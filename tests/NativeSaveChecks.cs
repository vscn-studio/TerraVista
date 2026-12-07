using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using ProtoBuf;
using TerraVista;
using TerraVista.Tests;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.Common;
using Vintagestory.Common.Database;

internal static class NativeSaveChecks
{
    [ProtoContract]
    private sealed class WorldHeader
    {
        [ProtoMember(1)] public int Width { get; set; }
        [ProtoMember(2)] public int Height { get; set; }
        [ProtoMember(3)] public int Length { get; set; }
        [ProtoMember(7)] public int Seed { get; set; }
        [ProtoMember(18)] public string CreatedVersion { get; set; } = "";
        [ProtoMember(30)] public string Generator { get; set; } = "";
        [ProtoMember(34)] public string Identifier { get; set; } = "";
    }

    [ProtoContract]
    private sealed class Heights
    {
        [ProtoMember(3)] public ushort[] Rain { get; set; } = [];
        [ProtoMember(4)] public EnumWorldGenPass Pass { get; set; }
        [ProtoMember(7)] public ushort[] Terrain { get; set; } = [];
        [ProtoMember(11)] public byte[] CaveHeightDistort { get; set; } = [];
    }

    [ProtoContract]
    private sealed class Section
    {
        [ProtoMember(1)] public byte[]? Solid { get; set; }
        [ProtoMember(15)] public int Version { get; set; }
        [ProtoMember(16)] public byte[]? Fluid { get; set; }
    }

    // Use the game's own palette and bit-plane decoder. Read the highest
    // non-air block independently of TerraVista's height/cover calculations.
    private sealed class Chunk : WorldChunk, IDisposable
    {
        public override IMapChunk MapChunk => throw new NotSupportedException();
        public override HashSet<int> LightPositions { get; set; } = [];
        public override Dictionary<string,byte[]> ModData { get; set; } = [];

        public Chunk(ChunkDataPool pool,Section section)
        {
            if (section.Version!=2) throw new InvalidDataException("Expected a Vintage Story 1.22 voxel section.");
            datapool=pool;
            chunkdataVersion=section.Version;
            blocksCompressed=section.Solid;
            fluidsCompressed=section.Fluid;
            Unpack();
        }
    }

    private static T Decode<T>(object? blob)
    {
        if (blob is not byte[] bytes) throw new InvalidDataException($"Missing native {typeof(T).Name} record.");
        using var input=new MemoryStream(bytes,false);
        return Serializer.Deserialize<T>(input);
    }

    private static long Key(int x,int y,int z) => unchecked((long)ChunkPos.ToChunkIndex(x,y,z));

    private static SqliteConnection Open(string path)
    {
        var db=new SqliteConnection(new SqliteConnectionStringBuilder {
            DataSource=path,Mode=SqliteOpenMode.ReadOnly,Pooling=false }.ToString());
        db.Open();
        return db;
    }

    // Decode the saved game independently, then recursively select each parent
    // material from its eight children and compare occupied and empty voxels.
    public static void CheckSurveyVoxels(string path,string cacheRoot,string blockTable)
    {
        using var save=Open(path);
        using var cmd=save.CreateCommand();
        cmd.CommandText="SELECT data FROM gamedata LIMIT 1";
        var world=Decode<WorldHeader>(cmd.ExecuteScalar());
        using var cache=Open(SurfaceStore.DatabasePath(cacheRoot,world.Identifier));
        using var page=cache.CreateCommand();
        page.CommandText="""
            SELECT x,z,step,-1 AS c,samples FROM surveyvolume
            UNION ALL
            SELECT x,z,step,c,samples FROM surveycolumn
            ORDER BY step,z,x,c
            """;
        var types=File.ReadLines(blockTable).Select(line=>line.Split('\t')).ToDictionary(f=>int.Parse(f[0]),
            f=>f[4]=="Empty" || f[3]=="Plant" && !bool.Parse(f[5]) ? 0 : bool.Parse(f[5]) ? 3 : f[3]=="Leaves" ? 2 : 1);
        var pool=new ChunkDataPool(32,null){CacheSize=2};
        cmd.CommandText="SELECT data FROM chunk WHERE position=$id";
        var key=cmd.Parameters.Add("$id",SqliteType.Integer);
        long matched=0,air=0; int columns=0;
        var levels=new HashSet<int>();
        var sampledByStep=new Dictionary<int,int>();
        try
        {
            using var rows=page.ExecuteReader();
            while (rows.Read())
            {
                int px=rows.GetInt32(0),pz=rows.GetInt32(1),step=rows.GetInt32(2);
                int storedIndex=rows.GetInt32(3);
                int sampled=sampledByStep.GetValueOrDefault(step);
                if (sampled>=16) continue;
                var bytes=(byte[])rows[4];
                if (bytes.Length==0) continue;
                var volumes=storedIndex<0 ? SurveyVoxels.Decode(bytes,step,world.Height,types.Keys.Max()+1) :
                    new SurveyVoxels?[WorldSurvey.Count];
                if (storedIndex>=0) volumes[storedIndex]=SurveyVoxels.DecodeColumn(bytes,step);
                for (int index=0;index<volumes.Length;index++)
                {
                    int x=px/32+index%32,z=pz/32+index/32;
                    if (x is <352 or >=480 || z is <352 or >=480 || volumes[index] is not {} volume ||
                        (x+z*7)%32!=0 && sampled>=2) continue;
                    sampledByStep[step]=++sampled;
                    int n=32/step;
                    for (int cy=(world.Height-1)/32;cy>=volume.Floor/32;cy--)
                    {
                        key.Value=Key(x,cy,z);
                        using var chunk=new Chunk(pool,Decode<Section>(cmd.ExecuteScalar()));
                        var blocks=(ChunkData)chunk.Data;
                        int Choose(int bx,int by,int bz,int size)
                        {
                            if (by+cy*32>=world.Height) return 0;
                            if (size==1)
                            {
                                int id=blocks.GetBlockIdUnsafe((by*32+bz)*32+bx,BlockLayersAccess.Default);
                                return types.GetValueOrDefault(id)>0 ? id : 0;
                            }
                            int chosen=0,weight=0,half=size/2;
                            for (int dy=0;dy<2;dy++) for (int dz=0;dz<2;dz++) for (int dx=0;dx<2;dx++)
                            {
                                int id=Choose(bx+dx*half,by+dy*half,bz+dz*half,half),p=types.GetValueOrDefault(id);
                                if (p>0 && p>=weight) { chosen=id; weight=p; }
                            }
                            return chosen;
                        }
                        for (int rz=0;rz<n;rz++) for (int rx=0;rx<n;rx++)
                        {
                            var ray=volume.Rays[rz*n+rx];
                            int at=0;
                            for (int ry=0;ry<n;ry++)
                            {
                                int y=cy*32+ry*step;
                                if (y<volume.Floor || y>=world.Height) continue;
                                while (at<ray.Length && ray[at].Top<=y) at++;
                                int actual=at<ray.Length && ray[at].Bottom<=y ? ray[at].Material : 0;
                                int expected=Choose(rx*step,ry*step,rz*step,step);
                                if (actual!=expected) throw new InvalidDataException($"LOD {step} at ({x*32+rx*step},{y},{z*32+rz*step}): cached {actual}, native {expected}.");
                                matched++; if (expected==0) air++;
                            }
                        }
                    }
                    columns++; levels.Add(step);
                    if (sampled>=16) break;
                }
            }
        }
        finally { pool.FreeAll(); }
        if (columns==0 || matched==0 || air==0) throw new InvalidDataException("Insufficient saved LOD volume coverage.");
        Console.WriteLine($"Native voxel pyramid matched {matched} occupied/empty cells, {air} air cells, {columns} columns at steps {string.Join(',',levels.Order())}.");
    }

    // Independent check of persisted survey samples against both native voxel
    // layers, including air above the rain height, over the natural ridge fixture.
    public static void CheckSurvey(string path,string cacheRoot,string blockTable)
    {
        using var save=Open(path);
        using var cmd=save.CreateCommand();
        cmd.CommandText="SELECT data FROM gamedata LIMIT 1";
        var world=Decode<WorldHeader>(cmd.ExecuteScalar());
        using var cache=Open(SurfaceStore.DatabasePath(cacheRoot,world.Identifier));
        using var page=cache.CreateCommand();
        page.CommandText="SELECT samples FROM worldsurvey WHERE x=$x AND z=$z";
        var px=page.Parameters.Add("$x",SqliteType.Integer); var pz=page.Parameters.Add("$z",SqliteType.Integer);
        var types=File.ReadLines(blockTable).Select(line=>line.Split('\t')).ToDictionary(f=>int.Parse(f[0]),
            f=>(Material:f[3],Visible:f[4]!="Empty" && (f[3]!="Plant" || bool.Parse(f[5]))));
        var groups=new Dictionary<string,int>();
        var pool=new ChunkDataPool(32,null){CacheSize=2};
        cmd.CommandText="SELECT data FROM chunk WHERE position=$id";
        var key=cmd.Parameters.Add("$id",SqliteType.Integer);
        var expected=new (int Height,int Block)[4];
        var pages=new Dictionary<HorizonTile,byte[]>();
        for (int z=384;z<416;z++) for (int x=400;x<448;x++)
        {
            var p=new ColumnPos(x,z);
            var t=WorldSurvey.Tile(p);
            if (!pages.TryGetValue(t,out var data))
            {
                px.Value=t.X; pz.Value=t.Z;
                pages[t]=data=(byte[]?)page.ExecuteScalar()??throw new InvalidDataException($"Missing survey {t}");
            }
            Array.Clear(expected); int left=4;
            for (int cy=(world.Height-1)/32;cy>=0 && left>0;cy--)
            {
                key.Value=Key(x,cy,z);
                using var c=new Chunk(pool,Decode<Section>(cmd.ExecuteScalar()));
                var voxels=(ChunkData)c.Data;
                for (int localY=31;localY>=0;localY--)
                for (int i=0;i<4;i++)
                {
                    if (expected[i].Height!=0) continue;
                    int id=voxels.GetBlockIdUnsafe((localY<<10)+((8+(i/2)*16)<<5)+8+(i%2)*16,BlockLayersAccess.Default);
                    if (!types[id].Visible) continue;
                    expected[i]=(cy*32+localY+1,id); left--;
                }
            }
            for (int i=0;i<4;i++)
            {
                int offset=((z%32)*32+x%32)*24+6*i;
                int height=BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));
                int id=BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset+2));
                if (expected[i]!=(height,id)) throw new InvalidDataException($"Survey at {x},{z} ray {i}: cached ({height},{id}), native {expected[i]}.");
                string mat=types[id].Material; groups[mat]=groups.GetValueOrDefault(mat)+1;
            }
        }
        pool.FreeAll();
        Console.WriteLine($"Native ridge survey: 1536 columns, 6144 ray heights and block IDs matched. {string.Join(", ",groups.OrderByDescending(g=>g.Value).Select(g=>$"{g.Key}={g.Value}"))}");
    }

    public static void Run(string path,int side,string? cacheRoot,bool westEdge=false,string? positionsPath=null,
        (int X, int Z)? origin=null)
    {
        using var db=Open(path);
        using var transaction=db.BeginTransaction(deferred:true);
        using var query=db.CreateCommand();
        query.Transaction=transaction;
        query.CommandText="SELECT data FROM gamedata LIMIT 1";
        var world=Decode<WorldHeader>(query.ExecuteScalar());
        if (world.Height<=0 || string.IsNullOrEmpty(world.Identifier) || world.Generator!="standard")
            throw new InvalidDataException("Expected an identified Vintage Story standard-generator save.");
        var area = OverviewArea.Create(world.Width, world.Length, side, westEdge, origin);
        int depth=area.Depth, z0=area.Z, x0=area.X;
        int x1=x0+side-1,z1=z0+depth-1;
        using var cache=cacheRoot==null ? null : Open(SurfaceStore.DatabasePath(cacheRoot,world.Identifier));
        using var cached=cache?.CreateCommand();
        if (cached!=null)
        {
            cached.CommandText="""
                SELECT s.source,s.samples,f.samples,0,0 FROM surface s LEFT JOIN farregion f USING(rx,rz,x,z)
                WHERE s.rx=($x>>4) AND s.rz=($z>>4) AND s.x=$x AND s.z=$z
                UNION ALL SELECT 0,NULL,NULL,top,block FROM verifiedwater WHERE x=$x AND z=$z
                """;
            cached.Parameters.Add("$x",SqliteType.Integer);
            cached.Parameters.Add("$z",SqliteType.Integer);
        }

        using var native=db.CreateCommand();
        native.Transaction=transaction;
        native.CommandText="SELECT data FROM chunk WHERE position=$id";
        var sectionKey=native.Parameters.Add("$id",SqliteType.Integer);
        query.CommandText="SELECT data FROM mapchunk WHERE position=$id";
        var key=query.Parameters.Add("$id",SqliteType.Integer);
        var pool=new ChunkDataPool(32,null) { CacheSize=16 };
        var unique=new HashSet<string>();
        var sampled=new HashSet<(int X,int Z)>();
        int varied=0,summaries=0,unfinished=0,verifiedColumns=0;
        long points=0,rayVoxels=0,airVoxels=0,detailVoxels=0,detailTops=0;
        int measuredColumns=0;
        // For a selected player-save area, verify every surface block. The large
        // benchmark stratifies its voxel reads but audits every native map record.
        bool exhaustive=origin.HasValue && cached!=null;
        int stride=exhaustive?1:8, perAxis=32/stride;
        var actualHeights=new int[perAxis*perAxis];
        var actualIds=new int[actualHeights.Length];
        try
        {
            // Stratify across the whole requested square, including all four
            // corners. Jitter the interior so a periodic layout cannot hide
            // by matching a fixed sampling interval.
            var random=new Random(295961227);
            int nx=exhaustive?side:Math.Min(16,side),nz=exhaustive?depth:Math.Min(16,depth);
            for (int row=0;row<nz;row++)
            for (int col=0;col<nx;col++)
            {
                int Pick(int i,int bins,int size)=>bins==size ? i : i==0 ? 0 : i==bins-1 ? size-1 : random.Next(i*size/bins,(i+1)*size/bins);
                int x=x0+Pick(col,nx,side),z=z0+Pick(row,nz,depth);
                if (!sampled.Add((x,z))) continue;
                key.Value=Key(x,0,z);
                var map=Decode<Heights>(query.ExecuteScalar());
                if (map.Rain.Length!=1024 || map.Terrain.Length!=1024)
                    throw new InvalidDataException($"Invalid native height maps at ({x},{z}).");
                if (map.Pass<EnumWorldGenPass.PreDone) unfinished++;
                if (map.Terrain.Max()-map.Terrain.Min()>=2)
                {
                    varied++;
                    using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    hash.AppendData(MemoryMarshal.AsBytes(map.Terrain.AsSpan()));
                    hash.AppendData(MemoryMarshal.AsBytes(map.Rain.AsSpan()));
                    unique.Add(Convert.ToHexString(hash.GetHashAndReset()));
                }
                if (cached==null) continue;
                cached.Parameters["$x"].Value=x;
                cached.Parameters["$z"].Value=z;
                using var rows=cached.ExecuteReader();
                if (!rows.Read()) throw new InvalidDataException($"Missing cached column ({x},{z}).");
                var surface=rows[1] is byte[] blob ? SurfaceColumn.Decode((SurfaceSource)rows.GetInt32(0),blob) : null;
                int top=rows.GetInt32(3),water=rows.GetInt32(4);
                var rays=surface==null ? null : FarSurface.From(surface);
                if (rows[2] is byte[] summary)
                {
                    // Compare the serialized far mesh input with this same
                    // coordinate's full surface; its absence is reported separately.
                    if (rays==null || !rays.Data.AsSpan().SequenceEqual(summary))
                        throw new InvalidDataException($"Distant summary differs from its surface at ({x},{z}).");
                    summaries++;
                }
                Array.Clear(actualHeights);
                Array.Clear(actualIds);
                int remaining=actualHeights.Length;
                if (rays?.Measured==true) measuredColumns++;
                for (int cy=(world.Height-1)/32;cy>=0 && (remaining>0 || rays?.Measured==true && cy*32+31>=rays.Floor);cy--)
                {
                    sectionKey.Value=Key(x,cy,z);
                    using var chunk=new Chunk(pool,Decode<Section>(native.ExecuteScalar()));
                    var blocks=(ChunkData)chunk.Data;
                    if (rays?.Measured==true)
                        for (int rz=0;rz<32;rz+=FarSurface.Unit)
                        for (int rx=0;rx<32;rx+=FarSurface.Unit)
                        {
                            var cell=rays.CellAt(rx,rz);
                            var runs=rays.Runs(cell);
                            int at=0,local=(rz+cell.Z)*32+rx+cell.X;
                            for (int h=Math.Max(rays.Floor,cy*32);h<Math.Min(world.Height,(cy+1)*32);h++)
                            {
                                while (at<runs.Length && runs[at].Top<=h) at++;
                                int cachedId=at<runs.Length && runs[at].Bottom<=h ? runs[at].Material:0;
                                int nativeId=blocks.GetBlockIdUnsafe(((h&31)<<10)+local,BlockLayersAccess.Default);
                                if (cachedId!=nativeId) throw new InvalidDataException($"Distant voxel at ({32*x+rx+cell.X},{h},{32*z+rz+cell.Z}) is {cachedId}; original save has {nativeId}.");
                                rayVoxels++;
                                if (nativeId==0) airVoxels++;
                            }
                        }
                    if (rays!=null)
                        for (int rz=0;rz<32;rz++)
                        for (int rx=0;rx<32;rx++)
                        {
                            if (!rays.TryDetail(rx,rz,out var cell,out int floor,out _)) continue;
                            var runs=rays.Runs(cell);
                            int local=(rz<<5)+rx;
                            if (floor<0)
                            {
                                // Older observations certify their ground and cover runs.
                                foreach (var run in runs)
                                    for (int y=Math.Max(cy*32,run.Bottom);y<Math.Min((cy+1)*32,run.Top);y++)
                                    {
                                        if (blocks.GetBlockIdUnsafe(((y&31)<<10)+local,BlockLayersAccess.Default)!=run.Material)
                                            throw new InvalidDataException($"Detail surface differs at ({32*x+rx},{y},{32*z+rz}).");
                                        detailTops++;
                                    }
                                continue;
                            }
                            int index=0;
                            for (int y=Math.Max(floor,cy*32);y<Math.Min(world.Height,(cy+1)*32);y++)
                            {
                                while (index<runs.Length && runs[index].Top<=y) index++;
                                int expected=index<runs.Length && runs[index].Bottom<=y ? runs[index].Material:0;
                                int original=blocks.GetBlockIdUnsafe(((y&31)<<10)+local,BlockLayersAccess.Default);
                                if (original!=expected)
                                    throw new InvalidDataException($"Detail voxel differs at ({32*x+rx},{y},{32*z+rz}): {surface?.Source} stored {expected}, volume {surface?.Volume?.Get(rx,y,rz)}, native {original}.");
                                detailVoxels++;
                            }
                        }
                    for (int i=0;i<actualHeights.Length;i++)
                    {
                        if (actualHeights[i]!=0) continue;
                        int cell=((i/perAxis*stride+stride/2)<<5)+(i%perAxis*stride+stride/2);
                        for (int y=Math.Min(31,world.Height-1-cy*32);y>=0;y--)
                        {
                            int id=blocks.GetBlockIdUnsafe((y<<10)+cell,BlockLayersAccess.Default);
                            if (id==0) continue;
                            actualHeights[i]=cy*32+y+1; actualIds[i]=id;
                            remaining--;
                            break;
                        }
                    }
                }
                for (int i=0;i<actualHeights.Length;i++)
                {
                    int dx=i%perAxis*stride+stride/2,dz=i/perAxis*stride+stride/2;
                    var ground=surface?.Sample(dx,dz)??new SurfacePoint(top,0,-water);
                    var crown=surface?.CoverAt(dx,dz)??default;
                    var p=crown.Height>ground.Height ? crown : ground;
                    if (p.Height!=actualHeights[i] || Math.Abs(p.Material)!=actualIds[i])
                        throw new InvalidDataException($"Voxel mismatch at ({32*x+dx},{32*z+dz}): native {actualHeights[i]}/{actualIds[i]}, cached {p.Height}/{p.Material}.");
                    points++;
                }
                verifiedColumns++;
            }
        }
        finally { pool.FreeAll(); }
        if (origin==null && (varied<16 || unique.Count<0.95*varied))
            throw new InvalidDataException($"Repeated or insufficient terrain relief: {unique.Count} distinct fingerprints in {varied} non-flat sampled columns ({sampled.Count} sampled).");
        if (unfinished!=0) throw new InvalidDataException($"Native generation is unfinished in {unfinished} of {sampled.Count} sampled columns.");

        string screen = positionsPath == null ? "" : InspectPositions(positionsPath, query, key, x0, z0, x1, z1, world.Height);
        query.Parameters.Clear();
        query.CommandText="SELECT position,data FROM mapchunk WHERE position BETWEEN $first AND $last ORDER BY position";
        var first=query.Parameters.Add("$first",SqliteType.Integer);
        var last=query.Parameters.Add("$last",SqliteType.Integer);
        int done=0,preDone=0;
        // Compare contiguous relief across the entire target, including tile
        // and cache-region boundaries. Flat ocean and plains may match naturally.
        var patches = new Dictionary<(ulong, ulong, ulong, ulong), (int X, int Z)>();
        var nativeColumns = new Dictionary<UInt128,(int X, int Z)>();
        var north = new ulong?[side];
        var south = new ulong?[side];
        using var fingerprinter = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> digest = stackalloc byte[32];
        for (int z=z0;z<=z1;z++)
        {
            first.Value=Key(x0,0,z); last.Value=Key(x1,0,z);
            using var row=query.ExecuteReader();
            for (int x=x0;x<=x1;x++)
            {
                if (!row.Read() || row.GetInt64(0)!=Key(x,0,z))
                    throw new InvalidDataException($"Missing native map column ({x},{z}).");
                var heightMap = Decode<Heights>(row[1]);
                var pass = heightMap.Pass;
                if (pass==EnumWorldGenPass.Done) done++;
                else if (pass==EnumWorldGenPass.PreDone) preDone++;
                else throw new InvalidDataException($"Unfinished native generation at ({x},{z}): {pass}.");
                if (heightMap.Terrain.Length != 1024 || heightMap.Rain.Length != 1024)
                    throw new InvalidDataException($"Incomplete native height map at ({x},{z}).");
                int col = x - x0;
                south[col] = null;
                bool relief = heightMap.Terrain.Max() - heightMap.Terrain.Min() >= 2;
                // A flat sea can look identical in many places. The independent
                // 32x32 native cave distortion field also distinguishes terrain
                // on both sides of the water line, even at the same surface height.
                bool variedCaves = heightMap.CaveHeightDistort.Length == 1024 &&
                    heightMap.CaveHeightDistort.Max() - heightMap.CaveHeightDistort.Min() >= 4;
                if (!relief && !variedCaves && heightMap.Rain.Max() - heightMap.Rain.Min() < 2) continue;
                fingerprinter.AppendData(MemoryMarshal.AsBytes(heightMap.Terrain.AsSpan()));
                fingerprinter.AppendData(MemoryMarshal.AsBytes(heightMap.Rain.AsSpan()));
                if (relief)
                {
                    fingerprinter.GetCurrentHash(digest);
                    south[col] = BinaryPrimitives.ReadUInt64LittleEndian(digest);
                }
                fingerprinter.AppendData(heightMap.CaveHeightDistort);
                fingerprinter.GetHashAndReset(digest);
                var signature=BinaryPrimitives.ReadUInt128LittleEndian(digest);
                if (!nativeColumns.TryAdd(signature,(x,z)))
                    throw new InvalidDataException($"Repeated native terrain, rain and cave data at {nativeColumns[signature]} and ({x},{z}).");
                if (!relief || col == 0 || north[col-1] is not ulong nw || north[col] is not ulong ne ||
                    south[col-1] is not ulong sw) continue;
                var patch = (nw, ne, sw, south[col]!.Value);
                if (!patches.TryAdd(patch, (x-1, z-1)))
                    throw new InvalidDataException($"Repeated 2x2 non-flat native columns at {patches[patch]} and ({x-1},{z-1}).");
            }
            (north, south) = (south, north);
        }
        Console.WriteLine($"PASS native-save scope={area.Scope} generator={world.Generator} created={world.CreatedVersion} seed={world.Seed} world={world.Identifier} map={world.Width}x{world.Length} columns={side*depth} done={done} predone={preDone} x={x0}..{x1} z={z0}..{z1} sampled={sampled.Count} nonflat={varied} distinct={unique.Count} distinct_native_columns={nativeColumns.Count} distinct_nonflat_2x2={patches.Count} voxel_columns={verifiedColumns} voxel_matches={points} summary_matches={summaries} sampled_volume_columns={measuredColumns} run_voxel_matches={rayVoxels} run_air_matches={airVoxels} detail_voxel_matches={detailVoxels} detail_surface_matches={detailTops}{screen}");
    }

    private static string InspectPositions(string path, SqliteCommand query, SqliteParameter key,
        int x0, int z0, int x1, int z1, int height)
    {
        var samples = new List<(int X, int Z, double Y)>();
        using var input = File.OpenText(path);
        if (input.ReadLine() != "world_x,world_y,world_z") throw new InvalidDataException("Invalid position buffer capture.");
        while (input.ReadLine() is {} line)
        {
            var fields = line.Split(',');
            double Field(int i) => double.Parse(fields[i], CultureInfo.InvariantCulture);
            double wx = Field(0), wy = Field(1), wz = Field(2);
            if (!(wx >= x0*32 && wx < (x1+1)*32 && wz >= z0*32 && wz < (z1+1)*32 &&
                wy >= -8 && wy <= height+8))
                throw new InvalidDataException($"Rendered fragment outside the measured world area: {line}");
            samples.Add(((int)wx, (int)wz, wy));
        }

        var heights = new List<(double Drawn, double Native)>();
        foreach (var group in samples.GroupBy(p => (X:p.X >> 5, Z:p.Z >> 5)))
        {
            key.Value = Key(group.Key.X, 0, group.Key.Z);
            var native = Decode<Heights>(query.ExecuteScalar());
            foreach (var p in group)
            {
                int cell = (p.Z & 31)*32 + (p.X & 31);
                int terrain = native.Terrain[cell]+1, rain = native.Rain[cell]+1;
                // On exposed ground the two independent engine heights agree.
                // An ocean surface, a tree canopy and its floor are ambiguous.
                if (Math.Abs(terrain-rain) <= 2) heights.Add((p.Y, rain));
            }
        }
        if (heights.Count < 32) throw new InvalidDataException("Insufficient exposed native terrain in the captured positions.");
        double drawn = heights.Average(p => p.Drawn), expected = heights.Average(p => p.Native);
        double variance = heights.Sum(p => Math.Pow(p.Native-expected, 2));
        double covariance = heights.Sum(p => (p.Native-expected)*(p.Drawn-drawn));
        double correlation = covariance / Math.Sqrt(variance * heights.Sum(p => Math.Pow(p.Drawn-drawn, 2)));
        var errors = heights.Select(p => Math.Abs(p.Drawn-p.Native)).Order().ToArray();
        double median = errors[errors.Length/2], p95 = errors[(int)Math.Ceiling(0.95*errors.Length)-1];
        // A distant cell selects a nearby measured ray. Apply the same acceptance
        // limits to both the old FP16 captures and the current FP32 measurements.
        if (median > 10 || p95 > 24 || !double.IsFinite(correlation) || correlation < 0.75)
            throw new InvalidDataException(FormattableString.Invariant(
                $"Screen relief does not match its native coordinates: exposed={heights.Count} median={median:F2} p95={p95:F2} r={correlation:F3}"));
        return FormattableString.Invariant($" screen_samples={samples.Count} exposed_samples={heights.Count} height_median_error={median:F2} height_p95_error={p95:F2} height_correlation={correlation:F3}");
    }
}
