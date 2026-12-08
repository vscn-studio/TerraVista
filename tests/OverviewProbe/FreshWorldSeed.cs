using System.Globalization;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.Server;

namespace TerraVista.Tests;

// The client --openWorld command has no seed option. The server creates its
// save header before loading mods, but initializes world generation only after
// Pre. Set the generation seed here, before any mod caches seeded generators.
public sealed class FreshWorldSeed : ModSystem
{
    public override double ExecuteOrder()=>-1000;
    public override bool ShouldLoad(EnumAppSide side)=>side==EnumAppSide.Server;

    public override void StartPre(ICoreAPI api)
    {
        if(Environment.GetEnvironmentVariable("TERRAVISTA_MOTION_OUTPUT") is not {Length:>0} output ||
            api is not ICoreServerAPI serverApi || api.World is not ServerMain server) return;
        if(serverApi.WorldManager.SaveGame is not SaveGame save)
            throw new InvalidOperationException("The benchmark could not access the initialized server save header.");
        string? requested=Environment.GetEnvironmentVariable("TERRAVISTA_TEST_SEED");
        if(requested is {Length:>0})
        {
            if(Environment.GetEnvironmentVariable("TERRAVISTA_MOTION_ROUTE")!="Walk" ||
                !save.IsNewWorld)
                throw new InvalidOperationException("A benchmark seed may only be applied to a newly created Walk world.");
            if(!int.TryParse(requested,NumberStyles.Integer,CultureInfo.InvariantCulture,out int seed))
                throw new InvalidOperationException("Invalid benchmark generation seed.");
            server.Config.Seed=seed;
            save.SeedWorldgen=seed;
        }
        // api.World.Seed is a separately randomized client seed in 1.23.
        // Persist both so comparisons can verify the actual generation input.
        File.WriteAllText(Path.Combine(output,"world-seed.txt"),
            $"generation_seed={save.SeedWorldgen} client_seed={save.Seed} " +
            $"new_world={save.IsNewWorld} explicit_seed={requested is {Length:>0}} " +
            $"runtime={Environment.Version}{Environment.NewLine}");
        api.Logger.Notification("[TerraVista test] Generation seed: {0}",save.SeedWorldgen);
    }
}
