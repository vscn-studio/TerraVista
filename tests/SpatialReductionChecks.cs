using TerraVista;

internal static class SpatialReductionChecks
{
    private static void Check(bool condition,string message)
    {
        if(!condition) throw new Exception(message);
    }

    public static void Run()
    {
        RejectsIsolatedCanopyAndMaterialNoise();
        UsesMaterialPriorityForEqualArea();
        BuilderSamplingRejectsSinglePointPeak();
        PreservesRidgeAndAirIntervals();
        PreservesWaterBoundary();
        Console.WriteLine("Spatial reduction filters isolated profile/material noise while retaining terrain contours, air gaps, and water edges.");
    }

    private static void UsesMaterialPriorityForEqualArea()
    {
        var profiles=Enumerable.Range(0,1024).Select(i=>(i&31)<8
            ? new[]{new FarSurface.Run(0,16,2)}
            : new[]{new FarSurface.Run(0,16,1)}).ToArray();
        var priorities=new byte[3];
        priorities[1]=1;
        priorities[2]=3;
        var source=SurveyVoxels.FromProfiles(1,0,profiles);
        using var store=new SurfaceStore(null,voxelPriorities:priorities);
        var reduced=store.Survey.Coarsen(source,16);
        Check(reduced.Ray(0) is [{Material:2}],
            "cached coarsening ignored the opaque material priority");
        Check(ReferenceEquals(reduced,store.Survey.Coarsen(source,16)),
            "the coarsening cache did not retain the priority-filtered result");
    }

    private static void BuilderSamplingRejectsSinglePointPeak()
    {
        static SurveyVoxels Capture(int step,ushort[] heights,int representative)
        {
            var builder=new SurveyVoxels.Builder(step);
            builder.SelectProfiles(heights);
            byte[] priorities=[0,3,3];
            builder.Sample(0,(xz,y)=>y==0 ? xz==representative ? 1 : 2 : 0,priorities);
            return builder.Finish();
        }

        var sparse= new ushort[1024];
        for(int z=0;z<8;z++)
        for(int x=0;x<8;x++) sparse[z*32+x]=64;
        sparse[0]=100;
        int nearestMedian=7+7*32;
        var coarse=Capture(16,sparse,nearestMedian);
        Check(coarse.Ray(0) is [{Material:1}],
            "coarse builder sampling selected a zero-height cell or isolated canopy peak");

        var empty=Capture(16,new ushort[1024],8+8*32);
        Check(empty.Ray(0) is [{Material:1}],
            "an all-zero footprint did not use its center profile");

        var exact=Capture(1,sparse,0);
        Check(exact.Ray(0) is [{Material:1}],
            "step-one capture stopped sampling its exact source position");
    }

    private static void RejectsIsolatedCanopyAndMaterialNoise()
    {
        var profiles=Enumerable.Range(0,1024).Select(_=>new[]{new FarSurface.Run(32,64,1)}).ToArray();
        profiles[0]=[new(32,64,1),new(80,81,2)];
        profiles[1]=[new(32,64,2)];
        var source=SurveyVoxels.FromProfiles(1,0,profiles);
        var reduced=source.Coarsen(16);
        Check(reduced.Ray(0) is [{Bottom:32,Top:64,Material:1}],
            "an isolated canopy/spike or material sample controlled an entire distant footprint");
        Check(!reduced.ExactShape && source.ExactShape,
            "spatial reduction changed the source precision or marked a reduced profile as exact");
    }

    private static void PreservesRidgeAndAirIntervals()
    {
        var ridge=Enumerable.Range(0,1024).Select(i=>
        {
            int x=i&31;
            return x<16 ? new[]{new FarSurface.Run(32,64,1)} : new[]{new FarSurface.Run(32,72,1)};
        }).ToArray();
        var reducedRidge=SurveyVoxels.FromProfiles(1,0,ridge).Coarsen(8);
        Check(reducedRidge.Ray(0)[^1].Top==64 && reducedRidge.Ray(2)[^1].Top==72,
            "a broad ridge edge was lost during profile selection");

        var cave=Enumerable.Range(0,1024).Select(_=>new[]
        {
            new FarSurface.Run(0,16,1),
            new FarSurface.Run(24,32,1)
        }).ToArray();
        cave[0]=[new(0,16,1),new(24,32,1),new(48,49,2)];
        var reducedCave=SurveyVoxels.FromProfiles(1,0,cave).Coarsen(16);
        Check(reducedCave.Ray(0) is [{Bottom:0,Top:16},{Bottom:24,Top:32}],
            "a cave air interval was filled or a single roof feature dominated its footprint");
    }

    private static void PreservesWaterBoundary()
    {
        var shore=Enumerable.Range(0,1024).Select(i=>(i&31)<16
            ? new[]{new FarSurface.Run(0,32,1)}
            : new[]{new FarSurface.Run(0,32,1),new FarSurface.Run(32,40,2)}).ToArray();
        var reduced=SurveyVoxels.FromProfiles(1,0,shore).Coarsen(16);
        Check(reduced.Ray(0) is [{Bottom:0,Top:32,Material:1}] &&
            reduced.Ray(1) is [{Bottom:0,Top:32,Material:1},{Bottom:32,Top:40,Material:2}],
            "the dry/water profile boundary shifted or lost its water layer");
    }
}
