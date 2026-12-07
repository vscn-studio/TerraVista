using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;

namespace TerraVista;

// Section-aligned surface band. Palette indices are bit-packed, including air.
// A uniform section occupies one palette entry and no voxel words.
internal sealed class VoxelVolume(int firstSection, VoxelVolume.Section[] sections)
{
    internal sealed record Section(int[] Palette, ulong[] Words, int Bits)
    {
        public byte[]? Sky { get; set; }
        public int Get(int i)
        {
            if (Bits == 0) return Palette[0];
            int perWord = 64 / Bits;
            return Palette[(int)(Words[i / perWord] >> (i % perWord * Bits)) & ((1 << Bits) - 1)];
        }

        public static Section Pack(ReadOnlySpan<int> ids)
        {
            var palette = new Dictionary<int,int>();
            foreach (int id in ids) palette.TryAdd(id, palette.Count);
            int bits = (int)BitOperations.Log2(BitOperations.RoundUpToPowerOf2((uint)palette.Count));
            var keys = new int[palette.Count];
            foreach (var (id, index) in palette) keys[index] = id;
            if (bits == 0) return new(keys, [], 0);
            int perWord = 64 / bits;
            var words = new ulong[(32768 + perWord - 1) / perWord];
            for (int i = 0; i < ids.Length; i++)
                words[i / perWord] |= (ulong)palette[ids[i]] << (i % perWord * bits);
            return new(keys, words, bits);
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
        if (first < 0 || first > 2047 || count is < 1 or > 16 || first + count > 2048)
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
