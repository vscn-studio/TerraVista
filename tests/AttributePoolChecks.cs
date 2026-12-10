using System.Numerics;
using TerraVista;
using Vintagestory.API.Client;

internal static class AttributePoolChecks
{
    private static void Check(bool condition,string message)
    { if(!condition) throw new Exception(message); }

    public static void Run()
    {
        foreach(bool shared in new[]{true,false}) CheckMixed(shared);
        Console.WriteLine("Mixed model/rectangle attribute capacity reuse and poisoned-padding checks passed.");
    }

    private static void CheckMixed(bool shared)
    {
        // Isolate the staging pool so reuse must come from the previous mixed
        // mesh, regardless of which unrelated geometry fixture ran earlier.
        const System.Reflection.BindingFlags flags=System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static;
        var pool=(System.Collections.IDictionary)typeof(GpuGeometry).GetField("buffers",flags)!.GetValue(null)!;
        var retained=typeof(GpuGeometry).GetField("retained",flags)!;
        pool.Clear(); retained.SetValue(null,0L);
        var models=new VoxelModels([new(true,false,false,false,false,0),new(false,false,true,false,false,0xffffff)],[]);
        var mesh=new MeshData(1200,1800,withUv:true,withRgba:true,withFlags:true);
        int modelFlags=VoxelModels.ModelFlag|VoxelModels.PackNormal(Vector3.UnitY);
        for(int q=0;q<300;q++)
        {
            int start=mesh.VerticesCount;
            for(int c=0;c<4;c++)
            {
                float x=q%16+(c>=2?1:0),z=q/16+(c is 1 or 2?1:0);
                if(!shared && c==2) x+=q/4096f;
                int vertex=q*4+c;
                mesh.AddVertexWithFlags(x,72,z,vertex,0.5f,unchecked((int)0xffabcdef)-vertex,modelFlags);
            }
            mesh.AddQuadIndices(start);
        }
        var tile=new HorizonTile(0,0,64);
        var geometry=new TileGeometry(tile,mesh,70,74,600,new(0,0),72);
        GpuGeometry Build(int rectangles)
        {
            using var builder=new GpuGeometry.Rectangles(tile,models);
            for(int i=0;i<rectangles;i++) builder.Add(i,73,24,i+1,73,25,1,0,0xabc000+i);
            return builder.Finish(geometry);
        }
        var poison=new GeometryTexel(int.MinValue,int.MinValue,int.MinValue,int.MinValue);
        var first=Build(10);
        var oldGeometry=first.Geometry; var oldAttributes=first.Attributes;
        Array.Fill(oldGeometry,poison); Array.Fill(oldAttributes,poison);
        first.Dispose();
        using var next=Build(11);
        Check(ReferenceEquals(next.Attributes,oldAttributes) || ReferenceEquals(next.Attributes,oldGeometry),
            "a one-record attribute-count change discarded reusable capacity");
        Check(next.Attributes.Length>=1211 && next.Attributes.Length<=1211+1211/8,
            "attribute capacity padding exceeded its bounded slack");
        int tail=next.AttributeCount-11;
        Check(tail==1200 && next.Attributes.Length>next.AttributeCount &&
            next.Attributes.AsSpan(next.AttributeCount).IndexOfAnyExcept(poison)<0,
            "mixed attribute table did not end before the poisoned staging tail");
        Check(next.GeometryCount==11+(shared ? 604 : 1200) && next.Records==next.GeometryCount+1211 &&
            next.Geometry.Length+next.Attributes.Length>next.Records,
            "unused staging records would be uploaded or were included in GPU admission");
        var seenModels=new HashSet<int>();
        var seenRectangles=new HashSet<int>();
        foreach(var cluster in next.Clusters)
        {
            const int relocation=123456;
            int relocated=GpuGeometry.Relocate(cluster.FirstRecord,relocation);
            int start=(relocated<0 ? GpuGeometry.ModelStart(relocated) : relocated)-relocation;
            if(cluster.FirstRecord>=0)
            {
                for(int q=0;q<cluster.Count/6;q++)
                {
                    int at=start+q;
                    var face=next.Geometry[at];
                    int index=at+face.D-next.GeometryCount;
                    Check(index>=tail && index<next.AttributeCount,"rectangle addressed model attributes or poisoned padding");
                    var attribute=next.Attributes[index];
                    int rectangle=attribute.C-0xabc000;
                    Check(rectangle is >=0 and <11 && seenRectangles.Add(rectangle) &&
                        attribute==new GeometryTexel(BitConverter.SingleToInt32Bits(1),0,0xabc000+rectangle,models.FaceFlags(1,0)) &&
                        (face with {D=0})==GeometryTexel.Rectangle(rectangle,73,24,rectangle+1,73,25,0),
                        "mixed rectangle geometry, material, colour or relative address changed");
                }
                continue;
            }
            bool template=((~cluster.FirstRecord)&GpuGeometry.TemplateFlag)!=0;
            Check(template==shared,"model fixture did not select its intended packing path");
            for(int q=0;q<cluster.Count/6;q++)
            for(int c=0;c<4;c++)
            {
                int at=start+q*(template?2:4);
                var instance=next.Geometry[at];
                int encoded;
                GeometryTexel vertex;
                int attributeIndex;
                if(template)
                {
                    var corners=next.Geometry[at+1];
                    encoded=c switch {0=>corners.A,1=>corners.B,2=>corners.C,_=>corners.D};
                    attributeIndex=at+1+(encoded>>5)-next.GeometryCount;
                    vertex=next.Geometry[at+instance.D+c];
                    int Add(int a,int b)=>BitConverter.SingleToInt32Bits(BitConverter.Int32BitsToSingle(a)+BitConverter.Int32BitsToSingle(b));
                    vertex=vertex with {A=Add(vertex.A,instance.A),B=Add(vertex.B,instance.B),C=Add(vertex.C,instance.C)};
                }
                else
                {
                    at+=c; vertex=next.Geometry[at]; encoded=vertex.D;
                    attributeIndex=at+(encoded>>5)-next.GeometryCount;
                }
                Check(attributeIndex is >=0 and <1200,"model addressed rectangle attributes or poisoned padding");
                var attribute=next.Attributes[attributeIndex];
                int source=(int)BitConverter.Int32BitsToSingle(attribute.A);
                int restoredFlags=attribute.D|((encoded&3)<<26)|((encoded&28)<<27);
                Check(source is >=0 and <1200 && seenModels.Add(source) && restoredFlags==mesh.Flags[source] &&
                    vertex.A==BitConverter.SingleToInt32Bits(mesh.xyz[source*3]) &&
                    vertex.B==BitConverter.SingleToInt32Bits(mesh.xyz[source*3+1]) &&
                    vertex.C==BitConverter.SingleToInt32Bits(mesh.xyz[source*3+2]) &&
                    attribute.B==BitConverter.SingleToInt32Bits(mesh.Uv[source*2+1]) &&
                    attribute.C==BitConverter.ToInt32(mesh.Rgba,source*4),
                    "mixed model vertex, UV, colour, owner or relative address changed");
            }
        }
        Check(seenModels.Count==1200 && seenRectangles.Count==11,"mixed packed mesh lost or duplicated faces");
    }
}
