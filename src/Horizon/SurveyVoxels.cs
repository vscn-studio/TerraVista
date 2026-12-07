using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using Vintagestory.API.Common;
using static TerraVista.FarSurface;

namespace TerraVista;

// Occupied intervals retain air between terrain, branches and overhangs. Each
// horizontal cell is a vertical stack of cubic voxels at the same LOD scale.
internal sealed class SurveyVoxels
{
    internal const int MaxPayload = 8 * 1024 * 1024;
    public readonly int Step, Floor, MinY, MaxY;
    private readonly record struct RayRange(int First, int Count);
    private readonly RayRange[] rays;
    private readonly Run[] intervals;
    [ThreadStatic] private static ArrayBufferWriter<Run>? work;
    public int RayCount => rays.Length;
    public ReadOnlySpan<Run> Ray(int index) => intervals.AsSpan(rays[index].First, rays[index].Count);
    public readonly long ResidentBytes;

    private SurveyVoxels(int step, int floor, RayRange[] rays, ArrayBufferWriter<Run> buffer)
    {
        Step=step; Floor=floor; this.rays=rays;
        intervals=buffer.WrittenSpan.ToArray();
        // A completed column owns its storage. The worker can reuse its scratch
        // buffer while cached columns and mesh jobs continue reading this one.
        if (buffer.Capacity>262144) work=null;
        int low=int.MaxValue, high=int.MinValue;
        foreach (var range in rays)
        {
            if (range.Count==0) continue;
            var ray=intervals.AsSpan(range.First,range.Count);
            low=Math.Min(low,ray[0].Bottom);
            high=Math.Max(high,ray[^1].Top);
        }
        MinY=low==int.MaxValue ? floor : low;
        MaxY=high==int.MinValue ? floor : high;
        ResidentBytes=104L+rays.Length*8L+intervals.Length*8L;
    }

    private static ArrayBufferWriter<Run> Buffer()
    {
        var buffer=work??=new(256);
        buffer.ResetWrittenCount();
        return buffer;
    }

    internal static SurveyVoxels FromProfiles(int step, int floor, Run[][] profiles)
    {
        var buffer=Buffer();
        var ranges=new RayRange[profiles.Length];
        RayRange previous=default;
        for (int i=0;i<profiles.Length;i++)
        {
            profiles[i].CopyTo(buffer.GetSpan(profiles[i].Length));
            ranges[i]=previous=Commit(buffer,profiles[i].Length,previous);
        }
        return new(step,floor,ranges,buffer);
    }

    // Adjacent equal profiles share the same immutable slice, including during
    // decoding. Reading a column allocates two arrays regardless of ray count.
    private static RayRange Commit(ArrayBufferWriter<Run> buffer, int count, RayRange previous)
    {
        if (previous.Count==count && buffer.GetSpan(count)[..count]
            .SequenceEqual(buffer.WrittenSpan.Slice(previous.First,previous.Count))) return previous;
        var range=new RayRange(buffer.WrittenCount,count);
        buffer.Advance(count);
        return range;
    }

    internal bool SameAs(SurveyVoxels? other)
    {
        if (other == null || Step != other.Step || Floor != other.Floor || RayCount != other.RayCount) return false;
        for (int i = 0; i < RayCount; i++)
            if (!Ray(i).SequenceEqual(other.Ray(i))) return false;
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
        private readonly List<Run>?[] rays = new List<Run>?[WorldSurvey.Rays(step)];
        private int floor;
        public int Step=>step;

        public void Reset()
        {
            foreach (var ray in rays) ray?.Clear();
            floor=0;
        }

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
                var target = rays[z * n + x] ??= new List<Run>();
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
            var ranges = new RayRange[rays.Length];
            var buffer=Buffer();
            RayRange previous=default;
            for (int i = 0; i < ranges.Length; i++)
            {
                var source=rays[i];
                if (source==null) continue;
                int first=0,last=source.Count-1;
                while (first<=last && source[first].Bottom>=maximum) first++;
                while (last>=first && source[last].Top<=low) last--;
                int length=last-first+1;
                var runs=buffer.GetSpan(length);
                for (int j=0;j<length;j++)
                {
                    var run=source[last-j];
                    runs[j]=new(Math.Max(low,run.Bottom),Math.Min(maximum,run.Top),run.Material);
                }
                ranges[i]=previous=Commit(buffer,length,previous);
            }
            return new(step, low, ranges, buffer);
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
                foreach (var run in Ray(z * n + x))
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
        var ranges=new RayRange[1024];
        var profiles=new Dictionary<(int Start,int Count),RayRange>();
        var buffer=Buffer();
        RayRange previous=default;
        for (int i=0;i<ranges.Length;i++)
        {
            var ray=FarMesher.ReadRay(surface,i&31,i>>5,1,null);
            var key=(ray.Cell.First,ray.Cell.Count);
            if (!profiles.TryGetValue(key,out var range))
            {
                var source=ray.Runs;
                var runs=buffer.GetSpan(source.Length);
                int count=0;
                foreach (var run in source)
                    if (priority.IsEmpty || (uint)run.Material<priority.Length && priority[run.Material]>0) runs[count++]=run;
                range=previous=Commit(buffer,count,previous);
                profiles.Add(key,range);
            }
            ranges[i]=range;
        }
        return new(1,surface.Floor,ranges,buffer);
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
    private sealed class VoxelReader(byte[] compressed) : IDisposable
    {
        private readonly BrotliStream stream=new(new MemoryStream(compressed,false),CompressionMode.Decompress);
        private readonly byte[] buffer=ArrayPool<byte>.Shared.Rent(16384);
        private int position,length;

        private ReadOnlySpan<byte> Read(int count)
        {
            if (length-position<count)
            {
                int remaining=length-position;
                buffer.AsSpan(position,remaining).CopyTo(buffer);
                position=0;
                length=remaining;
                while (length<count)
                {
                    int read=stream.Read(buffer.AsSpan(length));
                    if (read==0) throw new EndOfStreamException();
                    length+=read;
                }
            }
            var value=buffer.AsSpan(position,count);
            position+=count;
            return value;
        }

        public byte ReadByte()=>Read(1)[0];
        public ushort ReadUInt16()=>BinaryPrimitives.ReadUInt16LittleEndian(Read(2));
        public int ReadInt32()=>BinaryPrimitives.ReadInt32LittleEndian(Read(4));
        public bool End=>position==length && stream.ReadByte()==-1;

        public void Dispose()
        {
            try { stream.Dispose(); }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
    }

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
                if (column.Step != step || column.RayCount != WorldSurvey.Rays(step))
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
        using var reader = new VoxelReader(bytes);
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
        if (!reader.End) throw new InvalidDataException("Trailing survey voxel data.");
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
        using var reader = new VoxelReader(bytes);
        if (reader.ReadByte() != 1 || reader.ReadByte() != step)
            throw new InvalidDataException("Unknown cached survey column format.");
        int total = 0;
        var column = ReadColumn(reader, step, ushort.MaxValue, 16777216, ref total);
        if (!reader.End) throw new InvalidDataException("Trailing survey column data.");
        return column;
    }

    // An unchanged server reply already owns its decoded column. Compare the
    // stored stream directly so merging it doesn't allocate a second copy.
    internal static bool MatchesColumn(byte[] bytes, SurveyVoxels column)
    {
        if (bytes.Length>MaxPayload) return false;
        try
        {
            using var reader=new VoxelReader(bytes);
            if (reader.ReadByte()!=1 || reader.ReadByte()!=column.Step || reader.ReadUInt16()!=column.Floor) return false;
            for (int i=0;i<column.RayCount;i++)
            {
                var ray=column.Ray(i);
                if (reader.ReadUInt16()!=ray.Length) return false;
                foreach (var run in ray)
                    if (reader.ReadUInt16()!=run.Bottom || reader.ReadUInt16()!=run.Top || reader.ReadInt32()!=run.Material) return false;
            }
            return reader.End;
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { return false; }
    }

    private static void WriteColumn(BinaryWriter writer, SurveyVoxels column)
    {
        writer.Write(checked((ushort)column.Floor));
        for (int i=0;i<column.RayCount;i++)
        {
            var ray=column.Ray(i);
            writer.Write(checked((ushort)ray.Length));
            foreach (var run in ray)
            {
                writer.Write((ushort)run.Bottom);
                writer.Write((ushort)run.Top);
                writer.Write(run.Material);
            }
        }
    }

    private static SurveyVoxels ReadColumn(VoxelReader reader, int step, int height, int materials, ref int total)
    {
        int floor = reader.ReadUInt16();
        if (floor > height) throw new InvalidDataException("Invalid survey voxel floor.");
        var ranges = new RayRange[WorldSurvey.Rays(step)];
        var buffer=Buffer();
        RayRange previousRange=default;
        for (int r = 0; r < ranges.Length; r++)
        {
            int length = reader.ReadUInt16();
            total += length;
            if (length > height / step + 1 || total > 8 * 1024 * 1024)
                throw new InvalidDataException("Too many survey voxel intervals.");
            var runs=buffer.GetSpan(length);
            int previous = floor;
            for (int j = 0; j < length; j++)
            {
                int bottom = reader.ReadUInt16(), top = reader.ReadUInt16(), id = reader.ReadInt32();
                if (bottom < previous || top <= bottom || top > height || id <= 0 || id >= materials)
                    throw new InvalidDataException("Invalid survey voxel interval.");
                runs[j]=new(bottom,top,id);
                previous = top;
            }
            ranges[r]=previousRange=Commit(buffer,length,previousRange);
        }
        return new(step, floor, ranges, buffer);
    }
}
