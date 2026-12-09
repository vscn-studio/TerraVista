using System.Collections.Concurrent;
using System.Numerics;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;

namespace TerraVista;

internal sealed class VoxelModels
{
    internal readonly record struct BlockInfo(bool Hidden, bool Model, bool Occludes, bool Cutout, bool TopSoil, int Color,int Maps=0,float LiquidInset=0,EnumBlockMaterial Collapse=default,
        bool Rotate=false,float SizeAdjust=0,int DrawOffset=0,bool VaryY=false,bool Water=false,EnumFaceCullMode CullMode=EnumFaceCullMode.Default,byte OpaqueFaces=0,bool Transparent=false,
        bool HideEnclosedFoliage=false,bool Leaves=false,bool Ice=false,bool FarIceCube=false,bool SkipAtLod2=false);
    internal static readonly BlockFacing[] NativeFaces=[BlockFacing.UP,BlockFacing.WEST,BlockFacing.EAST,BlockFacing.NORTH,BlockFacing.SOUTH,BlockFacing.DOWN];
    private static readonly int[] Opposite=[5,2,1,4,3,0];
    internal readonly record struct ModelVertex(Vector3 Position, Vector2 Uv,int Normal=-1,byte Wind=0);
    internal sealed record Face(ModelVertex[] Corners, int Flags, int CullSide,int Tint=0,bool Detail=false,bool Fixed=false,int LightSide=6);
    internal const int ModelFlag = 1 << 28;
    internal const int ModelSpriteFlag = 1 << 24;
    private readonly ModelSpriteIndex? spriteIndex;
    internal System.Func<int,bool>? UseSprite { get; set; }
    // Terrain caps use alpha and flag bits 24..27 for four horizon slopes.
    internal const int ReliefFlag=1<<20, ReliefMask=ReliefFlag|(15<<24);
    internal const int PageShift = 18;
    internal const int DetailFlag = 1 << 21;
    private const int MissingTexture = 7 << 12;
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
    private IEnumerator<bool>? bake;
    private int bakingId;
    private readonly object waitLock=new();
    private readonly Dictionary<int,HashSet<HorizonTile>> waiting=new();
    private readonly Dictionary<HorizonTile,int> missingModels=new();
    private readonly ConcurrentQueue<HorizonTile> changed=new();
    public bool TryChanged(out HorizonTile tile)=>changed.TryDequeue(out tile);
    private readonly ICoreClientAPI? api;
    public int Count => shapes.Count;
    public int MissingFaces { get; private set; }

    public VoxelModels(ICoreClientAPI api)
    {
        this.api = api;
        spriteIndex=new(api.BlockTextureAtlas);
        var curve=api.World.SunLightLevels;
        for (int i=0;i<Math.Min(curve.Length,32);i++) sunLevels[i]=(byte)Math.Clamp(curve[i]*255.999f,0,255);
        OpenSky=sunLevels.Max();
        OpenSkyLevel=Array.IndexOf(sunLevels,OpenSky);
        for(int i=0;i<normalizedSunlight.Length;i++) normalizedSunlight[i]=(byte)NormalizeSkylight(i,OpenSky);
        var maps=((ClientMain)api.World).ColorMaps;
        int Map(string? name)=>name!=null && maps.TryGetValue(name,out var map) && map.LoadIntoBlockTextureAtlas ? map.RectIndex+1 : 0;
        blocks = new BlockInfo[api.World.Blocks.Count];
        foreach (var b in api.World.Blocks)
        {
            if (b == null || (uint)b.Id >= blocks.Length) continue;
            bool hidden = b.Id == 0 || b.DrawType == EnumDrawType.Empty;
            bool model = !hidden && !SurfaceCapture.UsesCubeFaces(b);
            bool cutout = b.BlockMaterial is EnumBlockMaterial.Leaves or EnumBlockMaterial.Plant;
            int tint=ColorMapData.FromValues((byte)Map(b.SeasonColorMap),(byte)Map(b.ClimateColorMap),0,0,b.Frostable,b.ExtraColorBits);
            float inset = b.DrawType==EnumDrawType.Liquid && b.LiquidLevel is >=1 and <=7 ? 1-b.LiquidLevel/8f : 0;
            byte opaqueFaces=0;
            for (int side=0;side<6;side++)
                if (!hidden && b.SideOpaque[NativeFaces[side].Index]) opaqueFaces|=(byte)(1<<side);
            blocks[b.Id] = new(hidden, model && !b.IsMissing, !hidden && !model && !cutout && b.SideOpaque.All,
                cutout, b.DrawType == EnumDrawType.TopSoil, SurfaceCapture.MaterialColor(b),tint,inset,
                b.FaceCullMode==EnumFaceCullMode.CollapseMaterial ? b.BlockMaterial : default,
                b.RandomizeRotations,b.RandomSizeAdjust,b.RandomDrawOffset,b.RandomizeAxes==EnumRandomizeAxes.XYZ,
                b.BlockMaterial==EnumBlockMaterial.Water && b.DrawType==EnumDrawType.Liquid,b.FaceCullMode,opaqueFaces,
                b.RenderPass==EnumChunkRenderPass.Transparent,cutout && b.Lod0Shape!=null &&
                b.FaceCullMode==EnumFaceCullMode.CollapseMaterial && b.Lod2Shape==null,b.BlockMaterial==EnumBlockMaterial.Leaves,
                b.BlockMaterial==EnumBlockMaterial.Ice,SurfaceCapture.UsesFarIceFaces(b),b.DoNotRenderAtLod2);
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
    internal static int NormalizeSkylight(int brightness,int maximum) =>
        maximum<=0 ? 255 : Math.Clamp((brightness*255+maximum/2)/maximum,0,255);
    public static bool CoversFoliage(BlockInfo self,BlockInfo other,int side) =>
        self.Collapse==other.Collapse || (other.OpaqueFaces&(1<<Opposite[side]))!=0;
    public bool CullsFace(int adjacent,int id,int side,bool solid)
    {
        // Missing samples are not occluders. Exact measured edge blocks must
        // keep their faces until the neighbouring occupancy is available.
        if (adjacent<=0) return false;
        var other=Info(adjacent);
        var self=Info(id);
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
    internal static int CanopyLight(int depth,int occupiedSides) =>
        Math.Clamp(250-Math.Max(0,depth)*11-3*BitOperations.PopCount((uint)occupiedSides),145,250);
    internal static int CornerLight(int light,int side,Vector3 position,int blockers)
    {
        if (blockers==0 || side==6) return light;
        if ((blockers&(1<<side))!=0) return (int)(0.67f*light);
        float Exposure(float t,int low,int high)
        {
            t=Math.Clamp(t,0,1);
            return ((blockers&(1<<low))==0 ? 1-t : 0)+((blockers&(1<<high))==0 ? t : 0);
        }
        bool horizontal=side is 0 or 5, alongZ=side is 1 or 2;
        float u=alongZ ? Exposure(position.Z,3,4) : Exposure(position.X,1,2);
        float v=horizontal ? Exposure(position.Z,3,4) : Exposure(position.Y,5,0);
        return (int)(light*(0.67f+0.33f*u*v));
    }
    public Face[]? Shape(int id,HorizonTile tile,int x,int y,int z)
    {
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

    // x and z are tile-local for upload; world coordinates select the native model variant.
    public bool Append(MeshData mesh,HorizonTile tile,int id,int x,int y,int z,int occluded,bool detail,int shade,int fallback,
        ReadOnlySpan<byte> faceLight=default,int blockers=0,bool bounded=true,int footprint=1)
    {
        int wx=tile.X+x,wz=tile.Z+z;
        if (Shape(id,tile,wx,y,wz) is not {} shape) return false;
        var info=Info(id);
        float offsetX=0,offsetZ=0,heightOffset=0,scale=1;
        if (info.DrawOffset!=0)
        {
            float divisor=24f+12f*info.DrawOffset;
            offsetX=(GameMath.oaatHash(wx,0,wz)%12)/divisor;
            offsetZ=(GameMath.oaatHash(wx,1,wz)%12)/divisor;
        }
        if (info.SizeAdjust!=0)
        {
            float amount=Math.Abs(info.SizeAdjust);
            float change=(amount%1)*(GameMath.MurmurHash3Mod(-wx,0,wz,2000)/1000f-1);
            scale+=change;
            heightOffset=(int)amount*change;
        }
        int rotation=info.Rotate ? GameMath.MurmurHash3Mod(wx,info.VaryY?y:0,wz,TesselationMetaData.randomRotMatrices.Length) : -1;
        float[]? matrix=rotation<0 ? null : TesselationMetaData.randomRotMatrices[rotation];
        // The shader unwraps these chunk residues around the actual vertex.
        // A branch protruding into another section still belongs to this block.
        int owner=((x>>5)&3)<<26 | ((z>>5)&3)<<29 | ((y>>5)&1)<<31;
        int shell=(x&31) is 0 or 31 || (y&31) is 0 or 31 || (z&31) is 0 or 31 ? 128 : 0;
        foreach (var face in shape)
        {
            bool transformed=!face.Fixed && (matrix!=null || scale!=1 || offsetX!=0 || offsetZ!=0);
            if (face.Detail && !detail || !transformed && face.CullSide>=0 && (occluded&(1<<face.CullSide))!=0) continue;
            if (bounded) SurfaceMesher.CheckBudget(mesh);
            int first=mesh.VerticesCount;
            int light=faceLight.IsEmpty ? (shade*OpenSky+127)/255 : faceLight[face.LightSide];
            bool missing=(face.Flags & MissingTexture)==MissingTexture;
            foreach (var v in face.Corners)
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
                int normalized=normalizedSunlight[CornerLight(light,face.LightSide,p,blockers)];
                int color=missing ? fallback : normalized|(face.Tint<<8);
                int rgba=(color&0xffffff)|((v.Wind|shell)<<24);
                if (footprint>1)
                {
                    // Stretch the unit cell across its measured footprint, preserving
                    // native heights and the original length of protruding parts.
                    p.X+=(x & -footprint)-x+Math.Clamp(p.X,0,1)*(footprint-1);
                    p.Z+=(z & -footprint)-z+Math.Clamp(p.Z,0,1)*(footprint-1);
                }
                mesh.AddVertexWithFlags(x+p.X,y+p.Y+heightOffset,z+p.Z,v.Uv.X,v.Uv.Y,rgba,(face.Flags & ~4095)|normal|owner);
            }
            mesh.AddQuadIndices(first);
        }
        return true;
    }

    // The game may lazily tessellate a block. Only the render thread accesses its
    // manager; the worker consumes immutable geometry copied out of the result.
    public bool ResolveNext(out bool published)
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
        foreach (var primitive in IndexedFaces(mesh))
        {
            int face=primitive.Face;
            int page=0;
            if (mesh.TextureIndicesCount>face && mesh.TextureIds is { Length: >0 })
            {
                int idx=mesh.TextureIndices[face];
                if (idx<mesh.TextureIds.Length)
                {
                    page=0;
                    while (page<atlas.AtlasTextures.Count && atlas.AtlasTextures[page].TextureId!=mesh.TextureIds[idx]) page++;
                    if (page==atlas.AtlasTextures.Count) page=-1;
                }
            }
            var v=new ModelVertex[4]; Vector2 mid=default;
            for (int k=0;k<4;k++)
            {
                int i=k switch {0=>primitive.A,1=>primitive.B,2=>primitive.C,_=>primitive.D};
                int lightNormal=((mesh.Flags?[i]??0)>>13)&4095;
                v[k]=new(new(mesh.xyz[i*3],mesh.xyz[i*3+1],mesh.xyz[i*3+2]),new(mesh.Uv[i*2],mesh.Uv[i*2+1]),
                    lightNormal==0 ? -1 : lightNormal,(byte)((uint)((mesh.Flags?[i]??0)|(b.VertexFlags?.All??0))>>25));
                mid+=v[k].Uv*0.25f;
            }
            var normal=Vector3.Cross(v[1].Position-v[0].Position,v[2].Position-v[0].Position);
            if (normal.LengthSquared()<1e-10f)
                normal=Vector3.Cross(v[2].Position-v[0].Position,v[3].Position-v[0].Position);
            if (normal.LengthSquared()<1e-10f) continue;
            normal=Vector3.Normalize(normal);
            bool missing=page is <0 or >=8 || atlas.UnknownTexturePosition is {} unknown &&
                unknown.atlasNumber==page && unknown.ContainsUV(mid.X,mid.Y);
            if (missing) MissingFaces++;
            int flags=ModelFlag | (missing?0:page)<<PageShift | PackNormal(normal);
            if (!missing)
            {
                int sub = spriteIndex!.Find(page, mid, v);
                if (sub >= 0 && UseSprite?.Invoke(sub)==true)
                {
                    flags |= ModelSpriteFlag;
                    for (int i = 0; i < v.Length; i++)
                        v[i] = v[i] with { Uv = new(ModelSpriteIndex.Pack(v[i].Uv.X, sub), ModelSpriteIndex.Pack(v[i].Uv.Y, sub >> 8)) };
                }
            }
            if (detail) flags|=DetailFlag;
            if (Info(b.Id).Cutout) flags|=CutoutFlag;
            int rawPass=face<mesh.RenderPassCount ? mesh.RenderPassesAndExtraBits[face] : -1;
            var pass=rawPass<0 ? b.RenderPass : (EnumChunkRenderPass)(rawPass&1023);
            if (pass==EnumChunkRenderPass.Transparent) flags|=TransparentFlag;
            int nativeFlags=(mesh.Flags?[primitive.A]??0)|(b.VertexFlags?.All??0);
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
                if (Math.Abs(v[0].Position[axis]-plane)<0.0001 && Math.Abs(v[1].Position[axis]-plane)<0.0001 &&
                    Math.Abs(v[2].Position[axis]-plane)<0.0001 && Math.Abs(v[3].Position[axis]-plane)<0.0001)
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
            yield return new(v,flags,side,tint,detail,rawPass>=1024,lightSide);
        }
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
