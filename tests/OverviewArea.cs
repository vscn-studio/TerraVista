namespace TerraVista.Tests;

// Chunk coordinates are absolute. A player save can have its explored area
// hundreds of thousands of blocks from the coordinate origin.
internal readonly record struct OverviewArea(int X, int Z, int Width, int Depth,
    int CameraX, int CameraZ, string Scope)
{
    public const int BenchmarkSize = 25000;
    public const int BenchmarkColumns = BenchmarkSize / 32;

    public static OverviewArea Create(int mapX, int mapZ, int side, bool west,
        (int X, int Z)? origin = null)
    {
        if (side is < 9 or > BenchmarkColumns || side % 2 == 0)
            throw new InvalidDataException("Choose an odd sample width from 9 through 781 columns.");
        if (origin is {} p)
        {
            if (p.X < 0 || p.Z < 0 || p.X > mapX / 32 - side || p.Z > mapZ / 32 - side)
                throw new InvalidDataException("The requested area extends outside the saved world.");
            return new(p.X, p.Z, side, side, p.X * 32 + side * 16, p.Z * 32 + side * 16, "area");
        }
        if (mapX != BenchmarkSize || mapZ != BenchmarkSize)
            throw new InvalidDataException($"The full benchmark requires 25000 x 25000 blocks. This save has {mapX} x {mapZ}.");
        int first = (BenchmarkColumns - side) / 2, center = BenchmarkColumns * 16;
        return new(west ? 0 : first, west ? 0 : first, side, west ? BenchmarkColumns : side,
            center, center, side == BenchmarkColumns ? "full" : west ? "west" : "center");
    }
}
