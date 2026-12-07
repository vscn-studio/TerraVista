using Vintagestory.API.Common;

namespace TerraVista;

public sealed class TerraVistaConfig
{
    public int HorizonDistanceBlocks { get; set; } = 3072;
    public bool UseServerAssistance { get; set; } = true;
    public int PreloadDistanceBlocks { get; set; } = 512;
}

internal static class TerraVistaSettings
{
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
