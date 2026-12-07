using System.Numerics;
using Vintagestory.API.Client;

namespace TerraVista;

// Authored meshes contain atlas UVs, including UVs for alternate textures.
// Resolve their actual sprite once when baking a face, before it is instanced.
internal sealed class ModelSpriteIndex
{
    private const int BucketSize = 32;
    internal const int Limit = 65536;
    private readonly Dictionary<(int Page, int X, int Y), List<int>> buckets = [];
    private readonly TextureAtlasPosition[] positions;
    private readonly int width, height;
    private readonly float padX, padY;

    public ModelSpriteIndex(IBlockTextureAtlasAPI atlas)
    {
        positions = atlas.Positions;
        width = atlas.Size.Width;
        height = atlas.Size.Height;
        padX = atlas.SubPixelPaddingX;
        padY = atlas.SubPixelPaddingY;
        for (int id = 1; id < Math.Min(positions.Length, Limit); id++)
        {
            if (positions[id] is not {} p || p.atlasNumber >= 8) continue;
            int x0 = (int)MathF.Round((p.x1 - padX) * width);
            int x1 = (int)MathF.Round((p.x2 + padX) * width);
            int y0 = (int)MathF.Round((p.y1 - padY) * height);
            int y1 = (int)MathF.Round((p.y2 + padY) * height);
            for (int y = y0 / BucketSize; y <= (y1 - 1) / BucketSize; y++)
            for (int x = x0 / BucketSize; x <= (x1 - 1) / BucketSize; x++)
            {
                var key = ((int)p.atlasNumber, x, y);
                if (!buckets.TryGetValue(key, out var ids)) buckets.Add(key, ids = []);
                ids.Add(id);
            }
        }
    }

    public int Find(int page, Vector2 center, VoxelModels.ModelVertex[] corners)
    {
        var key = (page, (int)(center.X * width) / BucketSize, (int)(center.Y * height) / BucketSize);
        if (!buckets.TryGetValue(key, out var ids)) return -1;
        foreach (int id in ids)
        {
            var p = positions[id];
            if (!p.ContainsUV(center.X, center.Y)) continue;
            bool inside = true;
            foreach (var corner in corners)
            {
                var uv = corner.Uv;
                if (uv.X >= p.x1 - padX && uv.X <= p.x2 + padX && uv.Y >= p.y1 - padY && uv.Y <= p.y2 + padY) continue;
                inside = false;
                break;
            }
            if (inside) return id;
        }
        return -1;
    }

    // Keep 23 fractional UV bits (less than 0.002 texel error on a 16K
    // atlas). The sign and exponent carry one byte of sprite ID per axis.
    // Every encoding is a finite normal float on both mesh upload paths.
    internal static float Pack(float uv, int idByte)
    {
        int mantissa = (int)MathF.Round(Math.Clamp(uv, 0, 1) * 8388607f);
        int bits = mantissa | (((idByte & 127) + 64) << 23) | ((idByte & 128) << 24);
        return BitConverter.Int32BitsToSingle(bits);
    }
}
