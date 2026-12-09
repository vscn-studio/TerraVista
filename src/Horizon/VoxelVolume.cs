using System.Buffers.Binary;
using System.Buffers;
using System.IO.Compression;
using System.Numerics;

namespace TerraVista;

// Section-aligned surface band. Palette indices are bit-packed, including air.
// A uniform section occupies one palette entry and no voxel words.
internal sealed class VoxelVolume(int firstSection, VoxelVolume.Section[] sections)
{
    public const int MaxSections=16;
    internal sealed record Section(int[] Palette, ulong[] Words, int Bits)
    {
        private readonly int perWord=Bits==0 ? 1 : 64/Bits, mask=(1<<Bits)-1;
        public byte[]? Sky { get; set; }
        public int Get(int i)
        {
            if (Bits == 0) return Palette[0];
            return Palette[(int)(Words[i / perWord] >> (i % perWord * Bits)) & mask];
        }

        public static Section Pack(ReadOnlySpan<int> ids)
        {
            int previous=ids[0];
            if (ids.IndexOfAnyExcept(previous)<0) return new([previous],[],0);
            var palette=new Dictionary<int,int> { [previous]=0 };
            var indices=ArrayPool<ushort>.Shared.Rent(ids.Length);
            try
            {
                int index=0;
                for (int i=0;i<ids.Length;i++)
                {
                    int id=ids[i];
                    if (id!=previous)
                    {
                        previous=id;
                        if (!palette.TryGetValue(id,out index)) palette.Add(id,index=palette.Count);
                    }
                    indices[i]=(ushort)index;
                }
                var keys=new int[palette.Count];
                foreach (var pair in palette) keys[pair.Value]=pair.Key;
                int bits=BitOperations.Log2(BitOperations.RoundUpToPowerOf2((uint)keys.Length));
                int perWord=64/bits;
                var words=new ulong[(ids.Length+perWord-1)/perWord];
                for (int i=0,w=0;i<ids.Length;w++)
                {
                    int end=Math.Min(ids.Length,i+perWord);
                    ulong packed=0;
                    for (int shift=0;i<end;shift+=bits) packed|=(ulong)indices[i++]<<shift;
                    words[w]=packed;
                }
                return new(keys,words,bits);
            }
            finally { ArrayPool<ushort>.Shared.Return(indices); }
        }

        // A client capture advances under the world's lookup lease. Keep each
        // private-snapshot packing step small so that lease and the frame budget
        // can be released between steps, including palette and word generation.
        internal sealed class Packing : IDisposable
        {
            internal const int BatchSize=1024;
            private enum Phase { Uniform, Palette, Allocate, Words }
            private ReadOnlyMemory<int> source;
            private readonly ArrayPool<ushort> pool;
            private readonly int first;
            private Dictionary<int,int>? palette;
            private ushort[]? indices;
            private int[]? keys;
            private ulong[]? words;
            private int cursor,previous,index,bits,perWord,word,paletteCount;
            private Phase phase;
            private bool disposed;
            public Section? Result { get; private set; }

            internal Packing(ReadOnlyMemory<int> source,ArrayPool<ushort>? pool=null)
            {
                ArgumentOutOfRangeException.ThrowIfZero(source.Length);
                this.source=source;
                this.pool=pool??ArrayPool<ushort>.Shared;
                first=previous=source.Span[0];
            }

            // True means a complete immutable section is available. No partial
            // palette or geometry is published to the capture/cache pipeline.
            public bool Step()
            {
                ObjectDisposedException.ThrowIf(disposed,this);
                if(Result!=null) return true;
                var ids=source.Span;
                if(phase==Phase.Uniform)
                {
                    int end=Math.Min(ids.Length,cursor+BatchSize);
                    if(ids[cursor..end].IndexOfAnyExcept(first)>=0)
                    {
                        palette=new() { [first]=0 };
                        indices=pool.Rent(ids.Length);
                        cursor=0;
                        phase=Phase.Palette;
                        return false;
                    }
                    cursor=end;
                    if(cursor==ids.Length) { Result=new([first],[],0); source=default; return true; }
                    return false;
                }
                if(phase==Phase.Palette)
                {
                    int end=Math.Min(ids.Length,cursor+BatchSize);
                    for(;cursor<end;cursor++)
                    {
                        int id=ids[cursor];
                        if(id!=previous)
                        {
                            previous=id;
                            if(!palette!.TryGetValue(id,out index)) palette.Add(id,index=palette.Count);
                        }
                        indices![cursor]=(ushort)index;
                    }
                    if(cursor==ids.Length)
                    {
                        paletteCount=palette!.Count;
                        palette=null;
                        phase=Phase.Allocate;
                    }
                    return false;
                }
                if(phase==Phase.Allocate)
                {
                    keys=new int[paletteCount];
                    bits=BitOperations.Log2(BitOperations.RoundUpToPowerOf2((uint)paletteCount));
                    perWord=64/bits;
                    words=new ulong[(ids.Length+perWord-1)/perWord];
                    cursor=0;
                    phase=Phase.Words;
                    return false;
                }
                int lastWord=Math.Min(words!.Length,word+Math.Max(1,BatchSize/perWord));
                for(;word<lastWord;word++)
                {
                    int end=Math.Min(ids.Length,cursor+perWord);
                    ulong packed=0;
                    for(int shift=0;cursor<end;cursor++,shift+=bits)
                    {
                        int value=indices![cursor];
                        keys![value]=ids[cursor];
                        packed|=(ulong)value<<shift;
                    }
                    words[word]=packed;
                }
                if(word<words.Length) return false;
                Result=new(keys!,words,bits);
                Release();
                return true;
            }

            private void Release()
            {
                if(indices!=null) { pool.Return(indices); indices=null; }
                source=default; palette=null; keys=null; words=null;
            }

            public void Dispose()
            {
                if(disposed) return;
                disposed=true;
                Release();
            }
        }
    }

    public readonly Section[] Sections = sections;
    public readonly int First = firstSection;
    public int Bottom => First * 32;
    public int Top => (First + Sections.Length) * 32;
    public bool HasSky => Sections.Any(s=>s.Sky!=null);
    public int SkyAt(int x,int y,int z)
    {
        int s=(y>>5)-First;
        return (uint)s<Sections.Length && Sections[s].Sky is {} sky ? sky[((y&31)<<10)|((z&31)<<5)|(x&31)] : -1;
    }
    public int Get(int x, int y, int z)
    {
        int s = (y >> 5) - First;
        return (uint)s >= Sections.Length ? 0 : Sections[s].Get(((y & 31) << 10) | ((z & 31) << 5) | (x & 31));
    }

    public bool SameAs(VoxelVolume? other,bool compareLight=true)
    {
        if (other == null || First != other.First || Sections.Length != other.Sections.Length) return false;
        for (int i = 0; i < Sections.Length; i++)
            if (!Sections[i].Palette.AsSpan().SequenceEqual(other.Sections[i].Palette) ||
                !Sections[i].Words.AsSpan().SequenceEqual(other.Sections[i].Words) ||
                compareLight && !Sections[i].Sky.AsSpan().SequenceEqual(other.Sections[i].Sky)) return false;
        return true;
    }

    public void Write(BinaryWriter w,bool includeLight=true)
    {
        w.Write(First); w.Write(Sections.Length);
        foreach (var s in Sections)
        {
            w.Write(s.Palette.Length);
            foreach (int id in s.Palette) w.Write(id);
            foreach (ulong word in s.Words) w.Write(word);
        }
        if (includeLight && HasSky) WriteSky(w);
    }

    // Kept in an optional protobuf field on the wire, so older peers still read the geometry.
    // On disk it follows the palettes inside the same compressed column and transaction.
    private void WriteSky(BinaryWriter w)
    {
        ushort mask=0;
        for (int i=0;i<Sections.Length;i++) if (Sections[i].Sky!=null) mask|=(ushort)(1<<i);
        w.Write(mask);
        foreach (var section in Sections) if (section.Sky is {} sky) w.Write(sky);
    }
    public byte[]? EncodeSky()
    {
        if (!HasSky) return null;
        using var buffer=new MemoryStream();
        using (var zip=new BrotliStream(buffer,CompressionLevel.Fastest,true))
        using (var w=new BinaryWriter(zip)) WriteSky(w);
        return buffer.ToArray();
    }
    public void ReadSky(Stream stream)
    {
        Span<byte> header=stackalloc byte[2];
        stream.ReadExactly(header);
        int mask=BinaryPrimitives.ReadUInt16LittleEndian(header);
        if (mask==0 || (mask>>Sections.Length)!=0) throw new InvalidDataException("Invalid skylight section mask.");
        for (int i=0;i<Sections.Length;i++)
        {
            if ((mask&(1<<i))==0) continue;
            var sky=new byte[32768];
            stream.ReadExactly(sky);
            if (sky.AsSpan().IndexOfAnyInRange((byte)32,byte.MaxValue)>=0) throw new InvalidDataException("Invalid sunlight level.");
            Sections[i].Sky=sky;
        }
        if (stream.ReadByte()!=-1) throw new InvalidDataException("Trailing skylight data.");
    }

    public static VoxelVolume Read(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8) throw new InvalidDataException("Missing voxel section header.");
        int first = BinaryPrimitives.ReadInt32LittleEndian(data), count = BinaryPrimitives.ReadInt32LittleEndian(data[4..]);
        if (first < 0 || first > 2047 || count is < 1 or > MaxSections || first + count > 2048)
            throw new InvalidDataException("Invalid voxel section range.");
        data = data[8..];
        var sections = new Section[count];
        for (int s = 0; s < count; s++)
        {
            if (data.Length < 4) throw new InvalidDataException("Missing voxel palette.");
            int n = BinaryPrimitives.ReadInt32LittleEndian(data);
            if (n is < 1 or > 32768 || data.Length < 4 + n*4) throw new InvalidDataException("Invalid voxel palette.");
            data = data[4..];
            var palette = new int[n];
            for (int j = 0; j < n; j++, data = data[4..])
            {
                palette[j] = BinaryPrimitives.ReadInt32LittleEndian(data);
                if ((uint)palette[j] > 16777215) throw new InvalidDataException("Invalid voxel material.");
            }
            int bits = (int)BitOperations.Log2(BitOperations.RoundUpToPowerOf2((uint)n));
            int perWord = bits == 0 ? 0 : 64 / bits;
            var words = new ulong[bits == 0 ? 0 : (32768 + perWord - 1) / perWord];
            if (data.Length < words.Length * 8) throw new InvalidDataException("Truncated voxel section.");
            for (int j = 0; j < words.Length; j++, data = data[8..])
            {
                ulong word = words[j] = BinaryPrimitives.ReadUInt64LittleEndian(data);
                if (n == 1 << bits) continue;
                for (int k = 0; k < Math.Min(perWord, 32768-j*perWord); k++, word >>= bits)
                    if ((word & ((1u << bits)-1)) >= (uint)n) throw new InvalidDataException("Invalid voxel palette index.");
            }
            sections[s] = new(palette, words, bits);
        }
        var result=new VoxelVolume(first,sections);
        if (!data.IsEmpty)
        {
            using var sky=new MemoryStream(data.ToArray(),false);
            result.ReadSky(sky);
        }
        return result;
    }
}
