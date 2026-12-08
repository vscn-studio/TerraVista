using HarmonyLib;
using Vintagestory.API.Common;

namespace TerraVista;

// A waiting worldgen queue can otherwise repeatedly scan the same requests
// and allocate native closures while another generation stage owns them.
// Yield only after a complete scan with attempts but no reported progress.
// Neither the render thread nor successful generation passes are delayed.
internal sealed class WorldgenBackpressure : IDisposable
{
    private readonly Harmony harmony=new("terravista.worldgen-backpressure");
    [ThreadStatic] private static bool scanning,attempted,progress;
    private static long yields,passes;
    internal static long Yields=>Interlocked.Read(ref yields);
    internal static long Passes=>Interlocked.Read(ref passes);
    public WorldgenBackpressure(ILogger log)
    {
        var type=AccessTools.TypeByName("Vintagestory.Server.ServerSystemSupplyChunks");
        var scan=AccessTools.Method(type,"tryLoadOrGenerateChunkColumnsInQueue");
        var step=AccessTools.Method(type,"loadOrGenerateChunkColumn_OnChunkThread");
        if(scan?.ReturnType!=typeof(bool) || scan.GetParameters().Length!=0 ||
            step?.ReturnType!=typeof(bool) || step.GetParameters().Length!=2 || step.GetParameters()[1].ParameterType!=typeof(int))
        {
            log.Warning("TerraVista worldgen backpressure unavailable: native queue signature changed.");
            return;
        }
        try
        {
            harmony.Patch(step,postfix:new HarmonyMethod(typeof(WorldgenBackpressure),nameof(AfterStep)));
            harmony.Patch(scan,prefix:new HarmonyMethod(typeof(WorldgenBackpressure),nameof(BeforeScan)),
                finalizer:new HarmonyMethod(typeof(WorldgenBackpressure),nameof(AfterScan)));
            log.Notification("TerraVista worldgen backpressure active: bounded yield on stalled queue scans.");
        }
        catch(Exception e)
        {
            harmony.UnpatchAll(harmony.Id);
            log.Warning("TerraVista worldgen backpressure unavailable: {0}",e.Message);
        }
    }
    private static void BeforeScan() { scanning=true; attempted=progress=false; }
    private static void AfterStep(bool __result)
    {
        if(!scanning) return;
        attempted=true; progress|=__result;
    }
    private static void AfterScan(Exception? __exception)
    {
        scanning=false;
        if(__exception!=null || !attempted || progress) return;
        Interlocked.Increment(ref passes);
        // A complete unsuccessful scan already checked every eligible request.
        // Give the neighbouring stage a scheduling opportunity before retrying.
        Thread.Sleep(1);
        Interlocked.Increment(ref yields);
    }
    public void Dispose()=>harmony.UnpatchAll(harmony.Id);
}
