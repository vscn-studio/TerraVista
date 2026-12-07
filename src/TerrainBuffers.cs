using System.Runtime.InteropServices;
using Vintagestory.API.Client;

namespace TerraVista;

internal static class TerrainBuffers
{
    public static bool Supported(MeshData mesh, bool topsoil)
    {
        int n = mesh.VerticesCount;
        return mesh.mode == EnumDrawMode.Triangles && n % 4 == 0 && mesh.IndicesCount == n / 4 * 6 &&
            mesh.xyz?.Length >= 3 * n && mesh.Uv?.Length >= 2 * n && mesh.Rgba?.Length >= 4 * n &&
            mesh.Flags?.Length >= n && mesh.Indices?.Length >= mesh.IndicesCount &&
            mesh.CustomInts?.Count == n && mesh.CustomInts.Values?.Length >= n &&
            (topsoil ? mesh.CustomShorts?.Count == n * 2 && mesh.CustomShorts.Values?.Length >= n * 2
                     : mesh.CustomShorts is null) &&
            mesh.CustomFloats is null && mesh.CustomBytes is null && mesh.Normals is null &&
            mesh.XyzFacesCount == 0 && mesh.TextureIndicesCount == 0 && mesh.ColorMapIdsCount == 0 &&
            mesh.RenderPassCount == 0;
    }

    public static bool HasQuadIndices(MeshData mesh)
    {
        var indices = mesh.Indices;
        for (int i = 0, v = 0; i < mesh.IndicesCount; i += 6, v += 4)
        {
            if (indices[i] != v || indices[i + 1] != v + 1 || indices[i + 2] != v + 2 ||
                indices[i + 3] != v || indices[i + 4] != v + 2 || indices[i + 5] != v + 3) return false;
        }
        return true;
    }

    // Reserve all destination streams before modifying any counts. These native staging
    // pools are reused by the game for subsequent chunks and include existing authored LODs.
    public static void Reserve(MeshData mesh, int faces)
    {
        int vertices = mesh.VerticesCount + faces * 4;
        if (vertices > mesh.VerticesMax)
        {
            int capacity = Math.Max(vertices, mesh.VerticesMax * 2);
            Array.Resize(ref mesh.xyz, capacity * 3);
            Array.Resize(ref mesh.Uv, capacity * 2);
            Array.Resize(ref mesh.Rgba, capacity * 4);
            Array.Resize(ref mesh.Flags, capacity);
            mesh.VerticesMax = capacity;
        }
        int indices = mesh.IndicesCount + faces * 6;
        if (indices > mesh.IndicesMax) mesh.GrowIndexBuffer(faces * 6);
        if (mesh.CustomInts.Values.Length < vertices)
            mesh.CustomInts.GrowBuffer(vertices - mesh.CustomInts.Values.Length);
        if (mesh.CustomShorts is { } overlay && overlay.Values.Length < vertices * 2)
            overlay.GrowBuffer(vertices * 2 - overlay.Values.Length);
    }

    public static void CopyFaces(MeshData src, int first, int count, MeshData dst, int destFace)
    {
        Copy(src.xyz, first, count, dst.xyz, destFace, 12);
        Copy(src.Uv, first, count, dst.Uv, destFace, 8);
        Copy(src.Rgba, first, count, dst.Rgba, destFace, 16);
        Copy(src.Flags, first, count, dst.Flags, destFace, 4);
        Copy(src.CustomInts.Values, first, count, dst.CustomInts.Values, destFace, 4);
        if (src.CustomShorts is { } overlay)
            Copy(overlay.Values, first, count, dst.CustomShorts.Values, destFace, 8);
    }

    private static void Copy<T>(T[] src, int first, int count, T[] dst, int destFace, int stride) =>
        src.AsSpan(first * stride, count * stride).CopyTo(dst.AsSpan(destFace * stride));

    public static void AppendFaces(MeshData src, int first, int count, MeshData dst)
    {
        int vertex = dst.VerticesCount;
        CopyFaces(src, first, count, dst, vertex / 4);
        for (int i = 0; i < count; i++) dst.AddQuadIndices(vertex + i * 4);
        dst.VerticesCount += count * 4;
        dst.CustomInts.Count += count * 4;
        if (dst.CustomShorts is { } overlay) overlay.Count += count * 8;
    }

    public static void AppendRectangle(MeshData src, MeshData dst, MergedFace rect, FaceCell cell, int[] owner)
    {
        int first = dst.VerticesCount;
        AppendFaces(src, rect.Source, 1, dst);
        int normalAxis = cell.Plane / (FaceCell.Size + 1) / 2;
        int u = (normalAxis + 1) % 3, v = (normalAxis + 2) % 3;
        var srcLight = MemoryMarshal.Cast<byte, uint>(src.Rgba);
        var dstLight = MemoryMarshal.Cast<byte, uint>(dst.Rgba.AsSpan());
        int middle = owner[(cell.Row + rect.Height / 2) * FaceCell.Size + cell.U + rect.Width / 2];
        int tint = src.CustomInts.Values[middle * 4];
        for (int corner = 0; corner < 4; corner++)
        {
            int i = (first + corner) * 3;
            int du = dst.xyz[i + u] > cell.U ? rect.Width - 1 : 0;
            int dv = dst.xyz[i + v] > cell.V ? rect.Height - 1 : 0;
            dst.xyz[i + u] += du;
            dst.xyz[i + v] += dv;
            int outer = owner[(cell.Row + dv) * FaceCell.Size + cell.U + du];
            dstLight[first + corner] = srcLight[outer * 4 + corner];
            // The SSBO renderer stores one colormap per face.
            dst.CustomInts.Values[first + corner] = tint;
        }
    }

    // The shared mesh's prefix already has canonical indices for the compacted vertices.
    public static void Truncate(MeshData mesh, int faces)
    {
        mesh.VerticesCount = faces * 4;
        mesh.IndicesCount = faces * 6;
        mesh.CustomInts.Count = faces * 4;
        if (mesh.CustomShorts is { } overlay) overlay.Count = faces * 8;
    }
}
