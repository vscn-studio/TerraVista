using System.Runtime.CompilerServices;
using TerraVista;

internal static class SurveyProfileBuilderChecks
{
    public static void Run()
    {
        const int step=2;
        int rayCount=WorldSurvey.Rays(step);
        var legacy=BuildJagged(step,rayCount);
        var direct=BuildDirect(step,rayCount);

        Check(legacy.SameAs(direct),"direct profile construction changed occupancy or material data");
        Check(legacy.MinY==direct.MinY && legacy.MaxY==direct.MaxY &&
            legacy.MeasuredHeights==direct.MeasuredHeights && legacy.ResidentBytes==direct.ResidentBytes,
            "direct profile construction changed survey metadata");

        long jaggedBytes=Measure(()=>BuildJagged(step,rayCount));
        long directBytes=Measure(()=>BuildDirect(step,rayCount));
        Check(directBytes+2048<jaggedBytes,
            $"direct profiles did not avoid per-ray allocations: jagged={jaggedBytes:N0} bytes, direct={directBytes:N0} bytes");
        Console.WriteLine($"Direct survey profiles: {jaggedBytes:N0} -> {directBytes:N0} allocated bytes for {rayCount} rays.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static SurveyVoxels BuildJagged(int step,int rayCount)
    {
        var profiles=new FarSurface.Run[rayCount][];
        for(int i=0;i<rayCount;i++)
            profiles[i]=(i%5)==0 ? [] : [new(i%7,24+i%5,1+i%3)];
        return SurveyVoxels.FromProfiles(step,-1,profiles,measuredHeights:false);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static SurveyVoxels BuildDirect(int step,int rayCount)
    {
        var profiles=new SurveyVoxels.ProfileBuilder(step,-1,rayCount);
        Span<FarSurface.Run> single=stackalloc FarSurface.Run[1];
        for(int i=0;i<rayCount;i++)
        {
            if((i%5)==0) profiles.Add(ReadOnlySpan<FarSurface.Run>.Empty);
            else
            {
                single[0]=new(i%7,24+i%5,1+i%3);
                profiles.Add(single);
            }
        }
        return profiles.Finish(measuredHeights:false);
    }

    private static long Measure(Func<SurveyVoxels> build)
    {
        _=build();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        long before=GC.GetAllocatedBytesForCurrentThread();
        var result=build();
        long allocated=GC.GetAllocatedBytesForCurrentThread()-before;
        GC.KeepAlive(result);
        return allocated;
    }

    private static void Check(bool condition,string message)
    {
        if(!condition) throw new Exception(message);
    }
}
