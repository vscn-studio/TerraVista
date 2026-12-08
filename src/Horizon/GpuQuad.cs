using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using Vintagestory.API.Client;

namespace TerraVista;

// The buffer texture uses RGBA32UI. All coordinates are local to a tile.
[StructLayout(LayoutKind.Sequential)]
internal readonly record struct GeometryTexel(int A,int B,int C,int D)
{
    public const int Bytes=16;
    // Cube coordinates are integral in X/Z. Liquid levels have eight steps
    // per block. Split two signed 24-bit heights across the three words.
    public static GeometryTexel Rectangle(float[] xyz,int vertex,int attributes)
    {
        int p=vertex*3,q=p+6;
        return Rectangle((int)xyz[p],xyz[p+1],(int)xyz[p+2],(int)xyz[q],xyz[q+1],(int)xyz[q+2],attributes);
    }

    public static GeometryTexel Rectangle(int x0,float y0,int z0,int x1,float y1,int z1,int attribute)
    {
        int a=(int)(y0*8),b=(int)(y1*8);
        return new(x0|(z0<<12)|((a>>16)<<24),x1|(z1<<12)|((b>>16)<<24),(a&65535)|(b<<16),attribute);
    }
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct GpuCluster(int X,int Z,int Size,int NativeSections,
    float MinX,float MinY,float MinZ,int Count,float MaxX,float MaxY,float MaxZ,int FirstRecord,int Direction);

// Tile draws share one vertex buffer. Only the index order changes so both
// the depth pass and the transparent pass can skip the other material group.
internal sealed record TileDrawData(int OpaqueIndices,int TransparentIndices,bool Water,int[] Materials)
{
    public static TileDrawData Prepare(MeshData mesh,VoxelModels models)
    {
        mesh.Flags??=new int[mesh.VerticesCount];
        var materials=new HashSet<int>();
        bool water=false;
        int opaque=0;
        for (int i=0;i<mesh.VerticesCount;i+=4)
        {
            int flags=mesh.Flags[i];
            if ((flags&VoxelModels.ModelFlag)==0)
            {
                int id=(int)Math.Abs(mesh.Uv[2*i]),side=(int)mesh.Uv[2*i+1];
                flags=models.FaceFlags(id,side)|(flags&VoxelModels.ReliefMask);
                Array.Fill(mesh.Flags,flags,i,4);
                if (id>0) materials.Add(id);
                water|=(flags&(1<<17))!=0 && side==0;
            }
            if ((flags&VoxelModels.TransparentFlag)==0) opaque+=6;
        }
        int transparent=mesh.IndicesCount-opaque;
        if (opaque>0 && transparent>0)
        {
            int nextOpaque=0,nextTransparent=opaque;
            var indices=new int[mesh.IndicesCount];
            for (int i=0,q=0;i<mesh.IndicesCount;i+=6,q+=4)
            {
                ref int next=ref ((mesh.Flags[q]&VoxelModels.TransparentFlag)==0 ? ref nextOpaque : ref nextTransparent);
                Array.Copy(mesh.Indices,i,indices,next,6);
                next+=6;
            }
            mesh.Indices=indices;
        }
        return new(opaque,transparent,water,materials.ToArray());
    }
}

internal sealed class GpuGeometry : IDisposable
{
    // Relative addresses account for pooled padding. Bound retained
    // arrays across producer/render threads rather than allocating LOH buffers
    // for every replacement mesh. Published GPU data no longer needs these.
    private static readonly object bufferLock=new();
    private sealed class BufferGroup
    {
        public readonly Stack<GeometryTexel[]> Arrays=new();
        public long Touched;
    }
    private static readonly Dictionary<int,BufferGroup> buffers=[];
    private static long bufferClock;
    private static long retained;
    private bool disposed;
    private static GeometryTexel[] Rent(int count,bool bucket=false)
    {
        if(bucket && count>0)
        {
            // Meshes of almost identical length should reuse the same staging
            // allocation. Bound slack to about 12.5%; shader offsets use the
            // actual array length, so padding never becomes a rendered face.
            int quantum=count<1024 ? 64 : 1<<Math.Max(6,System.Numerics.BitOperations.Log2((uint)count)-3);
            count=(count+quantum-1)&-quantum;
        }
        lock (bufferLock)
        {
            int length=count;
            // Closely sized geometry and attribute tables share staging capacity.
            // Relative addresses use the rented capacity; rectangle attributes
            // occupy the table's tail, after any unused model-attribute padding.
            if(bucket && !buffers.ContainsKey(length))
                foreach(int available in buffers.Keys)
                    if(available>=count && available<=count+count/8 && (length==count || available<length)) length=available;
            if (buffers.TryGetValue(length,out var group) && group.Arrays.TryPop(out var data))
            {
                retained-=length*(long)GeometryTexel.Bytes;
                group.Touched=++bufferClock;
                if (group.Arrays.Count==0) buffers.Remove(length);
                return data;
            }
        }
        return new GeometryTexel[count];
    }
    private static void Return(GeometryTexel[] data)
    {
        long bytes=data.Length*(long)GeometryTexel.Bytes;
        if (bytes<16384 || bytes>(16L<<20)) return;
        lock (bufferLock)
        {
            if(buffers.TryGetValue(data.Length,out var existing) && existing.Arrays.Count>=2) return;
            // Evict only the oldest idle allocation, not the entire hot pool.
            while(retained+bytes>(32L<<20))
            {
                int oldest=0; long stamp=long.MaxValue;
                foreach(var entry in buffers)
                    if(entry.Value.Touched<stamp) { oldest=entry.Key; stamp=entry.Value.Touched; }
                var cold=buffers[oldest];
                cold.Arrays.Pop(); retained-=oldest*(long)GeometryTexel.Bytes;
                if(cold.Arrays.Count==0) buffers.Remove(oldest);
            }
            if (!buffers.TryGetValue(data.Length,out var group)) buffers.Add(data.Length,group=new());
            group.Arrays.Push(data); group.Touched=++bufferClock; retained+=bytes;
        }
    }
    public void Dispose()
    {
        if (disposed) return;
        disposed=true;
        Return(Geometry); Return(Attributes);
    }
    internal const int ClusterQuads=256;
    internal const int TemplateFlag=1<<30;
    internal static int ModelStart(int first)=>(~first)&~TemplateFlag;
    internal static int Relocate(int first,int offset)=>first>=0 ? first+offset : ~((ModelStart(first)+offset)|((~first)&TemplateFlag));
    private readonly record struct ModelTemplate(GeometryTexel A,GeometryTexel B,GeometryTexel C,GeometryTexel D);
    [ThreadStatic] private static Dictionary<ModelTemplate,int>? templatePalette;
    private static long packedModelQuads,sharedModelQuads,modelRecordsSaved;
    internal static long PackedModelQuads=>Interlocked.Read(ref packedModelQuads);
    internal static long SharedModelQuads=>Interlocked.Read(ref sharedModelQuads);
    internal static long ModelRecordsSaved=>Interlocked.Read(ref modelRecordsSaved);
    private const int OwnerBits=unchecked((int)0xec000000);
    [ThreadStatic] private static Dictionary<GeometryTexel,int>? modelPalette;
    [ThreadStatic] private static List<GpuCluster>? modelClusters;
    [ThreadStatic] private static HashSet<int>? modelMaterials;
    public required GeometryTexel[] Geometry, Attributes;
    public required GpuCluster[] Clusters;
    public required int[] Materials;
    public bool Water;
    public int Records=>Geometry.Length+Attributes.Length;

    // Far terrain supplies exact rectangle corners directly. Only native model
    // faces need a four-vertex MeshData on the worker's indirect-draw path.
    internal sealed class Rectangles(HorizonTile tile,VoxelModels models) : IDisposable
    {
        private sealed class Scratch
        {
            public readonly Dictionary<GeometryTexel,int> Palette=[];
            public readonly HashSet<int> Materials=[];
        }
        [ThreadStatic] private static Scratch? availableScratch;
        private static Scratch TakeScratch()
        {
            var result=availableScratch;
            // A nested builder must never clear or append to a live builder's
            // palette. Keep at most one idle scratch per meshing thread.
            availableScratch=null;
            return result??new();
        }
        private static void ReturnScratch(Scratch scratch)
        {
            int capacity=scratch.Palette.EnsureCapacity(0);
            // Bound retained backing arrays, not just Count after Clear. A
            // high-entropy tile must not permanently grow worker scratch.
            if(capacity>65536 || scratch.Materials.EnsureCapacity(0)>4096) return;
            scratch.Palette.Clear(); scratch.Materials.Clear();
            if(availableScratch==null || capacity>availableScratch.Palette.EnsureCapacity(0))
                availableScratch=scratch;
        }
        private sealed class Chunk(int direction)
        {
            public readonly int Direction=direction;
            public readonly GeometryTexel[] Faces=ArrayPool<GeometryTexel>.Shared.Rent(ClusterQuads);
            public int Count;
            public Vector3 Min=new(float.MaxValue),Max=new(float.MinValue);
            public bool Water;
        }
        private readonly List<Chunk> chunks=[];
        private readonly int regions=tile.Size>=128 ? 16 : 1;
        private readonly Chunk?[] active=new Chunk?[9*(tile.Size>=128 ? 16 : 1)];
        private Scratch? scratch=TakeScratch();
        public int Count { get; private set; }

        public void Add(int x0,float y0,int z0,int x1,float y1,int z1,int material,int axis,int color,int extraFlags=0)
        {
            var palette=scratch!.Palette;
            int id=Math.Abs(material),flags=models.FaceFlags(id,axis)|extraFlags;
            int direction=(flags&VoxelModels.TransparentFlag)!=0 ? 8 : (flags&(1<<18))!=0 ? axis%6 : 6;
            int bin=direction*regions;
            if (regions>1) bin+=SpatialBin(x0+x1,z0+z1,tile.Size);
            if (active[bin] is not {} chunk || chunk.Count==ClusterQuads)
            {
                active[bin]=chunk=new(direction);
                chunks.Add(chunk);
            }
            var key=new GeometryTexel(BitConverter.SingleToInt32Bits(material),BitConverter.SingleToInt32Bits(axis),color,flags);
            if (!palette.TryGetValue(key,out int attribute)) palette.Add(key,attribute=palette.Count);
            chunk.Faces[chunk.Count++]=GeometryTexel.Rectangle(x0,y0,z0,x1,y1,z1,attribute);
            chunk.Min=Vector3.Min(chunk.Min,new(x0,Math.Min(y0,y1),z0));
            chunk.Max=Vector3.Max(chunk.Max,new(x1,Math.Max(y0,y1),z1));
            chunk.Water|=(flags&(1<<17))!=0 && axis==0;
            scratch.Materials.Add(id);
            Count++;
        }

        public GpuGeometry Finish(TileGeometry tileMesh)
        {
            if (Count==0) return Pack(tileMesh,models);
            var palette=scratch!.Palette;
            var materials=scratch.Materials;
            // Reserve the rectangle prefix in the final allocation. Model records
            // already address their final attribute table and cluster positions.
            var result=Pack(tileMesh,models,Count,palette.Count,chunks.Count);
            var geometry=result.Geometry;
            var attributes=result.Attributes;
            var clusters=result.Clusters;
            int modelAttributes=attributes.Length-palette.Count;
            foreach (var entry in palette) attributes[modelAttributes+entry.Value]=entry.Key;
            int at=0,i=0;
            bool water=false;
            foreach (var c in chunks)
            {
                var lo=c.Min; var hi=c.Max;
                int nativeY=lo.Y<0 ? -1 : ((int)lo.Y>>5)|(((int)Math.Ceiling(hi.Y)>>5)<<16);
                clusters[i++]=new(tile.X,tile.Z,tile.Size,c.Water?-1:nativeY,lo.X-0.5f,lo.Y-0.5f,lo.Z-0.5f,c.Count*6,
                    hi.X+0.5f,hi.Y+0.5f,hi.Z+0.5f,at,c.Direction);
                water|=c.Water;
                foreach (var face in c.Faces.AsSpan(0,c.Count))
                {
                    geometry[at]=face with { D=geometry.Length+modelAttributes+face.D-at };
                    at++;
                }
            }
            materials.UnionWith(result.Materials);
            result.Materials=materials.ToArray();
            result.Water|=water;
            return result;
        }

        public void Dispose()
        {
            var returned=scratch;
            if(returned==null) return;
            scratch=null;
            foreach (var c in chunks) ArrayPool<GeometryTexel>.Shared.Return(c.Faces);
            chunks.Clear(); Array.Clear(active);
            ReturnScratch(returned);
        }
    }

    private static int SpatialBin(float twiceX,float twiceZ,int size)
    {
        int x=Math.Clamp((int)(twiceX/(size/2)),0,3),z=Math.Clamp((int)(twiceZ/(size/2)),0,3);
        return z*4+x;
    }

    public static GpuGeometry Pack(TileGeometry tile,VoxelModels models)=>Pack(tile,models,0,0,0);

    private static GpuGeometry Pack(TileGeometry tile,VoxelModels models,int rectangleRecords,int rectangleAttributes,int rectangleClusters)
    {
        int quads=tile.Mesh.VerticesCount/4;
        var groups=ArrayPool<byte>.Shared.Rent(quads);
        var order=ArrayPool<int>.Shared.Rent(quads);
        var templateIds=ArrayPool<int>.Shared.Rent(quads);
        try { return Pack(tile,models,groups.AsSpan(0,quads),order,templateIds,rectangleRecords,rectangleAttributes,rectangleClusters); }
        finally
        {
            ArrayPool<byte>.Shared.Return(groups);
            ArrayPool<int>.Shared.Return(order);
            ArrayPool<int>.Shared.Return(templateIds);
        }
    }

    private static GpuGeometry Pack(TileGeometry tile,VoxelModels models,Span<byte> groups,int[] order,int[] templateIds,
        int rectangleRecords,int rectangleAttributes,int rectangleClusters)
    {
        var mesh=tile.Mesh;
        const int twoSided=6,modelGroup=7,transparentCube=8,transparentModel=9;
        // The far mesher visits columns in dispersed order. Give dense tiles
        // local draw bounds so one visible corner doesn't submit every face.
        int regions=tile.Tile.Size>=64 && groups.Length>=4*ClusterQuads ? 16 : 1;
        var counts=new int[10*regions];
        for (int q=0;q<groups.Length;q++)
        {
            int i=q*4,group=modelGroup;
            if (((mesh.Flags?[i]??0)&VoxelModels.ModelFlag)==0)
            {
                int id=(int)Math.Abs(mesh.Uv[2*i]),side=(int)mesh.Uv[2*i+1];
                int flags=models.FaceFlags(id,side);
                group=(flags & VoxelModels.TransparentFlag)!=0 ? transparentCube : (flags&(1<<18))!=0 ? side%6 : twoSided;
            }
            else if ((mesh.Flags![i]&VoxelModels.TransparentFlag)!=0) group=transparentModel;
            int bin=group*regions;
            if (regions>1)
            {
                int p=i*3;
                bin+=SpatialBin(mesh.xyz[p]+mesh.xyz[p+6],mesh.xyz[p+2]+mesh.xyz[p+8],tile.Tile.Size);
            }
            groups[q]=(byte)bin;
            counts[bin]++;
        }
        int modelQuads=0;
        for (int i=0;i<regions;i++) modelQuads+=counts[modelGroup*regions+i]+counts[transparentModel*regions+i];
        var ends=new int[counts.Length];
        for (int g=1;g<ends.Length;g++) ends[g]=ends[g-1]+counts[g-1];
        for (int q=0;q<groups.Length;q++) order[ends[groups[q]]++]=q;
        var palette=modelPalette??=new Dictionary<GeometryTexel,int>();
        var materials=modelMaterials??=new HashSet<int>();
        var clusters=modelClusters??=new List<GpuCluster>();
        palette.Clear(); materials.Clear(); clusters.Clear();
        // Repeated model faces share exact local positions. Translation and
        // per-corner attributes stay with each instance, so lighting, UVs and
        // ownership do not prevent shape reuse or lose their original precision.
        var templates=templatePalette??=new Dictionary<ModelTemplate,int>();
        templates.Clear();
        bool shared=false;
        int templateStart=rectangleRecords+groups.Length+modelQuads;
        if(modelQuads>=64)
        {
            // Stop early on high-entropy meshes instead of growing a large
            // dictionary only to discard it on every tile. Keep bounded scratch
            // for the next tile; fallback still preserves all original corners.
            int limit=Math.Min(16384,modelQuads/4);
            bool overflow=false;
            Span<GeometryTexel> corners=stackalloc GeometryTexel[4];
            for(int q=0;q<groups.Length;q++)
            {
                if(groups[q]/regions is not (modelGroup or transparentModel)) continue;
                int i=q*4;
                var anchor=Anchor(i);
                // A distant fractional coordinate may not survive subtract/add
                // exactly. Use zero translation for that face rather than round.
                for(int c=0;c<4;c++)
                {
                    int p=(i+c)*3;
                    var v=new Vector3(mesh.xyz[p],mesh.xyz[p+1],mesh.xyz[p+2]);
                    if(v-anchor+anchor!=v) { anchor=Vector3.Zero; break; }
                }
                for(int c=0;c<4;c++)
                {
                    int v=i+c,p=v*3;
                    corners[c]=new(BitConverter.SingleToInt32Bits(mesh.xyz[p]-anchor.X),
                        BitConverter.SingleToInt32Bits(mesh.xyz[p+1]-anchor.Y),BitConverter.SingleToInt32Bits(mesh.xyz[p+2]-anchor.Z),
                        0);
                }
                var key=new ModelTemplate(corners[0],corners[1],corners[2],corners[3]);
                if(!templates.TryGetValue(key,out int id))
                {
                    if(templates.Count==limit) { overflow=true; break; }
                    templates.Add(key,id=templates.Count);
                }
                templateIds[q]=anchor==Vector3.Zero ? ~id : id;
            }
            shared=!overflow && modelQuads*2+templates.Count*4<=modelQuads*3; // Save at least 25% of model records.
        }
        var geometry=Rent(shared ? templateStart+templates.Count*4 : rectangleRecords+groups.Length+modelQuads*3,true);
        Interlocked.Add(ref packedModelQuads,modelQuads);
        if(shared)
        {
            Interlocked.Add(ref sharedModelQuads,modelQuads);
            Interlocked.Add(ref modelRecordsSaved,modelQuads*2L-templates.Count*4L);
        }
        if(shared)
            foreach(var pair in templates)
            {
                int start=templateStart+pair.Value*4;
                Write(pair.Key.A,0); Write(pair.Key.B,1); Write(pair.Key.C,2); Write(pair.Key.D,3);
                void Write(GeometryTexel corner,int offset)
                {
                    int address=start+offset;
                    geometry[address]=corner;
                }
            }
        var t=tile.Tile;
        int nativeY=tile.MinY<0 ? -1 : (tile.MinY>>5)|((tile.MaxY>>5)<<16);
        bool hasWater=false;
        int at=rectangleRecords;
        for (int bin=0;bin<counts.Length;bin++)
        {
            if (counts[bin]==0) continue;
            int group=bin/regions;
            bool model=group is modelGroup or transparentModel,water=false;
            int first=at,quads=0;
            Vector3 lo=new(float.MaxValue),hi=new(float.MinValue);
            for (int n=ends[bin]-counts[bin];n<ends[bin];n++)
            {
                int i=order[n]*4;
                if(model && shared)
                {
                    int id=templateIds[order[n]];
                    var anchor=id<0 ? Vector3.Zero : Anchor(i);
                    int template=templateStart+(id<0?~id:id)*4;
                    geometry[at]=new(BitConverter.SingleToInt32Bits(anchor.X),BitConverter.SingleToInt32Bits(anchor.Y),
                        BitConverter.SingleToInt32Bits(anchor.Z),template-at);
                    at++;
                    geometry[at]=new(CornerAttribute(i),CornerAttribute(i+1),CornerAttribute(i+2),CornerAttribute(i+3));
                    at++;
                    int CornerAttribute(int v)
                    {
                        int flags=mesh.Flags![v],owner=((flags>>26)&3)|((flags>>>29)<<2);
                        return ((Attribute(v,flags&~OwnerBits)-at)<<5)|owner;
                    }
                }
                if (!model)
                {
                    int id=(int)Math.Abs(mesh.Uv[2*i]),side=(int)mesh.Uv[2*i+1];
                    materials.Add(id);
                    int flags=models.FaceFlags(id,side)|((mesh.Flags?[i]??0)&VoxelModels.ReliefMask);
                    water|=(flags&(1<<17))!=0 && side==0;
                    geometry[at]=GeometryTexel.Rectangle(mesh.xyz,i,Attribute(i,flags)-at);
                    at++;
                }
                for (int v=i;v<i+4;v++)
                {
                    int p=v*3;
                    var position=new Vector3(mesh.xyz[p],mesh.xyz[p+1],mesh.xyz[p+2]);
                    lo=Vector3.Min(lo,position); hi=Vector3.Max(hi,position);
                    if (!model || shared) continue;
                    int flags=mesh.Flags![v],owner=((flags>>26)&3)|((flags>>>29)<<2);
                    int delta=Attribute(v,flags&~OwnerBits)-at;
                    geometry[at++]=new(BitConverter.SingleToInt32Bits(position.X),BitConverter.SingleToInt32Bits(position.Y),
                        BitConverter.SingleToInt32Bits(position.Z),(delta<<5)|owner);
                }
                if (++quads==ClusterQuads) Finish();
            }
            if (quads!=0) Finish();

            void Finish()
            {
                float margin=model?6:0.5f;
                clusters.Add(new(t.X,t.Z,t.Size,water?-1:nativeY,lo.X-margin,lo.Y-margin,lo.Z-margin,quads*6,
                    hi.X+margin,hi.Y+margin,hi.Z+margin,model?~(first|(shared?TemplateFlag:0)):first,group));
                hasWater|=water;
                first=at; quads=0; water=false; lo=new(float.MaxValue); hi=new(float.MinValue);
            }
        }
        var attributes=Rent(palette.Count+rectangleAttributes,true);
        foreach (var entry in palette) attributes[entry.Value]=entry.Key;
        var finalClusters=new GpuCluster[rectangleClusters+clusters.Count];
        clusters.CopyTo(finalClusters,rectangleClusters);
        var result=new GpuGeometry(){Geometry=geometry,Attributes=attributes,Clusters=finalClusters,Materials=materials.ToArray(),Water=hasWater};
        // Keep worker scratch bounded after unusually complex authored models.
        if (palette.Count>262144) modelPalette=null;
        palette.Clear(); materials.Clear(); clusters.Clear();
        templates.Clear();
        return result;

        Vector3 Anchor(int v)=>new(MathF.Floor(mesh.xyz[v*3]),MathF.Floor(mesh.xyz[v*3+1]),MathF.Floor(mesh.xyz[v*3+2]));
        int Attribute(int v,int flags)=>geometry.Length+AttributeIndex(v,flags);
        int AttributeIndex(int v,int flags)
        {
            var key=new GeometryTexel(BitConverter.SingleToInt32Bits(mesh.Uv[v*2]),BitConverter.SingleToInt32Bits(mesh.Uv[v*2+1]),
                BitConverter.ToInt32(mesh.Rgba,v*4),flags);
            if (!palette.TryGetValue(key,out int index))
            {
                palette.Add(key,index=palette.Count);
            }
            return index;
        }
    }
}
