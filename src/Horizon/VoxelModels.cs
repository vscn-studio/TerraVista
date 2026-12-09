using System.Collections.Concurrent;
using System.Numerics;
using System.Reflection;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;

namespace TerraVista;

internal sealed class VoxelModels
{
    internal readonly record struct BlockInfo(bool Hidden, bool Model, bool Occludes, bool Cutout, bool TopSoil, int Color,int Maps=0,float LiquidInset=0,EnumBlockMaterial Collapse=default,
        bool Rotate=false,float SizeAdjust=0,int DrawOffset=0,bool VaryY=false,bool Water=false,EnumFaceCullMode CullMode=EnumFaceCullMode.Default,byte OpaqueFaces=0,bool Transparent=false,
        bool HideEnclosedFoliage=false,bool Leaves=false,bool Ice=false,bool FarIceCube=false,bool SkipAtLod2=false,bool Dynamic=false);
    internal static readonly BlockFacing[] NativeFaces=[BlockFacing.UP,BlockFacing.WEST,BlockFacing.EAST,BlockFacing.NORTH,BlockFacing.SOUTH,BlockFacing.DOWN];
    private static readonly int[] Opposite=[5,2,1,4,3,0];
    internal readonly record struct ModelVertex(Vector3 Position, Vector2 Uv,int Normal=-1,byte Wind=0,bool Unshaded=false);
    // Keep the four corners inline. A face array used to allocate one
    // ModelVertex[] per quad, multiplying bakery allocations and pointer
    // chasing for large block models.
    internal readonly record struct Face(ModelVertex A,ModelVertex B,ModelVertex C,ModelVertex D,
        int Flags,int CullSide,int Tint=0,bool Detail=false,bool Fixed=false,int LightSide=6)
    {
        public Face(ModelVertex[] Corners,int Flags,int CullSide,int Tint=0,bool Detail=false,bool Fixed=false,int LightSide=6)
            : this(Corners[0],Corners[1],Corners[2],Corners[3],Flags,CullSide,Tint,Detail,Fixed,LightSide) { }
    }
    internal const int ModelFlag = 1 << 28;
    internal const int ModelSpriteFlag = 1 << 24;
    private readonly ModelSpriteIndex? spriteIndex;
    internal System.Func<int,bool>? UseSprite { get; set; }
    // Terrain caps use alpha and flag bits 24..27 for four horizon slopes.
    internal const int ReliefFlag=1<<20, ReliefMask=ReliefFlag|(15<<24);
    internal const int PageShift = 18;
    internal const int DetailFlag = 1 << 21;
    private const int MissingTexture = 7 << 12;
    // The 1.23-pre.3 API assembly omits this constant, but the matching
    // vertexflagbits.ash defines 0x0E1 << 13 as the reserved negative-zero
    // normal used by the engine to disable directional shading.
    private const int NativeUnshadedNormal = 0x0E1 << 13;
    // Bit 25 is free in TerraVista's model flags; wind data remains in vertex
    // color alpha. Preserve the engine's unshaded-normal marker across baking.
    internal const int UnshadedModelFlag = 1 << 25;
    internal const int CutoutFlag = 1 << 22;
    internal const int TransparentFlag = 1 << 23;
    private readonly BlockInfo[] blocks;
    internal byte[] VoxelPriorities { get; }
    private readonly byte[] sunLevels=Enumerable.Range(0,32).Select(i=>(byte)(255*i/31)).ToArray();
    private readonly byte[] normalizedSunlight=Enumerable.Range(0,256).Select(i=>(byte)i).ToArray();
    public int OpenSkyLevel { get; private set; }=31;
    public byte OpenSky { get; private set; }=255;
    private sealed record ShapeSet(Face[][] Variants,bool VaryY)
    {
        public Face[] At(int x,int y,int z) => Variants.Length==1 ? Variants[0] :
            Variants[GameMath.MurmurHash3Mod(x,VaryY?y:0,z,Variants.Length)];
    }
    private readonly ConcurrentDictionary<int,ShapeSet> shapes=new();
    private readonly ConcurrentQueue<int> requests = new();
    internal readonly record struct InstanceKey(int Id,int X,int Y,int Z);
    private readonly ConcurrentDictionary<InstanceKey,Face[]> instances=new();
    private readonly Dictionary<InstanceKey,HashSet<HorizonTile>> instanceUsers=[];
    private readonly Dictionary<ColumnPos,HashSet<InstanceKey>> instanceColumns=[];
    private readonly HashSet<InstanceKey> instancePending=[];
    private readonly ConcurrentQueue<InstanceKey> instanceRequests=new();
    private readonly PriorityQueue<InstanceKey,long> instanceRetries=new();
    private readonly Dictionary<InstanceKey,long> instanceRetryAt=[];
    private readonly HashSet<InstanceKey> instanceRefresh=[];
    private readonly Dictionary<Type,FieldInfo?> instanceMeshFields=[];
    private readonly Dictionary<InstanceKey,WeakReference<MeshData>> capturedInstanceMeshes=[];
    private IEnumerator<Face>? instanceBake;
    private MeshData? bakingNativeMesh;
    private InstanceKey bakingInstance;
    private List<Face>? bakingInstanceFaces;
    private bool instanceTurn=true;
    private IEnumerator<bool>? bake;
    private int bakingId;
    private readonly object waitLock=new();
    private readonly Dictionary<int,HashSet<HorizonTile>> waiting=new();
    private readonly Dictionary<HorizonTile,int> missingModels=new();
    private readonly ConcurrentQueue<HorizonTile> changed=new();
    public bool TryChanged(out HorizonTile tile)=>changed.TryDequeue(out tile);
    private readonly ICoreClientAPI? api;
    public int Count => shapes.Count+instances.Count;
    public int MissingFaces { get; private set; }

    internal static bool HiddenFromLod(int id,EnumDrawType drawType,string? blockClass,string? entityClass) =>
        id==0 || drawType==EnumDrawType.Empty;

    public VoxelModels(ICoreClientAPI api)
    {
        this.api = api;
        spriteIndex=new(api.BlockTextureAtlas);
        ConfigureSkylight(api.World.SunLightLevels,api.World.SunBrightness);
        var maps=((ClientMain)api.World).ColorMaps;
        int Map(string? name)=>name!=null && maps.TryGetValue(name,out var map) && map.LoadIntoBlockTextureAtlas ? map.RectIndex+1 : 0;
        blocks = new BlockInfo[api.World.Blocks.Count];
        foreach (var b in api.World.Blocks)
        {
            if (b == null || (uint)b.Id >= blocks.Length) continue;
            bool hidden = HiddenFromLod(b.Id,b.DrawType,b.Class,b.EntityClass);
            bool dynamic=WorldSurvey.HasDynamicShape(b.Class,b.EntityClass);
            bool model = !hidden && (dynamic || !SurfaceCapture.UsesCubeFaces(b));
            bool cutout = b.BlockMaterial is EnumBlockMaterial.Leaves or EnumBlockMaterial.Plant;
            int tint=ColorMapData.FromValues((byte)Map(b.SeasonColorMap),(byte)Map(b.ClimateColorMap),0,0,b.Frostable,b.ExtraColorBits);
            float inset = b.DrawType==EnumDrawType.Liquid && b.LiquidLevel is >=1 and <=7 ? 1-b.LiquidLevel/8f : 0;
            byte opaqueFaces=0;
            for (int side=0;side<6;side++)
                if (!hidden && !dynamic && b.SideOpaque[NativeFaces[side].Index]) opaqueFaces|=(byte)(1<<side);
            blocks[b.Id] = new(hidden, model && !b.IsMissing, !hidden && !model && !cutout && b.SideOpaque.All,
                cutout, b.DrawType == EnumDrawType.TopSoil, SurfaceCapture.MaterialColor(b),tint,inset,
                !dynamic && b.FaceCullMode==EnumFaceCullMode.CollapseMaterial ? b.BlockMaterial : default,
                !dynamic && b.RandomizeRotations,dynamic ? 0 : b.RandomSizeAdjust,dynamic ? 0 : b.RandomDrawOffset,!dynamic && b.RandomizeAxes==EnumRandomizeAxes.XYZ,
                b.BlockMaterial==EnumBlockMaterial.Water && b.DrawType==EnumDrawType.Liquid,dynamic ? EnumFaceCullMode.NeverCull : b.FaceCullMode,opaqueFaces,
                b.RenderPass==EnumChunkRenderPass.Transparent,cutout && b.Lod0Shape!=null &&
                b.FaceCullMode==EnumFaceCullMode.CollapseMaterial && b.Lod2Shape==null,b.BlockMaterial==EnumBlockMaterial.Leaves,
                b.BlockMaterial==EnumBlockMaterial.Ice,SurfaceCapture.UsesFarIceFaces(b),b.DoNotRenderAtLod2,
                dynamic);
        }
        VoxelPriorities = SurveyVoxels.Priorities(api.World.Blocks);
    }

    internal VoxelModels(BlockInfo[] infos, Dictionary<int,Face[]> models)
    {
        blocks=infos;
        VoxelPriorities = SurveyVoxels.Priorities(this, blocks.Length);
        foreach (var (id, faces) in models) shapes[id]=new([faces],false);
    }

    public BlockInfo Info(int id) => (uint)id < blocks.Length ? blocks[id] : new(false,false,true,false,false,0x86817a);
    public int FaceFlags(int id,int axis)
    {
        var info=Info(id);
        bool bareSoil=info.TopSoil && axis>=5;
        bool oneSided=(info.TopSoil || info.Occludes) && info.CullMode!=EnumFaceCullMode.NeverCull;
        return (bareSoil ? 0 : info.Maps)|(info.Cutout?1<<16:0)|(info.Water?1<<17:0)|
            (oneSided?1<<18:0)|(bareSoil?1<<19:0)|(info.Transparent || info.Water ? TransparentFlag : 0);
    }
    public byte Sunlight(int level) => sunLevels[level];
    internal byte NormalizedSunlight(int level) => normalizedSunlight[Math.Clamp(level,0,255)];
    internal void ConfigureSkylight(ReadOnlySpan<float> curve,int openSkyLevel)
    {
        for (int i=0;i<Math.Min(curve.Length,32);i++) sunLevels[i]=(byte)Math.Clamp(curve[i]*255.999f,0,255);
        // SunBrightness is the world's configured open-sky level, not the
        // time of day. Survival uses 22 even though the curve extends to 31.
        // Both captured and fallback models must normalize against that same
        // reference before the shader restores it with outdoorLight.
        OpenSkyLevel=Math.Clamp(openSkyLevel,0,31);
        OpenSky=sunLevels[OpenSkyLevel];
        for(int i=0;i<normalizedSunlight.Length;i++) normalizedSunlight[i]=(byte)NormalizeSkylight(i,OpenSky);
    }
    internal static int NormalizeSkylight(int brightness,int maximum) =>
        maximum<=0 ? 255 : Math.Clamp((brightness*255+maximum/2)/maximum,0,255);
    internal static bool HasUnshadedNormal(int flags) =>
        (flags&VertexFlags.NormalBitMask)==NativeUnshadedNormal;
    public static bool CoversFoliage(BlockInfo self,BlockInfo other,int side) =>
        self.Collapse==other.Collapse || (other.OpaqueFaces&(1<<Opposite[side]))!=0;
    public bool CullsFace(int adjacent,int id,int side,bool solid)
    {
        // Missing samples are not occluders. Exact measured edge blocks must
        // keep their faces until the neighbouring occupancy is available.
        if (adjacent<=0) return false;
        var other=Info(adjacent);
        var self=Info(id);
        // A block ID does not describe a sculpture's occupied volume. Two
        // adjacent instances of the same chisel block can have different holes
        // and silhouettes, even when its placeholder declares opaque cube faces.
        if (self.Dynamic || other.Dynamic) return false;
        if (self.CullMode==EnumFaceCullMode.NeverCull) return false;
        // MergeSnowLayer also covers crossed plants with snow. Their baked
        // model can leave gaps over the nominally opaque underside.
        if (solid && side==0 && other.Model && other.CullMode==EnumFaceCullMode.MergeSnowLayer)
            return false;
        if (other.Occludes || (other.OpaqueFaces & (1<<Opposite[side]))!=0 &&
            (self.Occludes || (self.OpaqueFaces & (1<<side))!=0)) return true;
        if (self.Collapse!=default && self.Collapse==other.Collapse)
            return side is not (1 or 3); // The native cutout pool keeps west and north faces inside a canopy.
        if (adjacent!=id) return false;
        return self.CullMode==EnumFaceCullMode.Collapse ? side is not (0 or 1 or 3) : solid || self.CullMode==EnumFaceCullMode.Merge;
    }
    public Face[]? Shape(int id,HorizonTile tile,int x,int y,int z)
    {
        if (Info(id).Dynamic)
        {
            var key=new InstanceKey(id,x,y,z);
            lock(waitLock)
            {
                if(!instanceUsers.TryGetValue(key,out var tiles))
                {
                    instanceUsers[key]=tiles=[];
                    var column=ColumnPos.At(x,z);
                    if(!instanceColumns.TryGetValue(column,out var keys)) instanceColumns[column]=keys=[];
                    keys.Add(key);
                }
                bool firstUser=tiles.Count==0;
                tiles.Add(tile);
                if(instances.TryGetValue(key,out var instance))
                {
                    if(firstUser) QueueInstanceLocked(key,false);
                    return instance;
                }
                QueueInstanceLocked(key,false);
            }
            return null;
        }
        if (shapes.TryGetValue(id,out var model)) return model.At(x,y,z);
        lock (waitLock)
        {
            if (shapes.TryGetValue(id,out model)) return model.At(x,y,z);
            if (!waiting.TryGetValue(id,out var tiles))
            {
                waiting.Add(id,tiles=[]);
                requests.Enqueue(id);
            }
            if (tiles.Add(tile)) missingModels[tile]=missingModels.GetValueOrDefault(tile)+1;
        }
        return null;
    }

    // Native block-entity mesh is immutable between edits. Keep the previous
    // captured shape while the engine regenerates its replacement.
    public void RefreshInstances(ColumnPos column)
    {
        lock(waitLock)
            if(instanceColumns.TryGetValue(column,out var keys))
                foreach(var key in keys)
                    QueueInstanceLocked(key,true);
    }

    private void QueueInstanceLocked(InstanceKey key,bool refresh)
    {
        if(instanceRetryAt.Remove(key) || instancePending.Add(key)) instanceRequests.Enqueue(key);
        else if(refresh) instanceRefresh.Add(key);
    }

    internal bool TryInstanceRequest(long now,out InstanceKey key)
    {
        lock(waitLock)
        {
            while(instanceRequests.TryDequeue(out key))
                if(ClaimInstanceLocked(key)) return true;
            while(instanceRetries.TryPeek(out key,out long due) && due<=now)
            {
                instanceRetries.Dequeue();
                if(instanceRetryAt.GetValueOrDefault(key,-1)!=due) continue;
                instanceRetryAt.Remove(key);
                if(ClaimInstanceLocked(key)) return true;
            }
        }
        key=default;
        return false;
    }

    private bool ClaimInstanceLocked(InstanceKey key)
    {
        if(!instancePending.Contains(key)) return false;
        if(instanceUsers.TryGetValue(key,out var tiles) && tiles.Count>0) return true;
        instanceRefresh.Remove(key);
        CompleteInstanceLocked(key);
        return false;
    }

    internal void RetryInstance(InstanceKey key,long now)
    {
        lock(waitLock)
        {
            // Chunk/block-entity arrival and native tessellation are separate.
            // Retry a missing native mesh without spinning every render frame;
            // a native upload can promote this request immediately.
            long due=now+500;
            instancePending.Add(key);
            instanceRetryAt[key]=due;
            instanceRetries.Enqueue(key,due);
            instanceRefresh.Remove(key);
        }
    }

    private void CompleteInstanceLocked(InstanceKey key)
    {
        instancePending.Remove(key);
        instanceRetryAt.Remove(key);
        if(instanceRefresh.Remove(key)) QueueInstanceLocked(key,false);
    }

    internal void PruneInstanceUsers(ISet<HorizonTile> resident)
    {
        lock(waitLock)
            foreach(var tiles in instanceUsers.Values) tiles.RemoveWhere(t=>!resident.Contains(t));
    }

    internal bool PublishInstance(InstanceKey key,Face[] faces)
    {
        instances[key]=faces;
        lock(waitLock)
        {
            CompleteInstanceLocked(key);
            if(!instanceUsers.TryGetValue(key,out var tiles)) return false;
            foreach(var tile in tiles) changed.Enqueue(tile);
            return tiles.Count>0;
        }
    }

    private bool ResolveInstance(out bool published)
    {
        published=false;
        if(api==null || instanceBake==null && !TryInstanceRequest(Environment.TickCount64,out bakingInstance)) return false;
        var key=bakingInstance;
        bool retry=false,complete=false;
        try
        {
            if(instanceBake==null)
            {
                var entity=api.World.BlockAccessor.GetBlockEntity(new BlockPos(key.X,key.Y,key.Z));
                if(entity!=null && entity.Block?.Id==key.Id)
                {
                    MeshData? native=ReadInstanceMesh(entity);
                    if(native==null)
                        foreach(var behavior in entity.Behaviors)
                            if((native=ReadInstanceMesh(behavior))!=null) break;
                    if(native!=null)
                    {
                        if(!capturedInstanceMeshes.TryGetValue(key,out var previous) ||
                            !previous.TryGetTarget(out var prior) || !ReferenceEquals(prior,native))
                        {
                            instanceBake=ReadFaces(entity.Block,native,false).GetEnumerator();
                            bakingNativeMesh=native;
                            bakingInstanceFaces=[];
                        }
                        else complete=true;
                    }
                    else retry=true;
                }
                else retry=true;
            }
            if(instanceBake!=null)
            {
                for(int i=0;i<64;i++)
                {
                    if(instanceBake.MoveNext()) { bakingInstanceFaces!.Add(instanceBake.Current); continue; }
                    published=PublishInstance(key,bakingInstanceFaces!.ToArray());
                    capturedInstanceMeshes[key]=new(bakingNativeMesh!);
                    instanceBake.Dispose(); instanceBake=null; bakingInstanceFaces=null; bakingNativeMesh=null;
                    break;
                }
            }
        }
        catch(Exception e)
        {
            instanceBake?.Dispose(); instanceBake=null; bakingInstanceFaces=null; bakingNativeMesh=null;
            retry=true;
            api.Logger.Warning("TerraVista could not capture dynamic model at {0}/{1}/{2}: {3}",key.X,key.Y,key.Z,e.Message);
        }
        finally
        {
            if(retry) RetryInstance(key,Environment.TickCount64);
            else if(complete && !published) lock(waitLock) CompleteInstanceLocked(key);
        }
        return true;
    }

    private MeshData? ReadInstanceMesh(object owner)
    {
        var type=owner.GetType();
        if(!instanceMeshFields.TryGetValue(type,out var field))
            instanceMeshFields[type]=field=FindMeshField(type);
        return field?.GetValue(owner) as MeshData;
    }

    internal static FieldInfo? FindMeshField(Type type)
    {
        for(Type? current=type;current!=null;current=current.BaseType)
        {
            var field=current.GetField("Mesh",BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.DeclaredOnly) ??
                current.GetField("mesh",BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.DeclaredOnly);
            if(field?.FieldType==typeof(MeshData)) return field;
        }
        return null;
    }

    // x and z are tile-local for upload; world coordinates select the native model variant.
    public bool Append(MeshData mesh,HorizonTile tile,int id,int x,int y,int z,int occluded,bool detail,int shade,int fallback,
        ReadOnlySpan<byte> faceLight=default,bool bounded=true,int footprint=1)
    {
        int wx=tile.X+x,wz=tile.Z+z;
        if (Shape(id,tile,wx,y,wz) is not {} shape) return false;
        var info=Info(id);
        float offsetX=0,offsetZ=0,heightOffset=0,scale=1;
        if (!info.Dynamic && info.DrawOffset!=0)
        {
            float divisor=24f+12f*info.DrawOffset;
            offsetX=(GameMath.oaatHash(wx,0,wz)%12)/divisor;
            offsetZ=(GameMath.oaatHash(wx,1,wz)%12)/divisor;
        }
        if (!info.Dynamic && info.SizeAdjust!=0)
        {
            float amount=Math.Abs(info.SizeAdjust);
            float change=(amount%1)*(GameMath.MurmurHash3Mod(-wx,0,wz,2000)/1000f-1);
            scale+=change;
            heightOffset=(int)amount*change;
        }
        int rotation=!info.Dynamic && info.Rotate ? GameMath.MurmurHash3Mod(wx,info.VaryY?y:0,wz,TesselationMetaData.randomRotMatrices.Length) : -1;
        float[]? matrix=rotation<0 ? null : TesselationMetaData.randomRotMatrices[rotation];
        // The shader unwraps these chunk residues around the actual vertex.
        // A branch protruding into another section still belongs to this block.
        int owner=((x>>5)&3)<<26 | ((z>>5)&3)<<29 | ((y>>5)&1)<<31;
        int shell=(x&31) is 0 or 31 || (y&31) is 0 or 31 || (z&31) is 0 or 31 ? 128 : 0;
        Span<ModelVertex> corners=stackalloc ModelVertex[4];
        foreach (ref readonly var face in shape.AsSpan())
        {
            bool transformed=!face.Fixed && (matrix!=null || scale!=1 || offsetX!=0 || offsetZ!=0);
            if (face.Detail && !detail || !transformed && face.CullSide>=0 && (occluded&(1<<face.CullSide))!=0) continue;
            if (bounded) SurfaceMesher.CheckBudget(mesh);
            int first=mesh.VerticesCount;
            int light=faceLight.IsEmpty ? (shade*OpenSky+127)/255 : faceLight[face.LightSide];
            bool missing=(face.Flags & MissingTexture)==MissingTexture;
            corners[0]=face.A; corners[1]=face.B; corners[2]=face.C; corners[3]=face.D;
            foreach(var v in corners)
            {
                var p=v.Position;
                int normal=v.Normal<0 ? face.Flags&4095 : v.Normal;
                if (transformed)
                {
                    if (scale!=1)
                        p=new((p.X-0.5f)*scale+0.5f,info.SizeAdjust>0 ? p.Y*scale : p.Y,(p.Z-0.5f)*scale+0.5f);
                    if (matrix!=null)
                    {
                        p=new(matrix[0]*p.X+matrix[8]*p.Z+matrix[12],p.Y,matrix[2]*p.X+matrix[10]*p.Z+matrix[14]);
                        normal=RotatedNormals[rotation][normal];
                    }
                    p.X+=offsetX; p.Z+=offsetZ;
                }
                int normalized=normalizedSunlight[light];
                int color=missing ? fallback : normalized|(face.Tint<<8);
                int rgba=(color&0xffffff)|((v.Wind|shell)<<24);
                if (footprint>1 && !info.Dynamic)
                {
                    // Stretch the unit cell across its measured footprint, preserving
                    // native heights and the original length of protruding parts.
                    p.X+=(x & -footprint)-x+Math.Clamp(p.X,0,1)*(footprint-1);
                    p.Z+=(z & -footprint)-z+Math.Clamp(p.Z,0,1)*(footprint-1);
                }
                mesh.AddVertexWithFlags(x+p.X,y+p.Y+heightOffset,z+p.Z,v.Uv.X,v.Uv.Y,rgba,
                    (face.Flags & ~4095)|normal|owner|(v.Unshaded?UnshadedModelFlag:0));
            }
            mesh.AddQuadIndices(first);
        }
        return true;
    }

    // The game may lazily tessellate a block. Only the render thread accesses its
    // manager; the worker consumes immutable geometry copied out of the result.
    public bool ResolveNext(out bool published)
    {
        // A street full of sculptures must not starve ordinary block models,
        // and a long static bake must not hold up visible instance materials.
        bool resolved;
        if(instanceTurn)
        {
            resolved=ResolveInstance(out published);
            if(!resolved) resolved=ResolveBlock(out published);
        }
        else
        {
            resolved=ResolveBlock(out published);
            if(!resolved) resolved=ResolveInstance(out published);
        }
        if(resolved) instanceTurn=!instanceTurn;
        return resolved;
    }

    private bool ResolveBlock(out bool published)
    {
        published=false;
        if (api==null || bake==null && !requests.TryDequeue(out bakingId)) return false;
        var block=api.World.Blocks[bakingId];
        try
        {
            bake??=Bake(block).GetEnumerator();
            if (bake.MoveNext()) return true;
        }
        catch (Exception e)
        {
            shapes[bakingId]=new([[]],false);
            api.Logger.Warning("TerraVista could not read the block mesh for {0}: {1}",block.Code,e.Message);
        }
        bake?.Dispose(); bake=null;
        // A partially drawn tile keeps its current mesh while its other
        // missing shapes bake. Rebuild it once the last dependency is ready.
        lock (waitLock)
        {
            if (waiting.Remove(bakingId,out var tiles))
                foreach (var tile in tiles)
                {
                    if (--missingModels[tile]>0) continue;
                    missingModels.Remove(tile);
                    changed.Enqueue(tile);
                    published=true;
                }
        }
        return true;
    }

    private IEnumerable<bool> Bake(Block b)
    {
        var manager=api!.TesselatorManager;
        var main=manager.GetDefaultBlockMesh(b);
        var native=manager as ShapeTesselatorManager;
        var variants=native?.altblockModelDatasLod1?[b.Id];
        var detailVariants=native?.altblockModelDatasLod0?[b.Id];
        int n=Math.Max(1,Math.Max(variants?.Length??0,detailVariants?.Length??0));
        var result=new Face[n][];
        int remaining=64;
        for (int i=0;i<n;i++)
        {
            var body=variants is {Length:>0}?variants[i%variants.Length]:main;
            var fine=detailVariants is {Length:>0}?detailVariants[i%detailVariants.Length]:b.Lod0Mesh;
            var faces=new List<Face>((body?.VerticesCount??0)/4);
            for (int pass=0;pass<2;pass++)
                foreach (var face in ReadFaces(b,pass==0 ? body : fine,pass!=0 && faces.Count>0))
                {
                    faces.Add(face);
                    if (--remaining==0) { remaining=64; yield return true; }
                }
            result[i]=faces.ToArray();
        }
        shapes[b.Id]=new(result,b.RandomizeAxes==EnumRandomizeAxes.XYZ);
    }

    // Each entry can use the GPU's fixed quad indices (A,B,C,A,C,D).
    // A single native triangle has a degenerate second triangle. Preserve
    // the original winding and diagonal, including in meshes with shared vertices.
    internal readonly record struct IndexedFace(int Face,int A,int B,int C,int D);
    internal static IEnumerable<IndexedFace> IndexedFaces(MeshData mesh)
    {
        int perFace=mesh.IndicesPerFace>0 ? mesh.IndicesPerFace : 3;
        for (int i=0;i+2<mesh.IndicesCount;)
        {
            int face=i/perFace;
            int a=mesh.Indices[i], b=mesh.Indices[i+1], c=mesh.Indices[i+2];
            i+=3;
            if ((uint)a>=mesh.VerticesCount || (uint)b>=mesh.VerticesCount || (uint)c>=mesh.VerticesCount) continue;
            if (perFace==6 && i%6==3 && i+2<mesh.IndicesCount && mesh.Indices[i]==a && mesh.Indices[i+1]==c &&
                (uint)mesh.Indices[i+2]<mesh.VerticesCount)
            {
                yield return new(face,a,b,c,mesh.Indices[i+2]);
                i+=3;
            }
            else yield return new(face,a,b,c,c);
        }
    }

    private IEnumerable<Face> ReadFaces(Block b,MeshData? mesh,bool detail)
    {
        var atlas=api!.BlockTextureAtlas;
        if (mesh?.Uv==null || mesh.IndicesCount==0) yield break;
        bool dynamic=Info(b.Id).Dynamic;
        int blockFlags=b.VertexFlags?.All??0;
        int[]? texturePages=null;
        if(mesh.TextureIds is {Length:>0} textureIds)
        {
            texturePages=new int[textureIds.Length];
            Array.Fill(texturePages,-1);
            for(int index=0;index<textureIds.Length;index++)
                for(int atlasPage=0;atlasPage<atlas.AtlasTextures.Count;atlasPage++)
                    if(atlas.AtlasTextures[atlasPage].TextureId==textureIds[index])
                    { texturePages[index]=atlasPage; break; }
        }
        foreach (var primitive in IndexedFaces(mesh))
        {
            int face=primitive.Face;
            // A dynamic block-entity mesh must identify its own atlas page.
            // Guessing page 0 turns missing/malformed sculpture material data
            // into visible grey or white faces on unrelated atlas pages.
            int page=dynamic ? -1 : 0;
            if (texturePages is not null)
            {
                int idx=-1;
                if (mesh.TextureIndicesCount>face) idx=mesh.TextureIndices[face];
                // Some native single-material meshes omit the redundant
                // per-face index array. Their sole texture ID is unambiguous.
                else if (dynamic && texturePages.Length==1) idx=0;
                if ((uint)idx<(uint)texturePages.Length) page=texturePages[idx];
            }
            var v0=ReadVertex(mesh,blockFlags,primitive.A); var v1=ReadVertex(mesh,blockFlags,primitive.B);
            var v2=ReadVertex(mesh,blockFlags,primitive.C); var v3=ReadVertex(mesh,blockFlags,primitive.D);
            Vector2 mid=v0.Uv*0.25f;
            mid+=v1.Uv*0.25f;
            mid+=v2.Uv*0.25f;
            mid+=v3.Uv*0.25f;
            var normal=Vector3.Cross(v1.Position-v0.Position,v2.Position-v0.Position);
            if (normal.LengthSquared()<1e-10f)
                normal=Vector3.Cross(v2.Position-v0.Position,v3.Position-v0.Position);
            if (normal.LengthSquared()<1e-10f) continue;
            normal=Vector3.Normalize(normal);
            bool missing=page is <0 or >=8 || atlas.UnknownTexturePosition is {} unknown &&
                unknown.atlasNumber==page && unknown.ContainsUV(mid.X,mid.Y);
            if (missing) MissingFaces++;
            // Unknown dynamic material data is not permission to invent a
            // grey replacement face over the native sculpture.
            if(missing && dynamic) continue;
            int flags=ModelFlag | (missing?0:page)<<PageShift | PackNormal(normal);
            if (!missing)
            {
                int sub = spriteIndex!.Find(page,mid,in v0,in v1,in v2,in v3);
                if (sub >= 0 && UseSprite?.Invoke(sub)==true)
                {
                    flags |= ModelSpriteFlag;
                    v0=v0 with { Uv = new(ModelSpriteIndex.Pack(v0.Uv.X, sub), ModelSpriteIndex.Pack(v0.Uv.Y, sub >> 8)) };
                    v1=v1 with { Uv = new(ModelSpriteIndex.Pack(v1.Uv.X, sub), ModelSpriteIndex.Pack(v1.Uv.Y, sub >> 8)) };
                    v2=v2 with { Uv = new(ModelSpriteIndex.Pack(v2.Uv.X, sub), ModelSpriteIndex.Pack(v2.Uv.Y, sub >> 8)) };
                    v3=v3 with { Uv = new(ModelSpriteIndex.Pack(v3.Uv.X, sub), ModelSpriteIndex.Pack(v3.Uv.Y, sub >> 8)) };
                }
            }
            if (detail) flags|=DetailFlag;
            if (Info(b.Id).Cutout) flags|=CutoutFlag;
            int rawPass=face<mesh.RenderPassCount ? mesh.RenderPassesAndExtraBits[face] : -1;
            var pass=rawPass<0 ? b.RenderPass : (EnumChunkRenderPass)(rawPass&1023);
            if (pass==EnumChunkRenderPass.Transparent) flags|=TransparentFlag;
            int nativeFlags=(mesh.Flags?[primitive.A]??0)|blockFlags;
            int cut=pass switch
            {
                EnumChunkRenderPass.OpaqueNoCull or EnumChunkRenderPass.OpaqueWaterPlant=>2,
                EnumChunkRenderPass.BlendNoCull=>1, EnumChunkRenderPass.Decor=>3, _=>0
            };
            if (cut!=0 && ((nativeFlags>>25)&15)==13) cut+=3;
            flags|=(missing?MissingTexture:cut<<12) | ((nativeFlags>>8)&7)<<15;
            int side=-1;
            for (int axis=0;axis<3;axis++)
            {
                if (Math.Abs(normal[axis])<0.9999f) continue;
                bool positive=normal[axis]>0;
                float plane=positive?1:0;
                if (Math.Abs(v0.Position[axis]-plane)<0.0001 && Math.Abs(v1.Position[axis]-plane)<0.0001 &&
                    Math.Abs(v2.Position[axis]-plane)<0.0001 && Math.Abs(v3.Position[axis]-plane)<0.0001)
                    side=axis==1?(positive?0:5):axis==0?(positive?2:1):(positive?4:3);
            }
            int tint=Info(b.Id).Maps;
            if (face<mesh.ColorMapIdsCount)
            {
                tint=ColorMapData.FromValues(mesh.SeasonColorMapIds[face],mesh.ClimateColorMapIds[face],0,0,
                    mesh.FrostableBits?[face]??b.Frostable,b.ExtraColorBits);
            }
            int lightSide=face<mesh.XyzFacesCount ? mesh.XyzFaces[face] switch
            {
                1=>3,2=>2,3=>4,4=>1,5=>0,6=>5,_=>6
            } : 6;
            yield return new(v0,v1,v2,v3,flags,side,tint,detail,rawPass>=1024,lightSide);
        }
    }

    private static ModelVertex ReadVertex(MeshData mesh,int blockFlags,int index)
    {
        int nativeVertexFlags=(mesh.Flags?[index]??0)|blockFlags;
        int lightNormal=(nativeVertexFlags>>13)&4095;
        return new(new(mesh.xyz[index*3],mesh.xyz[index*3+1],mesh.xyz[index*3+2]),new(mesh.Uv[index*2],mesh.Uv[index*2+1]),
            lightNormal==0 ? -1 : lightNormal,(byte)((uint)nativeVertexFlags>>25),HasUnshadedNormal(nativeVertexFlags));
    }

    internal static int PackNormal(Vector3 n) => (VertexFlags.PackNormal(n.X,n.Y,n.Z)>>13)&4095;
    private static readonly int[][] RotatedNormals=TesselationMetaData.randomRotMatrices.Select(m=>
    {
        var result=new int[4096];
        var xyz=new float[3];
        for (int i=1;i<result.Length;i++)
        {
            VertexFlags.UnpackNormal(i<<13,xyz);
            var n=new Vector3(m[0]*xyz[0]+m[8]*xyz[2],xyz[1],m[2]*xyz[0]+m[10]*xyz[2]);
            if (n.LengthSquared()>0) result[i]=PackNormal(Vector3.Normalize(n));
        }
        return result;
    }).ToArray();
}
