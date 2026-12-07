using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.Client.NoObf;
using Vintagestory.GameContent;
using FluffyClouds;

namespace TerraVista;

internal static class HorizonClouds
{
    private static TerraVistaConfig? settings;
    private static WeakReference<CloudRenderer>? classic;
    private static WeakReference<CloudRendererMap>? volume;
    internal static void Install(Harmony harmony,TerraVistaConfig config)
    {
        settings=config;
        harmony.Patch(AccessTools.Method(typeof(ShaderRegistry),"LoadShader"),
            postfix:new HarmonyMethod(typeof(HorizonClouds),nameof(AdaptShader)));
        var adjust=new HarmonyMethod(typeof(HorizonClouds),nameof(GridSize));
        harmony.Patch(AccessTools.Method(typeof(CloudRendererMap),nameof(CloudRendererMap.InitCloudTiles)),prefix:adjust);
        harmony.Patch(AccessTools.Method(typeof(CloudRenderer),nameof(CloudRenderer.InitCloudTiles)),prefix:adjust);
    }

    // Both native renderers sample real weather per 50-block cell. Fill the
    // game's complete 200-cell climate grid for the largest horizon settings.
    private static void GridSize(object __instance,ref int viewDistance)
    {
        if (__instance is CloudRenderer renderer) classic=new(renderer);
        if (__instance is CloudRendererMap map) volume=new(map);
        if (settings is {} config) viewDistance=Math.Max(viewDistance,Math.Min(10000,2*config.HorizonDistanceBlocks));
    }

    internal static void DistanceChanged(int previous,int next,int native)
    {
        int Tiles(int radius)=>Math.Clamp(Math.Max(native*8,Math.Min(10000,2*radius))/50,20,200);
        if (Tiles(previous)==Tiles(next)) return;
        // The engine applies its pending rebuild after the weather worker
        // hands back its buffers. Request it through the same callbacks as its slider.
        if (classic?.TryGetTarget(out var renderer)==true)
            AccessTools.Method(typeof(CloudRenderer),"OnViewDistanceChanged").Invoke(renderer,[native]);
        if (volume?.TryGetTarget(out var map)==true)
            AccessTools.Method(typeof(CloudRendererMap),"OnViewDistanceChanged").Invoke(map,[native]);
    }

    private static void AdaptShader(ShaderProgram program,EnumShaderType shaderType)
    {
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
