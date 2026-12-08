namespace TerraVista;

// LOD generation is optional work. Give native streaming a quiet interval
// before admitting another column (which can fan out into neighbour jobs).
internal sealed class GenerationBudget
{
    private long quietAfter;
    // Already admitted native loads own a slot; deferred requests do not.
    internal static bool CanCapture(int active,int limit,bool deferred)=>!deferred || active<limit;
    public int Available(long now,int onlinePlayers,int generating,int slots,bool pending=false)
    {
        if(pending)
        {
            quietAfter=now+750;
            return 0;
        }
        if(onlinePlayers==0) return generating<96 ? Math.Max(0,slots) : 0;
        if(generating>0) quietAfter=now+750;
        return now<quietAfter ? 0 : Math.Min(1,Math.Max(0,slots));
    }
}
