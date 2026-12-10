namespace TerraVista;

internal static class HorizonGeometryBudget
{
    internal const long MaximumBytes=512L<<20;
    private const long MaximumTransitionHeadroom=80L<<20;

    internal static long ForAvailableVideoMemory(long availableBytes) => availableBytes<=0 ? 64L<<20 :
        Math.Max(1L<<20,Math.Min(availableBytes/8,MaximumBytes));

    internal static long TransitionHeadroom(long budget) =>
        Math.Min(MaximumTransitionHeadroom,budget/8);

    // Pages retain reusable holes and the fenced slot of a previous upload.
    // Only the final resident mesh footprint determines the soft limit. The
    // allocator independently enforces the hard limit, including in-flight slots.
    internal static bool UsesTransitionSpace(long budget,long residentBytes,long meshBytes,long previousBytes,bool lightweight) =>
        !lightweight && meshBytes>32768 && meshBytes>previousBytes &&
        residentBytes-previousBytes+meshBytes>budget-TransitionHeadroom(budget);
}
