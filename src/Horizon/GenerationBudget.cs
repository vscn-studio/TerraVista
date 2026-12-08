namespace TerraVista;

// LOD generation is optional work. Give native streaming a quiet interval
// before admitting another column (which can fan out into neighbour jobs).
internal sealed class GenerationBudget
{
    private long quietAfter;
    public int Available(long now,int onlinePlayers,int generating,int slots)
    {
        if(onlinePlayers==0) return generating<96 ? Math.Max(0,slots) : 0;
        if(generating>0) quietAfter=now+750;
        return now<quietAfter ? 0 : Math.Min(1,Math.Max(0,slots));
    }
}
