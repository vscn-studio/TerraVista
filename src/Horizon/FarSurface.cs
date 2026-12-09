using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace TerraVista;

// Each ray samples one actual X/Z through the saved solid/fluid sections. Air is
// the gap between two runs. The sample offset also locates native block models.
internal sealed class FarSurface
{
    internal const int Unit=8, Version=4, MaxBytes=512*1024;
    // The wire format stores two unsigned heights and a material in eight bytes.
    [StructLayout(LayoutKind.Sequential,Pack=1)]
    internal readonly record struct Run
    {
        private readonly ushort bottom,top;
        public readonly int Material;
        public int Bottom=>bottom;
        public int Top=>top;
        public Run(int bottom,int top,int material)
        {
            this.bottom=checked((ushort)bottom);
            this.top=checked((ushort)top);
            Material=material;
        }
    }
    internal readonly record struct Cell(SurfacePoint Ground,int X,int Z,int First,int Count);
    private readonly Cell[] cells;
    private readonly Run[]? runs;
    // Equal vertical profiles share their material runs, including air gaps.
    // The index is still the actual block's X/Z, even on a busy hillside.
    private sealed class Patch(int floor,Cell[] palette,byte[] indices)
    {
        public readonly int Floor=floor;
        public readonly Cell[] Palette=palette;
        public readonly byte[] Indices=indices;
        public Cell At(int x,int z)=>Palette[Indices.Length==0?0:Indices[(z&7)*8+(x&7)]];
        public readonly byte[] Sizes=Footprints(indices);
        public byte[]? ProfileErrors;

        private static byte[] Footprints(byte[] indices)
        {
            if (indices.Length==0) return [];
            var sizes=new byte[64];
            Array.Fill(sizes,(byte)1);
            for (int span=2;span<=8;span*=2)
            for (int z=0;z<8;z+=span)
            for (int x=0;x<8;x+=span)
            {
                byte first=indices[z*8+x];
                bool same=true;
                for (int dz=0;dz<span && same;dz++)
                    same=indices.AsSpan((z+dz)*8+x,span).IndexOfAnyExcept(first)<0;
                if (same)
                    for (int dz=0;dz<span;dz++) Array.Fill(sizes,(byte)span,(z+dz)*8+x,span);
            }
            return sizes;
        }
    }
    private readonly Patch?[]? patches;
    public int Floor { get; }
    public bool Measured => Floor>=0;
    internal bool AllProfilesMeasured => Measured && Data[0]>=4 &&
        (patches==null || Array.TrueForAll(patches,p=>p==null || p.Floor>=0));
    public byte[] Data { get; }
    private readonly int primaryBytes;
    internal byte[] ForVersion(int version)
    {
        if (version>=Data[0] || Data[0]==2) return Data;
        var previous=Data[..primaryBytes];
        previous[0]=2;
        return previous;
    }
    public int Bytes => Data.Length+cells.Length*40+(runs?.Length??0)*8+96+patchBytes;
    private readonly int patchBytes;
    public Cell CellAt(int x,int z)=>cells[cells.Length==1 ? 0 : ((z&31)/Unit)*4+(x&31)/Unit];
    public SurfacePoint At(int x,int z)=>CellAt(x,z).Ground;
    public ReadOnlySpan<Run> Runs(Cell cell)=>runs!=null ? runs.AsSpan(cell.First,cell.Count) :
        MemoryMarshal.Cast<byte,Run>(Data.AsSpan(cell.First,cell.Count*8));
    public bool Uniform => cells.Length==1 && patches==null;
    internal bool TryDetail(int x,int z,out Cell cell,out int floor,out int size)
    {
        cell=default; floor=-1; size=1;
        if (patches?[(z&31)/Unit*4+(x&31)/Unit] is not {} patch) return false;
        int index=(z&7)*8+(x&7);
        size=patch.Sizes.Length==0?Unit:patch.Sizes[index];
        int sx=(x & -size)+size/2,sz=(z & -size)+size/2;
        cell=patch.At(sx,sz) with {X=sx&7,Z=sz&7};
        floor=patch.Floor;
        // Older captures have full vertical occupancy only at their measured
        // coordinate. Keep that ray when adding detail from their surface.
        if (floor<0 && Measured)
        {
            var measured=CellAt(x,z);
            while (size>1 && ((measured.X^(x&7)) & -size)==0 && ((measured.Z^(z&7)) & -size)==0) size/=2;
            sx=(x & -size)+size/2; sz=(z & -size)+size/2;
            cell=patch.At(sx,sz) with {X=sx&7,Z=sz&7};
            if ((x&7)==measured.X && (z&7)==measured.Z) { cell=measured; floor=Floor; }
        }
        return true;
    }
    // Choose a real ray within each subpixel footprint. Subdivide again at
    // shores, ice, cave mouths and sharp changes of the ground elevation.
    internal bool TryProfile(int x,int z,int stride,VoxelModels models,out Cell cell,out int floor,out int size)
    {
        // Captured full profiles already provide lossless equality groups.
        // Expanding a representative ray would erase terraces and enlarge trees.
        if(AllProfilesMeasured) return TryDetail(x,z,out cell,out floor,out size);
        if (stride<2 || patches?[(z&31)/Unit*4+(x&31)/Unit] is not {} patch || patch.Floor<0 && Measured)
            return TryDetail(x,z,out cell,out floor,out size);
        stride=Math.Min(stride,Unit);
        size=Unit;
        if (patch.Sizes.Length>0)
        {
            var errors=patch.ProfileErrors??=MeasureProfileErrors(patch,models);
            int px=x&7,pz=z&7;
            size=patch.Sizes[pz*Unit+px];
            // One 8x8 node, four 4x4 nodes and sixteen 2x2 nodes. The
            // permitted vertical error follows the projection even after a split.
            if (stride>=8 && errors[0]<=stride) size=8;
            else if (stride>=4 && errors[1+(pz>>2)*2+(px>>2)]<=stride) size=Math.Max(size,4);
            else if (errors[5+(pz>>1)*4+(px>>1)]<=stride) size=Math.Max(size,2);
        }
        int sx=(x & -size)+size/2,sz=(z & -size)+size/2;
        cell=patch.At(sx,sz) with {X=sx&7,Z=sz&7};
        floor=patch.Floor;
        return true;
    }

    private byte[] MeasureProfileErrors(Patch patch,VoxelModels models)
    {
        var errors=new byte[21];
        Span<int> kinds=stackalloc int[patch.Palette.Length];
        Span<int> gaps=stackalloc int[patch.Palette.Length];
        Span<int> tops=stackalloc int[patch.Palette.Length];
        Span<int> topModels=stackalloc int[patch.Palette.Length];
        for (int i=0;i<kinds.Length;i++)
        {
            var cell=patch.Palette[i];
            int material=cell.Ground.Material;
            // Water levels/ice keep their own material on both sides of a coast.
            kinds[i]=cell.Ground.Height==0 ? int.MinValue :
                material<0 || models.Info(material).Ice ? material : 0;
            int end=-1,gap=0,top=(int)cell.Ground.Height,topModel=0;
            foreach (var run in Runs(cell))
            {
                var info=models.Info(run.Material);
                if (info.Leaves || info.Model && !info.Cutout && !info.SkipAtLod2 && run.Top>=cell.Ground.Height)
                {
                    top=Math.Max(top,run.Top);
                    if (!info.Leaves) topModel=run.Material;
                }
                if (run.Bottom<cell.Ground.Height)
                {
                    if (end>=0) gap=Math.Max(gap,run.Bottom-end);
                    end=run.Top;
                }
            }
            gaps[i]=gap;
            tops[i]=top;
            topModels[i]=topModel;
        }
        int node=0;
        for (int span=Unit;span>=2;span/=2)
        for (int z=0;z<Unit;z+=span)
        for (int x=0;x<Unit;x+=span,node++)
        {
            int center=Index(x+span/2,z+span/2),kind=kinds[center];
            int height=(int)patch.Palette[center].Ground.Height;
            int error=kind==int.MinValue ? byte.MaxValue : 0;
            for (int dz=0;dz<span && error<=Unit;dz++)
            for (int dx=0;dx<span;dx++)
            {
                int index=Index(x+dx,z+dz);
                int ground=(int)patch.Palette[index].Ground.Height;
                if (kinds[index]!=kind || kind!=0 && ground!=height || topModels[index]!=topModels[center] ||
                    (gaps[index]>=span)!=(gaps[center]>=span))
                { error=byte.MaxValue; break; }
                error=Math.Max(error,Math.Max(Math.Abs(ground-height),Math.Abs(tops[index]-tops[center])));
            }
            errors[node]=(byte)Math.Min(error,byte.MaxValue);
        }
        return errors;

        int Index(int x,int z)=>patch.Indices[z*Unit+x];
    }
    private byte[]? groups;
    // Keep measured shorelines, unknown cells and disconnected solid layers
    // when selecting a wider horizontal footprint.
    public Cell Select(int x,int z,int spacing,out int size,out int sampleX,out int sampleZ)
    {
        size=spacing;
        if (!Uniform && spacing>Unit)
        {
            groups??=BuildGroups();
            size=Math.Min(size,groups[(z&31)/8*4+(x&31)/8]);
        }
        int bx=((x & -size)+size/2)&-Unit, bz=((z & -size)+size/2)&-Unit;
        var cell=CellAt(bx,bz);
        sampleX=bx+cell.X; sampleZ=bz+cell.Z;
        return cell;
    }

    private byte[] BuildGroups()
    {
        var sizes=new byte[16];
        Visit(0,0,32);
        return sizes;

        void Visit(int x,int z,int size)
        {
            var first=CellAt(x,z);
            for (int dz=0;dz<size;dz+=Unit)
            for (int dx=0;dx<size;dx+=Unit)
            {
                var c=CellAt(x+dx,z+dz);
                if (size>Unit && (patches?[(z+dz)/Unit*4+(x+dx)/Unit]!=null ||
                    c.Ground!=first.Ground || !Runs(first).SequenceEqual(Runs(c))))
                {
                    int h=size/2;
                    Visit(x,z,h); Visit(x+h,z,h); Visit(x,z+h,h); Visit(x+h,z+h,h);
                    return;
                }
            }
            for (int dz=0;dz<size;dz+=Unit)
                Array.Fill(sizes,(byte)size,(z+dz)/Unit*4+x/Unit,size/Unit);
        }
    }

    private FarSurface(Cell[] cells,Run[] runs,int floor,Patch?[]? patches)
    {
        this.cells=cells; this.runs=runs; Floor=floor; this.patches=patches;
        patchBytes=PatchBytes(patches);
        int length=8;
        foreach (var cell in cells) length=checked(length+13+cell.Count*8);
        primaryBytes=length-2;
        ushort mask=0;
        if (patches!=null)
            for (int i=0;i<patches.Length;i++)
                if (patches[i] is {} patch)
                {
                    mask|=(ushort)(1<<i);
                    length=checked(length+5+patch.Indices.Length);
                    foreach (var cell in patch.Palette) length=checked(length+13+cell.Count*8);
                }
        // Encode directly into the retained v4 blob. A growing MemoryStream
        // otherwise allocates and copies the same run payload several times.
        Data=new byte[length];
        Data[0]=Version; Data[1]=(byte)cells.Length;
        BinaryPrimitives.WriteInt32LittleEndian(Data.AsSpan(2),floor);
        int offset=6;
        foreach (var cell in cells) WriteCell(cell);
        BinaryPrimitives.WriteUInt16LittleEndian(Data.AsSpan(offset),mask); offset+=2;
        if (patches!=null)
            foreach (var patch in patches)
            {
                if (patch==null) continue;
                BinaryPrimitives.WriteInt32LittleEndian(Data.AsSpan(offset),patch.Floor); offset+=4;
                Data[offset++]=(byte)patch.Palette.Length;
                foreach (var cell in patch.Palette) WriteCell(cell);
                patch.Indices.CopyTo(Data,offset); offset+=patch.Indices.Length;
            }

        void WriteCell(Cell cell)
        {
            var p=cell.Ground;
            var target=Data.AsSpan(offset,13);
            BinaryPrimitives.WriteUInt16LittleEndian(target,(ushort)p.Height);
            BinaryPrimitives.WriteInt32LittleEndian(target[2..],p.Rgb);
            BinaryPrimitives.WriteInt32LittleEndian(target[6..],p.Material);
            target[10]=(byte)(cell.X+Unit*cell.Z);
            BinaryPrimitives.WriteUInt16LittleEndian(target[11..],(ushort)cell.Count);
            offset+=13;
            foreach (var run in Runs(cell))
            {
                var encoded=Data.AsSpan(offset,8);
                BinaryPrimitives.WriteUInt16LittleEndian(encoded,(ushort)run.Bottom);
                BinaryPrimitives.WriteUInt16LittleEndian(encoded[2..],(ushort)run.Top);
                BinaryPrimitives.WriteInt32LittleEndian(encoded[4..],run.Material);
                offset+=8;
            }
        }
    }

    public FarSurface(byte[] data)
    {
        if (data.Length is <19 or >MaxBytes || data[0] is <2 or >Version || data[1] is not (1 or 16))
            throw new InvalidDataException("Invalid distant voxel header.");
        Data=data;
        Floor=BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(2));
        if (Floor is < -1 or > 65534) throw new InvalidDataException("Invalid distant section floor.");
        cells=new Cell[data[1]];
        // Current cache pages keep validated slices of the original blob. Legacy
        // upgrade code needs stable run indices while it appends new observations.
        var decoded=data[0]==Version && BitConverter.IsLittleEndian ? null : new List<Run>();
        using var input=new BinaryReader(new MemoryStream(data,6,data.Length-6,false));
        for (int i=0;i<cells.Length;i++) cells[i]=ReadCell(Floor);
        primaryBytes=6+(int)input.BaseStream.Position;
        int mask=data[0]>=3 ? input.ReadUInt16() : 0;
        if (mask!=0) patches=new Patch?[16];
        for (int i=0;i<16;i++)
        {
            if ((mask&(1<<i))==0) continue;
            int floor=input.ReadInt32();
            if (floor!=-1 && floor!=Floor) throw new InvalidDataException("Invalid detail floor.");
            if (data[0]==3)
            {
                var common=ReadCell(floor);
                int n=input.ReadByte();
                if (n is <1 or >16) throw new InvalidDataException("Invalid sparse detail count.");
                var oldPalette=new Cell[n+1]; oldPalette[0]=common;
                var oldIndices=new byte[64];
                for (byte j=1;j<=n;j++)
                {
                    int key=input.ReadByte();
                    if (key>=64 || oldIndices[key]!=0) throw new InvalidDataException("Invalid sparse detail coordinate.");
                    oldIndices[key]=j; oldPalette[j]=ReadCell(floor);
                }
                patches![i]=new(floor,oldPalette,oldIndices);
                continue;
            }
            int count=input.ReadByte();
            if (count is <1 or >64) throw new InvalidDataException("Invalid profile palette.");
            var palette=new Cell[count];
            for (int j=0;j<count;j++) palette[j]=ReadCell(floor);
            byte[] indices=count==1 ? [] : input.ReadBytes(64);
            if (count>1 && (indices.Length!=64 || indices.Any(id=>id>=count))) throw new InvalidDataException("Invalid profile index.");
            patches![i]=new(floor,palette,indices);
        }
        if (input.BaseStream.Position!=input.BaseStream.Length) throw new InvalidDataException("Trailing distant voxel data.");
        runs=decoded?.ToArray();
        patchBytes=PatchBytes(patches);

        Cell ReadCell(int floor)
        {
            int height=input.ReadUInt16(),rgb=input.ReadInt32(),id=input.ReadInt32();
            int offset=input.ReadByte(),count=input.ReadUInt16();
            if (id is < -16777215 or >16777215 || offset>=64 || count*8>input.BaseStream.Length-input.BaseStream.Position)
                throw new InvalidDataException("Invalid distant voxel cell.");
            int start=6+(int)input.BaseStream.Position;
            var cell=new Cell(new(height,rgb,id),offset%Unit,offset/Unit,decoded?.Count??start,count);
            var packed=decoded==null ? MemoryMarshal.Cast<byte,Run>(data.AsSpan(start,count*8)) : default;
            int end=Math.Max(0,floor);
            for (int j=0;j<count;j++)
            {
                var run=decoded==null ? packed[j] : new Run(input.ReadUInt16(),input.ReadUInt16(),input.ReadInt32());
                if (run.Bottom<end || run.Top<=run.Bottom || run.Material is <=0 or >16777215)
                    throw new InvalidDataException("Invalid distant voxel run.");
                decoded?.Add(run); end=run.Top;
            }
            if (decoded==null) input.BaseStream.Position+=count*8;
            return cell;
        }
    }

    // Include the lazy screen-space error table in the cache budget.
    private static int PatchBytes(Patch?[]? values)=>values==null?0:160+values.Sum(p=>p==null?0:208+40*p.Palette.Length+p.Indices.Length+p.Sizes.Length);

    // A newly surveyed archive may fill gaps in a live observation, but an
    // observed solid or air interval can also reflect a more recent edit.
    internal bool ContainsObservations(FarSurface older)
    {
        if (!AllProfilesMeasured || older.Measured && Floor>older.Floor) return false;
        for (int z=0;z<32;z++)
        for (int x=0;x<32;x++)
        {
            bool detail=older.TryDetail(x,z,out var observed,out int bottom,out _);
            if (!detail)
            {
                observed=older.CellAt(x,z);
                if ((x&7)!=observed.X || (z&7)!=observed.Z) continue;
                bottom=older.Floor;
            }
            if (!TryDetail(x,z,out var cell,out _,out _)) cell=CellAt(x,z);
            var known=older.Runs(observed);
            var fresh=Runs(cell);
            int j=0;
            foreach (var run in known)
            {
                while (j<fresh.Length && fresh[j].Top<=run.Bottom) j++;
                if (j==fresh.Length || fresh[j].Bottom>run.Bottom || fresh[j].Top<run.Top || fresh[j].Material!=run.Material)
                    return false;
            }
            if (bottom<0) continue;
            // Clipping to the old capture floor must reproduce every air gap too.
            j=0;
            foreach (var run in fresh)
            {
                if (run.Top<=bottom) continue;
                if (j==known.Length || new Run(Math.Max(bottom,run.Bottom),run.Top,run.Material)!=known[j++]) return false;
            }
            if (j!=known.Length) return false;
        }
        return true;
    }

    // Compare each certified vertical interval at its original position. A
    // client's atlas tint and an older packet's sampling density can differ.
    internal bool MatchesVolume(VoxelVolume volume)
    {
        if (!Measured) return true;
        if (Floor<volume.Bottom || Floor>=volume.Top) return false;
        for (int z=0;z<32;z+=Unit)
        for (int x=0;x<32;x+=Unit)
        {
            var sample=CellAt(x,z);
            if (!Matches(sample,x+sample.X,z+sample.Z)) return false;
            if (patches?[z/8*4+x/8] is not {Floor:>=0} patch) continue;
            for (int key=0;key<64;key++)
                if (!Matches(patch.At(key&7,key>>3),x+(key&7),z+(key>>3))) return false;
        }
        return true;

        bool Matches(Cell cell,int x,int z)
        {
            var measured=Runs(cell);
            if (!measured.IsEmpty && measured[^1].Top>volume.Top) return false;
            int index=0;
            for (int y=Floor;y<volume.Top;y++)
            {
                while (index<measured.Length && y>=measured[index].Top) index++;
                int id=index<measured.Length && y>=measured[index].Bottom ? measured[index].Material : 0;
                if (id!=volume.Get(x,y,z)) return false;
            }
            return true;
        }
    }

    public static FarSurface From(SurfaceColumn column)
    {
        if (column.Volume is {} vol) return Capture(column,vol.Bottom,vol.Top,vol.Get);
        if (column.FarVoxels is not {} old) return Capture(column,-1,0,null);
        if (old.Data[0]==Version) return old;
        var upgraded=old.runs!.ToList();
        // V3 stored the full footprint in the patches it could encode.
        // Keep those observations. Elsewhere only the primary ray and the
        // per-block surface/cover are known until the original save is read.
        var detail=FindPatches(column,-1,0,null,upgraded,old.patches,preservePrimary:old.Measured);
        return new(old.cells,upgraded.ToArray(),old.Floor,detail);
    }

    public static FarSurface Capture(SurfaceColumn column,int floor,int ceiling,Func<int,int,int,int>? blockAt)
    {
        var cells=new Cell[16];
        var runs=new List<Run>(64);
        for (int z=0;z<32;z+=Unit)
        for (int x=0;x<32;x+=Unit)
        {
            int index=z/Unit*4+x/Unit,first=runs.Count;
            int water=0,land=0;
            for (int dz=0;dz<Unit;dz++)
            for (int dx=0;dx<Unit;dx++)
            {
                var p=column.Sample(x+dx,z+dz);
                if (p.Height>0) { if (p.Material<0) water++; else land++; }
            }
            if (blockAt==null && water+land<64) continue;
            var (sx,sz)=Representative(column,x,z,water>=land && water>0);
            var ground=column.Sample(x+sx,z+sz);
            if (blockAt!=null)
            {
                int start=floor,current=0;
                for (int y=floor;y<ceiling;y++)
                {
                    int id=blockAt(x+sx,y,z+sz);
                    if (id<0) throw new InvalidDataException("Missing section in distant voxel sample.");
                    if (id==current) continue;
                    if (current>0) runs.Add(new(start,y,current));
                    start=y; current=id;
                }
                if (current>0) runs.Add(new(start,ceiling,current));
            }
            else KnownRuns(column,x+sx,z+sz,runs);
            cells[index]=new(ground,sx,sz,first,runs.Count-first);
        }
        var data=CollectionsMarshal.AsSpan(runs);
        bool uniform=true;
        for (int i=1;i<cells.Length && uniform;i++)
            uniform=(cells[i] with {First=0})==cells[0] &&
                data.Slice(cells[i].First,cells[i].Count).SequenceEqual(data[..cells[0].Count]);
        if (uniform)
        {
            cells=[cells[0]];
            runs.RemoveRange(cells[0].Count,runs.Count-cells[0].Count);
        }
        var patches=FindPatches(column,floor,ceiling,blockAt,runs);
        return new(cells,runs.ToArray(),floor,patches);
    }

    private static Patch?[]? FindPatches(SurfaceColumn column,int floor,int ceiling,Func<int,int,int,int>? blockAt,
        List<Run> runs,Patch?[]? previous=null,bool preservePrimary=false)
    {
        Patch?[]? result=previous?.ToArray();
        var profile=new List<Run>(12);
        var palette=new List<Cell>(16);
        var candidates=new Dictionary<(SurfacePoint Ground,int Hash),int>();
        var nextCandidate=new int[64];
        var keys=new byte[64];
        int payload=8+16*13+runs.Count*8;
        for (int z=0;z<32;z+=Unit)
        for (int x=0;x<32;x+=Unit)
        {
            int patchIndex=z/Unit*4+x/Unit;
            if (result?[patchIndex] is {} retained)
            {
                payload+=5+retained.Palette.Length*13+retained.Indices.Length;
                continue;
            }
            int first=runs.Count;
            // A pathological modded column can exceed the wire limit with full
            // occupancy. Its recorded surface and cover still fit in that case.
            var patch=ReadPatch(blockAt);
            if (patch!=null && payload+Bytes(patch)>MaxBytes-48*1024 && blockAt!=null)
            {
                runs.RemoveRange(first,runs.Count-first);
                patch=ReadPatch(null);
            }
            if (patch!=null)
            {
                (result??=new Patch?[16])[patchIndex]=patch;
                payload+=Bytes(patch);
            }
            int Bytes(Patch p)=>5+13*p.Palette.Length+p.Indices.Length+8*(runs.Count-first);

            Patch? ReadPatch(Func<int,int,int,int>? read)
            {
                palette.Clear();
                candidates.Clear();
                for (int i=0;i<64;i++)
                {
                    int sx=x+(i&7),sz=z+(i>>3);
                    var ground=column.Sample(sx,sz);
                    profile.Clear();
                    if (read==null) KnownRuns(column,sx,sz,profile);
                    else
                    {
                        int bottom=floor,id=0;
                        for (int y=floor;y<ceiling;y++)
                        {
                            int next=read(sx,y,sz);
                            if (next<0) throw new InvalidDataException("Missing section in distant block detail.");
                            if (next==id) continue;
                            if (id>0) profile.Add(new(bottom,y,id));
                            bottom=y; id=next;
                        }
                        if (id>0) profile.Add(new(bottom,ceiling,id));
                    }
                    int hash=17;
                    foreach (var run in profile) hash=unchecked(((hash*31+run.Material)*31+run.Top)*31+run.Bottom);
                    var key=(ground,hash);
                    int head=candidates.GetValueOrDefault(key,-1);
                    int index=head;
                    while (index>=0)
                    {
                        var candidate=palette[index];
                        if (CollectionsMarshal.AsSpan(runs).Slice(candidate.First,candidate.Count)
                            .SequenceEqual(CollectionsMarshal.AsSpan(profile))) break;
                        index=nextCandidate[index];
                    }
                    if (index<0)
                    {
                        index=palette.Count;
                        candidates[key]=index; nextCandidate[index]=head;
                        palette.Add(new(ground,i&7,i>>3,runs.Count,profile.Count));
                        runs.AddRange(profile);
                    }
                    keys[i]=(byte)index;
                }
                // A uniform native model or separate above-ground run has a
                // one-block footprint at every position, even in a full stand.
                var common=palette[0];
                if (!preservePrimary && (read!=null || floor<0) && palette.Count==1 && column.CoverAt(x,z).Material==0 &&
                    (common.Count==0 || runs[common.First+common.Count-1].Top<=common.Ground.Height))
                {
                    runs.RemoveRange(first,runs.Count-first);
                    return null;
                }
                return new(read==null?-1:floor,palette.ToArray(),palette.Count==1?[]:keys.ToArray());
            }
        }
        return result;
    }

    private static (int X,int Z) Representative(SurfaceColumn column,int x,int z,bool wet)
    {
        int best=int.MaxValue,sx=4,sz=4;
        for (int dz=0;dz<Unit;dz++)
        for (int dx=0;dx<Unit;dx++)
        {
            var p=column.Sample(x+dx,z+dz);
            int score=(dx-4)*(dx-4)+(dz-4)*(dz-4);
            if (p.Height==0) score+=256;
            if ((p.Material<0)!=wet) score+=128;
            if (column.HasCover && column.CoverAt(x+dx,z+dz).Material==0) score+=64;
            if (score<best) { best=score; sx=dx; sz=dz; }
        }
        return (sx,sz);
    }

    // Older observations certify the top block and these cover runs only.
    internal static void KnownRuns(SurfaceColumn col,int x,int z,List<Run> result)
    {
        int first=result.Count;
        var p=col.Sample(x,z);
        if (p.Height>0 && p.Material!=0) result.Add(new((int)p.Height-1,(int)p.Height,Math.Abs(p.Material)));
        for (var layer=CoverLayer.Crown;layer<=CoverLayer.Wood;layer++)
        {
            var cover=col.CoverAt(x,z,layer);
            if (cover.Material!=0) result.Add(new(cover.Base,(int)cover.Height,cover.Material));
        }
        if (result.Count-first>1) result.Sort(first,result.Count-first,RunOrder);
    }
    private static readonly IComparer<Run> RunOrder=Comparer<Run>.Create(static (a,b)=>a.Bottom.CompareTo(b.Bottom));
}
