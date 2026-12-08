using System.Diagnostics;
using Vintagestory.API.Client;

namespace TerraVista.Tests;

// Runs after route timing, on the tessellator's owning thread. This is a
// per-block CPU/model census, not a per-block GPU timing approximation.
internal static class MaterialCatalog
{
    public static IEnumerable<bool> Write(ICoreClientAPI api,string directory)
    {
        using var csv=File.CreateText(Path.Combine(directory,"block-models.csv"));
        csv.WriteLine("id,code,material,draw_type,render_pass,vertices,indices,up,west,east,north,south,down,sloped,model_lookup_ms,allocated_bytes,error");
        foreach(var b in api.World.Blocks)
        {
            if(b==null || b.Id==0) continue;
            long bytes=GC.GetAllocatedBytesForCurrentThread(),start=Stopwatch.GetTimestamp();
            MeshData? mesh=null; string error="";
            try { mesh=api.TesselatorManager.GetDefaultBlockMesh(b); }
            catch(Exception e) { error=e.GetType().Name+": "+e.Message; }
            double ms=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            bytes=GC.GetAllocatedBytesForCurrentThread()-bytes;
            var sides=new int[7];
            if(mesh?.xyz!=null && mesh.Indices!=null)
                for(int i=0;i+2<mesh.IndicesCount;i+=3)
                {
                    int a=mesh.Indices[i]*3,c=mesh.Indices[i+1]*3,d=mesh.Indices[i+2]*3;
                    if(Math.Max(a,Math.Max(c,d))+2>=mesh.VerticesCount*3 || Math.Min(a,Math.Min(c,d))<0) continue;
                    var p=new System.Numerics.Vector3(mesh.xyz[c]-mesh.xyz[a],mesh.xyz[c+1]-mesh.xyz[a+1],mesh.xyz[c+2]-mesh.xyz[a+2]);
                    var q=new System.Numerics.Vector3(mesh.xyz[d]-mesh.xyz[a],mesh.xyz[d+1]-mesh.xyz[a+1],mesh.xyz[d+2]-mesh.xyz[a+2]);
                    var n=System.Numerics.Vector3.Cross(p,q);
                    if(n.LengthSquared()<1e-12f) continue;
                    n=System.Numerics.Vector3.Normalize(n);
                    int side=Math.Abs(n.Y)>.999f?(n.Y>0?0:5):Math.Abs(n.X)>.999f?(n.X>0?2:1):Math.Abs(n.Z)>.999f?(n.Z>0?4:3):6;
                    sides[side]++;
                }
            csv.WriteLine(FormattableString.Invariant($"{b.Id},{Quote(b.Code?.ToString())},{b.BlockMaterial},{b.DrawType},{b.RenderPass},{mesh?.VerticesCount??0},{mesh?.IndicesCount??0},{string.Join(',',sides)},{ms:F4},{bytes},{Quote(error)}"));
            yield return true;
        }
        using var entities=File.CreateText(Path.Combine(directory,"entity-census.csv"));
        entities.WriteLine("code,loaded_count,render_owner");
        foreach(var group in api.World.LoadedEntities.Values.GroupBy(e=>e.Code?.ToString()??"unknown"))
            entities.WriteLine($"{Quote(group.Key)},{group.Count()},native-game");
    }
    private static string Quote(string? value)=>"\""+(value??"").Replace("\"","\"\"")+"\"";
}
