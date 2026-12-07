using System.Numerics;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace TerraVista;

public sealed record TerraVistaConfig
{
    public int HorizonDistanceBlocks { get; set; } = 3072;
    public bool UseServerAssistance { get; set; } = true;
    public int PreloadDistanceBlocks { get; set; } = 512;
    public TextureOptimizationSettings TextureOptimization { get; set; } = new();

    internal TerraVistaConfig Normalized() => this with
    {
        HorizonDistanceBlocks = Math.Clamp(HorizonDistanceBlocks, 256, 32768),
        PreloadDistanceBlocks = Math.Clamp(PreloadDistanceBlocks, 0, 4096),
        TextureOptimization = (TextureOptimization ?? new()).Normalized()
    };
}

public sealed record TextureOptimizationSettings
{
    public bool Enabled { get; set; }
    public int MaxTextureResolution { get; set; } = 32;
    public int MinTextureResolution { get; set; } = 4;
    public bool DistanceBasedScaling { get; set; } = true;
    public bool GenerateMipmaps { get; set; } = true;
    public bool CacheProcessedTextures { get; set; } = true;

    internal TextureOptimizationSettings Normalized()
    {
        int max = 1 << BitOperations.Log2((uint)Math.Clamp(MaxTextureResolution, 4, 64));
        return this with
        {
            MaxTextureResolution = max,
            MinTextureResolution = 1 << BitOperations.Log2((uint)Math.Clamp(MinTextureResolution, 1, max))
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
