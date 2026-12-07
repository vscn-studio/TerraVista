using System.Buffers;
using System.IO.Compression;
using Vintagestory.API.Common;
using static TerraVista.FarSurface;

namespace TerraVista;

// Occupied intervals retain air between terrain, branches and overhangs. Each
// horizontal cell is a vertical stack of cubic voxels at the same LOD scale.
internal sealed class SurveyVoxels(int step, int floor, Run[][] rays)
{
    internal const int MaxPayload = 8 * 1024 * 1024;
    public readonly int Step = step, Floor = floor;
    public readonly Run[][] Rays = rays;
    public readonly int MinY = rays.Where(r => r.Length > 0).Select(r => r[0].Bottom).DefaultIfEmpty(floor).Min();
    public readonly int MaxY = rays.Where(r => r.Length > 0).Select(r => r[^1].Top).DefaultIfEmpty(floor).Max();
    public readonly long ResidentBytes = 48L + rays.Length * 8L + rays.Sum(r => 24L + r.Length * 8L);
    internal bool SameAs(SurveyVoxels? other)
    {
        if (other == null || Step != other.Step || Floor != other.Floor || Rays.Length != other.Rays.Length) return false;
        for (int i = 0; i < Rays.Length; i++)
            if (!Rays[i].AsSpan().SequenceEqual(other.Rays[i])) return false;
        return true;
    }

    internal static byte[] Priorities(IList<Block> blocks)
    {
        var visible = WorldSurvey.VisibleBlocks(blocks);
        return blocks.Select((b, i) => !visible[i] ? (byte)0 : b.SideOpaque.All ? (byte)3 :
            b.BlockMaterial == EnumBlockMaterial.Leaves ? (byte)2 : (byte)1).ToArray();
    }

    internal static byte[] Priorities(VoxelModels models, int count)
    {
        var result = new byte[count];
        for (int i = 1; i < count; i++)
        {
            var b = models.Info(i);
            result[i] = b.Hidden ? (byte)0 : b.Occludes ? (byte)3 : b.Leaves ? (byte)2 : (byte)1;
        }
        return result;
    }

    // Eight measured children choose a measured non-air material. Position is
    // the stable tie-breaker, with the upper children visited last.
    internal static void Reduce(Span<int> cells, int width, ReadOnlySpan<byte> priority)
    {
        int n = width / 2;
        for (int y = 0; y < n; y++)
        for (int z = 0; z < n; z++)
        for (int x = 0; x < n; x++)
        {
            int id = 0, best = 0;
            for (int dy = 0; dy < 2; dy++)
            for (int dz = 0; dz < 2; dz++)
            for (int dx = 0; dx < 2; dx++)
            {
                int child = cells[((y * 2 + dy) * width + z * 2 + dz) * width + x * 2 + dx];
                int weight = (uint)child < priority.Length ? priority[child] : 0;
                if (weight == 0 || weight < best) continue;
                best = weight;
                id = child;
            }
            cells[(y * n + z) * n + x] = id;
        }
    }

    // Visit the same octants as Reduce in reverse order. Once an opaque child
    // wins, earlier children cannot change either its priority or tie-break.
    internal static int SampleCube(System.Func<int, int, int, int> read, int x, int y, int z, int size, ReadOnlySpan<byte> priority)
    {
        if (size == 1)
        {
            int id = read(x, y, z);
            return (uint)id < priority.Length && priority[id] > 0 ? id : 0;
        }
        int half = size / 2, chosen = 0, weight = 0;
        for (int dy = 1; dy >= 0; dy--)
        for (int dz = 1; dz >= 0; dz--)
        for (int dx = 1; dx >= 0; dx--)
        {
            int id = SampleCube(read, x + dx * half, y + dy * half, z + dz * half, half, priority);
            int next = (uint)id < priority.Length ? priority[id] : 0;
            if (next <= weight) continue;
            chosen = id;
            weight = next;
            if (weight == 3) return chosen;
        }
        return chosen;
    }

    internal sealed class Builder(int step)
    {
        private readonly List<Run>[] rays = Enumerable.Range(0, WorldSurvey.Rays(step)).Select(_ => new List<Run>()).ToArray();
        private int floor;

        // Sections arrive from the sky down. Adjacent equal material intervals
        // merge across section boundaries without filling intervening air.
        public void Add(int cy, ReadOnlySpan<int> cells)
        {
            int n = 32 / step;
            floor = cy * 32;
            for (int z = 0; z < n; z++)
            for (int x = 0; x < n; x++)
            for (int y = n - 1; y >= 0; y--)
            {
                int id = cells[(y * n + z) * n + x];
                if (id <= 0) continue;
                var target = rays[z * n + x];
                int bottom = cy * 32 + y * step, top = bottom + step;
                if (target.Count > 0 && target[^1].Material == id && target[^1].Bottom == top)
                    target[^1] = new(bottom, target[^1].Top, id);
                else target.Add(new(bottom, top, id));
            }
        }

        public void Air(int cy) => floor = cy * 32;
        public SurveyVoxels Finish(int? minimum = null, int maximum = ushort.MaxValue)
        {
            int low = minimum ?? floor;
            var values = new Run[rays.Length][];
            for (int i = 0; i < values.Length; i++)
            {
                rays[i].Reverse();
                if (low > floor)
                {
                    rays[i].RemoveAll(r => r.Top <= low);
                    if (rays[i].Count > 0 && rays[i][0].Bottom < low)
                        rays[i][0] = new(low, rays[i][0].Top, rays[i][0].Material);
                }
                rays[i].RemoveAll(r => r.Bottom >= maximum);
                if (rays[i].Count > 0 && rays[i][^1].Top > maximum)
                    rays[i][^1] = new(rays[i][^1].Bottom, maximum, rays[i][^1].Material);
                values[i] = rays[i].ToArray();
            }
            return new(step, low, values);
        }
    }

    public SurveyVoxels Coarsen(int target, ReadOnlySpan<byte> priority)
    {
        if (target <= Step) return this;
        int bottom = Floor & -32, top = (MaxY + 31) & -32;
        var builder = new Builder(target);
        var cells = ArrayPool<int>.Shared.Rent(32768);
        try
        {
            int n = 32 / Step;
            for (int cy = top / 32 - 1; cy >= bottom / 32; cy--)
            {
                var data = cells.AsSpan(0, n * n * n);
                data.Clear();
                for (int z = 0; z < n; z++)
                for (int x = 0; x < n; x++)
                foreach (var run in Rays[z * n + x])
                {
                    int first = Math.Max(0, (run.Bottom - cy * 32) / Step);
                    int last = Math.Min(n, (run.Top - cy * 32 + Step - 1) / Step);
                    for (int y = first; y < last; y++) data[(y * n + z) * n + x] = run.Material;
                }
                for (int s = Step; s < target; s *= 2) Reduce(data, 32 / s, priority);
                builder.Add(cy, data);
            }
            return builder.Finish(Floor);
        }
        finally { ArrayPool<int>.Shared.Return(cells); }
    }

    internal static SurveyVoxels FromMeasured(FarSurface surface, ReadOnlySpan<byte> priority)
    {
        var rays=new Run[1024][];
        var profiles=new Dictionary<(int Start,int Count),Run[]>();
        for (int i=0;i<rays.Length;i++)
        {
            var ray=FarMesher.ReadRay(surface,i&31,i>>5,1,null);
            var key=(ray.Cell.First,ray.Cell.Count);
            if (!profiles.TryGetValue(key,out var runs))
            {
                var source=ray.Runs;
                int count=0;
                foreach (var run in source)
                    if (priority.IsEmpty || (uint)run.Material<priority.Length && priority[run.Material]>0) count++;
                runs=new Run[count];
                int at=0;
                foreach (var run in source)
                    if (priority.IsEmpty || (uint)run.Material<priority.Length && priority[run.Material]>0) runs[at++]=run;
                profiles.Add(key,runs);
            }
            rays[i]=runs;
        }
        return new(1,surface.Floor,rays);
    }

    internal static SurveyVoxels? FromSurface(SurfaceColumn? column, int step, ReadOnlySpan<byte> priority)
    {
        if (column == null || column.Volume == null && column.FarVoxels == null) return null;
        if (priority.IsEmpty)
        {
            int maximum = column.Volume?.Sections.SelectMany(s => s.Palette).Max() ??
                Enumerable.Range(0, 1024).SelectMany(i => FarMesher.ReadRay(column.FarVoxels, i & 31, i >> 5, 1, null).Runs.ToArray())
                    .Select(r => r.Material).DefaultIfEmpty(0).Max();
            var fallback = new byte[maximum + 1];
            fallback.AsSpan(1).Fill(3);
            priority = fallback;
        }
        if (step<=2 && column.Volume==null && column.FarVoxels is {AllProfilesMeasured:true} measured)
            return FromMeasured(measured,priority).Coarsen(step,priority);
        int bottom = column.Volume?.Bottom ?? column.FarVoxels!.Floor;
        int top = column.Volume?.Top ?? Enumerable.Range(0, 1024)
            .Select(i => Math.Max(column.Sample(i & 31, i >> 5).Height, column.CoverAt(i & 31, i >> 5).Height))
            .Select(y => (int)Math.Ceiling(y)).DefaultIfEmpty(bottom).Max();
        if (bottom < 0) return null;
        var builder = new Builder(step);
        var cells = ArrayPool<int>.Shared.Rent(32768);
        try
        {
            int Read(int x, int y, int z)
            {
                if (column.Volume is {} volume) return volume.Get(x, y, z);
                foreach (var run in FarMesher.ReadRay(column.FarVoxels, x, z, 1, null).Runs)
                {
                    if (run.Bottom > y) break;
                    if (run.Top > y) return run.Material;
                }
                return 0;
            }
            System.Func<int, int, int, int> read = Read;
            int n = 32 / step;
            for (int cy = (top + 31) / 32 - 1; cy >= bottom / 32; cy--)
            {
                var data = cells.AsSpan(0, n * n * n);
                for (int y = 0; y < n; y++)
                for (int z = 0; z < n; z++)
                for (int x = 0; x < n; x++)
                    data[(y * n + z) * n + x] = SampleCube(read, x * step, cy * 32 + y * step, z * step, step, priority);
                builder.Add(cy, data);
            }
            return builder.Finish(bottom);
        }
        finally { ArrayPool<int>.Shared.Return(cells); }
    }

    // The versioned page is bounded before allocating ray arrays. Compression
    // and decoding run on terrain workers, outside rendering and packet handlers.
    internal static byte[] Encode(SurveyVoxels?[] columns, int step)
    {
        if (step is not (1 or 2 or 4 or 8 or 16) || columns.Length != WorldSurvey.Count)
            throw new InvalidDataException("Invalid survey voxel page dimensions.");
        using var bytes = new MemoryStream();
        using (var zip = new BrotliStream(bytes, CompressionLevel.Fastest, true))
        using (var writer = new BinaryWriter(new BufferedStream(zip, 16384)))
        {
            writer.Write((byte)1);
            writer.Write((byte)step);
            writer.Write((ushort)columns.Count(c => c != null));
            for (int i = 0; i < columns.Length; i++)
            {
                if (columns[i] is not { } column) continue;
                if (column.Step != step || column.Rays.Length != WorldSurvey.Rays(step))
                    throw new InvalidDataException("Mismatched survey voxel resolution.");
                writer.Write((ushort)i);
                WriteColumn(writer, column);
            }
        }
        if (bytes.Length > MaxPayload) throw new InvalidDataException("Survey voxel page exceeds the transfer limit.");
        return bytes.ToArray();
    }

    internal static SurveyVoxels?[] Decode(byte[] bytes, int step, int height = ushort.MaxValue, int materials = 16777216)
    {
        if (step is not (1 or 2 or 4 or 8 or 16) || bytes.Length > MaxPayload)
            throw new InvalidDataException("Invalid survey voxel page dimensions.");
        using var input = new MemoryStream(bytes, false);
        using var zip = new BrotliStream(input, CompressionMode.Decompress);
        using var buffer = new BufferedStream(zip, 16384);
        using var reader = new BinaryReader(buffer);
        if (reader.ReadByte() != 1 || reader.ReadByte() != step) throw new InvalidDataException("Unknown survey voxel format.");
        int count = reader.ReadUInt16(), total = 0;
        if (count > WorldSurvey.Count) throw new InvalidDataException("Too many survey columns.");
        var columns = new SurveyVoxels?[WorldSurvey.Count];
        for (int i = 0; i < count; i++)
        {
            int index = reader.ReadUInt16();
            if (index >= columns.Length || columns[index] != null)
                throw new InvalidDataException("Invalid survey voxel column.");
            columns[index] = ReadColumn(reader, step, height, materials, ref total);
        }
        if (buffer.ReadByte() != -1) throw new InvalidDataException("Trailing survey voxel data.");
        return columns;
    }

    // Disk writes cover only changed columns. A dense page can therefore grow
    // independently of the size limit applied to an individual network reply.
    internal static byte[] EncodeColumn(SurveyVoxels column)
    {
        using var bytes = new MemoryStream();
        using (var zip = new BrotliStream(bytes, CompressionLevel.Fastest, true))
        using (var writer = new BinaryWriter(new BufferedStream(zip, 16384)))
        {
            writer.Write((byte)1);
            writer.Write((byte)column.Step);
            WriteColumn(writer, column);
        }
        return bytes.ToArray();
    }

    internal static SurveyVoxels DecodeColumn(byte[] bytes, int step)
    {
        if (step is not (1 or 2 or 4 or 8 or 16) || bytes.Length > MaxPayload)
            throw new InvalidDataException("Invalid cached survey column dimensions.");
        using var input = new MemoryStream(bytes, false);
        using var zip = new BrotliStream(input, CompressionMode.Decompress);
        using var buffer = new BufferedStream(zip, 16384);
        using var reader = new BinaryReader(buffer);
        if (reader.ReadByte() != 1 || reader.ReadByte() != step)
            throw new InvalidDataException("Unknown cached survey column format.");
        int total = 0;
        var column = ReadColumn(reader, step, ushort.MaxValue, 16777216, ref total);
        if (buffer.ReadByte() != -1) throw new InvalidDataException("Trailing survey column data.");
        return column;
    }

    private static void WriteColumn(BinaryWriter writer, SurveyVoxels column)
    {
        writer.Write(checked((ushort)column.Floor));
        foreach (var ray in column.Rays)
        {
            writer.Write(checked((ushort)ray.Length));
            foreach (var run in ray)
            {
                writer.Write((ushort)run.Bottom);
                writer.Write((ushort)run.Top);
                writer.Write(run.Material);
            }
        }
    }

    private static SurveyVoxels ReadColumn(BinaryReader reader, int step, int height, int materials, ref int total)
    {
        int floor = reader.ReadUInt16();
        if (floor > height) throw new InvalidDataException("Invalid survey voxel floor.");
        var rays = new Run[WorldSurvey.Rays(step)][];
        for (int r = 0; r < rays.Length; r++)
        {
            int length = reader.ReadUInt16();
            total += length;
            if (length > height / step + 1 || total > 8 * 1024 * 1024)
                throw new InvalidDataException("Too many survey voxel intervals.");
            var runs = rays[r] = new Run[length];
            int previous = floor;
            for (int j = 0; j < length; j++)
            {
                int bottom = reader.ReadUInt16(), top = reader.ReadUInt16(), id = reader.ReadInt32();
                if (bottom < previous || top <= bottom || top > height || id <= 0 || id >= materials)
                    throw new InvalidDataException("Invalid survey voxel interval.");
                runs[j] = new(bottom, top, id);
                previous = top;
            }
        }
        return new(step, floor, rays);
    }
}
