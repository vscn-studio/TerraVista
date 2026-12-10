using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using HarmonyLib;
using Vintagestory.Client.NoObf;
using Vintagestory.GameContent;

namespace TerraVista;

public sealed class TerraVistaSystem : ModSystem
{
    private HorizonClient? horizon;
    private TerraVistaSettingsDialog? settingsDialog;
    private HorizonDiagnosticsDialog? diagnosticsDialog;
    private Harmony? harmony;
    internal static float RainIntensity { get; private set; }
    private static void RainChanged(float value)=>RainIntensity=value;
    internal SurfaceStream? Stream => horizon?.Stream;
    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Client;

    public override void StartPre(ICoreAPI api)
    {
        // The dialog draws the registry in insertion order. Register before
        // WorldMapManager.Start adds the explored terrain and marker layers.
        api.ModLoader.GetModSystem<WorldMapManager>()?.RegisterMapLayer<HorizonMapLayer>("terravista-surface", 0);
    }

    public override void StartClientSide(ICoreClientAPI api)
    {
        var config = TerraVistaSettings.Read(api, "terravista.json", new TerraVistaConfig());
        horizon = new HorizonClient(api, config);
        api.Input.RegisterHotKey(TerraVistaSettingsDialog.Hotkey,Lang.Get("terravista:settings-title"),
            GlKeys.V,HotkeyType.GUIOrOtherControls);
        const string diagnosticsHotkey = "terravista-diagnostics";
        // The native coordinates HUD has the same default chord. Let the game
        // route it to diagnostics in gameplay; focused text inputs handle paste first.
        if (api.Input.GetHotKeyByCode(diagnosticsHotkey) == null)
            api.Input.RegisterHotKeyFirst(diagnosticsHotkey, Lang.Get("terravista:diagnostics-title"),
                GlKeys.V, HotkeyType.CharacterControls, ctrlPressed: true);
        settingsDialog=new(api,horizon);
        api.Gui.RegisterDialog(settingsDialog);
        diagnosticsDialog=new(api,horizon);
        api.Gui.RegisterDialog(diagnosticsDialog);
        api.Input.SetHotKeyHandler(diagnosticsHotkey, _ =>
        {
            diagnosticsDialog.ToggleOverlay();
            return true;
        });
        harmony = new Harmony("terravista.native-fade");
        HorizonClouds.Install(harmony);
        HorizonShadows.Install(harmony);
        harmony.Patch(AccessTools.PropertySetter(typeof(ShaderProgramChunkliquid),nameof(ShaderProgramChunkliquid.DropletIntensity)),
            postfix:new HarmonyMethod(typeof(TerraVistaSystem),nameof(RainChanged)));
        harmony.Patch(AccessTools.Method(typeof(ChunkRenderer),nameof(ChunkRenderer.AddTesselatedChunk)),
            postfix:new HarmonyMethod(typeof(NativeSections),nameof(NativeSections.Uploaded)));
        harmony.Patch(AccessTools.Method(typeof(ShaderProgramBase), nameof(ShaderProgramBase.Use)),
            postfix: new HarmonyMethod(typeof(TerraVistaSystem), nameof(ApplyNativeFade)));
        harmony.Patch(AccessTools.PropertySetter(typeof(ShaderProgramChunkliquiddepth), nameof(ShaderProgramChunkliquiddepth.ViewDistance)),
            prefix: new HarmonyMethod(typeof(TerraVistaSystem), nameof(ApplyWaterDepthDistance)));
        var command = api.ChatCommands.Create("terravista").WithDescription("Show horizon rendering and cache statistics.")
            .HandleWith(_ => TextCommandResult.Success(horizon.Statistics()));
        command.BeginSubCommand("distance").WithDescription("Set the horizon distance in blocks.")
            .WithArgs(api.ChatCommands.Parsers.Int("blocks"))
            .HandleWith(args => (int)args[0] is >= 256 and <= TerraVistaConfig.MaxRadius
                ? horizon.SetDistance((int)args[0])
                : TextCommandResult.Error($"Horizon distance must be between 256 and {TerraVistaConfig.MaxRadius} blocks.")).EndSubCommand();
        command.BeginSubCommand("overview").WithDescription("Show the cached square around the camera without terrain fog.")
            .WithArgs(api.ChatCommands.Parsers.WordRange("mode","on","off"))
            .HandleWith(args=>TextCommandResult.Success(horizon.SetOverview((string)args[0]=="on"))).EndSubCommand();
        command.BeginSubCommand("culling").WithDescription("Diagnose horizon visibility culling for the current session.")
            .WithArgs(api.ChatCommands.Parsers.WordRange("mode","normal","no-depth","no-native","no-occlusion","force-visible"))
            .HandleWith(args=>horizon.SetCullDiagnosticMode((string)args[0])
                ? TextCommandResult.Success($"TerraVista culling mode = {args[0]}. Run /terravista to inspect visibility counts.")
                : TextCommandResult.Error("GPU culling diagnostics are unavailable in tile-draw mode."))
            .EndSubCommand();
    }

    // The engine mixes sky into leaves at ~0.8 times the vanilla distance
    // even when cached terrain is visible behind them. Keep loaded opaque faces
    // at their own color; the regular per-pixel depth test performs the handoff.
    private static void ApplyNativeFade(ShaderProgramBase __instance)
    {
        HorizonClouds.Bind(__instance);
        if (__instance is ShaderProgramChunkliquid or ShaderProgramChunkliquiddepth && __instance.HasUniform("terraWaterRadius"))
            __instance.Uniform("terraWaterRadius",HorizonRenderer.WaterRadius);
        float distance = HorizonRenderer.NativeFadeDistance;
        if (distance > 0 && __instance is ShaderProgramChunkopaque or ShaderProgramChunktopsoil or ShaderProgramChunkliquid)
            __instance.Uniform("viewDistance", distance);
    }

    // The liquid prepass sets this after Use(). Its vertex shader pushes water
    // behind the far plane from 0.75 * viewDistance. Match the visible water pass.
    private static void ApplyWaterDepthDistance(ref float value)
    {
        if (HorizonRenderer.NativeFadeDistance > 0) value = HorizonRenderer.NativeFadeDistance;
    }

    public override void Dispose()
    {
        settingsDialog?.TryClose();
        settingsDialog?.Dispose();
        diagnosticsDialog?.TryClose();
        diagnosticsDialog?.Dispose();
        diagnosticsDialog=null;
        horizon?.Dispose();
        RainIntensity=0;
        harmony?.UnpatchAll(harmony.Id);
        base.Dispose();
    }
}
