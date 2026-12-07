using System.Diagnostics;
using Microsoft.Data.Sqlite;
using TerraVista;

internal static class RangeChecks
{
    // A flat, confirmed water disk isolates the large coordinate, cache index,
    // selection, coverage mask and merged surface area from GPU performance.
    public static void Run()
    {
        const int radius=32768,dimension=2*radius;
        var root=Directory.CreateTempSubdirectory("terravista-range-");
        try
        {
            string path=Path.Combine(root.FullName,"range.sqlite");
            using (var schema=new SurfaceStore(path)) { }
            int columns;
            using (var sql=new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                sql.Open();
                using var cmd=sql.CreateCommand();
                cmd.CommandText="""
                    WITH RECURSIVE n(i) AS (VALUES(0) UNION ALL SELECT i+1 FROM n WHERE i<2047)
                    INSERT INTO verifiedwater
                    SELECT x.i,z.i,100,2 FROM n x CROSS JOIN n z
                    WHERE (2*x.i-2047)*(2*x.i-2047)+(2*z.i-2047)*(2*z.i-2047)<=2048*2048;
                    """;
                cmd.ExecuteNonQuery();
                cmd.CommandText="SELECT count(*) FROM verifiedwater";
                columns=Convert.ToInt32(cmd.ExecuteScalar());
            }
            var watch=Stopwatch.StartNew();
            using var store=new SurfaceStore(path);
            var view=new HorizonView(radius,radius,radius,128,0,-1,dimension,dimension,false,altitude:30000);
            var models=new VoxelModels([new(true,false,false,false,false,0),default,
                new(false,false,false,false,false,0x416e88,LiquidInset:0.125f,Water:true)],[]);
            var ready=new Dictionary<HorizonTile,byte[]?>();
            long area=0,quads=0;
            foreach (var t in view.Tiles)
            {
                var geometry=t.Size==WorldSurvey.Size ? SurveyMesher.Build(store.Survey,t,dimension,dimension,models,false) :
                    SurfaceMesher.Build(store,t,dimension,dimension,view);
                var mesh=geometry.Mesh;
                ready[t]=geometry.ColumnCoverage;
                quads+=mesh.VerticesCount/4;
                for (int i=0;i<mesh.VerticesCount;i+=4)
                {
                    if (Math.Abs(mesh.Uv[2*i])!=2) throw new Exception("Unexpected material in water disk.");
                    if (mesh.Uv[2*i+1]!=0) continue;
                    area+=(long)(mesh.xyz[(i+2)*3]-mesh.xyz[i*3])*(long)(mesh.xyz[(i+2)*3+2]-mesh.xyz[i*3+2]);
                }
            }
            var owners=new HorizonOwnership();
            owners.Select(view,ready,[]);
            if (area!=(long)columns*1024 || owners.OwnedColumns!=columns || store.CachedBytes!=0 ||
                !owners.Covers(new(0,1024)) || !owners.Covers(new(2047,1024)) ||
                !owners.Covers(new(1024,0)) || !owners.Covers(new(1024,2047)) || owners.Covers(new(0,0)))
                throw new Exception("Incorrect ownership or surface area at a 32768-block radius.");
            if (quads>view.Tiles.Length*12L) throw new Exception("Uniform ocean geometry grew with column count.");
            Console.WriteLine($"32768-block CPU water disk: {columns:N0} columns, {view.Tiles.Length} tiles, {quads:N0} quads, " +
                $"{area:N0} covered block tops, {watch.Elapsed.TotalSeconds:F2}s index/mesh/ownership, " +
                $"{Process.GetCurrentProcess().PeakWorkingSet64>>20} MiB process peak working set.");
        }
        finally { root.Delete(true); }
    }
}
