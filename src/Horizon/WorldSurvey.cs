using System.Buffers.Binary;
using Microsoft.Data.Sqlite;
using ProtoBuf;
using Vintagestory.API.Client;
using Vintagestory.API.Common;

namespace TerraVista;

[ProtoContract]
internal sealed class SurveyRequest
{
    [ProtoMember(1)] public int X { get; set; }
    [ProtoMember(2)] public int Z { get; set; }
    [ProtoMember(3)] public long Ticket { get; set; }
    [ProtoMember(4)] public int Radius { get; set; }
    [ProtoMember(5)] public int Step { get; set; } = 16;
    [ProtoMember(6)] public bool IncludeVoxels { get; set; }
    [ProtoMember(7)] public byte[]? Columns { get; set; }
}

[ProtoContract]
internal sealed class SurveyReply
{
    [ProtoMember(1)] public int X { get; set; }
    [ProtoMember(2)] public int Z { get; set; }
    [ProtoMember(3)] public long Ticket { get; set; }
    [ProtoMember(4)] public int Limit { get; set; }
    [ProtoMember(5)] public byte[]? Checked { get; set; }
    [ProtoMember(6)] public byte[]? Samples { get; set; }
    [ProtoMember(7)] public byte[]? Missing { get; set; }
    [ProtoMember(8)] public int Step { get; set; } = 16;
    [ProtoMember(9)] public byte[]? Voxels { get; set; }
    [ProtoMember(10)] public bool GeneratesMissing { get; set; }
}

// Each 1024-block page carries measured top samples and material profiles at
// several horizontal resolutions. Zero denotes air at every resolution.
internal static class WorldSurvey
{
    public const int Size=1024, Columns=Size/32, Count=Columns*Columns, ColumnBytes=4*6, Bytes=Count*ColumnBytes;
    internal const int MinStep=1, MeshSize=256, FineBatch=16;
    internal const int MaxInFlight=4;
    // A sampled ray is extended over its footprint. Keep that footprint
    // subpixel so a distant ridge cannot turn into a readable square pillar.
    internal const double VoxelPixels=1;
    internal static int Rays(int step)=>(32/step)*(32/step);
    internal static int ColumnSize(int step)=>Rays(step)*6;
    internal static int PageSize(int step)=>Count*ColumnSize(step);
    // Chiseled blocks are rendered from block-entity geometry, not the unit
    // cube declared by their block definition. A world survey only stores
    // block IDs and cannot reproduce that geometry. Instance meshes captured
    // from the native renderer are handled separately from this coarse survey.
    internal static bool HasDynamicShape(string? blockClass,string? entityClass) =>
        string.Equals(blockClass,"BlockChisel",StringComparison.OrdinalIgnoreCase) ||
        string.Equals(blockClass,"BlockMicroBlock",StringComparison.OrdinalIgnoreCase) ||
        string.Equals(blockClass,"BlockClutter",StringComparison.OrdinalIgnoreCase) ||
        string.Equals(blockClass,"BlockClutterBookshelf",StringComparison.OrdinalIgnoreCase) ||
        string.Equals(blockClass,"BlockClutterBookshelfWithLore",StringComparison.OrdinalIgnoreCase) ||
        string.Equals(blockClass,"BlockBarrel",StringComparison.OrdinalIgnoreCase) ||
        string.Equals(entityClass,"Chisel",StringComparison.OrdinalIgnoreCase) ||
        string.Equals(entityClass,"MicroBlock",StringComparison.OrdinalIgnoreCase) ||
        string.Equals(entityClass,"Clutter",StringComparison.OrdinalIgnoreCase) ||
        string.Equals(entityClass,"Barrel",StringComparison.OrdinalIgnoreCase);

    internal static bool IncludeInSurvey(int id,bool missing,EnumDrawType drawType,EnumBlockMaterial material,
        bool sideOpaque,string? blockClass,string? entityClass) =>
        !missing && !VoxelModels.HiddenFromLod(id,drawType,blockClass,entityClass) && !HasDynamicShape(blockClass,entityClass) &&
        (material!=EnumBlockMaterial.Plant || sideOpaque);

    internal static bool[] VisibleBlocks(IList<Block> blocks)=>blocks.Select(b=>b!=null && IncludeInSurvey(b.Id,b.IsMissing,
        b.DrawType,b.BlockMaterial,b.SideOpaque.All,b.Class,b.EntityClass)).ToArray();
    internal static HorizonTile Tile(ColumnPos p)=>new(p.X*32 & -Size,p.Z*32 & -Size,Size);
    internal static HorizonTile MeshTile(ColumnPos p)=>new(p.X*32 & -MeshSize,p.Z*32 & -MeshSize,MeshSize);
    internal static int Index(ColumnPos p)=>(p.Z&(Columns-1))*Columns+(p.X&(Columns-1));
    internal static bool Has(byte[] mask,int i)=>(mask[i>>3]&(1<<(i&7)))!=0;
    internal static void Mark(byte[] mask,int i)=>mask[i>>3]|=(byte)(1<<(i&7));
    internal static bool InRange(int x,int z,double centerX,double centerZ,int radius)
    {
        double dx=x*32+16-centerX,dz=z*32+16-centerZ;
        return dx*dx+dz*dz<=(double)radius*radius;
    }

    internal readonly record struct Sample(int Height,int Block);
    public static Sample Read(ReadOnlySpan<byte> data,int ray)
    {
        var s=data[(ray*6)..];
        return new(BinaryPrimitives.ReadUInt16LittleEndian(s),BinaryPrimitives.ReadInt32LittleEndian(s[2..]));
    }
    public static void Write(Span<byte> data,int ray,int height,int block)
    {
        var s=data[(ray*6)..];
        BinaryPrimitives.WriteUInt16LittleEndian(s,checked((ushort)height));
        BinaryPrimitives.WriteInt32LittleEndian(s[2..],block);
    }
    // Start near the player, then interleave distant pages across the footprint.
    // An isolated generated mountain need not wait for every empty ring.
    internal static int PageOrder(HorizonTile a,HorizonTile b,int x,int z)
    {
        int Band(HorizonTile t)=>t.DistanceSquared(x,z)<=(double)(Size*2)*(Size*2) ? 0 : 1;
        static uint Hash(HorizonTile t)=>unchecked(((uint)(t.X/Size)*0x9E3779B9u)^((uint)(t.Z/Size)*0x85EBCA6Bu));
        int band=Band(a).CompareTo(Band(b));
        if (band!=0) return band;
        return Band(a)==0 ? a.DistanceSquared(x,z).CompareTo(b.DistanceSquared(x,z)) : Hash(a).CompareTo(Hash(b));
    }

    public static void SampleColumn(SurfaceColumn col,Span<byte> result,bool[]? visible,int step=16)
    {
        bool Draws(int id)=>id>0 && (visible==null || (uint)id<visible.Length && visible[id]);
        int width=32/step;
        for (int i=0;i<width*width;i++)
        {
            int x=step/2+(i%width)*step,z=step/2+(i/width)*step;
            var g=col.Sample(x,z);
            var crown=col.CoverAt(x,z);
            int height=(int)g.Height,block=Math.Abs(g.Material);
            if (!Draws(block)) { height=0; block=0; }
            if (crown.Height>height)
            {
                if (Draws(crown.Material)) { height=(int)crown.Height; block=crown.Material; }
                else if (col.Volume is {} volume)
                {
                    for (int y=Math.Min((int)crown.Height-2,volume.Top-1);y>=Math.Max(height,volume.Bottom);y--)
                    {
                        int id=volume.Get(x,y,z);
                        if (Draws(id)) { height=y+1; block=id; break; }
                    }
                }
                else
                {
                    var leaves=col.CoverAt(x,z,CoverLayer.Foliage);
                    var wood=col.CoverAt(x,z,CoverLayer.Wood);
                    if (leaves.Height>height && Draws(leaves.Material)) { height=(int)leaves.Height; block=leaves.Material; }
                    if (wood.Height>height && Draws(wood.Material)) { height=(int)wood.Height; block=wood.Material; }
                }
            }
            Write(result,i,height,block);
        }
    }
}

// Lives on the terrain worker. Old caches migrate one requested page at a time,
// using just their surface prefix. Writes to live columns share the existing
// store transaction. The database is already scoped to the world's identifier.
internal sealed class SurveyCache(SqliteConnection db,SurfaceStore store,bool[]? visible,byte[]? voxelPriorities=null)
{
    private sealed class Page
    {
        public byte[]? Data;
        public SurveyVoxels?[]? Voxels;
        public bool Dirty, Legacy, HasColumns;
        public long Bytes, VoxelBytes;
        public int EvictionCursor;
        public readonly HashSet<int> Changed=[];
        public readonly HashSet<int> Loaded=[];
    }
    private readonly Dictionary<(HorizonTile Tile,int Step),Page> pages=[];
    private readonly Queue<(HorizonTile Tile,int Step)> order=new();
    private readonly HashSet<(HorizonTile Tile,int Step)> dirty=[];
    private readonly Dictionary<HorizonTile,bool> knownPages=[];
    private readonly Dictionary<FarSurface,SurveyVoxels> measured=[];
    private readonly Queue<FarSurface> measuredOrder=new();
    private long measuredBytes;
    private readonly Dictionary<(SurveyVoxels Source,int Step),SurveyVoxels> reduced=[];
    private readonly Queue<(SurveyVoxels Source,int Step)> reducedOrder=new();
    private long reducedBytes;
    private readonly Dictionary<SurveyVoxels,ExteriorAir?> exterior=[];
    private readonly Queue<SurveyVoxels> exteriorOrder=new();
    private long exteriorBytes;
    private long resident;
    public int DiskHits { get; private set; }
    internal long ResidentBytes=>resident+measuredBytes+reducedBytes+exteriorBytes;
    private readonly byte[] priorities=voxelPriorities ?? visible?.Select(v=>v ? (byte)3 : (byte)0).ToArray() ?? [];

    private Page Get(HorizonTile t,int step=16)
    {
        var key=(t,step);
        if (pages.TryGetValue(key,out var page)) return page;
        while (order.Count>0 && (order.Count>=128 || resident>=64L*1024*1024))
        {
            var oldest=order.Dequeue();
            Flush(oldest);
            resident-=pages[oldest].Bytes;
            pages.Remove(oldest);
        }
        order.Enqueue(key); pages[key]=page=new();
        using var cmd=db.CreateCommand();
        cmd.Transaction=store.Transaction;
        cmd.CommandText=step==16 ? "SELECT samples FROM worldsurvey WHERE x=$x AND z=$z" :
            "SELECT samples FROM surveydetail WHERE x=$x AND z=$z AND step=$step";
        cmd.Parameters.AddWithValue("$x",t.X); cmd.Parameters.AddWithValue("$z",t.Z);
        if (step!=16) cmd.Parameters.AddWithValue("$step",step);
        if (cmd.ExecuteScalar() is byte[] data && data.Length==WorldSurvey.PageSize(step)) { page.Data=data; DiskHits++; }
        else if (step==16 && store.MayHaveRegion(t))
        {
            for (int i=0;i<WorldSurvey.Count;i++)
            {
                var p=new ColumnPos(t.X/32+i%WorldSurvey.Columns,t.Z/32+i/WorldSurvey.Columns);
                if (!store.HasCoverage(p) || store.Get(p,true) is not {} col) continue;
                page.Data??=new byte[WorldSurvey.Bytes];
                WorldSurvey.SampleColumn(col,page.Data.AsSpan(i*WorldSurvey.ColumnBytes),visible);
            }
            if (page.Data!=null) Mark(key,page);
        }
        cmd.CommandText="SELECT samples FROM surveyvolume WHERE x=$x AND z=$z AND step=$step";
        if (step==16) cmd.Parameters.AddWithValue("$step",step);
        if (cmd.ExecuteScalar() is byte[] voxels)
        {
            try
            {
                page.Voxels=SurveyVoxels.Decode(voxels,step);
                DiskHits++;
                page.VoxelBytes=page.Voxels.Sum(v=>v?.ResidentBytes??0);
                page.Legacy=true;
                for (int i=0;i<page.Voxels.Length;i++) if (page.Voxels[i]!=null) page.Changed.Add(i);
                page.Dirty=true; dirty.Add(key);
            }
            catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { }
        }
        cmd.CommandText="SELECT 1 FROM surveycolumn WHERE x=$x AND z=$z AND step=$step LIMIT 1";
        page.HasColumns=cmd.ExecuteScalar()!=null;
        Measure(page);
        return page;
    }

    private void Measure(Page page)
    {
        long size=(page.Data?.Length??0)+(page.Voxels?.Length??0)*8L+page.VoxelBytes;
        resident+=size-page.Bytes;
        page.Bytes=size;
    }
    private static void SetColumn(Page page,int index,SurveyVoxels? column)
    {
        page.VoxelBytes+=(column?.ResidentBytes??0)-(page.Voxels?[index]?.ResidentBytes??0);
        if (column!=null || page.Voxels!=null) (page.Voxels??=new SurveyVoxels?[WorldSurvey.Count])[index]=column;
    }

    // A page can keep growing after Get has admitted it. Release decoded
    // columns between mesh jobs, after persisting any overrides they contain.
    public void Trim(long limit=64L<<20)
    {
        if (resident<=limit) return;
        foreach (var key in order)
        {
            var page=pages[key];
            if (page.VoxelBytes==0) continue;
            Flush(key);
            for (int scan=0;scan<WorldSurvey.Count && resident>limit;scan++)
            {
                int index=page.EvictionCursor;
                page.EvictionCursor=(index+1)%WorldSurvey.Count;
                if (page.Voxels?[index]==null) continue;
                SetColumn(page,index,null);
                page.Loaded.Remove(index);
                Measure(page);
            }
            if (resident<=limit) return;
        }
        while (order.Count>1 && resident>limit)
        {
            var oldest=order.Dequeue();
            Flush(oldest);
            resident-=pages[oldest].Bytes;
            pages.Remove(oldest);
        }
    }
    private void Mark((HorizonTile Tile,int Step) key,Page p)
    {
        knownPages[key.Tile]=true;
        Measure(p); p.Dirty=true; dirty.Add(key);
    }
    public byte[]? Read(HorizonTile t,int step=16)=>Get(t,step).Data;
    // Fine pages can contain hundreds of MiB of cave intervals. Decode only
    // the columns needed by a render patch and its shared borders.
    private void LoadColumn(Page page,HorizonTile tile,int step,int index)
    {
        if (!page.Loaded.Add(index) || !page.HasColumns) return;
        if (ReadColumnBlob(tile,step,index) is not {} blob) return;
        try
        {
            SetColumn(page,index,blob.Length==0 ? null : SurveyVoxels.DecodeColumn(blob,step));
            if (blob.Length!=0) DiskHits++;
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { }
        Measure(page);
    }
    private byte[]? ReadColumnBlob(HorizonTile tile,int step,int index)
    {
        using var cmd=db.CreateCommand();
        cmd.Transaction=store.Transaction;
        cmd.CommandText="SELECT samples FROM surveycolumn WHERE x=$x AND z=$z AND step=$step AND c=$c";
        cmd.Parameters.AddWithValue("$x",tile.X); cmd.Parameters.AddWithValue("$z",tile.Z);
        cmd.Parameters.AddWithValue("$step",step); cmd.Parameters.AddWithValue("$c",index);
        return cmd.ExecuteScalar() as byte[];
    }
    private bool ReplaceColumn(Page page,HorizonTile tile,int step,int index,SurveyVoxels? next)
    {
        var old=page.Voxels?[index];
        bool same=next!=null ? next.SameAs(old) : old==null;
        if (!page.Loaded.Contains(index) && page.HasColumns && ReadColumnBlob(tile,step,index) is {} blob)
            same=blob.Length==0 ? next==null : next!=null && SurveyVoxels.MatchesColumn(blob,next);
        SetColumn(page,index,next);
        page.Loaded.Add(index);
        return !same;
    }
    public SurveyVoxels? ReadVoxel(ColumnPos p,int step)
    {
        var tile=WorldSurvey.Tile(p);
        var page=Get(tile,step);
        int index=WorldSurvey.Index(p);
        LoadColumn(page,tile,step,index);
        return page.Voxels?[index];
    }
    // Distance selects draw/material budgets, not permission to discard an
    // already measured contour. Old coarse pages may coexist with exact data.
    public SurveyVoxels? ReadFinest(ColumnPos p)
    {
        var fine=ReadVoxel(p,WorldSurvey.MinStep);
        if (fine is {Step:1,MeasuredHeights:true,Floor:>=0}) return fine;
        if (store.HasCoverage(p) && ReadMeasured(p) is {} measured)
        {
            // Older surface caches can contain complete profiles without a
            // unit-resolution survey row. Promote once, so eviction/restart
            // does not repeatedly decode the volume and rebuild FarSurface.
            var tile=WorldSurvey.Tile(p);
            var page=Get(tile,WorldSurvey.MinStep);
            int index=WorldSurvey.Index(p);
            SetColumn(page,index,measured);
            page.Loaded.Add(index);
            page.Changed.Add(index);
            Mark((tile,WorldSurvey.MinStep),page);
            return measured;
        }
        for (int step=2;step<=16;step*=2)
            if (ReadVoxel(p,step) is {} available) return available;
        return fine;
    }
    public SurveyVoxels? ReadMeasured(ColumnPos p)
    {
        if (store.GetFar(p) is not {AllProfilesMeasured:true} surface) return null;
        // SurfaceStore replaces this immutable object when a column changes.
        // Reuse its conversion across neighboring patches and LOD rebuilds.
        if (measured.TryGetValue(surface,out var column)) return column;
        column=SurveyVoxels.FromMeasured(surface,priorities);
        long bytes=surface.Bytes+column.ResidentBytes;
        while (measuredOrder.Count>0 && (measuredOrder.Count>=128 || measuredBytes+bytes>(8L<<20)))
        {
            var oldest=measuredOrder.Dequeue();
            measuredBytes-=oldest.Bytes+measured[oldest].ResidentBytes;
            measured.Remove(oldest);
        }
        if (bytes<=(8L<<20))
        {
            measuredOrder.Enqueue(surface);
            measured.Add(surface,column);
            measuredBytes+=bytes;
        }
        return column;
    }
    // Immutable source identity invalidates a reduction when a column changes.
    // Repeated neighboring meshes and FOV changes reuse the same exact profiles.
    // Account for retained sources too, even if another cache also owns them.
    public SurveyVoxels Coarsen(SurveyVoxels source,int step)
    {
        if(step<=source.Step) return source;
        var key=(source,step);
        if(reduced.TryGetValue(key,out var result)) return result;
        result=source.Coarsen(step,priorities);
        long bytes=source.ResidentBytes+result.ResidentBytes+128;
        while(reducedOrder.Count>0 && (reducedOrder.Count>=1024 || reducedBytes+bytes>(8L<<20)))
        {
            var oldest=reducedOrder.Dequeue();
            reducedBytes-=oldest.Source.ResidentBytes+reduced[oldest].ResidentBytes+128;
            reduced.Remove(oldest);
        }
        if(bytes<=(8L<<20))
        {
            reduced.Add(key,result); reducedOrder.Enqueue(key); reducedBytes+=bytes;
        }
        return result;
    }
    public SurveyVoxels?[]? ReadVoxels(HorizonTile tile,int step=16)
    {
        var page=Get(tile,step);
        for (int i=0;i<WorldSurvey.Count;i++) LoadColumn(page,tile,step,i);
        return page.Voxels;
    }
    public ExteriorAir? Exterior(SurveyVoxels source,VoxelModels models)
    {
        if(source.Step!=1 || !source.MeasuredHeights || source.Floor<0) return null;
        if(exterior.TryGetValue(source,out var found)) return found;
        found=ExteriorAir.Build(source,models);
        long bytes=source.ResidentBytes+(found?.Bytes??0)+128;
        while(exteriorOrder.Count>0 && (exteriorOrder.Count>=128 || exteriorBytes+bytes>(8L<<20)))
        {
            var old=exteriorOrder.Dequeue();
            exteriorBytes-=old.ResidentBytes+(exterior[old]?.Bytes??0)+128;
            exterior.Remove(old);
        }
        if(bytes<=(8L<<20)) { exterior.Add(source,found); exteriorOrder.Enqueue(source); exteriorBytes+=bytes; }
        return found;
    }
    // A cache miss is remembered until Mark publishes data for this page.
    // A page we have not looked up yet is still eligible for a first mesh.
    public bool KnownEmpty(HorizonTile t)=>knownPages.TryGetValue(t,out bool present) && !present;

    public bool HasPage(HorizonTile t)
    {
        if (knownPages.TryGetValue(t,out bool present)) return present;
        if (store.MayHaveRegion(t)) return knownPages[t]=true;
        using var cmd=db.CreateCommand();
        cmd.Transaction=store.Transaction;
        cmd.CommandText="SELECT EXISTS(SELECT 1 FROM worldsurvey WHERE x=$x AND z=$z) OR "+
            "EXISTS(SELECT 1 FROM surveydetail WHERE x=$x AND z=$z) OR "+
            "EXISTS(SELECT 1 FROM surveyvolume WHERE x=$x AND z=$z) OR "+
            "EXISTS(SELECT 1 FROM surveycolumn WHERE x=$x AND z=$z)";
        cmd.Parameters.AddWithValue("$x",t.X); cmd.Parameters.AddWithValue("$z",t.Z);
        return knownPages[t]=Convert.ToInt32(cmd.ExecuteScalar())!=0;
    }
    public void Observe(ColumnPos p,SurfaceColumn? col)
    {
        var t=WorldSurvey.Tile(p);
        // Persist complete local observations at their original block spacing.
        // Previously a new column with no fine page was written only at step16;
        // retreat then selected that lossy page even though capture was exact.
        int finest=col?.Volume!=null || col?.FarVoxels is {AllProfilesMeasured:true} ? 1 : 16;
        for (int step=WorldSurvey.MinStep;finest!=1 && step<16;step*=2)
        {
            var page=Get(t,step);
            if (ReadVoxel(p,step)!=null || page.Data!=null) { finest=step; break; }
        }
        var voxel=SurveyVoxels.FromSurface(col,finest,priorities);
        for (int step=finest;step<=16;step*=2) Update(step);
        void Update(int step)
        {
            var page=Get(t,step);
            LoadColumn(page,t,step,WorldSurvey.Index(p));
            if (step!=finest && step!=16 && page.Data==null && page.Voxels==null && !page.HasColumns) return;
            bool changed=false;
            if (step==16 || page.Data!=null)
            {
                int size=WorldSurvey.ColumnSize(step);
                Span<byte> value=stackalloc byte[size];
                value.Clear();
                if (col!=null) WorldSurvey.SampleColumn(col,value,visible,step);
                if (page.Data==null && !value.ContainsAnyExcept((byte)0) && voxel==null) return;
                var old=(page.Data??=new byte[WorldSurvey.PageSize(step)]).AsSpan(WorldSurvey.Index(p)*size,size);
                changed=!value.SequenceEqual(old);
                if (changed) value.CopyTo(old);
            }
            voxel=voxel?.Coarsen(step,priorities);
            int at=WorldSurvey.Index(p);
            if (voxel!=null ? !voxel.SameAs(page.Voxels?[at]) : page.Voxels?[at]!=null)
            {
                SetColumn(page,at,voxel);
                page.Changed.Add(at);
                changed=true;
            }
            if (changed) Mark((t,step),page);
        }
    }

    public bool Merge(SurveyReply reply,HashSet<ColumnPos>? edits=null)
    {
        var t=new HorizonTile(reply.X,reply.Z,WorldSurvey.Size);
        if (reply.Voxels==null && reply.Samples==null && !HasPage(t)) return false;
        int step=reply.Step, size=WorldSurvey.ColumnSize(step);
        var page=Get(t,step);
        SurveyVoxels?[]? incoming=null;
        if (reply.Voxels!=null)
        {
            try { incoming=SurveyVoxels.Decode(reply.Voxels,step); }
            catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { }
        }
        if (page.Data==null && page.Voxels==null && !page.HasColumns && reply.Samples==null && incoming==null) return false;
        Span<byte> empty=stackalloc byte[size];
        empty.Clear();
        bool changed=false;
        for (int i=0;i<WorldSurvey.Count;i++)
        {
            if (!WorldSurvey.Has(reply.Checked!,i)) continue;
            var p=new ColumnPos(t.X/32+i%WorldSurvey.Columns,t.Z/32+i/WorldSurvey.Columns);
            bool liveColumn=store.IsLive(p);
            if (incoming==null || liveColumn) LoadColumn(page,t,step,i);
            void Changed() { changed=true; edits?.Add(p); }
            if (liveColumn)
            {
                if (store.Get(p,true) is {} live)
                {
                    if (page.Data!=null || reply.Samples!=null)
                    {
                        WorldSurvey.SampleColumn(live,empty,visible,step);
                        var previous=(page.Data??=new byte[WorldSurvey.PageSize(step)]).AsSpan(i*size,size);
                        if (!empty.SequenceEqual(previous)) { empty.CopyTo(previous); Changed(); }
                        empty.Clear();
                    }
                    var voxel=SurveyVoxels.FromSurface(live,step,priorities);
                    if (voxel!=null && !voxel.SameAs(page.Voxels?[i]))
                    {
                        SetColumn(page,i,voxel);
                        page.Changed.Add(i);
                        Changed();
                    }
                }
                continue;
            }
            if (incoming!=null)
            {
                if (ReplaceColumn(page,t,step,i,incoming[i]))
                {
                    page.Changed.Add(i);
                    Changed();
                }
            }
            else if (reply.Voxels==null && reply.Samples==null && page.Voxels?[i]!=null)
            {
                SetColumn(page,i,null);
                page.Changed.Add(i);
                Changed();
            }
            if (reply.Samples==null && page.Data==null) continue;
            ReadOnlySpan<byte> sample=reply.Samples==null ? empty : reply.Samples.AsSpan(i*size,size);
            var old=(page.Data??=new byte[WorldSurvey.PageSize(step)]).AsSpan(i*size,size);
            if (sample.SequenceEqual(old)) continue;
            sample.CopyTo(old); Changed();
        }
        if (changed) Mark((t,step),page); else Measure(page);
        return changed;
    }

    private void Flush((HorizonTile Tile,int Step) key)
    {
        var (t,step)=key;
        var page=pages[key];
        if (!page.Dirty) return;
        using var transaction=store.Transaction==null ? db.BeginTransaction() : null;
        using var cmd=db.CreateCommand();
        cmd.Transaction=store.Transaction??transaction;
        cmd.Parameters.AddWithValue("$x",t.X); cmd.Parameters.AddWithValue("$z",t.Z);
        cmd.Parameters.AddWithValue("$step",step);
        cmd.Parameters.Add("$data",SqliteType.Blob);
        if (page.Data!=null)
        {
            cmd.CommandText=step==16 ? "INSERT OR REPLACE INTO worldsurvey VALUES($x,$z,$data)" :
                "INSERT OR REPLACE INTO surveydetail VALUES($x,$z,$step,$data)";
            cmd.Parameters["$data"].Value=page.Data;
            cmd.ExecuteNonQuery();
        }
        if (page.Changed.Count>0)
        {
            cmd.CommandText="INSERT OR REPLACE INTO surveycolumn VALUES($x,$z,$step,$c,$data)";
            var index=cmd.Parameters.Add("$c",SqliteType.Integer);
            foreach (int i in page.Changed)
            {
                index.Value=i;
                cmd.Parameters["$data"].Value=page.Voxels?[i] is {} column ? SurveyVoxels.EncodeColumn(column) : [];
                cmd.ExecuteNonQuery();
            }
        }
        if (page.Legacy)
        {
            cmd.CommandText="DELETE FROM surveyvolume WHERE x=$x AND z=$z AND step=$step";
            cmd.ExecuteNonQuery();
        }
        transaction?.Commit();
        page.HasColumns|=page.Changed.Count>0;
        page.Changed.Clear(); page.Legacy=false;
        page.Dirty=false; dirty.Remove(key);
    }
    public void Flush(int limit=int.MaxValue)
    {
        for (int i=0;i<limit && dirty.Count!=0;i++) Flush(dirty.First());
    }
}
