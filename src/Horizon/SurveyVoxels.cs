using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using Vintagestory.API.Common;
using static TerraVista.FarSurface;

namespace TerraVista;

// Occupied intervals retain air between terrain, branches and overhangs. Each
// horizontal cell stores the material intervals of one measured vertical profile.
internal sealed class SurveyVoxels
{
    internal const int MaxPayload = 8 * 1024 * 1024;
    public readonly int Step, Floor, MinY, MaxY;
    public readonly bool MeasuredHeights;
    // Coarse profiles certify the sampled heights, not every block in the
    // footprint. Only measured unit profiles preserve complete spatial shape.
    public bool ExactShape=>Step==1 && Floor>=0 && MeasuredHeights;
    private readonly record struct RayRange(int First, int Count);
    private readonly RayRange[] rays;
    private readonly Run[] intervals;
    // A value is set only on a locally reduced mesh source after comparing it
    // to all of the measured unit profiles. Network and disk inputs start at 0.
    internal byte VerifiedReductionWidth { get; private set; }
    private bool reductionChecked;
    private byte[]? footprints;
    [ThreadStatic] private static ArrayBufferWriter<Run>? work;
    public int RayCount => rays.Length;
    public ReadOnlySpan<Run> Ray(int index) => intervals.AsSpan(rays[index].First, rays[index].Count);
    public readonly long ResidentBytes;

    private SurveyVoxels(int step, int floor, RayRange[] rays, ArrayBufferWriter<Run> buffer,bool measuredHeights=true)
    {
        Step=step; Floor=floor; this.rays=rays; MeasuredHeights=measuredHeights;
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
        // Reserve the lazy equality-group table as part of the cache budget.
        ResidentBytes=136L+rays.Length*9L+intervals.Length*8L;
    }

    public int Footprint(int x,int z)
    {
        var sizes=footprints;
        if(sizes==null)
        {
            int n=32/Step;
            sizes=new byte[rays.Length];
            Array.Fill(sizes,(byte)Step);
            for(int size=Step*2;size<=32;size*=2)
            {
                int half=size/2, cells=size/Step, h=half/Step;
                for(int rz=0;rz<n;rz+=cells)
                for(int rx=0;rx<n;rx+=cells)
                {
                    int first=rz*n+rx;
                    bool same=true;
                    for(int dz=0;dz<=h && same;dz+=h)
                    for(int dx=0;dx<=h;dx+=h)
                    {
                        int at=(rz+dz)*n+rx+dx;
                        if(sizes[at]<half || rays[at]!=rays[first] && !Ray(at).SequenceEqual(Ray(first)))
                        { same=false; break; }
                    }
                    if(same)
                        for(int dz=0;dz<cells;dz++) Array.Fill(sizes,(byte)size,(rz+dz)*n+rx,cells);
                }
            }
            footprints=sizes;
        }
        return sizes[((z&31)/Step)*(32/Step)+(x&31)/Step];
    }

    private static ArrayBufferWriter<Run> Buffer()
    {
        var buffer=work??=new(256);
        buffer.ResetWrittenCount();
        return buffer;
    }

    internal sealed class ProfileBuilder
    {
        private readonly int step,floor;
        private readonly RayRange[] ranges;
        private readonly ArrayBufferWriter<Run> buffer;
        private RayRange previous;
        private int count;

        internal ProfileBuilder(int step,int floor,int rayCount)
        {
            if (step is not (1 or 2 or 4 or 8 or 16 or 32) || rayCount!=WorldSurvey.Rays(step))
                throw new ArgumentOutOfRangeException(nameof(rayCount));
            this.step=step;
            this.floor=floor;
            ranges=new RayRange[rayCount];
            buffer=Buffer();
        }

        public void Add(ReadOnlySpan<Run> profile)
        {
            if (count>=ranges.Length) throw new InvalidOperationException("Too many survey profiles.");
            profile.CopyTo(buffer.GetSpan(profile.Length));
            ranges[count++]=previous=Commit(buffer,profile.Length,previous);
        }

        public SurveyVoxels Finish(bool measuredHeights=true)
        {
            if (count!=ranges.Length) throw new InvalidOperationException("Survey profile set is incomplete.");
            return new(step,floor,ranges,buffer,measuredHeights);
        }
    }

    internal static SurveyVoxels FromProfiles(int step, int floor, Run[][] profiles,bool measuredHeights=true)
    {
        var builder=new ProfileBuilder(step,floor,profiles.Length);
        foreach (var profile in profiles) builder.Add(profile);
        return builder.Finish(measuredHeights);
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
        if (other == null || Step != other.Step || MeasuredHeights!=other.MeasuredHeights || Floor != other.Floor || RayCount != other.RayCount) return false;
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

    internal sealed class Builder(int step)
    {
        private readonly List<Run>?[] rays = new List<Run>?[WorldSurvey.Rays(step)];
        private int floor;
        public int Step=>step;
        private readonly int[] offsets=new int[WorldSurvey.Rays(step)];

        public void SelectProfiles(ReadOnlySpan<ushort> heights)
        {
            Span<ushort> candidates=stackalloc ushort[1024];
            for (int z=0;z<32;z+=step)
            for (int x=0;x<32;x+=step)
            {
                int center=(z+step/2)*32+x+step/2;
                if(step==1 || heights.Length<1024)
                {
                    offsets[(z/step)*(32/step)+x/step]=step==1 ? Highest(heights,32,x,z,step) : center;
                    continue;
                }

                int count=0;
                for(int dz=0;dz<step;dz++)
                for(int dx=0;dx<step;dx++)
                {
                    ushort height=heights[(z+dz)*32+x+dx];
                    if(height>0) candidates[count++]=height;
                }
                if(count==0)
                {
                    offsets[(z/step)*(32/step)+x/step]=center;
                    continue;
                }

                candidates[..count].Sort();
                ushort representative=candidates[count/2];
                int selected=center,bestDistance=int.MaxValue,centerX=step/2,centerZ=step/2;
                for(int dz=0;dz<step;dz++)
                for(int dx=0;dx<step;dx++)
                {
                    if(heights[(z+dz)*32+x+dx]!=representative) continue;
                    int distance=(dx-centerX)*(dx-centerX)+(dz-centerZ)*(dz-centerZ);
                    if(distance>=bestDistance) continue;
                    selected=(z+dz)*32+x+dx;
                    bestDistance=distance;
                }
                offsets[(z/step)*(32/step)+x/step]=selected;
            }
        }

        // The footprint grows horizontally. Sample one actual representative
        // profile, including its original lake level, caves and overhangs.
        public void Sample(int cy,System.Func<int,int,int> blockAt,ReadOnlySpan<byte> priority)
        {
            floor=cy*32;
            for (int i=0;i<rays.Length;i++)
            {
                int top=32,previousId=0;
                for (int y=31;y>=-1;y--)
                {
                    int id=y<0 ? 0 : blockAt(offsets[i],y);
                    if ((uint)id>=priority.Length || priority[id]==0) id=0;
                    if (y==31) { previousId=id; continue; }
                    if (id==previousId) continue;
                    if (previousId>0) Append(i,floor+y+1,floor+top,previousId);
                    top=y+1; previousId=id;
                }
            }
        }

        private void Append(int i,int bottom,int top,int id)
        {
            var target=rays[i]??=new();
            if (target.Count>0 && target[^1].Material==id && target[^1].Bottom==top)
                target[^1]=new(bottom,target[^1].Top,id);
            else target.Add(new(bottom,top,id));
        }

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
                int bottom = cy * 32 + y * step;
                Append(z*n+x,bottom,bottom+step,id);
            }
        }

        public void Uniform(int cy,int material)
        {
            floor=cy*32;
            if (material>0)
                for (int i=0;i<rays.Length;i++) Append(i,floor,floor+32,material);
        }
        public SurveyVoxels Finish(int? minimum = null, int maximum = ushort.MaxValue, bool measuredHeights = true)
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
            return new(step, low, ranges, buffer, measuredHeights);
        }
    }

    internal static int Highest(ReadOnlySpan<ushort> heights,int pitch,int x,int z,int width)
    {
        int best=(z+width/2)*pitch+x+width/2;
        if (heights.Length >= pitch*pitch)
            for (int dz=0;dz<width;dz++)
            for (int dx=0;dx<width;dx++)
            {
                int i=(z+dz)*pitch+x+dx;
                if (heights[i]>heights[best]) best=i;
            }
        return best;
    }

    private static int MaterialAt(ReadOnlySpan<Run> ray,int y)
    {
        int low=0,high=ray.Length-1;
        while(low<=high)
        {
            int middle=low+(high-low)/2;
            var run=ray[middle];
            if(y<run.Bottom) high=middle-1;
            else if(y>=run.Top) low=middle+1;
            else return run.Material;
        }
        return 0;
    }

    public SurveyVoxels Coarsen(int target, ReadOnlySpan<byte> priorities = default)
    {
        if (target <= Step) return this;
        if (target % Step != 0 || target is not (2 or 4 or 8 or 16 or 32))
            throw new ArgumentOutOfRangeException(nameof(target));
        int n=32/Step, factor=target/Step;
        Span<int> heights=stackalloc int[1024];
        Span<int> materialIds=stackalloc int[1024];
        var buffer=Buffer();
        var ranges=new RayRange[WorldSurvey.Rays(target)];
        RayRange previous=default;
        for (int z=0;z<n;z+=factor)
        for (int x=0;x<n;x+=factor)
        {
            int heightCount=0;
            for (int dz=0;dz<factor;dz++)
            for (int dx=0;dx<factor;dx++)
            {
                var candidate=Ray((z+dz)*n+x+dx);
                if (!candidate.IsEmpty) heights[heightCount++]=candidate[^1].Top;
            }
            if (heightCount==0) continue;

            // A median occupied profile is a stable spatial representative.
            // The former maximum-height choice let a single tree crown, spike,
            // or snow cap dictate every material and air interval in a large
            // footprint. Keeping the upper median preserves coherent ridges
            // while preventing isolated high samples from expanding sideways.
            heights[..heightCount].Sort();
            int representativeHeight=heights[heightCount/2];
            var ray=default(ReadOnlySpan<Run>);
            int selected=-1, centerX=factor/2, centerZ=factor/2, bestDistance=int.MaxValue;
            for (int dz=0;dz<factor;dz++)
            for (int dx=0;dx<factor;dx++)
            {
                int index=(z+dz)*n+x+dx;
                var candidate=Ray(index);
                if (candidate.IsEmpty || candidate[^1].Top!=representativeHeight) continue;
                int distance=(dx-centerX)*(dx-centerX)+(dz-centerZ)*(dz-centerZ);
                if (distance>=bestDistance) continue;
                selected=index;
                bestDistance=distance;
            }
            if (selected<0) continue;
            ray=Ray(selected);

            var output=buffer.GetSpan(ray.Length);
            for (int runIndex=0;runIndex<ray.Length;runIndex++)
            {
                var run=ray[runIndex];
                int materialCount=0, chosenMaterial=run.Material, chosenWeight=0;
                int chosenPriority=(uint)run.Material<priorities.Length ? priorities[run.Material] : 0;
                int sampleY=run.Bottom+(run.Top-run.Bottom)/2;
                for (int dz=0;dz<factor;dz++)
                for (int dx=0;dx<factor;dx++)
                {
                    var source=Ray((z+dz)*n+x+dx);
                    int material=MaterialAt(source,sampleY);
                    if(material>0) materialIds[materialCount++]=material;
                }
                materialIds[..materialCount].Sort();
                for (int first=0;first<materialCount;)
                {
                    int material=materialIds[first], next=first+1;
                    while(next<materialCount && materialIds[next]==material) next++;
                    int weight=next-first;
                    int materialPriority=(uint)material<priorities.Length ? priorities[material] : 0;
                    bool sourceTie=material==run.Material && chosenMaterial!=run.Material;
                    bool chosenSourceTie=chosenMaterial==run.Material && material!=run.Material;
                    if (weight>chosenWeight || weight==chosenWeight && (materialPriority>chosenPriority ||
                        materialPriority==chosenPriority && (sourceTie || !chosenSourceTie && material<chosenMaterial)))
                    {
                        chosenMaterial=material;
                        chosenWeight=weight;
                        chosenPriority=materialPriority;
                    }
                    first=next;
                }
                // A material vote only chooses among occupied samples. If the
                // interval is unique, retaining its source material prevents
                // thin bridges, ice edges, and exposed cave roofs from vanishing.
                output[runIndex]=new(run.Bottom,run.Top,materialCount==0 ? run.Material : chosenMaterial);
            }
            ranges[(z/factor)*(32/target)+x/factor]=previous=Commit(buffer,ray.Length,previous);
        }
        return new(target,Floor,ranges,buffer,MeasuredHeights);
    }

    // Each original block line must still have every material interval and
    // intervening opening, in the same order. Bound vertical displacement as
    // well as cell width. Authored models have per-instance geometry/UVs
    // which a block profile alone cannot certify.
    internal void VerifyReduction(SurveyVoxels original,VoxelModels models)
    {
        if (reductionChecked || !original.ExactShape || Step<=1) return;
        reductionChecked=true;
        for (int z=0;z<32;z++)
        for (int x=0;x<32;x++)
        {
            var before=original.Ray(z*32+x);
            var after=Ray((z/Step)*(32/Step)+x/Step);
            if (before.Length!=after.Length) return;
            for (int i=0;i<before.Length;i++)
            {
                var a=before[i]; var b=after[i];
                if (a.Material!=b.Material || models.Info(a.Material).Model ||
                    Math.Abs(a.Bottom-b.Bottom)>Step || Math.Abs(a.Top-b.Top)>Step ||
                    i>0 && (before[i-1].Top<a.Bottom)!=(after[i-1].Top<b.Bottom)) return;
            }
        }
        VerifiedReductionWidth=(byte)Step;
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
        if (column.Volume==null && column.FarVoxels is {AllProfilesMeasured:true} measured)
            return FromMeasured(measured,priority).Coarsen(step,priority);
        int bottom = column.Volume?.Bottom ?? column.FarVoxels!.Floor;
        int top = column.Volume?.Top ?? Enumerable.Range(0, 1024)
            .Select(i => Math.Max(column.Sample(i & 31, i >> 5).Height, column.CoverAt(i & 31, i >> 5).Height))
            .Select(y => (int)Math.Ceiling(y)).DefaultIfEmpty(bottom).Max();
        if (bottom < 0) return null;
        var builder = new Builder(step);
        Span<ushort> heights=stackalloc ushort[1024];
        for (int i=0;i<heights.Length;i++)
            heights[i]=(ushort)Math.Max(column.Sample(i&31,i>>5).Height,column.CoverAt(i&31,i>>5).Height);
        builder.SelectProfiles(heights);
        for (int cy=(top+31)/32-1;cy>=bottom/32;cy--)
        {
            int Read(int xz,int localY)
            {
                int y=cy*32+localY,x=xz&31,z=xz>>5;
                if (column.Volume is {} volume) return volume.Get(x, y, z);
                foreach (var run in FarMesher.ReadRay(column.FarVoxels, x, z, 1, null).Runs)
                {
                    if (run.Bottom > y) break;
                    if (run.Top > y) return run.Material;
                }
                return 0;
            }
            builder.Sample(cy,Read,priority);
        }
        bool measuredHeights = column.Volume != null || column.FarVoxels is {AllProfilesMeasured:true};
        return builder.Finish(bottom, measuredHeights: measuredHeights);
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
            writer.Write((byte)3);
            writer.Write((byte)step);
            writer.Write((ushort)columns.Count(c => c != null));
            for (int i = 0; i < columns.Length; i++)
            {
                if (columns[i] is not { } column) continue;
                if (column.Step != step || column.RayCount != WorldSurvey.Rays(step))
                    throw new InvalidDataException("Mismatched survey voxel resolution.");
                writer.Write((ushort)i);
                writer.Write(column.MeasuredHeights);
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
        int version=reader.ReadByte();
        if (version is not (1 or 2 or 3) || reader.ReadByte() != step) throw new InvalidDataException("Unknown survey voxel format.");
        int count = reader.ReadUInt16(), total = 0;
        if (count > WorldSurvey.Count) throw new InvalidDataException("Too many survey columns.");
        var columns = new SurveyVoxels?[WorldSurvey.Count];
        for (int i = 0; i < count; i++)
        {
            int index = reader.ReadUInt16();
            if (index >= columns.Length || columns[index] != null)
                throw new InvalidDataException("Invalid survey voxel column.");
            columns[index] = ReadColumn(reader, step, height, materials, ref total,version);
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
            writer.Write((byte)3);
            writer.Write((byte)column.Step);
            writer.Write(column.MeasuredHeights);
            WriteColumn(writer, column);
        }
        return bytes.ToArray();
    }

    internal static SurveyVoxels DecodeColumn(byte[] bytes, int step)
    {
        if (step is not (1 or 2 or 4 or 8 or 16) || bytes.Length > MaxPayload)
            throw new InvalidDataException("Invalid cached survey column dimensions.");
        using var reader = new VoxelReader(bytes);
        int version=reader.ReadByte();
        if (version is not (1 or 2 or 3) || reader.ReadByte() != step)
            throw new InvalidDataException("Unknown cached survey column format.");
        int total = 0;
        var column = ReadColumn(reader, step, ushort.MaxValue, 16777216, ref total, version);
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
            int version=reader.ReadByte();
            if (version is not (1 or 2 or 3) || reader.ReadByte()!=column.Step) return false;
            bool measured=version switch
            {
                1 => false,
                // Older step-1 data may be a surface-only cap. The previous
                // format inferred exactness from the resolution and cannot
                // distinguish that fallback from a complete vertical profile.
                2 => column.Step>1,
                _ => reader.ReadByte() switch { 0=>false, 1=>true, _=>throw new InvalidDataException("Invalid measurement flag.") }
            };
            if (measured!=column.MeasuredHeights || reader.ReadUInt16()!=column.Floor) return false;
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

    private static SurveyVoxels ReadColumn(VoxelReader reader, int step, int height, int materials, ref int total,int version)
    {
        bool measured=version switch
        {
            1 => false,
            2 => step>1,
            _ => reader.ReadByte() switch { 0=>false, 1=>true, _=>throw new InvalidDataException("Invalid measurement flag.") }
        };
        int floor = reader.ReadUInt16();
        if (floor > height) throw new InvalidDataException("Invalid survey voxel floor.");
        var ranges = new RayRange[WorldSurvey.Rays(step)];
        var buffer=Buffer();
        RayRange previousRange=default;
        for (int r = 0; r < ranges.Length; r++)
        {
            int length = reader.ReadUInt16();
            total += length;
            if (length > height-floor || total > 8 * 1024 * 1024)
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
        return new(step, floor, ranges, buffer,measured);
    }
}
