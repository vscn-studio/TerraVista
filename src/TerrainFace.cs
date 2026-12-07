using System.Numerics;
using System.Runtime.InteropServices;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace TerraVista;

internal readonly record struct FaceStyle(int Orientation, int Flags, int Tint, uint Light,
    Vector4 UvDiagonal, uint OverlayMin, uint OverlayMax);

internal readonly record struct FaceCell(int Plane, int U, int V, FaceStyle Style)
{
    public const int Size = GlobalConstants.ChunkSize;
    public const int PlaneCount = 6 * (Size + 1);
    public int Row => Plane * Size + V;

    public static bool TryRead(MeshData mesh, int face, out FaceCell cell)
    {
        cell = default;
        int first = face * 4;
        int flags = mesh.Flags[first];
        if ((flags & ~VertexFlags.NormalBitMask) != 0) return false;

        var lights = MemoryMarshal.Cast<byte, uint>(mesh.Rgba.AsSpan(first * 4, 16));
        int tint = TintBucket(mesh.CustomInts.Values[first]);
        uint light = lights[0] & 0xf0f0f0f0u;
        for (int i = 1; i < 4; i++)
        {
            if (mesh.Flags[first + i] != flags || TintBucket(mesh.CustomInts.Values[first + i]) != tint ||
                (lights[i] & 0xf0f0f0f0u) != light) return false;
        }

        var corners = MemoryMarshal.Cast<float, Vector3>(mesh.xyz.AsSpan(first * 3, 12));
        var start = corners[0];
        if (!(start.X >= 0 && start.X <= Size && start.X == (int)start.X &&
              start.Y >= 0 && start.Y <= Size && start.Y == (int)start.Y &&
              start.Z >= 0 && start.Z <= Size && start.Z == (int)start.Z)) return false;

        var a = corners[1] - start;
        var b = corners[3] - start;
        int dirA = UnitDirection(a), dirB = UnitDirection(b);
        int axisA = Math.Abs(dirA) - 1, axisB = Math.Abs(dirB) - 1;
        if (dirA == 0 || dirB == 0 || axisA == axisB || corners[2] != start + a + b) return false;

        int normalAxis = 3 - axisA - axisB;
        int uAxis = (normalAxis + 1) % 3, vAxis = (normalAxis + 2) % 3;
        bool positive = (axisA == uAxis) == ((dirA > 0) == (dirB > 0));
        int plane = (2 * normalAxis + (positive ? 1 : 0)) * (Size + 1) + (int)start[normalAxis];
        var min = Vector3.Min(start, corners[2]);
        int u = (int)min[uAxis], v = (int)min[vAxis];
        if ((uint)u >= Size || (uint)v >= Size) return false;

        var uv = MemoryMarshal.Cast<float, Vector2>(mesh.Uv.AsSpan(first * 2, 8));
        bool firstEdgeAlongU = uv[0].Y == uv[1].Y && uv[0].X == uv[3].X;
        if ((!firstEdgeAlongU && !(uv[0].X == uv[1].X && uv[0].Y == uv[3].Y)) ||
            uv[2].X != (firstEdgeAlongU ? uv[1].X : uv[3].X) ||
            uv[2].Y != (firstEdgeAlongU ? uv[3].Y : uv[1].Y) ||
            uv[0].X == uv[2].X || uv[0].Y == uv[2].Y) return false;

        uint overlayMin = 0, overlayMax = 0;
        if (mesh.CustomShorts is { } overlay)
        {
            // Topsoil mirrors the grass tile per block. Keep the tile identity (including
            // snow and coverage) while allowing mirrored versions of that tile to coalesce.
            var packed = MemoryMarshal.Cast<short, ushort>(overlay.Values.AsSpan(first * 2, 8));
            int lowU = Math.Min(packed[0], packed[4]), highU = Math.Max(packed[0], packed[4]);
            int lowV = Math.Min(packed[1], packed[5]), highV = Math.Max(packed[1], packed[5]);
            bool edgeAlongU = packed[1] == packed[3] && packed[0] == packed[6];
            if ((!edgeAlongU && !(packed[0] == packed[2] && packed[1] == packed[7])) ||
                packed[4] != (edgeAlongU ? packed[2] : packed[6]) ||
                packed[5] != (edgeAlongU ? packed[7] : packed[3])) return false;
            overlayMin = (uint)lowU | ((uint)lowV << 16);
            overlayMax = (uint)highU | ((uint)highV << 16);
        }

        int orientation = ((dirA + 3) * 7 + dirB + 3) * 2 + (firstEdgeAlongU ? 1 : 0);
        var style = new FaceStyle(orientation, flags, tint, light,
            new Vector4(uv[0].X, uv[0].Y, uv[2].X, uv[2].Y), overlayMin, overlayMax);
        cell = new FaceCell(plane, u, v, style);
        return true;
    }

    // The low 16 bits carry the map identities, frost and variant flags. The high
    // bytes are temperature and rainfall samples, ignored for completely untinted faces.
    private static int TintBucket(int packed) => (packed & 0xffff) == 0 ? 0 : packed & unchecked((int)0xf8f8ffff);

    private static int UnitDirection(Vector3 edge)
    {
        if (edge.X is 1 or -1 && edge.Y == 0 && edge.Z == 0) return (int)edge.X;
        if (edge.Y is 1 or -1 && edge.X == 0 && edge.Z == 0) return 2 * (int)edge.Y;
        if (edge.Z is 1 or -1 && edge.X == 0 && edge.Y == 0) return 3 * (int)edge.Z;
        return 0;
    }
}
