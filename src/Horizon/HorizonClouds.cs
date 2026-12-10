using HarmonyLib;
using FluffyClouds;
using System.Runtime.CompilerServices;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.Client.NoObf;
using Vintagestory.GameContent;

namespace TerraVista;

internal static class HorizonClouds
{
    // A 64x64 native map covers 3,200 blocks. The engine samples every cell
    // on each weather update, even when no cell moved.
    private const int ExtendedWidth = 3200;
    private sealed class CloudWeather { public volatile WeatherSimulationRegion? Local; }
    private static readonly ConditionalWeakTable<WeatherDataReaderBase,CloudWeather> readers = new();

    internal static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(ShaderRegistry),"LoadShader"),
            postfix:new HarmonyMethod(typeof(HorizonClouds),nameof(AdaptShader)));
        PatchGrid(typeof(CloudRenderer),nameof(CheckSimpleGrid));
        PatchGrid(typeof(CloudRendererMap),nameof(CheckVolumeGrid));
        harmony.Patch(AccessTools.Method(typeof(WeatherDataReaderBase),nameof(WeatherDataReaderBase.LoadAdjacentSims)),
            postfix:new HarmonyMethod(typeof(HorizonClouds),nameof(FillMissingRegions)));

        void PatchGrid(Type type,string check)
        {
            harmony.Patch(AccessTools.Method(type,"CloudTick"),
                prefix:new HarmonyMethod(typeof(HorizonClouds),check));
            harmony.Patch(AccessTools.Method(type,"InitCloudTiles"),
                prefix:new HarmonyMethod(typeof(HorizonClouds),nameof(ExtendGrid)));
        }
    }

    // These callbacks run only for the active native cloud mode, on the render
    // thread. Let the weather worker hand back its buffers before reallocating.
    private static void CheckSimpleGrid(CloudRenderer __instance,ICoreClientAPI ___capi, WeatherSystemClient ___weatherSys,
        WeatherDataReaderPreLoad ___wreaderpreload, ref bool ___requireTileRebuild) =>
        ___requireTileRebuild |= Update(__instance.CloudTileLength,__instance.CloudTileSize,___capi,___weatherSys,___wreaderpreload);

    private static void CheckVolumeGrid(CloudRendererMap __instance,ICoreClientAPI ___capi, WeatherSystemClient ___weatherSys,
        WeatherDataReaderPreLoad ___wreaderpreload, ref bool ___requireTileRebuild) =>
        ___requireTileRebuild |= Update(__instance.CloudTileLength,__instance.CloudTileSize,___capi,___weatherSys,___wreaderpreload);

    private static bool Update(int cells,int tileSize,ICoreClientAPI api,WeatherSystemClient weather,WeatherDataReaderPreLoad reader)
    {
        var source = readers.GetOrCreateValue(reader);
        WeatherSimulationRegion? local = null;
        if (HorizonRenderer.CloudGridRadius > 0 && weather.WeatherDataAtPlayer is {} playerWeather)
        {
            int quadrant = (playerWeather.LerpTopBot > 0.5 ? 2 : 0) + (playerWeather.LerpLeftRight > 0.5 ? 1 : 0);
            foreach (var region in playerWeather.AdjacentSims)
            {
                if (region is not { IsDummy:false }) continue;
                local = region;
                if (region == playerWeather.AdjacentSims[quadrant]) break;
            }
        }
        source.Local = local;
        int width=8*api.World.Player.WorldData.DesiredViewDistance;
        return cells!=Math.Clamp(GridWidth(width)/tileSize,20,200);
    }

    // Unstreamed map regions have a native placeholder with permanently zero
    // cloud density. Continue the bordering weather pattern across that gap.
    // Only the private readers of the two cloud renderers receive the fallback.
    private static void FillMissingRegions(WeatherDataReaderBase __instance,ref IMapRegion? ___hereMapRegion)
    {
        if (!readers.TryGetValue(__instance,out var source) || source.Local is not {} local) return;
        var regions = __instance.AdjacentSims;
        foreach (var region in regions)
            if (region is { IsDummy:false }) { local=region; break; }
        for (int i=0;i<regions.Length;i++)
            if (regions[i]?.IsDummy != false) regions[i] = local;
        ___hereMapRegion ??= local.MapRegion;
    }

    // Native initialization performs the first weather sample synchronously.
    // Keep its normal startup size; enlarge on the active mode's next handoff.
    private static void ExtendGrid(ref int viewDistance,bool ___requireTileRebuild)
    {
        if (___requireTileRebuild) viewDistance=GridWidth(viewDistance);
    }

    // Keep larger native grids when the game's own distance already requires them.
    private static int GridWidth(int nativeWidth) =>
        Math.Max(nativeWidth,Math.Min(ExtendedWidth,2*HorizonRenderer.CloudGridRadius));

    private static void AdaptShader(ShaderProgram program,EnumShaderType shaderType)
    {
        if (program.PassName is "chunkliquid" or "chunkliquiddepth" && shaderType==EnumShaderType.VertexShader &&
            program.VertexShader is {} liquid)
        {
            const string camera="vec4 cameraPos = modelViewMatrix * worldPos;";
            if (liquid.Code.Contains(camera,StringComparison.Ordinal))
                liquid.Code=liquid.Code.Replace("uniform vec3 origin;","uniform float terraWaterRadius;\nuniform vec3 origin;")
                    .Replace(camera,"""
                        if (terraWaterRadius>0.0) {
                            float edge=smoothstep(0.75*terraWaterRadius,terraWaterRadius,length(worldPos.xz));
                            worldPos.y=mix(worldPos.y,xyz.y+origin.y,edge);
                        }
                        """+"\n"+camera);
        }
        const string uniforms="uniform vec3 terraCloudPlanes;\n";
        if (program.PassName=="clouds" && shaderType==EnumShaderType.VertexShader && program.VertexShader is {} vertex)
        {
            const string project="gl_Position = projectionMatrix * camPos;";
            if (!vertex.Code.Contains(project,StringComparison.Ordinal)) return;
            vertex.Code=vertex.Code.Replace("uniform float cloudsLength;",uniforms+"uniform float cloudsLength;")
                .Replace(project,project+"""

                    // Same comparison depth as TerraVista terrain, including the native near range.
                    if (terraCloudPlanes.z>0.0 && -camPos.z>terraCloudPlanes.y*0.72) {
                        float n=terraCloudPlanes.x, f=terraCloudPlanes.y, join=f*0.72;
                        float tail=2.0*n*(f-join)/(f-n);
                        gl_Position.z=min(1.0-tail/(-camPos.z),0.99999976)*gl_Position.w;
                    }
                    """);
        }
        if (program.PassName!="cloudvolumetric" || shaderType!=EnumShaderType.FragmentShader || program.FragmentShader is not {} fragment) return;
        const string start="direction = curve(direction, 0.07);";
        const string limit="far = min(far, cloudMapWidth * cloudTileSize / 2.0 - near);";
        if (!fragment.Code.Contains(start,StringComparison.Ordinal) || !fragment.Code.Contains(limit,StringComparison.Ordinal)) return;
        fragment.Code=fragment.Code.Replace("uniform float cloudMapWidth;",uniforms+"uniform float cloudMapWidth;")
            .Replace(start,"""
                if (terraCloudPlanes.z>0.0) {
                    float n=terraCloudPlanes.x, f=terraCloudPlanes.y, join=f*0.72;
                    float scene=texelFetch(depthTex,ivec2(gl_FragCoord.xy),0).r;
                    float nativeLiquid=texelFetch(liquidDepth,ivec2(gl_FragCoord.xy/4.0),0).r;
                    float eye=n*f/(f-scene*(f-n));
                    float rayScale=length(origin)/n;
                    if (scene>=1.0) far=terraCloudPlanes.z*rayScale;
                    else if (eye>join) far=(n*(f-join)/((f-n)*max(1.0-scene,1e-8))-n)*rayScale;
                    else far=distance(origin,world);
                    if (nativeLiquid<1.0) far=min(far,distance(origin,liquid));
                }
                """+"\n"+start)
            // From high above the grid, 'near' is mainly vertical travel. Clip
            // the remaining ray against the actual horizontal map boundary.
            .Replace(limit,"""
                if (terraCloudPlanes.z>0.0) {
                    vec2 border=mix(vec2(0),vec2(cloudMapWidth),greaterThanEqual(direction.xz,vec2(0)));
                    vec2 remaining=(border-origin.xz)*sign(direction.xz)/max(abs(direction.xz),vec2(1e-6));
                    if (any(lessThan(origin.xz,vec2(0))) || any(greaterThanEqual(origin.xz,vec2(cloudMapWidth)))) discard;
                    remaining=mix(remaining,vec2(1e9),lessThan(abs(direction.xz),vec2(1e-6)));
                    far=min(far,max(0.0,min(remaining.x,remaining.y))*cloudTileSize);
                } else
                """+" "+limit);
    }

    internal static void Bind(ShaderProgramBase program)
    {
        if (program.PassName is "clouds" or "cloudvolumetric" && program.HasUniform("terraCloudPlanes"))
            program.Uniform("terraCloudPlanes",HorizonRenderer.CloudNear,HorizonRenderer.CloudFar,HorizonRenderer.CloudReach);
    }
}
