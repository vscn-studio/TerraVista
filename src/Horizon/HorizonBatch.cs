using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace TerraVista;

// The compute shader writes standard DrawElementsIndirectCommand records. Tile meshes
// share reusable vertex slots and one quad index buffer across all VAOs.
internal sealed class HorizonBatch : IDisposable
{
    internal enum CullMode
    {
        Normal,
        NoDepth,
        NoNative,
        NoOcclusion,
        ForceVisible,
        Shadow
    }

    internal readonly record struct VisibilityStats(int Clusters,int Drawn,int Backface,int Radius,int Frustum,int Depth,int Native)
    {
        public int Rejected=>Clusters-Drawn;
    }

    private const int ClusterVertices=GpuGeometry.ClusterQuads*4, BoundsBytes=52, DrawBytes=20;
    internal const int GeometryUnit=16;
    internal static long GeometryBudget()
    {
        int count=GL.GetInteger(GetPName.NumExtensions);
        for (int i=0;i<count;i++)
        {
            if (GL.GetString(StringNameIndexed.Extensions,i)!="GL_NVX_gpu_memory_info") continue;
            // Reserve up to one eighth of reported free VRAM for horizon meshes.
            // Keep the cap bounded so chunks, framebuffers, shadows and the desktop
            // retain room even on high-memory GPUs.
            long availableKiB=GL.GetInteger((GetPName)0x9049);
            if (availableKiB>0) return HorizonGeometryBudget.ForAvailableVideoMemory(availableKiB*1024);
        }
        // Integrated GPUs and drivers without NVX reporting share the system
        // memory pool. Keep their horizon allocation deliberately small.
        return HorizonGeometryBudget.ForAvailableVideoMemory(0);
    }
    private readonly long budget;
    public long ReservedBytes=>pages.Sum(p=>(long)p.Capacity*GeometryTexel.Bytes);
    public long FailedReservations { get; private set; }
    private readonly int pageLimit=GL.GetInteger(GetPName.MaxTextureBufferSize);
    private readonly List<Page> pages = [];
    public long UsedBytes=>pages.Sum(p=>(long)p.Used*GeometryTexel.Bytes);
    private readonly HorizonSelection selection = new();
    public bool HasOpaqueModels => selection.HasOpaqueModels;
    private readonly List<HorizonSelection.PageInput> selectionPages = [];
    private readonly List<Item> selectionInput = [];
    private Item[] selectionSnapshot = [];
    private int selectionSnapshotCount;
    private bool selectionGpuDirty;
    private readonly int program, metadata, commands, cullReasons, quadIndices;
    private readonly int depthProgram,occlusionProgram,depthTiles,viewport,nativeProjection,horizonOcclusion;
    private readonly int sourceSize,sourceOffset;
    private int depthCells;
    private readonly int tileCount, viewProjection, cameraBlock, cameraOffset, eyeOffset, radius, nativeOrigin, cullModeUniform, recordReasonsUniform;
    private GpuCluster[] bounds = [];
    private HorizonTile[] tiles = [];
    private uint[] diagnostics = [];
    private uint[] reasons = [];
    private int count;
    private int cullReasonCapacity;
    public CullMode DiagnosticCullMode { get; private set; }
    public long SelectionCalls { get; private set; }
    public long SelectionUploads { get; private set; }
    public long SelectionUploadBytes { get; private set; }
    public long SelectionUnchanged { get; private set; }
    private readonly float[] lastMatrix=new float[16];
    private (double X,double Y,double Z,float Distance,int Native) lastCull;
    private bool cullValid;
    public int Submissions { get; private set; }

    internal sealed class Page : IDisposable
    {
        private readonly int vbo;
        public readonly int Vao, Texture, Capacity;
        private readonly List<(int Start,int Count)> free=[];
        public readonly List<HorizonSelection.Entry> Selection=[];
        public int Used { get; private set; }
        public Page(int capacity,int quadIndices,int metadata)
        {
            Capacity=capacity;
            free.Add((0,capacity));
            int oldVao = GL.GetInteger(GetPName.VertexArrayBinding);
            int oldArray = GL.GetInteger(GetPName.ArrayBufferBinding);
            Vao = GL.GenVertexArray(); vbo = GL.GenBuffer();
            GL.BindVertexArray(Vao);
            GL.BindBuffer(BufferTarget.ArrayBuffer, vbo);
            GL.BufferData(BufferTarget.ArrayBuffer, Capacity * GeometryTexel.Bytes, IntPtr.Zero, BufferUsageHint.DynamicDraw);
            int bound=GL.GetInteger(GetPName.TextureBindingBuffer);
            Texture=GL.GenTexture();
            GL.BindTexture(TextureTarget.TextureBuffer,Texture);
            GL.TexBuffer(TextureBufferTarget.TextureBuffer,SizedInternalFormat.Rgba32ui,vbo);
            GL.BindTexture(TextureTarget.TextureBuffer,bound);
            // Each indirect command selects its own bounds record via baseInstance.
            GL.BindBuffer(BufferTarget.ArrayBuffer,metadata);
            GL.VertexAttribIPointer(4, 3, VertexAttribIntegerType.Int, BoundsBytes, IntPtr.Zero);
            GL.VertexAttribDivisor(4,1);
            GL.EnableVertexAttribArray(4);
            GL.VertexAttribIPointer(5,1,VertexAttribIntegerType.Int,BoundsBytes,(IntPtr)44);
            GL.VertexAttribDivisor(5,1);
            GL.EnableVertexAttribArray(5);
            GL.BindBuffer(BufferTarget.ElementArrayBuffer, quadIndices);
            GL.BindVertexArray(oldVao);
            GL.BindBuffer(BufferTarget.ArrayBuffer, oldArray);
        }

        public Slot? Allocate(int length)
        {
            for (int i=0;i<free.Count;i++)
            {
                var span=free[i];
                if (span.Count<length) continue;
                if (span.Count==length) free.RemoveAt(i);
                else free[i]=(span.Start+length,span.Count-length);
                Used+=length;
                return new(this,span.Start,length);
            }
            return null;
        }

        public void Free(Slot slot)
        {
            int start=slot.Start,length=slot.Length,i=0;
            while (i<free.Count && free[i].Start<start) i++;
            if (i>0 && free[i-1].Start+free[i-1].Count==start)
            {
                i--; start=free[i].Start; length+=free[i].Count; free.RemoveAt(i);
            }
            if (i<free.Count && start+length==free[i].Start)
            {
                length+=free[i].Count; free.RemoveAt(i);
            }
            free.Insert(i,(start,length)); Used-=slot.Length;
        }

        public void Upload(Slot slot,GpuGeometry data,int first,int count)
        {
            int old=GL.GetInteger(GetPName.ArrayBufferBinding);
            GL.BindBuffer(BufferTarget.ArrayBuffer,vbo);
            try
            {
                int geometryCount=Math.Clamp(data.GeometryCount-first,0,count);
                Write(data.Geometry,first,first,geometryCount);
                Write(data.Attributes,Math.Max(0,first-data.GeometryCount),first+geometryCount,count-geometryCount);
            }
            finally { GL.BindBuffer(BufferTarget.ArrayBuffer,old); }

            void Write(GeometryTexel[] records,int source,int destination,int length)
            {
                if (length==0) return;
                GL.BufferSubData(BufferTarget.ArrayBuffer,(IntPtr)((slot.Start+destination)*GeometryTexel.Bytes),
                    length*GeometryTexel.Bytes,ref records[source]);
            }
        }

        public void Dispose() { Selection.Clear(); GL.DeleteVertexArray(Vao); GL.DeleteTexture(Texture); GL.DeleteBuffer(vbo); }
    }

    internal sealed record Slot(Page Page,int Start,int Length)
    {
        public GpuCluster[] Clusters=[];
    }
    internal readonly record struct Item(HorizonTile Tile,Slot Slot);

    public static HorizonBatch? TryCreate(ICoreClientAPI api,long budget)
    {
        if (!api.Render.UseSSBOs) return null;
        int major = GL.GetInteger(GetPName.MajorVersion), minor = GL.GetInteger(GetPName.MinorVersion);
        if (major < 4 || major == 4 && minor < 3) return null;
        int cull=0,depth=0,occlusion=0;
        try
        {
            cull=Compile("terravistacull");
            depth=Compile("terravistadepth");
            occlusion=Compile("terravistaocclusion");
            return new HorizonBatch(cull,depth,occlusion,budget);
        }
        catch (Exception e)
        {
            if (cull!=0) GL.DeleteProgram(cull);
            if (depth!=0) GL.DeleteProgram(depth);
            if (occlusion!=0) GL.DeleteProgram(occlusion);
            api.Logger.Warning("TerraVista will use individual tile draws: {0}", e.Message);
            return null;
        }
        int Compile(string name)
        {
            int shader = GL.CreateShader(ShaderType.ComputeShader), program = GL.CreateProgram();
            try
            {
                GL.ShaderSource(shader, api.Assets.Get(new AssetLocation("terravista", $"shaders/{name}.comp")).ToText());
                GL.CompileShader(shader);
                GL.GetShader(shader, ShaderParameter.CompileStatus, out int ok);
                if (ok == 0) throw new InvalidOperationException(GL.GetShaderInfoLog(shader));
                GL.AttachShader(program, shader);
                GL.LinkProgram(program);
                GL.GetProgram(program, GetProgramParameterName.LinkStatus, out ok);
                if (ok == 0) throw new InvalidOperationException(GL.GetProgramInfoLog(program));
                return program;
            }
            catch
            {
                GL.DeleteProgram(program);
                throw;
            }
            finally { GL.DeleteShader(shader); }
        }
    }

    private HorizonBatch(int program,int depthProgram,int occlusionProgram,long budget)
    {
        this.program = program;
        this.depthProgram=depthProgram;
        this.occlusionProgram=occlusionProgram;
        sourceSize=GL.GetUniformLocation(occlusionProgram,"sourceSize");
        sourceOffset=GL.GetUniformLocation(occlusionProgram,"sourceOffset");
        depthTiles=GL.GenBuffer();
        viewport=GL.GetUniformLocation(program,"viewport");
        nativeProjection=GL.GetUniformLocation(program,"nativeProjection");
        horizonOcclusion=GL.GetUniformLocation(program,"horizonOcclusion");
        this.budget=budget;
        metadata = GL.GenBuffer(); commands = GL.GenBuffer(); cullReasons=GL.GenBuffer(); quadIndices = GL.GenBuffer();
        var indices=new int[ClusterVertices/4*6];
        for (int i=0,j=0;i<ClusterVertices;i+=4,j+=6)
        {
            indices[j]=indices[j+3]=i; indices[j+1]=i+1;
            indices[j+2]=indices[j+4]=i+2; indices[j+5]=i+3;
        }
        int old=GL.GetInteger(GetPName.ArrayBufferBinding);
        GL.BindBuffer(BufferTarget.ArrayBuffer,quadIndices);
        GL.BufferData(BufferTarget.ArrayBuffer,indices.Length*sizeof(int),indices,BufferUsageHint.StaticDraw);
        GL.BindBuffer(BufferTarget.ArrayBuffer,old);
        tileCount = GL.GetUniformLocation(program, "tileCount"); cullModeUniform=GL.GetUniformLocation(program,"cullMode");
        recordReasonsUniform=GL.GetUniformLocation(program,"recordReasons");
        viewProjection = GL.GetUniformLocation(program, "viewProjection");
        cameraBlock = GL.GetUniformLocation(program, "cameraBlock"); cameraOffset = GL.GetUniformLocation(program, "cameraOffset");
        eyeOffset=GL.GetUniformLocation(program,"eyeOffset");
        radius = GL.GetUniformLocation(program, "radius"); nativeOrigin = GL.GetUniformLocation(program, "nativeOrigin");
    }

    private readonly Queue<(Slot Slot,IntPtr Fence)> retired=[];

    public Slot? Reserve(int records)
    {
        CollectReleased();
        int capacity=(records+31)&~31;
        foreach (var p in pages) if (p.Allocate(capacity) is {} slot) return slot;
        // Keep empty pages for streamed replacements, but release incompatible
        // ones if a larger allocation actually needs their budget.
        foreach(var unused in pages.Where(p=>p.Used==0).ToArray())
        { pages.Remove(unused); unused.Dispose(); }
        int available=(int)((budget-ReservedBytes)/GeometryTexel.Bytes);
        // Grow from 2 to 32 MiB pages as coverage fills. More tiles share each
        // indirect submission while the first uploads keep their small pages.
        int target=131072<<Math.Min(4,pages.Count);
        int size=Math.Min(Math.Min(pageLimit,available),Math.Max(target,capacity));
        if (size<capacity) { FailedReservations++; return null; }
        var page=new Page(size,quadIndices,metadata);
        pages.Add(page);
        return page.Allocate(capacity);
    }

    public static void Publish(Slot slot,GpuGeometry geometry)
    {
        var clusters=geometry.Clusters;
        for (int i=0;i<clusters.Length;i++)
        {
            int first=clusters[i].FirstRecord;
            clusters[i]=clusters[i] with {FirstRecord=GpuGeometry.Relocate(first,slot.Start)};
        }
        slot.Clusters=clusters;
    }

    public void Release(Slot slot)
    {
        // Previous-frame draws may still read this region. Defer reuse until
        // the fence signals; never stall BufferSubData on an in-flight mesh.
        retired.Enqueue((slot,GL.FenceSync(SyncCondition.SyncGpuCommandsComplete,WaitSyncFlags.None)));
    }

    private void CollectReleased()
    {
        while(retired.TryPeek(out var item))
        {
            var status=GL.ClientWaitSync(item.Fence,ClientWaitSyncFlags.None,0);
            if(status is WaitSyncStatus.TimeoutExpired or WaitSyncStatus.WaitFailed) break;
            retired.Dequeue(); GL.DeleteSync(item.Fence);
            var page=item.Slot.Page;
            page.Free(item.Slot);
            if(page.Used==0 && pages.Count(p=>p.Used==0)>1) { pages.Remove(page); page.Dispose(); }
        }
    }

    public void SetSelection(IEnumerable<Item> selected)
    {
        SelectionCalls++;
        selectionInput.Clear();
        foreach(var item in selected) selectionInput.Add(item);
        if(!selectionGpuDirty && MatchesSelectionInput())
        {
            SelectionUnchanged++;
            return;
        }
        int oldCapacity = bounds.Length;
        foreach (var page in pages) page.Selection.Clear();
        foreach (var item in selectionInput)
            item.Slot.Page.Selection.Add(new(item.Tile,item.Slot,item.Slot.Clusters));
        selectionPages.Clear();
        foreach (var page in pages)
            selectionPages.Add(new(page,page.Selection));
        bool rebuilt=selection.Rebuild(selectionPages);
        if(rebuilt)
        {
            cullValid=false;
            selectionGpuDirty=true;
        }
        if (!rebuilt && !selectionGpuDirty)
        {
            SelectionUnchanged++;
            SaveSelectionInput();
            return;
        }
        bounds=selection.Bounds;
        tiles=selection.Tiles;
        count=selection.Count;
        if (count == 0)
        {
            selectionGpuDirty=false;
            SaveSelectionInput();
            return;
        }
        int oldArray = GL.GetInteger(GetPName.ArrayBufferBinding);
        if (oldCapacity != bounds.Length)
        {
            GL.BindBuffer(BufferTarget.ArrayBuffer, commands);
            GL.BufferData(BufferTarget.ArrayBuffer, bounds.Length * DrawBytes, IntPtr.Zero, BufferUsageHint.DynamicCopy);
            GL.BindBuffer(BufferTarget.ArrayBuffer,cullReasons);
            GL.BufferData(BufferTarget.ArrayBuffer,bounds.Length*sizeof(uint),IntPtr.Zero,BufferUsageHint.DynamicCopy);
            cullReasonCapacity=bounds.Length;
        }
        GL.BindBuffer(BufferTarget.ArrayBuffer, metadata);
        // The previous frame may still be culling from this buffer. Replace
        // its backing store before publishing a different cluster selection.
        GL.BufferData(BufferTarget.ArrayBuffer, bounds.Length * BoundsBytes, IntPtr.Zero, BufferUsageHint.StreamDraw);
        GL.BufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, count * BoundsBytes, bounds);
        GL.BindBuffer(BufferTarget.ArrayBuffer, oldArray);
        SelectionUploads++;
        SelectionUploadBytes+=count*(long)BoundsBytes;
        selectionGpuDirty=false;
        SaveSelectionInput();
    }

    private bool MatchesSelectionInput()
    {
        if(selectionInput.Count!=selectionSnapshotCount) return false;
        for(int i=0;i<selectionSnapshotCount;i++)
        {
            var current=selectionInput[i];
            var previous=selectionSnapshot[i];
            if(current.Tile!=previous.Tile || !ReferenceEquals(current.Slot,previous.Slot) ||
                !ReferenceEquals(current.Slot.Clusters,previous.Slot.Clusters)) return false;
        }
        return true;
    }

    private void SaveSelectionInput()
    {
        HorizonSelectionSnapshot.Save(selectionInput,ref selectionSnapshot,ref selectionSnapshotCount);
    }

    private readonly record struct Binding(int Id, long Start, long Size)
    {
        public static Binding Get(int index)
        {
            GL.GetInteger(GetIndexedPName.ShaderStorageBufferBinding, index, out int id);
            if (id == 0) return default;
            GL.GetInteger64(GetIndexedPName.ShaderStorageBufferStart, index, out long start);
            GL.GetInteger64(GetIndexedPName.ShaderStorageBufferSize, index, out long size);
            return new(id, start, size);
        }
        public void Restore(int index)
        {
            if (Size > 0) GL.BindBufferRange(BufferRangeTarget.ShaderStorageBuffer, index, Id, (IntPtr)Start, (IntPtr)Size);
            else GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer, index, Id);
        }
    }

    public void SetDiagnosticCullMode(CullMode mode)
    {
        if (DiagnosticCullMode==mode) return;
        DiagnosticCullMode=mode;
        cullValid=false;
    }

    public void Draw(int terrainProgram, int blockLocation, float[] matrix, Vec3d camera, float distance, NativeSections native,bool cull,bool transparent,
        FrameBufferRef primary,float[] projection,Vec3f eye,int horizonDepth=0,int modelGroup=-1)
    {
        Submissions = 0;
        if (count == 0) return;
        var key=(camera.X,camera.Y,camera.Z,distance,native.Revision);
        // Re-evaluate current native depth even for a stationary camera. A newly
        // opened doorway or unloaded chunk must immediately reveal the horizon.
        bool depthCulling=DiagnosticCullMode is CullMode.Normal or CullMode.NoNative;
        bool horizon=depthCulling && horizonDepth>0 && count>=256;
        bool occlusion=depthCulling && (horizon || count>=256 && native.Count>0 && primary.DepthTextureId>0);
        cull=cull && (DiagnosticCullMode!=CullMode.Normal || occlusion || !cullValid || key!=lastCull || !matrix.AsSpan().SequenceEqual(lastMatrix));
        int oldVao = GL.GetInteger(GetPName.VertexArrayBinding);
        int oldIndirect = GL.GetInteger(GetPName.DrawIndirectBufferBinding);
        int oldStorage = cull ? GL.GetInteger(GetPName.ShaderStorageBufferBinding) : 0;
        int activeTexture=GL.GetInteger(GetPName.ActiveTexture);
        GL.ActiveTexture(TextureUnit.Texture0+GeometryUnit);
        int previousTexture=GL.GetInteger(GetPName.TextureBindingBuffer);
        var binding6 = cull ? Binding.Get(6) : default; var binding7 = cull ? Binding.Get(7) : default;
        var binding8 = cull ? Binding.Get(8) : default;
        var binding5 = cull && occlusion ? Binding.Get(5) : default;
        int x = (int)Math.Floor(camera.X), z = (int)Math.Floor(camera.Z);
        try
        {
            if (cull)
            {
                if (occlusion)
                {
                    int w=(primary.Width+15)/16,h=(primary.Height+15)/16;
                    GL.ActiveTexture(TextureUnit.Texture14);
                    int oldDepth=GL.GetInteger(GetPName.TextureBinding2D);
                    GL.BindTexture(TextureTarget.Texture2D,horizon ? horizonDepth : primary.DepthTextureId);
                    GL.BindBuffer(BufferTarget.ShaderStorageBuffer,depthTiles);
                    int cells=0;
                    for(int cw=w,ch=h;;cw=(cw+1)/2,ch=(ch+1)/2)
                    {
                        cells+=cw*ch;
                        if(cw==1 && ch==1) break;
                    }
                    if (depthCells!=cells)
                    {
                        depthCells=cells;
                        GL.BufferData(BufferTarget.ShaderStorageBuffer,depthCells*sizeof(float),IntPtr.Zero,BufferUsageHint.DynamicCopy);
                    }
                    GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer,5,depthTiles);
                    GL.UseProgram(horizon ? occlusionProgram : depthProgram);
                    if(horizon) GL.Uniform1(sourceOffset,-1);
                    GL.DispatchCompute(w,h,1);
                    GL.MemoryBarrier(MemoryBarrierFlags.ShaderStorageBarrierBit);
                    if(horizon)
                    {
                        int offset=0;
                        while(w>1 || h>1)
                        {
                            GL.Uniform2(sourceSize,w,h); GL.Uniform1(sourceOffset,offset);
                            GL.DispatchCompute((w+15)/16,(h+15)/16,1);
                            GL.MemoryBarrier(MemoryBarrierFlags.ShaderStorageBarrierBit);
                            // One workgroup reduces 16x16 source cells to a
                            // single cell, writing each intermediate level.
                            for(int level=0;level<4 && (w>1 || h>1);level++)
                            {
                                offset+=w*h; w=(w+1)/2; h=(h+1)/2;
                            }
                        }
                    }
                    GL.BindTexture(TextureTarget.Texture2D,oldDepth);
                    GL.ActiveTexture(TextureUnit.Texture0+GeometryUnit);
                }
                GL.UseProgram(program);
                GL.Uniform2(viewport,occlusion ? primary.Width : 0,primary.Height);
                GL.Uniform2(nativeProjection,projection[10],projection[14]);
                GL.Uniform1(horizonOcclusion,horizon ? 1 : 0);
                GL.Uniform1(tileCount,count); GL.UniformMatrix4(viewProjection,1,false,matrix);
                GL.Uniform1(cullModeUniform,(int)DiagnosticCullMode);
                GL.Uniform1(recordReasonsUniform,DiagnosticCullMode is CullMode.Normal or CullMode.Shadow ? 0 : 1);
                GL.Uniform2(cameraBlock,x,z); GL.Uniform3(cameraOffset,(float)(camera.X-x),(float)camera.Y,(float)(camera.Z-z));
                GL.Uniform3(eyeOffset,eye.X,eye.Y,eye.Z);
                GL.Uniform1(radius,distance); GL.Uniform2(nativeOrigin,native.X,native.Z);
                GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer,6,metadata);
                GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer,7,commands);
                if(cullReasonCapacity<count)
                {
                    GL.BindBuffer(BufferTarget.ShaderStorageBuffer,cullReasons);
                    GL.BufferData(BufferTarget.ShaderStorageBuffer,count*sizeof(uint),IntPtr.Zero,BufferUsageHint.DynamicCopy);
                    cullReasonCapacity=count;
                }
                GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer,8,cullReasons);
                GL.DispatchCompute((count+63)/64,1,1);
                GL.MemoryBarrier(MemoryBarrierFlags.CommandBarrierBit | MemoryBarrierFlags.BufferUpdateBarrierBit);
                lastCull=key; matrix.CopyTo(lastMatrix,0); cullValid=!occlusion;
            }
            GL.UseProgram(terrainProgram);
            GL.Uniform2(blockLocation, x, z);
            GL.BindBuffer(BufferTarget.DrawIndirectBuffer, commands);
            foreach (var range in selection.Ranges)
            {
                if (range.Transparent!=transparent) continue;
                if(modelGroup>=0 && range.Model!=(modelGroup==1)) continue;
                var page=(Page)range.Page;
                GL.BindTexture(TextureTarget.TextureBuffer,page.Texture);
                GL.BindVertexArray(page.Vao);
                GL.MultiDrawElementsIndirect(PrimitiveType.Triangles, DrawElementsType.UnsignedInt,
                    (IntPtr)(range.First * DrawBytes), range.Count, 0);
                Submissions++;
            }
        }
        finally
        {
            GL.BindTexture(TextureTarget.TextureBuffer,previousTexture);
            GL.ActiveTexture((TextureUnit)activeTexture);
            GL.UseProgram(terrainProgram); GL.BindVertexArray(oldVao);
            GL.BindBuffer(BufferTarget.DrawIndirectBuffer, oldIndirect);
            if (cull)
            {
                if (occlusion) binding5.Restore(5);
                binding6.Restore(6); binding7.Restore(7); binding8.Restore(8);
                GL.BindBuffer(BufferTarget.ShaderStorageBuffer, oldStorage);
            }
        }
    }

    // Read back the actual nonempty GPU commands only when the player requests diagnostics.
    public VisibilityStats Inspect(Action<HorizonTile>? visible=null)
    {
        if (count == 0) return default;
        if (diagnostics.Length < count * 5) diagnostics = new uint[bounds.Length * 5];
        if(reasons.Length<count) reasons=new uint[bounds.Length];
        int old = GL.GetInteger(GetPName.ArrayBufferBinding);
        GL.BindBuffer(BufferTarget.ArrayBuffer, commands);
        GL.GetBufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, count * DrawBytes, diagnostics);
        if(DiagnosticCullMode!=CullMode.Normal)
        {
            GL.BindBuffer(BufferTarget.ArrayBuffer,cullReasons);
            GL.GetBufferSubData(BufferTarget.ArrayBuffer,IntPtr.Zero,count*sizeof(uint),reasons);
        }
        GL.BindBuffer(BufferTarget.ArrayBuffer, old);
        var seen=new HashSet<HorizonTile>();
        int drawn=0,backface=0,radius=0,frustum=0,depth=0,native=0;
        for (int i=0;i<count;i++)
        {
            if(diagnostics[i*5]>0)
            {
                drawn++;
                if(visible!=null && seen.Add(tiles[i])) visible(tiles[i]);
            }
            if(DiagnosticCullMode!=CullMode.Normal) switch(reasons[i])
            {
                case 1: backface++; break;
                case 2: radius++; break;
                case 3: frustum++; break;
                case 4: depth++; break;
                case 5: native++; break;
            }
        }
        return new(count,drawn,backface,radius,frustum,depth,native);
    }

    public void Dispose()
    {
        while(retired.TryDequeue(out var item)) GL.DeleteSync(item.Fence);
        foreach (var p in pages) p.Dispose();
        GL.DeleteBuffer(quadIndices); GL.DeleteBuffer(metadata); GL.DeleteBuffer(commands); GL.DeleteProgram(program);
        GL.DeleteBuffer(depthTiles); GL.DeleteBuffer(cullReasons); GL.DeleteProgram(depthProgram); GL.DeleteProgram(occlusionProgram);
    }
}
