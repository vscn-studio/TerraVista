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
        int y0=(int)(xyz[p+1]*8),y1=(int)(xyz[q+1]*8);
        static int Corner(float[] pos,int i,int y)=>(int)pos[i]|((int)pos[i+2]<<12)|((y>>16)<<24);
        return new(Corner(xyz,p,y0),Corner(xyz,q,y1),(y0&65535)|(y1<<16),attributes);
    }
}

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct GpuCluster(int X,int Z,int Size,int NativeSections,
    float MinX,float MinY,float MinZ,int Count,float MaxX,float MaxY,float MaxZ,int FirstRecord,int Direction);

internal sealed class GpuGeometry
{
    internal const int ClusterQuads=1024;
    private const int OwnerBits=unchecked((int)0xec000000);
    public required GeometryTexel[] Geometry, Attributes;
    public required GpuCluster[] Clusters;
    public required int[] Materials;
    public bool Water;
    public int Records=>Geometry.Length+Attributes.Length;

    public static GpuGeometry Pack(TileGeometry tile,VoxelModels models)
    {
        var mesh=tile.Mesh;
        const int twoSided=6,modelGroup=7;
        var groups=new byte[mesh.VerticesCount/4];
        var counts=new int[8];
        for (int q=0;q<groups.Length;q++)
        {
            int i=q*4,group=modelGroup;
            if (((mesh.Flags?[i]??0)&VoxelModels.ModelFlag)==0)
            {
                int id=(int)Math.Abs(mesh.Uv[2*i]),side=(int)mesh.Uv[2*i+1];
                group=(models.FaceFlags(id,side)&(1<<18))!=0 ? side%6 : twoSided;
            }
            groups[q]=(byte)group;
            counts[group]++;
        }
        var geometry=new GeometryTexel[groups.Length+counts[modelGroup]*3];
        var palette=new Dictionary<GeometryTexel,int>();
        var attributes=new List<GeometryTexel>();
        var materials=new HashSet<int>();
        var clusters=new List<GpuCluster>();
        var t=tile.Tile;
        int nativeY=tile.MinY<0 ? -1 : (tile.MinY>>5)|((tile.MaxY>>5)<<16);
        bool hasWater=false;
        int at=0;
        for (int group=0;group<counts.Length;group++)
        {
            if (counts[group]==0) continue;
            bool model=group==modelGroup,water=false;
            int first=at,quads=0;
            Vector3 lo=new(float.MaxValue),hi=new(float.MinValue);
            for (int q=0;q<groups.Length;q++)
            {
                if (groups[q]!=group) continue;
                int i=q*4;
                if (!model)
                {
                    int id=(int)Math.Abs(mesh.Uv[2*i]),side=(int)mesh.Uv[2*i+1];
                    materials.Add(id);
                    int flags=models.FaceFlags(id,side);
                    water|=(flags&(1<<17))!=0 && side==0;
                    geometry[at]=GeometryTexel.Rectangle(mesh.xyz,i,Attribute(i,flags)-at);
                    at++;
                }
                for (int v=i;v<i+4;v++)
                {
                    int p=v*3;
                    var position=new Vector3(mesh.xyz[p],mesh.xyz[p+1],mesh.xyz[p+2]);
                    lo=Vector3.Min(lo,position); hi=Vector3.Max(hi,position);
                    if (!model) continue;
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
                    hi.X+margin,hi.Y+margin,hi.Z+margin,model?~first:first,group));
                hasWater|=water;
                first=at; quads=0; water=false; lo=new(float.MaxValue); hi=new(float.MinValue);
            }
        }
        return new(){Geometry=geometry,Attributes=attributes.ToArray(),Clusters=clusters.ToArray(),Materials=materials.ToArray(),Water=hasWater};

        int Attribute(int v,int flags)
        {
            var key=new GeometryTexel(BitConverter.SingleToInt32Bits(mesh.Uv[v*2]),BitConverter.SingleToInt32Bits(mesh.Uv[v*2+1]),
                BitConverter.ToInt32(mesh.Rgba,v*4),flags);
            if (!palette.TryGetValue(key,out int index))
            {
                palette.Add(key,index=attributes.Count);
                attributes.Add(key);
            }
            return geometry.Length+index;
        }
    }
}
