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
                if (Contains(p,corner.Uv)) continue;
                inside = false;
                break;
            }
            if (inside) return id;
        }
        return -1;
    }

    public int Find(int page,Vector2 center,in VoxelModels.ModelVertex a,in VoxelModels.ModelVertex b,
        in VoxelModels.ModelVertex c,in VoxelModels.ModelVertex d)
    {
        var key=(page,(int)(center.X*width)/BucketSize,(int)(center.Y*height)/BucketSize);
        if(!buckets.TryGetValue(key,out var ids)) return -1;
        foreach(int id in ids)
        {
            var p=positions[id];
            if(p.ContainsUV(center.X,center.Y) && Contains(p,a.Uv) && Contains(p,b.Uv) &&
                Contains(p,c.Uv) && Contains(p,d.Uv)) return id;
        }
        return -1;
    }

    private bool Contains(TextureAtlasPosition position,Vector2 uv) =>
        uv.X>=position.x1-padX && uv.X<=position.x2+padX &&
        uv.Y>=position.y1-padY && uv.Y<=position.y2+padY;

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
