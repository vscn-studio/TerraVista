namespace TerraVista.Tests;

// Chunk coordinates are absolute. A player save can have its explored area
// hundreds of thousands of blocks from the coordinate origin.
internal readonly record struct OverviewArea(int X, int Z, int Width, int Depth,
    int CameraX, int CameraZ, string Scope)
{
    // A width of zero selects the complete saved footprint, including rectangular maps.
    public static OverviewArea Create(int mapX, int mapZ, int side, bool west,
        (int X, int Z)? origin = null)
    {
        int columns=mapX/32, rows=mapZ/32;
        if (columns<1 || rows<1) throw new InvalidDataException("Empty world dimensions.");
        if (side==0 && !west && origin==null)
            return new(0,0,columns,rows,columns*16,rows*16,"full");
        if (side<1 || side>columns || !west && side>rows)
            throw new InvalidDataException("The sample width exceeds the saved footprint.");
        if (origin is {} p)
        {
            if (p.X < 0 || p.Z < 0 || p.X > mapX / 32 - side || p.Z > mapZ / 32 - side)
                throw new InvalidDataException("The requested area extends outside the saved world.");
            return new(p.X, p.Z, side, side, p.X * 32 + side * 16, p.Z * 32 + side * 16, "area");
        }
        return new(west ? 0 : (columns-side)/2, west ? 0 : (rows-side)/2, side, west ? rows : side,
            columns*16, rows*16, side==columns && (west || side==rows) ? "full" : west ? "west" : "center");
    }
}
