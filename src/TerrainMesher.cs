using System.Numerics;
using Vintagestory.API.Client;

namespace TerraVista;

internal readonly record struct MeshReduction(int NearFaces, int FarFaces);
internal readonly record struct MergedFace(int Source, int Width, int Height);

internal sealed class TerrainMesher
{
    private const int Size = FaceCell.Size;
    private const int MinimumArea = 3;
    // Each bit represents a unit face on one row of one directed chunk plane.
    // Only touched planes are cleared. The large owner array is reused without a full clear.
    private readonly uint[] rows = new uint[FaceCell.PlaneCount * Size];
    private readonly int[] owner = new int[FaceCell.PlaneCount * Size * Size];
    private readonly bool[] activePlane = new bool[FaceCell.PlaneCount];
    private readonly List<int> planes = [];
    private readonly List<MergedFace> rectangles = [];
    private FaceCell[] cells = [];
    private bool[] moved = [];

    public MeshReduction Simplify(MeshData common, MeshData near, MeshData far, EnumChunkRenderPass pass, int maxEdge)
    {
        int count = common.VerticesCount / 4;
        if (count < 12 || pass is not (EnumChunkRenderPass.Opaque or EnumChunkRenderPass.TopSoil)) return default;
        bool topsoil = pass == EnumChunkRenderPass.TopSoil;
        if (!TerrainBuffers.Supported(common, topsoil) || !TerrainBuffers.Supported(near, topsoil) ||
            !TerrainBuffers.Supported(far, topsoil) || !TerrainBuffers.HasQuadIndices(common)) return default;

        if (cells.Length < count)
        {
            cells = new FaceCell[count];
            moved = new bool[count];
        }
        Array.Clear(moved, 0, count);
        rectangles.Clear();
        int merged = 0;
        try
        {
            for (int face = 0; face < count; face++)
            {
                if (!FaceCell.TryRead(common, face, out cells[face])) continue;
                ref readonly var cell = ref cells[face];
                if (!activePlane[cell.Plane])
                {
                    activePlane[cell.Plane] = true;
                    planes.Add(cell.Plane);
                }

                uint bit = 1u << cell.U;
                int slot = cell.Row * Size + cell.U;
                // Multiple coplanar faces at one cell can belong to layered models.
                owner[slot] = (rows[cell.Row] & bit) == 0 ? face : -1;
                rows[cell.Row] |= bit;
            }

            foreach (int plane in planes)
                merged += MergePlane(plane, maxEdge);
        }
        finally
        {
            foreach (int plane in planes)
            {
                Array.Clear(rows, plane * Size, Size);
                activePlane[plane] = false;
            }
            planes.Clear();
        }

        // A near/far pair costs extra pool entries. Leave marginal wins in the shared mesh.
        if (merged - rectangles.Count < Math.Max(8, count / 8)) return default;

        TerrainBuffers.Reserve(near, merged);
        TerrainBuffers.Reserve(far, rectangles.Count);
        foreach (var rect in rectangles)
            TerrainBuffers.AppendRectangle(common, far, rect, cells[rect.Source], owner);

        int retained = 0;
        for (int first = 0; first < count;)
        {
            int end = first + 1;
            while (end < count && moved[end] == moved[first]) end++;
            int length = end - first;
            if (moved[first])
            {
                TerrainBuffers.AppendFaces(common, first, length, near);
            }
            else
            {
                if (retained != first) TerrainBuffers.CopyFaces(common, first, length, common, retained);
                retained += length;
            }
            first = end;
        }
        TerrainBuffers.Truncate(common, retained);
        return new MeshReduction(merged, rectangles.Count);
    }

    private int MergePlane(int plane, int maxEdge)
    {
        int merged = 0;
        int firstRow = plane * Size;
        for (int v = 0; v < Size; v++)
        {
            int row = firstRow + v;
            while (rows[row] != 0)
            {
                int u = BitOperations.TrailingZeroCount(rows[row]);
                int face = owner[row * Size + u];
                if (face < 0)
                {
                    rows[row] &= ~(1u << u);
                    continue;
                }

                int width = Math.Min(maxEdge, Size - u);
                int bestWidth = 0, bestHeight = 0;
                for (int h = 1; h <= maxEdge && v + h <= Size; h++)
                {
                    int nextRow = row + h - 1;
                    uint bits = rows[nextRow] >> u;
                    int run = 0;
                    while (run < width && ((bits >> run) & 1u) != 0)
                    {
                        int other = owner[nextRow * Size + u + run];
                        if (other < 0 || cells[other].Style != cells[face].Style) break;
                        run++;
                    }
                    width = run;
                    if (width == 0) break;
                    if (width * h > bestWidth * bestHeight)
                        (bestWidth, bestHeight) = (width, h);
                }

                int area = bestWidth * bestHeight;
                if (area < MinimumArea)
                {
                    rows[row] &= ~(1u << u);
                    continue;
                }

                uint mask = ((1u << bestWidth) - 1u) << u;
                for (int dy = 0; dy < bestHeight; dy++)
                {
                    int nextRow = row + dy;
                    rows[nextRow] &= ~mask;
                    int slot = nextRow * Size + u;
                    for (int dx = 0; dx < bestWidth; dx++) moved[owner[slot + dx]] = true;
                }
                rectangles.Add(new MergedFace(face, bestWidth, bestHeight));
                merged += area;
            }
        }
        return merged;
    }
}
