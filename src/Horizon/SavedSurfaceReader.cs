using Microsoft.Data.Sqlite;
using ProtoBuf;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Server;
using Vintagestory.Common;
using Vintagestory.Common.Database;
using Vintagestory.Server;

namespace TerraVista;

// Query a committed snapshot on a separate, read-only connection. The live game's
// connection, chunk list, entities, and worldgen queues are never used by this thread.
internal sealed class SavedSurfaceReader : IDisposable
{
    // These are the block, fluid and compression fields of the 1.22 ServerChunk wire format.
    [ProtoContract]
    private sealed class PackedVoxels
    {
        [ProtoMember(1)] public byte[]? Blocks { get; set; }
        [ProtoMember(2)] public byte[]? Light { get; set; }
        [ProtoMember(3)] public byte[]? LightPalette { get; set; }
        [ProtoMember(13)] public bool EmptyBeforeSave { get; set; }
        [ProtoMember(15)] public int Version { get; set; }
        [ProtoMember(16)] public byte[]? Fluids { get; set; }
    }

    [ProtoContract]
    private sealed class PackedRegion
    {
        [ProtoMember(3)] public IntDataMap2D? Climate { get; set; }
    }

    private sealed class SurfaceChunk : WorldChunk,IDisposable
    {
        private readonly IMapChunk? mapChunk;
        public override IMapChunk MapChunk => mapChunk??throw new NotSupportedException();
        public override HashSet<int> LightPositions { get; set; } = [];
        public override Dictionary<string, byte[]> ModData { get; set; } = [];

        public SurfaceChunk(ChunkDataPool pool, PackedVoxels data, IMapChunk? map,bool includeLight)
        {
            mapChunk = map;
            datapool = pool;
            chunkdataVersion = data.Version;
            Empty = data.EmptyBeforeSave;
            blocksCompressed = data.Blocks;
            fluidsCompressed = data.Fluids;
            if (includeLight)
            {
                lightCompressed=data.Light;
                lightSatCompressed=data.LightPalette;
            }
        }
    }

    [ProtoContract]
    private sealed class PackedSurveySection
    {
        [ProtoMember(1)] public byte[]? Blocks { get; set; }
        [ProtoMember(15)] public int Version { get; set; }
        [ProtoMember(16)] public byte[]? Fluids { get; set; }
    }

    internal static bool SampleSection(ChunkDataPool pool,byte[] bytes,int cy,int height,bool[] visible,ref ulong rays,Span<byte> result,int step=16,
        SurveyVoxels.Builder? voxels=null,byte[]? priorities=null)
    {
        using var input=new MemoryStream(bytes,false);
        var data=Serializer.Deserialize<PackedSurveySection>(input);
        if (data.Version!=2) return false;
        static bool Air(byte[]? b)=>b==null || b is [0,0,0,0];
        if (Air(data.Blocks) && Air(data.Fluids)) { voxels?.Air(cy); return true; }
        using var chunk=new SurfaceChunk(pool,new(){Version=2,Blocks=data.Blocks,Fluids=data.Fluids},null,false);
        chunk.Unpack();
        if (voxels==null) SampleRays((ChunkData)chunk.Data,cy,height,visible,ref rays,result,step);
        if (voxels!=null && priorities!=null)
        {
            var blocks=(ChunkData)chunk.Data;
            var cells=System.Buffers.ArrayPool<int>.Shared.Rent(32768);
            try
            {
                int n=32/step;
                var values=cells.AsSpan(0,n*n*n);
                if ((blocks.blocksLayer?.paletteCount??0)<=1 && (blocks.fluidsLayer?.paletteCount??0)<=1)
                {
                    int id=blocks.GetBlockIdUnsafe(0,BlockLayersAccess.Default);
                    values.Fill((uint)id<priorities.Length && priorities[id]>0 ? id : 0);
                }
                else if (step==1)
                {
                    for (int i=0;i<values.Length;i++)
                    {
                        int id=cy*32+(i>>10)>=height ? 0 : blocks.GetBlockIdUnsafe(i,BlockLayersAccess.Default);
                        values[i]=(uint)id<priorities.Length && priorities[id]>0 ? id : 0;
                    }
                }
                else
                {
                    int Read(int x,int y,int z)=>cy*32+y>=height ? 0 : blocks.GetBlockIdUnsafe((y*32+z)*32+x,BlockLayersAccess.Default);
                    System.Func<int,int,int,int> read=Read;
                    for (int y=0;y<n;y++)
                    for (int z=0;z<n;z++)
                    for (int x=0;x<n;x++)
                        values[(y*n+z)*n+x]=SurveyVoxels.SampleCube(read,x*step,y*step,z*step,step,priorities);
                }
                voxels.Add(cy,values);
            }
            finally { System.Buffers.ArrayPool<int>.Shared.Return(cells); }
        }
        return true;
    }

    internal static void SampleRays(ChunkData blocks,int cy,int height,bool[] visible,ref byte rays,Span<byte> result)
    {
        ulong remaining=rays;
        SampleRays(blocks,cy,height,visible,ref remaining,result);
        rays=(byte)remaining;
    }

    internal static void SampleRays(ChunkData blocks,int cy,int height,bool[] visible,ref ulong rays,Span<byte> result,int step=16)
    {
        int width=32/step;
        for (int i=0;i<width*width;i++)
        {
            ulong bit=1UL<<i;
            if ((rays&bit)==0) continue;
            int xz=(step/2+(i/width)*step)*32+step/2+(i%width)*step;
            for (int y=Math.Min(31,height-1-cy*32);y>=0;y--)
            {
                int id=blocks.GetBlockIdUnsafe((y<<10)+xz,BlockLayersAccess.Default);
                if ((uint)id>=visible.Length || !visible[id]) continue;
                WorldSurvey.Write(result,i,cy*32+y+1,id);
                rays&=~bit; break;
            }
        }
    }

    private readonly ICoreServerAPI api;
    private readonly ServerMain world;
    private readonly string path;
    private readonly Action<ColumnPos, SurfaceColumn?, bool?> onRead;
    private readonly record struct Job(ColumnPos Pos,bool Detailed,ulong DetailMask,Action<SurfacePatchReply>? OnPatch,
        int RayVersion=FarSurface.Version,ulong SkipMask=0);
    private readonly object gate=new();
    private readonly Queue<Job> columns=[], patches=[];
    private bool closing;
    private readonly int limit;
    private readonly Thread worker;
    private readonly Dictionary<ColumnPos,IntDataMap2D> climates=[];
    private readonly Queue<ColumnPos> climateOrder=[];
    private readonly Dictionary<int,SurfaceColumn> completedSeas=[];
    private readonly Dictionary<SurfaceColumn,byte[]> seaPayloads=[];

    private IntDataMap2D? ReadClimate(SqliteConnection db,int x,int z)
    {
        var key=new ColumnPos(x,z);
        if (climates.TryGetValue(key,out var map)) return map;
        using var query=db.CreateCommand();
        query.CommandText="SELECT data FROM mapregion WHERE position=$id";
        query.Parameters.AddWithValue("$id",unchecked((long)ChunkPos.ToChunkIndex(x,0,z)));
        if (query.ExecuteScalar() is not byte[] data) return null;
        using var input=new MemoryStream(data,false);
        map=Serializer.Deserialize<PackedRegion>(input).Climate;
        if (map==null) return null;
        if (climateOrder.Count==64) climates.Remove(climateOrder.Dequeue());
        climates.Add(key,map); climateOrder.Enqueue(key);
        return map;
    }

    public SavedSurfaceReader(ICoreServerAPI api, Action<ColumnPos, SurfaceColumn?, bool?> onRead,int limit)
    {
        this.limit=limit;
        this.api = api; this.onRead = onRead;
        world = (ServerMain)api.World;
        path = world.GetSaveFilepath();
        worker = new Thread(Run) { Name = "TerraVista saved surface reader", IsBackground = true };
        worker.Start();
    }
    public void Read(ColumnPos p,bool detailed)
    {
        lock (gate) { columns.Enqueue(new(p,detailed,0,null)); Monitor.Pulse(gate); }
    }
    public bool TryReadPatch(ColumnPos p,ulong detail,int rayVersion,ulong skipMask,Action<SurfacePatchReply> done)
    {
        lock (gate)
        {
            if (closing || patches.Count>=4) return false;
            patches.Enqueue(new(p,false,detail,done,rayVersion,skipMask)); Monitor.Pulse(gate); return true;
        }
    }

    private void Run()
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2
        }.ToString());
        var pool = new ChunkDataPool(32, world) { CacheSize = 32 };
        bool reported = false;
        bool patchTurn=true;
        while (true)
        {
            Job job;
            lock (gate)
            {
                while (!closing && columns.Count==0 && patches.Count==0) Monitor.Wait(gate);
                if (closing) break;
                job=(patches.Count>0 && (patchTurn || columns.Count==0) ? patches : columns).Dequeue();
                patchTurn=job.OnPatch==null;
            }
            var p=job.Pos;
            SurfaceColumn? data = null;
            bool? exists = null;
            var reply=job.OnPatch!=null ? new SurfacePatchReply {X=p.X,Z=p.Z,Limit=limit} : null;
            try
            {
                if (db.State != System.Data.ConnectionState.Open) db.Open();
                if (reply==null)
                {
                    data=ReadSnapshot(db,pool,p,job.Detailed,out bool onDisk,out _);
                    exists=onDisk;
                }
                else
                {
                    int packetBytes=0,detailBytes=0;
                    ulong incomplete=0, terrainMask=0, unread=0,absent=0;
                    var oceans=new List<OceanSurface>();
                    for (int z=0;z<HorizonView.PatchWidth;z++)
                    for (int x=0;x<HorizonView.PatchWidth;x++)
                    {
                        var key=new ColumnPos(p.X+x,p.Z+z);
                        int bit=z*HorizonView.PatchWidth+x;
                        if ((job.SkipMask&(1UL<<bit))!=0 || !key.InWorld(world.WorldMap.MapSizeX,world.WorldMap.MapSizeZ))
                        {
                            unread |= 1UL << bit;
                            continue;
                        }
                        bool detail=detailBytes<512*1024 && (job.DetailMask&(1UL<<bit))!=0;
                        bool existsOnDisk;
                        int oceanId;
                        SurfaceColumn? col;
                        try { col=ReadSnapshot(db,pool,key,detail,out existsOnDisk,out oceanId,true); }
                        catch (Exception e) when (e is IOException or InvalidDataException or SqliteException or ProtoException)
                        {
                            if (!reported) api.Logger.Warning("TerraVista deferred saved column {0},{1} to the engine: {2}",key.X,key.Z,e.Message);
                            reported=true;
                            unread|=1UL<<bit; incomplete|=1UL<<bit;
                            continue;
                        }
                        if (col==null)
                        {
                            if (oceanId>0) oceans.Add(new() {Offset=bit,Top=world.SeaLevel,Block=oceanId});
                            else if (existsOnDisk) incomplete |= 1UL << bit;
                            else absent|=1UL<<bit;
                            continue;
                        }
                        byte[] samples=seaPayloads.TryGetValue(col,out var uniform)?uniform:col.Encode(false,job.RayVersion);
                        byte[]? sky=col.Volume?.EncodeSky();
                        if (col.Source == SurfaceSource.TerrainSnapshot)
                        {
                            terrainMask |= 1UL << (z * HorizonView.PatchWidth + x);
                            if (col.HasUnknownTerrain) incomplete |= 1UL << (z * HorizonView.PatchWidth + x);
                        }
                        if (samples.Length>192*1024 && col.Volume!=null)
                        {
                            col.FarVoxels=FarSurface.From(col);
                            col.Volume=null; samples=col.Encode(false,job.RayVersion); sky=null;
                        }
                        if (samples.Length+(sky?.Length??0)>192*1024) sky=null;
                        int size=samples.Length+(sky?.Length??0);
                        if (reply.Columns.Count>0 && packetBytes+size>192*1024)
                        {
                            var part=reply; part.More=true;
                            api.Event.EnqueueMainThreadTask(()=>job.OnPatch!(part),"terravista-saved-patch");
                            reply=new(){X=p.X,Z=p.Z,Limit=limit}; packetBytes=0;
                        }
                        reply.Columns.Add(new(){X=key.X,Z=key.Z,Source=(int)col.Source,Samples=samples,Skylight=sky});
                        packetBytes+=size;
                        if (detail) detailBytes+=size;
                    }
                    reply.IncompleteMask=incomplete;
                    reply.UnreadMask=unread;
                    reply.AbsentMask=absent;
                    reply.TerrainMask=terrainMask;
                    reply.Oceans=oceans;
                    reply.OceanSurvey=true;
                    reply.Climate=SurfaceClimate.Sample(p,world.BlockAccessor.RegionSize,(rx,rz)=>ReadClimate(db,rx,rz));
                }
            }
            catch (Exception e)
            {
                if (!reported) api.Logger.Warning("TerraVista will use the engine save reader for unavailable snapshots: {0}", e.Message);
                reported = true;
                if (reply is {OceanSurvey:false}) reply.IncompleteMask=reply.UnreadMask=ulong.MaxValue;
            }
            if (reply!=null) api.Event.EnqueueMainThreadTask(()=>job.OnPatch!(reply),"terravista-saved-patch");
            else api.Event.EnqueueMainThreadTask(() => onRead(p, data, exists), "terravista-saved-surface");
        }
        pool.FreeAll();
    }

    private SurfaceColumn? ReadSnapshot(SqliteConnection db, ChunkDataPool pool, ColumnPos p,bool detailed,
        out bool exists,out int oceanId,bool checkOcean=false)
    {
        oceanId=0;
        using var transaction = db.BeginTransaction(deferred: true);
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT data FROM mapchunk WHERE position=$id";
        var id = cmd.Parameters.Add("$id", SqliteType.Integer);
        id.Value = unchecked((long)ChunkPos.ToChunkIndex(p.X, 0, p.Z));
        exists=false;
        if (cmd.ExecuteScalar() is not byte[] bytes) return null;
        exists=true;
        var map = ServerMapChunk.FromBytes(bytes);
        bool unfinished=map.CurrentIncompletePass<=EnumWorldGenPass.Vegetation;
        if (unfinished && (!checkOcean || map.CurrentIncompletePass<=EnumWorldGenPass.Terrain)) return null;
        bool deepWater = checkOcean && (unfinished || !detailed) && SurfaceCapture.IsDeepSeaLevel(map.RainHeightMap,
            map.WorldGenTerrainHeightMap,map.YMax,world.SeaLevel);
        cmd.CommandText = "SELECT data FROM chunk WHERE position=$id";
        var layers = new Dictionary<int, SurfaceChunk?>();
        IWorldChunk? Layer(int y)
        {
            if (layers.TryGetValue(y, out var found)) return found;
            id.Value = unchecked((long)ChunkPos.ToChunkIndex(p.X,y,p.Z));
            if (cmd.ExecuteScalar() is not byte[] payload) return layers[y] = null;
            using var stream = new MemoryStream(payload, false);
            var voxels = Serializer.Deserialize<PackedVoxels>(stream);
            // The server owns the block/fluid migration for older saves.
            if (voxels.Version != 2) throw new InvalidDataException($"Chunk compression version {voxels.Version} requires the engine reader.");
            return layers[y] = new SurfaceChunk(pool, voxels, map,detailed && !unfinished);
        }
        try
        {
            int waterSection=(world.SeaLevel-1)>>5;
            if (deepWater && (!detailed || unfinished) && SurfaceCapture.HighestSection(world.BlockAccessor.MapSizeY,world.SeaLevel-1,Layer)==waterSection &&
                Layer(waterSection) is {} waterLayer)
            {
                waterLayer.Unpack();
                if (waterLayer.Data is ChunkData blocks)
                {
                    int waterId=SurfaceCapture.UniformWater((world.SeaLevel-1)&31,blocks.GetBlockIdUnsafe);
                    if (IsFullWater(waterId))
                    {
                        if (unfinished) { oceanId=waterId; return null; }
                        if (!completedSeas.TryGetValue(waterId,out var surface))
                        {
                            completedSeas[waterId]=surface=new(SurfaceSource.Saved);
                            int rgb=SurfaceCapture.MaterialColor(world.Blocks[waterId]);
                            for (int i=0;i<1024;i++) surface.Set(i,world.SeaLevel,rgb,-waterId);
                            seaPayloads[surface]=surface.Encode(false);
                        }
                        return surface;
                    }
                }
            }
            if (!unfinished)
                return SurfaceCapture.Read(world,p,map,Layer,SurfaceSource.Saved,includeVolume:detailed,privateChunks:true);
            {
                var terrain = SurfaceCapture.Read(world,p,map,Layer,SurfaceSource.TerrainSnapshot,includeVolume:false,privateChunks:true);
                int shoreY=world.SeaLevel-1;
                ChunkData? capBlocks=null;
                bool DryCap(int i)
                {
                    if (capBlocks==null)
                    {
                        if (Layer(shoreY>>5) is not {} capLayer) return false;
                        capLayer.Unpack();
                        if (capLayer.Data is not ChunkData data) return false;
                        capBlocks=data;
                    }
                    int index=((shoreY&31)<<10)+i;
                    int solid=capBlocks.GetBlockIdUnsafe(index,BlockLayersAccess.Solid);
                    return capBlocks.GetBlockIdUnsafe(index,BlockLayersAccess.Fluid)==0 && IsGroundMaterial(solid);
                }
                return terrain != null && SurfaceCapture.VerifyTerrain(terrain,map.RainHeightMap,map.WorldGenTerrainHeightMap,
                    world.SeaLevel, IsFullWater, IsNaturalGround, DryCap)>0 ? terrain : null;
            }
        }
        finally { foreach (var layer in layers.Values) layer?.Dispose(); }
    }

    private bool IsFullWater(int id) => id > 0 && id < world.Blocks.Count && world.Blocks[id] is
        { IsMissing:false, DrawType:EnumDrawType.Liquid, BlockMaterial:EnumBlockMaterial.Water, LiquidLevel:7 };

    private bool IsGroundMaterial(int id) => id > 0 && id < world.Blocks.Count && world.Blocks[id] is
        { IsMissing:false, BlockMaterial:EnumBlockMaterial.Stone or EnumBlockMaterial.Soil or EnumBlockMaterial.Sand or EnumBlockMaterial.Gravel };

    private bool IsNaturalGround(int id) => IsGroundMaterial(id) && SurfaceCapture.UsesCubeFaces(world.Blocks[id]);

    public void Dispose()
    {
        lock (gate) { closing=true; Monitor.Pulse(gate); }
        worker.Join();
    }
}
