using System.IO.Compression;
using System.Reflection;
using System.Runtime.Loader;
using Vintagestory.API.Common;

internal sealed class ServerLoadCheck(string gamePath) : AssemblyLoadContext
{
    protected override Assembly? Load(AssemblyName name)
    {
        // Exercise the server's discovery path even on a full client installation.
        if (name.Name == "OpenTK.Graphics")
            throw new FileNotFoundException("OpenTK.Graphics is unavailable on the dedicated server.", name.FullName);
        if (name.Name == typeof(ModSystem).Assembly.GetName().Name)
            return typeof(ModSystem).Assembly;

        foreach (var directory in new[] { "", "Mods", "Lib" })
        {
            string path = Path.Combine(gamePath, directory, name.Name + ".dll");
            if (File.Exists(path)) return LoadFromAssemblyPath(path);
        }
        return null;
    }

    public static void Run(string package, string gamePath)
    {
        using var zip = ZipFile.OpenRead(package);
        var entry = zip.GetEntry("TerraVista.dll") ?? throw new InvalidDataException("TerraVista.dll is missing from the package.");
        using var compressed = entry.Open();
        using var dll = new MemoryStream();
        compressed.CopyTo(dll);
        dll.Position = 0;
        var context = new ServerLoadCheck(Path.GetFullPath(gamePath));
        var systems = context.LoadFromStream(dll).GetTypes()
            .Where(type => !type.IsAbstract && type.IsSubclassOf(typeof(ModSystem)))
            .Select(type => (ModSystem)Activator.CreateInstance(type)!).ToArray();
        if (!systems.Any(system => system.ShouldLoad(EnumAppSide.Server)))
            throw new InvalidDataException("The package has no enabled server ModSystem.");
        Console.WriteLine("Dedicated server ModSystem discovery passed.");
    }
}
