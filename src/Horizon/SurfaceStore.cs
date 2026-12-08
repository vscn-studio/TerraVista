using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace TerraVista;

// The mesher can test sparsely populated footprints without opening or decompressing
// a region. Only columns it actually samples enter the bounded decoded cache.
internal sealed class SurfaceStore : IDisposable
{
    private readonly SqliteConnection db;
    private readonly SqliteCommand read,write;
    internal readonly SurveyCache Survey;
    internal SqliteTransaction? Transaction=>write.Transaction;
    internal bool IsLive(ColumnPos p)=>liveColumns.Contains(p);
    // At 32768 blocks the footprint contains millions of columns. Store one
    // source byte per cell and share verified water by level and material.
    private sealed class ColumnSources
    {
        private readonly Dictionary<ColumnPos,byte[]> regions=[];
        private static ColumnPos Region(ColumnPos p)=>new(p.X>>4,p.Z>>4);
        private static int Offset(ColumnPos p)=>(p.Z&15)*16+(p.X&15);
        public SurfaceSource this[ColumnPos p]
        {
            set
            {
                var region=Region(p);
                if (!regions.TryGetValue(region,out var data)) regions[region]=data=new byte[256];
                data[Offset(p)]=(byte)((int)value+2);
            }
        }
        public bool TryGetValue(ColumnPos p,out SurfaceSource source)
        {
            int raw=regions.TryGetValue(Region(p),out var data)?data[Offset(p)]:0;
            source=(SurfaceSource)(raw-2);
            return raw!=0;
        }
        public bool ContainsKey(ColumnPos p)=>TryGetValue(p,out _);
        public bool HasRegion(ColumnPos region)=>regions.ContainsKey(region);
        public void Remove(ColumnPos p) { if (regions.TryGetValue(Region(p),out var data)) data[Offset(p)]=0; }
    }
    private sealed class WaterColumns
    {
        private readonly Dictionary<ColumnPos,int[]> regions=[];
        private readonly Dictionary<SurfaceColumn,int> ids=[];
        private readonly List<SurfaceColumn?> types=[null];
        private static ColumnPos Region(ColumnPos p)=>new(p.X>>4,p.Z>>4);
        private static int Offset(ColumnPos p)=>(p.Z&15)*16+(p.X&15);
        public SurfaceColumn this[ColumnPos p]
        {
            set
            {
                var region=Region(p);
                if (!regions.TryGetValue(region,out var data)) regions[region]=data=new int[256];
                if (!ids.TryGetValue(value,out var id)) { ids[value]=id=types.Count; types.Add(value); }
                data[Offset(p)]=id;
            }
        }
        public SurfaceColumn? GetValueOrDefault(ColumnPos p)=>regions.TryGetValue(Region(p),out var data)?types[data[Offset(p)]]:null;
        public bool ContainsKey(ColumnPos p)=>GetValueOrDefault(p)!=null;
        public bool HasRegion(ColumnPos region)=>regions.ContainsKey(region);
        public void Remove(ColumnPos p) { if (regions.TryGetValue(Region(p),out var data)) data[Offset(p)]=0; }
    }
    private readonly ColumnSources keys=new();
    private readonly Dictionary<ColumnPos,(SurfaceColumn Data,LinkedListNode<ColumnPos> Node,int Bytes)> cache=[];
    private readonly LinkedList<ColumnPos> lru=[];
    // Adjacent map pages share their border columns. Cache a small set of
    // decoded prefixes without retaining their volumes or evicting terrain.
    private readonly (ColumnPos Pos, SurfaceColumn? Data)[] mapColumns=new (ColumnPos,SurfaceColumn?)[256];
    private int MapSlot(ColumnPos p) => (p.X*31+p.Z) & (mapColumns.Length-1);
    private readonly HashSet<ColumnPos> liveColumns = [];
    private readonly Dictionary<ColumnPos,int> revisions = [];
    private readonly WaterColumns oceans=new();
    private readonly Dictionary<(int Top,int Block),SurfaceColumn> oceanSurfaces=[];
    private readonly int columnLimit;
    private readonly long byteLimit;
    public long CachedBytes { get; private set; }
    private readonly Dictionary<ColumnPos,FarSurface?[]> regions=[];
    internal const int FarPageSize=4;
    private static ColumnPos FarPage(ColumnPos p)=>new(p.X & -FarPageSize,p.Z & -FarPageSize);
    private static int FarOffset(int x,int z)=>(z&(FarPageSize-1))*FarPageSize+(x&(FarPageSize-1));
    private readonly Queue<ColumnPos> regionOrder=[];
    private long regionBytes;
    private readonly Dictionary<SurfaceColumn,FarSurface> waterSummaries=[];
    private readonly (byte[]? Blob, FarSurface? Surface)[] recentSummaries=new (byte[]?,FarSurface?)[128];
    public int Restored { get; private set; }
    public int Writes { get; private set; }
    public static string DatabasePath(string root, string world) =>
        Path.Combine(root, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(world))), "surface-v1.sqlite");

    public static string DatabasePathWithMigration(string root,string legacyRoot,string world,Action<string>? warning=null)
    {
        string target=DatabasePath(root,world),legacy=DatabasePath(legacyRoot,world);
        if (File.Exists(target) || !File.Exists(legacy) ||
            StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(target),Path.GetFullPath(legacy))) return target;

        string? temporary=null;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            temporary=target+"."+Guid.NewGuid().ToString("N")+".tmp";
            using (var source=new SqliteConnection(new SqliteConnectionStringBuilder
                {DataSource=legacy,Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString()))
            using (var destination=new SqliteConnection(new SqliteConnectionStringBuilder
                {DataSource=temporary,Mode=SqliteOpenMode.ReadWriteCreate,Pooling=false}.ToString()))
            {
                source.Open(); destination.Open(); source.BackupDatabase(destination);
            }
            if (!File.Exists(target)) File.Move(temporary,target);
            return target;
        }
        catch (Exception e)
        {
            warning?.Invoke(e.Message);
            return File.Exists(target)?target:legacy;
        }
        finally
        {
            if (temporary!=null)
                foreach (string suffix in new[]{"","-wal","-shm"})
                    try { File.Delete(temporary+suffix); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public SurfaceStore(string? path, int columnLimit = 1024, long byteLimit=96L<<20,bool[]? surveyMaterials=null,byte[]? voxelPriorities=null)
    {
        this.columnLimit = columnLimit;
        this.byteLimit=byteLimit;
        if (path != null) Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        db = new(new SqliteConnectionStringBuilder { DataSource = path ?? ":memory:", Pooling = false }.ToString());
        try
        {
            db.Open();
            using var init = db.CreateCommand();
            init.CommandText = """
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=NORMAL;
                CREATE TABLE IF NOT EXISTS surface(rx INTEGER, rz INTEGER, x INTEGER, z INTEGER,
                    source INTEGER NOT NULL, samples BLOB NOT NULL, PRIMARY KEY(rx,rz,x,z)) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS verifiedwater(x INTEGER, z INTEGER, top INTEGER NOT NULL,
                    block INTEGER NOT NULL, PRIMARY KEY(x,z)) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS climate(x INTEGER, z INTEGER, samples BLOB NOT NULL,
                    PRIMARY KEY(x,z)) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS worldsurvey(x INTEGER, z INTEGER, samples BLOB NOT NULL,
                    PRIMARY KEY(x,z)) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS surveydetail(x INTEGER, z INTEGER, step INTEGER, samples BLOB NOT NULL,
                    PRIMARY KEY(x,z,step)) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS surveyvolume(x INTEGER, z INTEGER, step INTEGER, samples BLOB NOT NULL,
                    PRIMARY KEY(x,z,step)) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS surveycolumn(x INTEGER, z INTEGER, step INTEGER, c INTEGER, samples BLOB NOT NULL,
                    PRIMARY KEY(x,z,step,c)) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS farregion(rx INTEGER, rz INTEGER, x INTEGER, z INTEGER, samples BLOB NOT NULL,
                    PRIMARY KEY(rx,rz,x,z)) WITHOUT ROWID;
                CREATE TRIGGER IF NOT EXISTS far_surface_changed AFTER INSERT ON surface BEGIN
                    DELETE FROM farregion WHERE rx=new.rx AND rz=new.rz AND x=new.x AND z=new.z;
                END;
                CREATE TRIGGER IF NOT EXISTS far_surface_removed AFTER DELETE ON surface BEGIN
                    DELETE FROM farregion WHERE rx=old.rx AND rz=old.rz AND x=old.x AND z=old.z;
                END;
                CREATE TRIGGER IF NOT EXISTS far_surface_updated AFTER UPDATE OF samples,source ON surface BEGIN
                    DELETE FROM farregion WHERE rx=new.rx AND rz=new.rz AND x=new.x AND z=new.z;
                END;
                """;
            init.ExecuteNonQuery();
            // Older clients persisted intermediate worldgen passes. Keep those rows
            // off screen until a completed snapshot replaces them at the same key.
            init.CommandText="SELECT x,z,source FROM surface WHERE source >= $minimum OR source=$terrain";
            init.Parameters.AddWithValue("$minimum",(int)SurfaceSource.Saved);
            init.Parameters.AddWithValue("$terrain",(int)SurfaceSource.TerrainSnapshot);
            using (var rows=init.ExecuteReader())
                while (rows.Read()) keys[new(rows.GetInt32(0),rows.GetInt32(1))]=(SurfaceSource)rows.GetInt32(2);
            init.Parameters.Clear();
            init.CommandText="SELECT x,z,top,block FROM verifiedwater";
            using (var rows=init.ExecuteReader())
                while (rows.Read())
                {
                    var pos=new ColumnPos(rows.GetInt32(0),rows.GetInt32(1));
                    int top=rows.GetInt32(2),block=rows.GetInt32(3);
                    if (top is >0 and <=ushort.MaxValue && block is >0 and <=16777215)
                        oceans[pos]=OceanColumn(top,block);
                }
            read=db.CreateCommand();
            read.CommandText="SELECT samples FROM surface WHERE rx=$rx AND rz=$rz AND x=$x AND z=$z";
            write=db.CreateCommand();
            write.CommandText="INSERT OR REPLACE INTO surface VALUES ($rx,$rz,$x,$z,$src,$data)";
            foreach (var cmd in new[]{read,write})
                foreach (string key in new[]{"$rx","$rz","$x","$z"}) cmd.Parameters.Add(key,SqliteType.Integer);
            write.Parameters.Add("$src",SqliteType.Integer); write.Parameters.Add("$data",SqliteType.Blob);
            read.Prepare(); write.Prepare();
            Survey=new(db,this,surveyMaterials,voxelPriorities);
        }
        catch { db.Dispose(); throw; }
    }

    private static void Position(SqliteCommand cmd,ColumnPos p)
    {
        cmd.Parameters["$rx"].Value=p.X>>4; cmd.Parameters["$rz"].Value=p.Z>>4;
        cmd.Parameters["$x"].Value=p.X; cmd.Parameters["$z"].Value=p.Z;
    }
    private void Keep(ColumnPos p,SurfaceColumn col)
    {
        int slot=MapSlot(p);
        if (mapColumns[slot].Pos==p) mapColumns[slot]=default;
        Drop(p);
        int bytes=col.ReservedBytes;
        cache[p]=(col,lru.AddFirst(p),bytes);
        CachedBytes+=bytes;
        while (cache.Count>columnLimit || CachedBytes>byteLimit && cache.Count>1) Drop(lru.Last!.Value);
    }
    private void Drop(ColumnPos p)
    {
        if (!cache.Remove(p,out var old)) return;
        lru.Remove(old.Node); CachedBytes-=old.Bytes;
    }
    public FarSurface? GetFar(ColumnPos p)
    {
        if (!keys.ContainsKey(p))
        {
            if (oceans.GetValueOrDefault(p) is not {} ocean) return null;
            if (!waterSummaries.TryGetValue(ocean,out var water)) waterSummaries[ocean]=water=FarSurface.From(ocean);
            return water;
        }
        var region=FarPage(p);
        if (!regions.TryGetValue(region,out var data))
        {
            while (regions.Count>0 && (regions.Count>=1536 || regionBytes>=24L<<20))
            {
                var oldest=regionOrder.Dequeue();
                regionBytes-=regions[oldest].Sum(s=>s?.Bytes??0);
                regions.Remove(oldest);
            }
            regionOrder.Enqueue(region);
            regions[region]=data=ReadFarRegion(region);
            regionBytes+=data.Sum(s=>s?.Bytes??0);
        }
        return data[FarOffset(p.X,p.Z)];
    }
    private FarSurface?[] ReadFarRegion(ColumnPos region)
    {
        var result=new FarSurface?[FarPageSize*FarPageSize];
        var migrated=new List<(int X,int Z,byte[] Data)>();
        using var query=db.CreateCommand();
        query.Transaction=write.Transaction;
        query.CommandText="""
            SELECT s.x,s.z,s.source,f.samples
            FROM surface AS s LEFT JOIN farregion AS f USING(rx,rz,x,z)
            WHERE s.rx=$rx AND s.rz=$rz AND s.x BETWEEN $x AND $lastX AND s.z BETWEEN $z AND $lastZ
            """;
        query.Parameters.AddWithValue("$rx",region.X>>4);
        query.Parameters.AddWithValue("$rz",region.Z>>4);
        query.Parameters.AddWithValue("$x",region.X);
        query.Parameters.AddWithValue("$lastX",region.X+FarPageSize-1);
        query.Parameters.AddWithValue("$z",region.Z);
        query.Parameters.AddWithValue("$lastZ",region.Z+FarPageSize-1);
        using (var rows=query.ExecuteReader())
        while (rows.Read())
        {
            int x=rows.GetInt32(0),z=rows.GetInt32(1);
            if (!keys.ContainsKey(new(x,z))) continue;
            FarSurface? surface=null;
            if (rows[3] is byte[] {Length:>=19} saved && saved[0]==FarSurface.Version)
            {
                try { surface=new(saved); }
                catch (Exception e) when (e is IOException or InvalidDataException) { }
            }
            if (surface==null)
            {
                Position(read,new(x,z));
                if (read.ExecuteScalar() is not byte[] {Length:>0} blob) continue;
                try
                {
                    // Repeated homogeneous columns are common in deep water,
                    // ice and flat terrain. Verify the bytes before sharing.
                    int slot=(blob.Length*31+blob[0]+blob[^1])&127;
                    var last=recentSummaries[slot];
                    if (last.Surface!=null && blob.AsSpan().SequenceEqual(last.Blob)) surface=last.Surface;
                    else
                    {
                        var col=cache.TryGetValue(new(x,z),out var existing) ? existing.Data :
                            SurfaceColumn.Decode((SurfaceSource)rows.GetInt32(2),blob);
                        if (col.Legacy) continue;
                        surface=FarSurface.From(col);
                        if (blob.Length<=16384) recentSummaries[slot]=(blob,surface);
                    }
                    migrated.Add((x,z,surface.Data));
                }
                catch (Exception e) when (e is IOException or InvalidOperationException or InvalidDataException) { continue; }
            }
            result[FarOffset(x,z)]=surface;
        }
        if (migrated.Count==0) return result;
        bool own=write.Transaction==null;
        if (own) BeginBatch();
        using var insert=db.CreateCommand();
        insert.Transaction=write.Transaction;
        insert.CommandText="INSERT OR REPLACE INTO farregion VALUES($rx,$rz,$x,$z,$data)";
        insert.Parameters.AddWithValue("$rx",region.X>>4); insert.Parameters.AddWithValue("$rz",region.Z>>4);
        var px=insert.Parameters.Add("$x",SqliteType.Integer); var pz=insert.Parameters.Add("$z",SqliteType.Integer);
        var payload=insert.Parameters.Add("$data",SqliteType.Blob);
        try { foreach (var m in migrated) { px.Value=m.X; pz.Value=m.Z; payload.Value=m.Data; insert.ExecuteNonQuery(); } }
        finally { if (own) EndBatch(); }
        return result;
    }
    public bool HasSurface(ColumnPos p)=>keys.TryGetValue(p,out var source) && source>=SurfaceSource.Saved;
    public bool HasVerifiedWater(ColumnPos p)=>oceans.ContainsKey(p);
    public bool HasCoverage(ColumnPos p)=>keys.ContainsKey(p) || oceans.ContainsKey(p);
    public bool MayHaveRegion(HorizonTile tile)
    {
        for (int z=tile.Z>>9;z<=(tile.Z+tile.Size-1)>>9;z++)
        for (int x=tile.X>>9;x<=(tile.X+tile.Size-1)>>9;x++)
            if (keys.HasRegion(new(x,z)) || oceans.HasRegion(new(x,z))) return true;
        return false;
    }
    public bool PatchCovered(ColumnPos origin,int mapX,int mapZ)
    {
        int endX=Math.Min(origin.X+8,mapX/32),endZ=Math.Min(origin.Z+8,mapZ/32);
        for (int z=origin.Z;z<endZ;z++)
        for (int x=origin.X;x<endX;x++) if (!HasCoverage(new(x,z))) return false;
        return true;
    }

    public IEnumerable<(ColumnPos Pos,byte[] Data)> ReadClimates()
    {
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT x,z,samples FROM climate";
        using var rows=cmd.ExecuteReader();
        while (rows.Read())
            if (rows[2] is byte[] {Length:SurfaceClimate.Bytes} data)
                yield return (new(rows.GetInt32(0),rows.GetInt32(1)),data);
    }

    public void PutClimate(ColumnPos p,byte[] data)
    {
        using var cmd=db.CreateCommand();
        cmd.Transaction=write.Transaction;
        cmd.CommandText="INSERT OR REPLACE INTO climate VALUES ($x,$z,$samples)";
        cmd.Parameters.AddWithValue("$x",p.X); cmd.Parameters.AddWithValue("$z",p.Z);
        cmd.Parameters.AddWithValue("$samples",data);
        cmd.ExecuteNonQuery();
    }

    private SurfaceColumn OceanColumn(int top,int block)
    {
        if (!oceanSurfaces.TryGetValue((top,block),out var col))
        {
            col=new(SurfaceSource.PartialSave);
            for (int i=0;i<1024;i++) col.Set(i,top,0x416e88,-block);
            oceanSurfaces[(top,block)]=col;
        }
        return col;
    }

    public bool UseOcean(ColumnPos pos,int top,int block)
    {
        if (top<=0 || block<=0 || HasSurface(pos) && Get(pos) is {Source:>=SurfaceSource.Saved}) return false;
        var water=OceanColumn(top,block);
        if (oceans.GetValueOrDefault(pos)==water) return false;
        using var cmd=db.CreateCommand();
        cmd.Transaction=write.Transaction;
        cmd.CommandText="INSERT OR REPLACE INTO verifiedwater VALUES ($x,$z,$top,$block)";
        cmd.Parameters.AddWithValue("$x",pos.X); cmd.Parameters.AddWithValue("$z",pos.Z);
        cmd.Parameters.AddWithValue("$top",top); cmd.Parameters.AddWithValue("$block",block);
        cmd.ExecuteNonQuery();
        oceans[pos]=water;
        Survey.Observe(pos,water);
        revisions[pos]=++Writes;
        return true;
    }

    public bool ForgetOcean(ColumnPos pos)
    {
        if (!oceans.ContainsKey(pos)) return false;
        using var cmd=db.CreateCommand();
        cmd.Transaction=write.Transaction;
        cmd.CommandText="DELETE FROM verifiedwater WHERE x=$x AND z=$z";
        cmd.Parameters.AddWithValue("$x",pos.X); cmd.Parameters.AddWithValue("$z",pos.Z);
        cmd.ExecuteNonQuery();
        oceans.Remove(pos);
        Survey.Observe(pos,Get(pos,true));
        revisions[pos]=HasCoverage(pos) ? ++Writes : -(++Writes);
        return true;
    }

    public bool ForgetTerrain(ColumnPos pos)
    {
        if (!keys.TryGetValue(pos,out var source) || source!=SurfaceSource.TerrainSnapshot) return false;
        using var cmd=db.CreateCommand();
        cmd.Transaction=write.Transaction;
        cmd.CommandText="DELETE FROM surface WHERE rx=$rx AND rz=$rz AND x=$x AND z=$z";
        cmd.Parameters.AddWithValue("$rx",pos.X>>4); cmd.Parameters.AddWithValue("$rz",pos.Z>>4);
        cmd.Parameters.AddWithValue("$x",pos.X); cmd.Parameters.AddWithValue("$z",pos.Z);
        cmd.ExecuteNonQuery();
        keys.Remove(pos);
        int slot=MapSlot(pos);
        if (mapColumns[slot].Pos==pos) mapColumns[slot]=default;
        Drop(pos);
        UpdateFar(pos,null);
        Survey.Observe(pos,oceans.GetValueOrDefault(pos));
        revisions[pos]=HasCoverage(pos) ? ++Writes : -(++Writes);
        return true;
    }

    public int[]? SnapshotRevisions(HorizonTile tile)
    {
        // Negative revisions are explicit source withdrawals. A positive
        // revision with no drawable faces only means a remesh is incomplete
        // (for example a native model is still baking), never confirmed air.
        int[]? snapshot = null;
        int span = tile.Size / 32;
        for (int z=0; z<span; z++)
        for (int x=0; x<span; x++)
        {
            if (!revisions.TryGetValue(new((tile.X>>5)+x,(tile.Z>>5)+z), out int revision)) continue;
            (snapshot ??= new int[span*span])[z*span+x]=revision;
        }
        return snapshot;
    }
    public SurfaceColumn? Get(ColumnPos p, bool surfaceOnly = false)
    {
        if (cache.TryGetValue(p,out var c))
        {
            if (lru.First!=c.Node) { lru.Remove(c.Node); lru.AddFirst(c.Node); }
            return c.Data;
        }
        if (!keys.TryGetValue(p,out var src)) return oceans.GetValueOrDefault(p);
        int slot=MapSlot(p);
        if (surfaceOnly && mapColumns[slot].Pos==p && mapColumns[slot].Data is {} surface) return surface;
        Position(read,p);
        try
        {
            if (read.ExecuteScalar() is byte[] data)
            {
                var col=SurfaceColumn.Decode(src,data,surfaceOnly);
                if (!col.Legacy)
                {
                    if (!surfaceOnly) Keep(p,col);
                    else mapColumns[slot]=(p,col);
                    Restored++;
                    return col;
                }
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or InvalidDataException) { }
        keys.Remove(p);
        return oceans.GetValueOrDefault(p);
    }

    public void BeginBatch()
    {
        write.Transaction=db.BeginTransaction();
        read.Transaction=write.Transaction;
    }
    public void EndBatch()
    {
        using var tx=write.Transaction!;
        tx.Commit(); read.Transaction=null; write.Transaction=null;
    }

    public bool Put(ColumnPos pos,SurfaceColumn value,byte[]? encoded=null,bool archive=false)
    {
        bool terrain=value.Source==SurfaceSource.TerrainSnapshot;
        if (value.Legacy || (terrain ? !archive || value.Volume!=null : value.Source<SurfaceSource.Saved)) return false;
        bool wasLive=liveColumns.Contains(pos);
        if (!archive) liveColumns.Add(pos);
        var old=Get(pos);
        if (old!=null)
        {
            SurfaceColumn merged;
            if (terrain)
            {
                if (old.Source>=SurfaceSource.Saved) return false;
                merged=value;
            }
            else if (archive && wasLive) merged=SurfaceColumn.AddMatchingVolume(old,value);
            else if (value.Source==SurfaceSource.Saved && !wasLive)
            {
                merged=value.Volume==null && old.Volume is {} volume && old.MatchesSurface(value)
                    && old.MatchesRays(value) ? value.WithVolume(volume) : value;
            }
            else merged = SurfaceColumn.Prefer(old,value);
            if (ReferenceEquals(old,merged) || old.SameAs(merged)) return false;
            if (!ReferenceEquals(value,merged)) encoded=null;
            value=merged;
        }
        Position(write,pos);
        write.Parameters["$src"].Value=(int)value.Source;
        write.Parameters["$data"].Value=encoded??value.Encode();
        write.ExecuteNonQuery();
        keys[pos]=value.Source; Keep(pos,value); Writes++;
        if (regions.ContainsKey(FarPage(pos))) UpdateFar(pos,FarSurface.From(value));
        ForgetOcean(pos);
        Survey.Observe(pos,value);
        if (old!=null || revisions.ContainsKey(pos)) revisions[pos]=Writes;
        return true;
    }

    private void UpdateFar(ColumnPos pos,FarSurface? value)
    {
        if (!regions.TryGetValue(FarPage(pos),out var region)) return;
        int i=FarOffset(pos.X,pos.Z);
        regionBytes+=(value?.Bytes??0)-(region[i]?.Bytes??0);
        region[i]=value;
    }

    public void Dispose() { try { Survey.Flush(); } finally { read.Dispose(); write.Dispose(); db.Dispose(); } }
}
