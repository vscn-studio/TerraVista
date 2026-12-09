using System.Numerics;
using System.Runtime.InteropServices;
using TerraVista;
using Vintagestory.API.Client;

internal static class GeometryChecks
{
    private static readonly TerrainMesher Mesher = new();

    private static void Main(string[] args)
    {
        if(args is ["--observed-retreat"]) { ObservedRetreatChecks.Run(); return; }
        if(args is ["--cache-fidelity"]) { CacheFidelityChecks.Run(); return; }
        if(args is ["--plan-costs"]) { ObservedRetreatChecks.MeasurePlans(); return; }
        if(args is ["--rectangle-scratch"]) { RectangleScratchChecks.Run(); return; }
        if(args is ["--horizon-selection"]) { HorizonSelectionChecks.Run(); return; }
        if(args is ["--far-encoding"]) { FarSurfaceEncodingChecks.Run(); FarSurfaceEncodingChecks.Measure(); return; }
        if(args is ["--native-capture"]) { NativeCaptureChecks.Run(); return; }
        if(args is ["--voxel-packing"]) { VoxelPackingChecks.Run(); return; }
        if(args is ["--material-matrix",var output]) { MaterialChecks.Run(output); return; }
        if (args.Length is 3 or 4 && args[0]=="--snapshot-route")
        {
            NativeSaveChecks.Snapshot(args[1],args[2],args.ElementAtOrDefault(3));
            return;
        }
        if (args is ["--check-ridge-voxels",var voxelSave,var voxelCache,var voxelBlocks])
        {
            NativeSaveChecks.CheckSurveyVoxels(voxelSave,voxelCache,voxelBlocks);
            return;
        }
        if (args is ["--check-ridge-survey",var save,var cache,var blocks])
        {
            NativeSaveChecks.CheckSurvey(save,cache,blocks);
            return;
        }
        if (args.FirstOrDefault() == "--check-server-load")
        {
            if (args.Length != 3) throw new ArgumentException("Expected a mod ZIP and a game installation directory.");
            ServerLoadCheck.Run(args[1], args[2]);
            return;
        }
        if (args.Length > 0 && args[0] is "--check-save" or "--check-west" or "--check-area")
        {
            bool area = args[0] == "--check-area";
            int optional = area ? 5 : 3;
            if (args.Length < optional || args.Length > optional + 2)
                throw new ArgumentException("Expected save, width, optional area origin X Z, then optional cache directory and rendered positions.");
            try { NativeSaveChecks.Run(args[1], int.Parse(args[2]), args.ElementAtOrDefault(optional),
                args[0]=="--check-west", args.ElementAtOrDefault(optional+1),
                area ? (int.Parse(args[3]), int.Parse(args[4])) : null); }
            catch (InvalidDataException ex) { Console.Error.WriteLine($"FAIL native-save {ex.Message}"); Environment.ExitCode=1; }
            return;
        }
        if (args is ["--radius-32768"]) { RangeChecks.Run(); return; }
        for (int axis = 0; axis < 3; axis++)
        foreach (bool positive in new[] { true, false })
        foreach (bool topsoil in new[] { true, false })
        foreach (int edge in new[] { 2, 4, 8 })
            CheckSurface(axis, positive, topsoil, edge);

        CheckFlatTerrain();
        foreach (int id in new[] { 1,127,128,255,256,32767,32768,65535 })
        foreach (float uv in new[] { 0f,0.00001f,0.321456f,0.99999f,1f })
        {
            int Decode(int part)
            {
                float encoded=ModelSpriteIndex.Pack(uv,part);
                int bits=BitConverter.SingleToInt32Bits(encoded);
                Require(float.IsNormal(encoded) && Math.Abs((bits&8388607)/8388607f-uv)<=0.00000012f,"Native model UV lost precision");
                return (((bits>>23)&255)-64)|((bits>>>31)<<7);
            }
            Require((Decode(id)|(Decode(id>>8)<<8))==id,"Baked model sprite ID did not round-trip");
        }
        CheckDynamicModelSkylight();
        TaauHistoryChecks.Run();
        CheckLightingGradient();
        CheckUnsupportedGeometry();
        HorizonChecks.Run();
        NativeCaptureChecks.Run();
        VoxelPackingChecks.Run();
        LoadingRegressionChecks.Run();
        RectangleScratchChecks.Run();
        HorizonSelectionChecks.Run();
        FarSurfaceEncodingChecks.Run();
        ObservedRetreatChecks.Run();
        CacheFidelityChecks.Run();
        Console.WriteLine("All geometry checks passed.");
    }

    private static void CheckDynamicModelSkylight()
    {
        foreach(byte[] curve in new[]
        {
            Enumerable.Range(0,32).Select(i=>(byte)(i*7)).ToArray(),
            Enumerable.Range(0,32).Select(i=>(byte)Math.Round(211*Math.Pow(i/31.0,2.2))).ToArray()
        })
        {
            int maximum=curve.Max();
            Require(maximum>0,"Solar curve has no usable maximum");
            foreach(int bakedLevel in new[] {0,7,16,24,31})
            foreach(int currentLevel in new[] {0,5,13,22,31})
            {
                int baked=VoxelModels.NormalizeSkylight(curve[bakedLevel],maximum);
                float rendered=baked/255f*curve[currentLevel];
                float expected=curve[bakedLevel]*(curve[currentLevel]/(float)maximum);
                Require(Math.Abs(rendered-expected)<1.01f,
                    "Normalized model skylight did not track changing outdoor brightness");
            }
        }
    }

    private static MeshData Mesh(bool topsoil = false) => new(16)
    {
        CustomInts = new CustomMeshDataPartInt(16),
        CustomShorts = topsoil ? new CustomMeshDataPartShort(32) : null
    };

    private static void Face(MeshData mesh, int axis, bool positive, int plane, int u, int v,
        int material = 0, int tint = 0, bool shaded = false)
    {
        int a = (axis + 1) % 3, b = (axis + 2) % 3;
        int first = mesh.VerticesCount;
        for (int i = 0; i < 4; i++)
        {
            bool right = i is 1 or 2, top = i >= 2;
            var p = Vector3.Zero;
            p[axis] = plane;
            p[a] = u + ((positive ? right : top) ? 1 : 0);
            p[b] = v + ((positive ? top : right) ? 1 : 0);
            mesh.AddVertexWithFlags(p.X, p.Y, p.Z, material + (right ? 0.5f : 0.25f),
                top ? 0.5f : 0.25f, shaded && i == 2 ? -256 : -1, 0);
            mesh.CustomInts.Add(tint);
            bool overlayRight = right ^ ((u + v) % 2 == 1);
            mesh.CustomShorts?.AddPackedUV((material + (overlayRight ? 2 : 1)) / 16f,
                (top ? 2 : 1) / 16f, overlayRight, top);
        }
        mesh.AddQuadIndices(first);
    }

    private static void CheckSurface(int axis, bool positive, bool topsoil, int edge)
    {
        var common = Mesh(topsoil);
        var near = Mesh(topsoil);
        var far = Mesh(topsoil);
        var original = new Dictionary<(int, int), string>();
        var materialAt = new Dictionary<(int, int), (float, int, int, int)>();
        int plane = positive ? 32 : 0;
        // An irregular hole plus a second material, tint boundary, and a strip of varying light.
        for (int v = 0; v < 32; v++)
        for (int u = 0; u < 32; u++)
        {
            if ((u >= 6 && u < 16 && v >= 3 && v < 15) || (u == 30 && v % 3 == 0)) continue;
            int first = common.VerticesCount;
            Face(common, axis, positive, plane, u, v, u / 17, v / 19, u == 3);
            original.Add((u, v), Signature(common, first));
            materialAt.Add((u, v), Material(common, first));
        }

        // Simulate near/far geometry already provided by the game or another mod.
        Face(near, axis, positive, plane, 7, 9, 3);
        Face(far, axis, positive, plane, 7, 9, 4);
        string nearPrefix = Signature(near, 0), farPrefix = Signature(far, 0);
        var result = Mesher.Simplify(common, near, far,
            topsoil ? EnumChunkRenderPass.TopSoil : EnumChunkRenderPass.Opaque, edge);
        Require(result.NearFaces > result.FarFaces && result.FarFaces > 0, "No reduction");
        Require(Signature(near, 0) == nearPrefix && Signature(far, 0) == farPrefix, "Authored LOD changed");

        int a = (axis + 1) % 3, b = (axis + 2) % 3;
        var nearCoverage = new HashSet<(int, int)>();
        var farCoverage = new HashSet<(int, int)>();
        foreach (var (mesh, shared) in new[] { (common, true), (near, false), (far, false) })
        {
            Require(TerrainBuffers.HasQuadIndices(mesh) && TerrainBuffers.Supported(mesh, topsoil), "Invalid GPU buffers");
            for (int first = shared ? 0 : 4; first < mesh.VerticesCount; first += 4)
            {
                var points = MemoryMarshal.Cast<float, Vector3>(mesh.xyz.AsSpan(first * 3, 12));
                var min = Vector3.Min(points[0], points[2]);
                var max = Vector3.Max(points[0], points[2]);
                var normal = Vector3.Cross(points[1] - points[0], points[3] - points[0]);
                Require(normal[axis] * (positive ? 1 : -1) > 0 && min[axis] == plane && max[axis] == plane, "Winding or plane changed");
                Require(max[a] - min[a] <= edge && max[b] - min[b] <= edge, "Oversized rectangle");

                for (int u = (int)min[a]; u < (int)max[a]; u++)
                for (int v = (int)min[b]; v < (int)max[b]; v++)
                {
                    if (mesh != far)
                        Require(nearCoverage.Add((u, v)) && original[(u, v)] == Signature(mesh, first), "Near face changed");
                    if (mesh != near)
                        Require(farCoverage.Add((u, v)) && Material(mesh, first) == materialAt[(u, v)], "Far face overlap, material or light changed");
                }
            }
        }
        Require(nearCoverage.SetEquals(original.Keys) && farCoverage.SetEquals(original.Keys), "Holes or missing faces");
    }

    private static (float, int, int, int) Material(MeshData mesh, int first)
    {
        int overlayMin = mesh.CustomShorts is { } second ?
            Math.Min((ushort)second.Values[first * 2], (ushort)second.Values[first * 2 + 4]) : 0;
        return (mesh.Uv[first * 2], mesh.CustomInts.Values[first],
            BitConverter.ToInt32(mesh.Rgba, (first + 2) * 4), overlayMin);
    }

    private static string Signature(MeshData mesh, int first)
    {
        static string Bytes<T>(T[] array, int vertex, int stride) where T : struct =>
            Convert.ToHexString(MemoryMarshal.AsBytes(array.AsSpan(vertex * stride, 4 * stride)));
        return Bytes(mesh.xyz, first, 3) + Bytes(mesh.Uv, first, 2) + Bytes(mesh.Rgba, first, 4) +
            Bytes(mesh.Flags, first, 1) + Bytes(mesh.CustomInts.Values, first, 1) +
            (mesh.CustomShorts is null ? "" : Bytes(mesh.CustomShorts.Values, first, 2));
    }

    private static void CheckFlatTerrain()
    {
        var original = Mesh();
        for (int v = 0; v < 32; v++)
        for (int u = 0; u < 32; u++)
            Face(original, 1, true, 20, u, v);
        var result = Mesher.Simplify(original, Mesh(), Mesh(), EnumChunkRenderPass.Opaque, 4);
        Require(result == new MeshReduction(1024, 64) && original.VerticesCount == 0, "Flat terrain reduction");
        Console.WriteLine("Uniform 32 x 32 plane, edge 4: 1024 near quads, 64 far quads.");
    }

    private static void CheckUnsupportedGeometry()
    {
        var common = Mesh();
        var far = Mesh();
        for (int i = 0; i < 32; i++) Face(common, 1, true, 1, i, 0);
        // Two faces in this cell must both stay shared. Fractional geometry and emissive
        // flags must survive common-buffer compaction even when neighbouring faces merge.
        Face(common, 1, true, 1, 15, 0);
        common.xyz[0] += 0.25f;
        common.Flags[4] = 1;
        var untouched = new[] { 0, 1, 15, 32 }.Select(i => Signature(common, i * 4)).ToArray();
        var result = Mesher.Simplify(common, Mesh(), far, EnumChunkRenderPass.Opaque, 4);
        Require(result.FarFaces > 0, "Irregular geometry disabled the whole mesh");
        var retained = Enumerable.Range(0, common.VerticesCount / 4).Select(i => Signature(common, i * 4)).ToList();
        foreach (var face in untouched) Require(retained.Remove(face), "Lost a detail face");

        var invalid = Mesh();
        for (int i = 0; i < 32; i++) Face(invalid, 1, true, 1, i, 0);
        invalid.Indices[1] = 3;
        Require(Mesher.Simplify(invalid, Mesh(), Mesh(), EnumChunkRenderPass.Opaque, 4) == default &&
            invalid.VerticesCount == 128 && invalid.Indices[1] == 3, "Unsupported index layout modified");
        Require(Mesher.Simplify(invalid, Mesh(), Mesh(), EnumChunkRenderPass.Liquid, 4) == default, "Liquid entered opaque path");
    }

    private static void CheckLightingGradient()
    {
        var common = Mesh();
        for (int v = 0; v < 4; v++)
        for (int u = 0; u < 4; u++)
        {
            int first = common.VerticesCount;
            Face(common, 1, true, 20, u, v, tint: 1 | ((160 + u) << 16) | ((80 + v) << 24));
            for (int i = 0; i < 4; i++)
                common.Rgba[(first + i) * 4] = (byte)(160 + u + v + (i is 1 or 2 ? 1 : 0) + (i >= 2 ? 1 : 0));
        }
        var far = Mesh();
        var reduction = Mesher.Simplify(common, Mesh(), far, EnumChunkRenderPass.Opaque, 4);
        Require(reduction == new MeshReduction(16, 1), "Bounded lighting variation failed to merge");
        Require(far.Rgba[0] == 160 && far.Rgba[4] == 164 && far.Rgba[8] == 168 && far.Rgba[12] == 164,
            "Outer-corner light samples were lost");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
