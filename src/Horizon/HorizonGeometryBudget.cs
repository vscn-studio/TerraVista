namespace TerraVista;

internal static class HorizonGeometryBudget
{
    internal const long MaximumBytes=512L<<20;

    internal static long ForAvailableVideoMemory(long availableBytes) => availableBytes<=0 ? 64L<<20 :
        Math.Max(1L<<20,Math.Min(availableBytes/8,MaximumBytes));
}
