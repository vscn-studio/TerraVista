using System.Numerics;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace TerraVista;

public sealed record TerraVistaConfig
{
    // Covers the diagonal of a 25,000 x 25,000 world from an edge spawn.
    internal const int MaxRadius=36864;
    public int HorizonDistanceBlocks { get; set; } = MaxRadius;
    public bool FullWorldLoad { get; set; }
    public bool UseServerAssistance { get; set; } = true;
    public int PreloadDistanceBlocks { get; set; } = 512;
    public bool DistantCloudsWeather { get; set; } = true;
    public TextureOptimizationSettings TextureOptimization { get; set; } = new();

    internal TerraVistaConfig Normalized() => this with
    {
        HorizonDistanceBlocks = Math.Clamp(HorizonDistanceBlocks, 256, MaxRadius),
        PreloadDistanceBlocks = Math.Clamp(PreloadDistanceBlocks, 0, 4096),
        TextureOptimization = (TextureOptimization ?? new()).Normalized()
    };

    internal int RenderRadius(int x,int z,int mapX,int mapZ)
    {
        if (!FullWorldLoad || mapX<=0 || mapZ<=0) return HorizonDistanceBlocks;
        double dx=Math.Max(Math.Abs((double)x),Math.Abs((double)mapX-x));
        double dz=Math.Max(Math.Abs((double)z),Math.Abs((double)mapZ-z));
        int required=(int)Math.Ceiling(Math.Sqrt(dx*dx+dz*dz)/32)*32;
        return Math.Min(MaxRadius,Math.Max(HorizonDistanceBlocks,required));
    }
}

public sealed record TextureOptimizationSettings
{
    public bool Enabled { get; set; } = true;
    // Zero allows native detail when the projected texels are readable.
    public int MaxTextureResolution { get; set; }
    public int MinTextureResolution { get; set; } = 1;
    public bool DistanceBasedScaling { get; set; } = true;
    public bool GenerateMipmaps { get; set; } = true;
    public bool CacheProcessedTextures { get; set; } = true;

    internal TextureOptimizationSettings Normalized()
    {
        int max = MaxTextureResolution==0 ? 0 : 1 << BitOperations.Log2((uint)Math.Clamp(MaxTextureResolution, 1, 256));
        return this with
        {
            MaxTextureResolution = max,
            MinTextureResolution = 1 << BitOperations.Log2((uint)Math.Clamp(MinTextureResolution, 1, max==0 ? 256 : max))
        };
    }
}

internal static class TerraVistaSettings
{
    internal static bool TryWrite<T>(ICoreAPI api, string file, T config) where T : class
    {
        string temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        string path = Path.Combine(GamePaths.ModConfig, temporary);
        try
        {
            api.StoreModConfig(config, temporary);
            File.Move(path, Path.Combine(GamePaths.ModConfig, file), overwrite: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Newtonsoft.Json.JsonException)
        {
            api.Logger.Error("TerraVista could not save {0}: {1}", file, e.Message);
            return false;
        }
        finally
        {
            try { File.Delete(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { api.Logger.Warning("TerraVista could not remove {0}: {1}", temporary, e.Message); }
        }
    }

    public static T Read<T>(ICoreAPI api, string file, T defaults) where T : class
    {
        try
        {
            var config = api.LoadModConfig<T>(file);
            if (config != null) return config;
            api.StoreModConfig(defaults, file);
        }
        catch (Exception e) when (e is Newtonsoft.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            api.Logger.Warning("TerraVista could not read or create {0}: {1}", file, e.Message);
        }
        return defaults;
    }
}
