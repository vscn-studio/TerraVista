using TerraVista;
using Microsoft.Data.Sqlite;

internal static class CacheFidelityChecks
{
    private static void Check(bool value,string message) { if(!value) throw new Exception(message); }

    public static void Run()
    {
        var root=Directory.CreateTempSubdirectory("terravista-fidelity-");
        try
        {
            string file=Path.Combine(root.FullName,"surface.sqlite");
            var pos=new ColumnPos(5,6);
            var values=new int[32768];
            // A one-block spire and an arch separated by measured air. Their
            // exact X/Z occupancy must survive cold-cache retreat and updates.
            values[(12*32+7)*32+3]=1;
            values[(8*32+10)*32+10]=1;
            values[(8*32+10)*32+12]=1;
            for(int x=10;x<=12;x++) values[(9*32+10)*32+x]=1;
            SurfaceColumn Source(int[] ids)
            {
                var col=new SurfaceColumn(SurfaceSource.Observed) {Volume=new(2,[VoxelVolume.Section.Pack(ids)])};
                for(int z=0;z<32;z++) for(int x=0;x<32;x++)
                    for(int y=31;y>=0;y--)
                        if(ids[(y*32+z)*32+x]>0) { col.Set(z*32+x,65+y,0x888888,1); break; }
                return col;
            }
            void Exact(SurveyVoxels? source,int[] ids)
            {
                Check(source is {Step:1,Floor:64,MeasuredHeights:true},"exact observation became a coarse distant cache");
                for(int z=0;z<32;z++) for(int x=0;x<32;x++) for(int y=0;y<32;y++)
                {
                    int actual=0;
                    foreach(var run in source!.Ray(z*32+x))
                        if(y+64>=run.Bottom && y+64<run.Top) { actual=run.Material; break; }
                    Check(actual==ids[(y*32+z)*32+x],"distant cache expanded or lost measured occupancy");
                }
            }
            using(var store=new SurfaceStore(file,voxelPriorities:[0,3]))
            {
                Check(store.Put(pos,Source(values)),"new local observation was rejected");
                Exact(store.Survey.ReadVoxel(pos,1),values);
                Exact(store.Survey.ReadFinest(pos),values);
                store.Survey.Trim(1); // Persist and evict, including new step1.
            }
            using(var restored=new SurfaceStore(file,voxelPriorities:[0,3]))
            {
                Exact(restored.Survey.ReadFinest(pos),values);
                // An old coarse server page may arrive after local detail. It
                // must never be selected in preference to the exact disk row.
                var coarse=new SurveyVoxels?[WorldSurvey.Count];
                coarse[WorldSurvey.Index(pos)]=SurveyVoxels.FromProfiles(16,64,
                    Enumerable.Range(0,4).Select(_=>new[]{new FarSurface.Run(64,90,1)}).ToArray());
                var mask=new byte[WorldSurvey.Count/8]; WorldSurvey.Mark(mask,WorldSurvey.Index(pos));
                var page=WorldSurvey.Tile(pos);
                restored.Survey.Merge(new() {X=page.X,Z=page.Z,Step=16,Checked=mask,Voxels=SurveyVoxels.Encode(coarse,16)});
                Exact(restored.Survey.ReadFinest(pos),values);
                values[(12*32+7)*32+3]=0;
                Check(restored.Put(pos,Source(values)),"new observed removal was rejected");
                Exact(restored.Survey.ReadFinest(pos),values);
            }
            using(var reopened=new SurfaceStore(file,voxelPriorities:[0,3]))
                Exact(reopened.Survey.ReadFinest(pos),values);
            // Emulate an older complete surface cache with no finest survey
            // row. One conversion must persist, including across eviction.
            void Execute(string sql)
            {
                using var db=new SqliteConnection(new SqliteConnectionStringBuilder {DataSource=file,Pooling=false}.ToString());
                db.Open(); using var query=db.CreateCommand(); query.CommandText=sql; query.ExecuteNonQuery();
            }
            Execute("DELETE FROM surveycolumn WHERE step=1; DELETE FROM surveyvolume WHERE step=1; DELETE FROM surveydetail WHERE step=1;");
            using(var legacy=new SurfaceStore(file,voxelPriorities:[0,3]))
            {
                Check(legacy.Survey.ReadVoxel(pos,1)==null,"legacy-cache fixture still has exact survey row");
                Exact(legacy.Survey.ReadFinest(pos),values);
                legacy.Survey.Trim(1);
            }
            Execute("DELETE FROM surface; DELETE FROM farregion;");
            using(var promoted=new SurfaceStore(file,voxelPriorities:[0,3]))
                Exact(promoted.Survey.ReadVoxel(pos,1),values);
        }
        finally { root.Delete(true); }
        Console.WriteLine("New observed exact profiles, cold restart, coarse reply priority, real edits and legacy exact-cache promotion passed.");
    }
}
