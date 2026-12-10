using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.Client.NoObf;

namespace TerraVista;

internal static class HorizonShadows
{
    internal static int RenderDistance { get; set; }

    internal static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(SystemRenderShadowMap), "PrepareForShadowRendering"),
            prefix: new HarmonyMethod(typeof(HorizonShadows), nameof(ExtendFarCascade)));
    }

    private static void ExtendFarCascade(ref double shadowDistance, EnumFrameBuffer fb, ClientMain ___game)
    {
        if (fb != EnumFrameBuffer.ShadowmapFar || RenderDistance == 0) return;
        var uniforms = ___game.shUniforms;
        float nativeRange = uniforms.ShadowRangeFar;
        if (nativeRange <= 0 || shadowDistance <= 0) return;
        var api = (ICoreClientAPI)___game.Api;
        var map = api.Render.FrameBuffers[(int)fb];
        int resolution = Math.Min(map.Width, map.Height);
        // In single-cascade mode this map also shades blocks underfoot. With
        // a separate near map we can spend the far map's texels on larger forms.
        int rangeLimit = resolution / (api.Settings.Int["shadowMapQuality"] > 1 ? 2 : 8);
        int range = Math.Min(RenderDistance, rangeLimit);
        if (range <= nativeRange) return;

        // The engine uses a quality-dependent ratio between its shadow box
        // and shader fade range. Extend both before it builds the frustum and
        // light matrix so all casters and receivers use the same cascade.
        shadowDistance *= range / (double)nativeRange;
        uniforms.ShadowRangeFar = range;
    }
}
