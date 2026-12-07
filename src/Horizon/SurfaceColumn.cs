using System.Buffers.Binary;
using System.IO.Compression;

namespace TerraVista;

internal readonly record struct ColumnPos(int X, int Z)
{
    public static ColumnPos At(int x, int z) => new(x >> 5, z >> 5);
    // The native 2D map index is z * (sizeX / 32) + x. Looking up the
    // fractional last column would alias the first column of the next row.
    public bool InWorld(int sizeX, int sizeZ) => (uint)X < sizeX / 32 && (uint)Z < sizeZ / 32;
}

internal enum SurfaceSource : sbyte { TerrainSnapshot = -1, PartialSave = 0, Preview = 1, Saved = 2, Observed = 3 }
internal enum CoverLayer { Crown, Foliage, Wood }

internal readonly record struct SurfacePoint(float Height, int Rgb, int Material = 0, int Base = 0);

// A height is the top face of a surface voxel, including water and upper canopies.
// Intentional air/void is stored as height zero and never contributes a triangle.
internal sealed class SurfaceColumn(SurfaceSource source)
{
    public const int Width = 32, Step = 1;
    // A single native profile can exceed the target size for a multi-column
    // packet. Include the surface prefix, three cover layers and Brotli framing.
    public const int MaxArchiveBytes=FarSurface.MaxBytes+64*1024;
    private const int Count = Width * Width;
    private const int ScannedSurface = 1 << 29;
    private const int SampledRays = 1 << 28;
    public SurfaceSource Source { get; } = source;
    private readonly ushort[] heights = new ushort[Count], colors = new ushort[Count];
    private readonly int[] materials = new int[Count];
    private readonly record struct Cover(ushort Top, ushort Bottom, ushort Color, int Material);
    private Cover[]?[]? layers;
    private byte[]?[]? splitLayers;
    public bool HasCover => HasLayer(CoverLayer.Crown);
    public bool HasLayer(CoverLayer layer) => layers?[(int)layer]!=null;
    public bool HasUnknownTerrain => Source == SurfaceSource.TerrainSnapshot && heights.AsSpan().Contains((ushort)0);
    public bool Legacy { get; private set; }
    public VoxelVolume? Volume { get; set; }
    public FarSurface? FarVoxels { get; set; }
    internal void CompactTallVolume()
    {
        if (Volume is not {Sections.Length: > VoxelVolume.MaxSections} snapshot) return;
        FarVoxels=FarSurface.Capture(this,snapshot.Bottom,snapshot.Top,snapshot.Get);
        Volume=null;
    }
    // Reserve space for the lazy surface and cover split tables as well.
    internal int ReservedBytes => 12288+(FarVoxels?.Bytes??0)+(layers?.Count(l=>l!=null)??0)*13312+
        (Volume?.Sections.Sum(s=>128+s.Palette.Length*4+s.Words.Length*8+(s.Sky?.Length??0))??0);
    public SurfaceColumn WithVolume(VoxelVolume volume)
    {
        var copy=(SurfaceColumn)MemberwiseClone();
        copy.Volume=volume;
        copy.FarVoxels=null;
        return copy;
    }

    public static SurfaceColumn Prefer(SurfaceColumn current, SurfaceColumn incoming)
    {
        if (current.Legacy && !incoming.Legacy && incoming.Source >= SurfaceSource.Saved) return incoming;
        if (current.Source>incoming.Source) return AddMatchingVolume(current,incoming);
        if (incoming.Volume == null && current.Volume is {} volume && current.Source >= SurfaceSource.Saved &&
            current.MatchesSurface(incoming) && current.MatchesRays(incoming))
            return incoming.WithVolume(volume);
        return incoming;
    }

    internal bool MatchesRays(SurfaceColumn incoming) =>
        Volume==null || incoming.FarVoxels==null || incoming.FarVoxels.MatchesVolume(Volume);

    internal static SurfaceColumn AddMatchingVolume(SurfaceColumn current,SurfaceColumn incoming)
    {
        if (incoming.Source!=SurfaceSource.Saved || !current.MatchesSurface(incoming)) return current;
        if (incoming.Volume is {} volume && (current.Volume==null && incoming.MatchesRays(current) ||
            current.Volume is {HasSky:false} old && volume.HasSky && old.SameAs(volume,false))) return current.WithVolume(volume);
        if (current.Volume==null && incoming.FarVoxels is {} incomingRays &&
            (current.FarVoxels==null || incomingRays.AllProfilesMeasured && !current.FarVoxels.AllProfilesMeasured &&
                incomingRays.ContainsObservations(current.FarVoxels) ||
             incomingRays.Measured && !current.FarVoxels.Measured))
        {
            var copy=(SurfaceColumn)current.MemberwiseClone();
            copy.FarVoxels=incoming.FarVoxels;
            return copy;
        }
        return current;
    }

    internal bool MatchesSurface(SurfaceColumn other) =>
        heights.AsSpan().SequenceEqual(other.heights) && materials.AsSpan().SequenceEqual(other.materials) &&
        SameGeometry(layers?[0],other.layers?[0]) && SameGeometry(layers?[1],other.layers?[1]) &&
        SameGeometry(layers?[2],other.layers?[2]);

    private static bool SameGeometry(Cover[]? a,Cover[]? b)
    {
        if (a==null || b==null) return a==b;
        for (int i=0;i<Count;i++)
            if (a[i].Top!=b[i].Top || a[i].Bottom!=b[i].Bottom || a[i].Material!=b[i].Material) return false;
        return true;
    }

    private readonly record struct Cell(ushort Low, ushort High, bool Shore, bool Materials);
    private Cell[]? cells;
    private long Class(int i) => heights[i]==0 ? 0 : materials[i]>=0 ? 1 : ((long)heights[i]<<32)|(uint)materials[i];
    internal bool IsMixed(int x,int z,int step) => step > 1 && Summary(x,z,step).Shore;
    internal bool SplitSurface(int x, int z, int size, int nominal)
    {
        if (size <= 1) return false;
        var cell = Summary(x,z,size);
        if (nominal<=8) return cell.Shore || cell.High!=cell.Low || cell.Materials;
        return cell.Shore || cell.High-cell.Low > nominal/2 ||
            cell.Materials && size > Math.Max(1,nominal/4);
    }

    internal int SurfaceFootprint(int x,int z,int nominal)
    {
        int size=nominal;
        while (size>1)
        {
            if (!SplitSurface(x,z,size,nominal) && (!HasCover || !SplitCover(x,z,size,CoverLayer.Crown) &&
                !SplitCover(x,z,size,CoverLayer.Foliage) && !SplitCover(x,z,size,CoverLayer.Wood) &&
                CoverAt(x,z).Material==0)) break;
            size/=2;
        }
        return size;
    }

    private Cell Summary(int x,int z,int step)
    {
        if (cells==null)
        {
            cells=new Cell[341];
            for (int s=2;s<=32;s*=2)
            {
                int half=s/2;
                for (int cz=0;cz<32;cz+=s)
                for (int cx=0;cx<32;cx+=s)
                {
                    int first=cz*32+cx;
                    long type=Class(first);
                    ushort low=heights[first], high=low;
                    bool shore=false, heterogeneous=false;
                    for (int i=0;i<4;i++)
                    {
                        int bx=cx+(i&1)*half,bz=cz+(i>>1)*half;
                        int at=bz*32+bx;
                        var child=half==1 ? new Cell(heights[at],heights[at],false,false) : cells[CellIndex(bx,bz,half)];
                        low=Math.Min(low,child.Low);
                        high=Math.Max(high,child.High);
                        shore |= child.Shore || Class(at)!=type;
                        heterogeneous |= child.Materials || materials[at]!=materials[first];
                    }
                    cells[CellIndex(cx,cz,s)]=new(low,high,shore,heterogeneous);
                }
            }
        }
        return cells[CellIndex(x&31,z&31,step)];
    }
    private static int CellIndex(int x,int z,int step) =>
        (1024-4096/(step*step))/3 + z/step*(32/step) + x/step;

    public void Set(int i, int top, int rgb, int material = 0)
    {
        FarVoxels=null;
        cells=null;
        heights[i] = (ushort)Math.Clamp(top, 0, ushort.MaxValue);
        colors[i] = (ushort)(((rgb >> 8) & 0xf800) | ((rgb >> 5) & 0x7e0) | ((rgb >> 3) & 31));
        materials[i] = material;
    }

    public SurfacePoint Sample(int x, int z)
    {
        int i = ((z & 31) / Step) * Width + (x & 31) / Step, c = colors[i];
        return new(heights[i], Rgb(c), materials[i]);
    }

    public void ClearSample(int i)
    {
        Set(i,0,0);
        if (layers!=null)
            foreach (var samples in layers)
                if (samples!=null) samples[i]=default;
        splitLayers=null;
    }

    private static int Rgb(int c) => ((c >> 11) * 255 / 31 << 16) | (((c >> 5) & 63) * 255 / 63 << 8) | (c & 31) * 255 / 31;
    public void SetCover(int i,int top,int bottom,int rgb,int material,CoverLayer layer=CoverLayer.Crown)
    {
        FarVoxels=null;
        if (splitLayers!=null) splitLayers[(int)layer]=null;
        layers??=new Cover[3][];
        var target=layers[(int)layer]??=new Cover[Count];
        target[i]=new((ushort)top,(ushort)bottom,(ushort)(((rgb>>8)&0xf800)|((rgb>>5)&0x7e0)|((rgb>>3)&31)),material);
    }
    public SurfacePoint CoverAt(int x,int z,CoverLayer layer=CoverLayer.Crown)
    {
        var samples=layers?[(int)layer];
        if (samples==null) return default;
        var c=samples[(z&31)*32+(x&31)];
        return new(c.Top,Rgb(c.Color),c.Material,c.Bottom);
    }

    // Sample only occupied runs. Air between branches must survive even when a
    // neighbouring column is still represented by its recorded surface.
    public int CoverBlockAt(int x,int y,int z)
    {
        if (Volume is {} volume && y>=volume.Bottom && y<volume.Top) return volume.Get(x,y,z);
        int i=(z&31)*32+(x&31);
        if (heights[i]>0 && y<heights[i]) return materials[i]<0 ? -materials[i] : -1;
        if (layers!=null)
            foreach (var layer in layers)
                if (layer!=null && y>=layer[i].Bottom && y<layer[i].Top) return layer[i].Material;
        return 0;
    }

    public bool SplitCover(int x,int z,int size,CoverLayer kind)
    {
        var layer=layers?[(int)kind];
        if (size==1 || layer==null) return false;
        splitLayers??=new byte[3][];
        ref var splits=ref splitLayers[(int)kind];
        if (splits==null)
        {
            splits=new byte[341];
            for (int s=2;s<=32;s*=2)
            {
                int h=s/2;
                for (int cz=0;cz<32;cz+=s)
                for (int cx=0;cx<32;cx+=s)
                {
                    var first=layer[cz*32+cx];
                    for (int k=0;k<4;k++)
                    {
                        int bx=cx+(k&1)*h,bz=cz+(k>>1)*h;
                        var c=layer[bz*32+bx];
                        int tolerance=s<=2 ? 0 : h;
                        if (c.Material==first.Material && Math.Abs(c.Top-first.Top)<=tolerance &&
                            Math.Abs(c.Bottom-first.Bottom)<=tolerance && (h==1 || splits[CellIndex(bx,bz,h)]==0)) continue;
                        splits[CellIndex(cx,cz,s)]=1;
                        break;
                    }
                }
            }
        }
        return splits[CellIndex(x&31,z&31,size)]!=0;
    }

    public bool SameAs(SurfaceColumn other) => Source == other.Source &&
        Legacy == other.Legacy && heights.AsSpan().SequenceEqual(other.heights) && colors.AsSpan().SequenceEqual(other.colors) &&
        materials.AsSpan().SequenceEqual(other.materials) && SameLayer(other,0) && SameLayer(other,1) && SameLayer(other,2) &&
        (Volume?.SameAs(other.Volume) ?? other.Volume == null) &&
        (FarVoxels?.Data).AsSpan().SequenceEqual(other.FarVoxels?.Data);

    private bool SameLayer(SurfaceColumn other,int layer) =>
        (layers?[layer]).AsSpan().SequenceEqual(other.layers?[layer]);

    public byte[] Encode(bool includeLight=true,int rayVersion=FarSurface.Version)
    {
        int covered=layers?.Sum(layer=>layer?.Count(c=>c.Top>0)??0)??0;
        Span<byte> raw = stackalloc byte[8 * Count + 4 + covered * 12];
        var rays=Volume==null ? FarVoxels?.ForVersion(rayVersion) : null;
        BinaryPrimitives.WriteInt32LittleEndian(raw[(8*Count)..],covered | (Legacy ? 0 : ScannedSurface) | (rays==null?0:SampledRays));
        int offset=8*Count+4;
        for (int i = 0; i < Count; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(raw[(2 * i)..], heights[i]);
            BinaryPrimitives.WriteUInt16LittleEndian(raw[(2 * (Count + i))..], colors[i]);
            BinaryPrimitives.WriteInt32LittleEndian(raw[(4 * (Count + i))..], materials[i]);
            for (int layer=0;layers!=null && layer<3;layer++)
            {
                var samples=layers[layer];
                if (samples==null || samples[i].Top==0) continue;
                var c=samples[i];
                BinaryPrimitives.WriteUInt16LittleEndian(raw[offset..],(ushort)(i|(layer<<14)));
                BinaryPrimitives.WriteUInt16LittleEndian(raw[(offset+2)..],c.Top);
                BinaryPrimitives.WriteUInt16LittleEndian(raw[(offset+4)..],c.Bottom);
                BinaryPrimitives.WriteUInt16LittleEndian(raw[(offset+6)..],c.Color);
                BinaryPrimitives.WriteInt32LittleEndian(raw[(offset+8)..],c.Material);
                offset+=12;
            }
        }
        using var output = new MemoryStream();
        using (var stream = new BrotliStream(output, CompressionLevel.Fastest, true))
        {
            stream.Write(raw);
            if (rays!=null)
            {
                BinaryPrimitives.WriteInt32LittleEndian(raw,rays.Length);
                stream.Write(raw[..4]); stream.Write(rays);
            }
            if (Volume != null)
            {
                using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true);
                Volume.Write(writer,includeLight);
            }
        }
        return output.ToArray();
    }

    public static SurfaceColumn Decode(SurfaceSource source, byte[] payload, bool surfaceOnly=false)
    {
        const int maxBytes = 4 * 1024 * 1024;
        if (source is < SurfaceSource.TerrainSnapshot or > SurfaceSource.Observed || payload.Length is 0 or > maxBytes)
            throw new InvalidDataException("Invalid surface column.");
        using var input = new MemoryStream(payload, false);
        using var stream = new BrotliStream(input, CompressionMode.Decompress);
        const int head=Count*8+4;
        Span<byte> raw = stackalloc byte[head];
        int length=stream.ReadAtLeast(raw,head,throwOnEndOfStream:false);
        if (length!=1024 && length!=Count*8 && length!=head) throw new InvalidDataException("Invalid surface column size.");
        var column = new SurfaceColumn(source);
        bool halfResolution=length==1024;
        column.Legacy = length <= Count*8;
        for (int i = 0; i < Count; i++)
        {
            int j = halfResolution ? ((i >> 6) * 16 + ((i & 31) >> 1)) : i;
            int samples = halfResolution ? 256 : Count;
            column.heights[i] = BinaryPrimitives.ReadUInt16LittleEndian(raw[(2 * j)..]);
            column.colors[i] = BinaryPrimitives.ReadUInt16LittleEndian(raw[(2 * (samples + j))..]);
            if (!halfResolution) column.materials[i] = BinaryPrimitives.ReadInt32LittleEndian(raw[(4 * (Count + j))..]);
            if (column.materials[i] is < -16777215 or > 16777215) throw new InvalidDataException("Invalid surface material.");
        }
        if (column.Legacy) return column;
        int header=BinaryPrimitives.ReadInt32LittleEndian(raw[(head-4)..]);
        column.Legacy=(header & ScannedSurface)==0;
        int covers=header & ~(ScannedSurface|SampledRays);
        if ((uint)covers>Count*3) throw new InvalidDataException("Invalid cover sample count.");
        // Land and ocean surveys normally end after this prefix. Decode covers
        // directly into their layers without retaining a second copy of the column.
        for (int left=covers;left>0;)
        {
            int count=Math.Min(left,raw.Length/12);
            stream.ReadExactly(raw[..(count*12)]);
            for (int off=0;off<count*12;off+=12)
            {
                int i=BinaryPrimitives.ReadUInt16LittleEndian(raw[off..]);
                int kind=i>>14;
                if (kind>=3) throw new InvalidDataException("Invalid cover layer.");
                column.layers??=new Cover[3][];
                var layer=column.layers[kind]??=new Cover[Count];
                i &= 0x3fff;
                var c=new Cover(BinaryPrimitives.ReadUInt16LittleEndian(raw[(off+2)..]),BinaryPrimitives.ReadUInt16LittleEndian(raw[(off+4)..]),
                    BinaryPrimitives.ReadUInt16LittleEndian(raw[(off+6)..]),BinaryPrimitives.ReadInt32LittleEndian(raw[(off+8)..]));
                if (i>=Count || c.Top<=c.Bottom || c.Material is <=0 or >16777215) throw new InvalidDataException("Invalid cover sample.");
                layer[i]=c;
            }
            left-=count;
        }
        if (!surfaceOnly && (header & SampledRays)!=0)
        {
            stream.ReadExactly(raw[..4]);
            int bytes=BinaryPrimitives.ReadInt32LittleEndian(raw);
            if (bytes is <19 or >FarSurface.MaxBytes) throw new InvalidDataException("Invalid distant voxel payload size.");
            var data=new byte[bytes]; stream.ReadExactly(data);
            column.FarVoxels=new(data);
        }
        if (!surfaceOnly && stream.Read(raw) is >0 and var size)
        {
            using var volume=new MemoryStream(size);
            int maxVolume=maxBytes-head-12*covers;
            do
            {
                if (volume.Length+size>maxVolume) throw new InvalidDataException("Oversized surface column.");
                volume.Write(raw[..size]);
                size=stream.Read(raw);
            } while (size>0);
            column.Volume=VoxelVolume.Read(volume.GetBuffer().AsSpan(0,(int)volume.Length));
        }
        return column;
    }
}
