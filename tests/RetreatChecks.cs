using TerraVista;

internal static class RetreatChecks
{
    private static void Check(bool value,string message) { if(!value) throw new Exception(message); }
    public static void Run()
    {
        GenerationPressureChecks.Run();
        CaptureRequestChecks.Run();
        CheckStagingEviction();
        var near=new HorizonView(16,16,32768,128,0,1,25000,25000,true,projectionScale:768,surveyAssistance:true,cameraHeight:80);
        var far=new HorizonView(8192,8192,32768,128,0,1,25000,25000,true,projectionScale:768,surveyAssistance:true,cameraHeight:80);
        var pos=new ColumnPos(0,0);
        var child=near.SurveyTile(pos); var parent=far.SurveyTile(pos);
        Check(parent.Size>child.Size && near.Resident.Contains(parent) && !near.SurveySelected.Contains(parent) &&
            far.SurveySelected.Contains(parent),"retreat did not select an unbuilt resident ancestor");
        var models=new VoxelModels([new(true,false,false,false,false,0),new(false,false,true,false,false,0x778855),
            new(false,true,false,false,false,0xffffff)],[]);
        var root=Directory.CreateTempSubdirectory("terravista-retreat-");
        try
        {
            string path=Path.Combine(root.FullName,"surface.sqlite");
            using(var saved=new SurfaceStore(path,voxelPriorities:models.VoxelPriorities))
            {
                var columns=new SurveyVoxels?[WorldSurvey.Count];
                var marked=new byte[WorldSurvey.Count/8];
                for(int i=0;i<2;i++)
                {
                    columns[i]=SurveyVoxels.FromProfiles(1,64,Enumerable.Range(0,1024)
                        .Select(_=>new[]{new FarSurface.Run(64,72,i+1)}).ToArray());
                    WorldSurvey.Mark(marked,i);
                }
                saved.Survey.Merge(new SurveyReply {X=0,Z=0,Step=1,Checked=marked,Voxels=SurveyVoxels.Encode(columns,1)});
            }
            using var restored=new SurfaceStore(path,voxelPriorities:models.VoxelPriorities);
            var fine=SurveyMesher.Build(restored.Survey,child,25000,25000,models,false,2,1,near);
            Check(fine.SurfaceTriangles>0 && fine.ColumnCoverage![0]>0 && fine.ColumnCoverage[1]==0,
                "unresolved model-only column claimed coverage without drawable faces");
            var broad=SurveyMesher.Build(restored.Survey,parent,25000,25000,models,false,far.SurveyStride(parent),far.SurveyResolution(parent),far);
            Check(broad.SurfaceTriangles>0 && broad.ColumnCoverage![0]>0,"cached terrain disappeared after retreat");
            var ready=new Dictionary<HorizonTile,byte[]?> {[child]=fine.ColumnCoverage};
            var owner=new HorizonOwnership();
            owner.Select(near,ready,[]);
            Check(owner.Covers(pos),"near cached column was not owned");
            owner.Select(far,ready,[]);
            Check(owner.Covers(pos) && owner.Owners.Contains(child),"fine fallback vanished before the parent was ready");
            ready[parent]=broad.ColumnCoverage;
            Check(HorizonOwnership.CanHandOff(child,fine.ColumnCoverage,null,broad.ColumnCoverage!,null,
                allowCoarser:true),"ready cached parent could not replace fine fallback with covered coarse terrain");
            ready.Remove(child); owner.Select(far,ready,[]);
            Check(owner.Covers(pos) && owner.Owners.Contains(parent),"retreat handoff left a coverage hole");
        }
        finally { root.Delete(true); }
        Check(!HorizonOwnership.CanReplace([2],[7],[1],[7],true) &&
            !HorizonOwnership.CanReplace([2],[7],[1],[7],true,allowCoarser:true) &&
            HorizonOwnership.CanReplace([2],[7],[2],[7],true,allowCoarser:true) &&
            HorizonOwnership.CanReplace([2],[7],[1],[8],true,allowCoarser:true) &&
            !HorizonOwnership.CanReplace([2],[7],[1],[6],true,allowCoarser:true) &&
            !HorizonOwnership.CanReplace([2],[7],[1],[7],false,allowCoarser:true),
            "coarsening accepted missing/stale geometry or blocked a complete distant replacement");
        var budget=new GenerationBudget();
        Check(budget.Available(0,1,12,6)==0 && budget.Available(500,1,0,6)==0 &&
            budget.Available(750,1,0,6)==1 && budget.Available(800,1,2,6)==0 &&
            budget.Available(1200,1,0,6)==0 && budget.Available(1550,1,0,6)==1 &&
            budget.Available(1600,0,10,6)==6 && budget.Available(1700,0,96,6)==0,
            "optional worldgen ignored player queue pressure or starved idle/offline preloading");
        Console.WriteLine("Cold-cache approach/retreat ownership, drawable coverage and native generation backpressure passed.");
    }

    private static void CheckStagingEviction()
    {
        const System.Reflection.BindingFlags flags=System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Static;
        var type=typeof(GpuGeometry);
        var rent=type.GetMethod("Rent",flags)!; var give=type.GetMethod("Return",flags)!;
        var pool=(System.Collections.IDictionary)type.GetField("buffers",flags)!.GetValue(null)!;
        var bytes=type.GetField("retained",flags)!;
        pool.Clear(); bytes.SetValue(null,0L);
        GeometryTexel[] Take(int n)=>(GeometryTexel[])rent.Invoke(null,[n,false])!;
        void Put(GeometryTexel[] a)=>give.Invoke(null,[a]);
        var cold=Take(1<<20); var hot=Take(1024); var next=Take(1<<20);
        Put(cold); Put(hot); Put(next); // Exceeds32MiB by16KiB; only cold should retire.
        Check(ReferenceEquals(hot,Take(1024)),"pool pressure evicted every hot staging allocation");
        Check((long)bytes.GetValue(null)!<=(32L<<20),"staging pool exceeded its retained byte limit");
        pool.Clear(); bytes.SetValue(null,0L);
    }
}
