using ProtoBuf;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace TerraVista;

[ProtoContract]
internal sealed class SurfaceRequest
{
    [ProtoMember(1)] public int X { get; set; }
    [ProtoMember(2)] public int Z { get; set; }
    [ProtoMember(3)] public bool Detailed { get; set; }
    [ProtoMember(4)] public int RayVersion { get; set; }
}

[ProtoContract]
internal sealed class SurfaceReply
{
    [ProtoMember(1)] public int X { get; set; }
    [ProtoMember(2)] public int Z { get; set; }
    [ProtoMember(3)] public int Source { get; set; }
    [ProtoMember(4)] public byte[]? Samples { get; set; }
    [ProtoMember(5)] public int Limit { get; set; }
    [ProtoMember(6)] public byte[]? Climate { get; set; }
    [ProtoMember(7)] public byte[]? Skylight { get; set; }
}

[ProtoContract]
internal sealed class SurfacePatchRequest
{
    [ProtoMember(1)] public int X { get; set; }
    [ProtoMember(2)] public int Z { get; set; }
    [ProtoMember(3)] public ulong DetailMask { get; set; }
    [ProtoMember(4)] public long Ticket { get; set; }
    [ProtoMember(5)] public int RayVersion { get; set; }
}

[ProtoContract]
internal sealed class OceanSurface
{
    [ProtoMember(1)] public int Offset { get; set; }
    [ProtoMember(2)] public int Top { get; set; }
    [ProtoMember(3)] public int Block { get; set; }
}

[ProtoContract]
internal sealed class SurfacePatchReply
{
    [ProtoMember(1)] public int X { get; set; }
    [ProtoMember(2)] public int Z { get; set; }
    [ProtoMember(3)] public int Limit { get; set; }
    [ProtoMember(4)] public List<SurfaceReply> Columns { get; set; }=[];
    [ProtoMember(5)] public bool More { get; set; }
    // Set on the last packet. These columns exist on disk and still need the
    // engine to complete generation before we can send their surface.
    [ProtoMember(6)] public ulong IncompleteMask { get; set; }
    [ProtoMember(7)] public List<OceanSurface> Oceans { get; set; }=[];
    [ProtoMember(8)] public bool OceanSurvey { get; set; }
    [ProtoMember(9)] public ulong TerrainMask { get; set; }
    [ProtoMember(10)] public byte[]? Climate { get; set; }
    [ProtoMember(11)] public ulong UnreadMask { get; set; }
    [ProtoMember(12)] public long Ticket { get; set; }
    [ProtoMember(13)] public ulong AbsentMask { get; set; }
    [ProtoMember(14)] public bool GeneratesMissing { get; set; }
}

public sealed class HorizonServer : ModSystem
{
    internal const string ChannelName = "terravista-surface-v8";
    internal const string SettingsChannelName = "terravista-settings-v1";
    private const string SettingsFile = "terravista-server.json";
    private ICoreServerAPI api = null!;
    private IServerNetworkChannel channel = null!;
    private IServerNetworkChannel settingsChannel = null!;
    private HorizonServerConfig activeSettings = null!, savedSettings = null!;
    private int settingsRevision;
    private readonly Dictionary<string, Queue<ColumnPos>> pending = [];
    private readonly Queue<string> players = [];
    private readonly Dictionary<ColumnPos, List<string>> running = [];
    private readonly Dictionary<string,int> rayVersions=[];
    private readonly HashSet<ColumnPos> detailedRequests=[];
    private readonly Dictionary<ColumnPos,long> loading=[];
    private SavedSurfaceReader? reader;
    private readonly Dictionary<string,int> patchReads=[];
    private SavedSurfaceReader Reader => reader??=new(api,OnSavedRead,limit);
    private long listener;
    private int limit, concurrency;
    private bool closed,generateMissing;

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;
    public override void StartServerSide(ICoreServerAPI api)
    {
        this.api = api;
        var config = TerraVistaSettings.Read(api, SettingsFile, new HorizonServerConfig()).Normalized();
        savedSettings = activeSettings = config;
        settingsChannel = api.Network.RegisterChannel(SettingsChannelName)
            .RegisterMessageType<ServerSettingsRequest>().RegisterMessageType<ServerSettingsReply>()
            .SetMessageHandler<ServerSettingsRequest>(HandleSettings);
        if (!config.EnableWorldgenAssistance) return;
        limit = config.MaxDistanceBlocks;
        concurrency = config.ConcurrentColumns;
        generateMissing=config.GenerateMissingColumns;
        channel = api.Network.RegisterChannel(ChannelName)
            .RegisterMessageType<SurfaceRequest>().RegisterMessageType<SurfaceReply>()
            .RegisterMessageType<SurfacePatchRequest>().RegisterMessageType<SurfacePatchReply>()
            .SetMessageHandler<SurfaceRequest>(Receive).SetMessageHandler<SurfacePatchRequest>(ReceivePatch);
        listener = api.Event.RegisterGameTickListener(Tick, 90);
        api.Logger.Notification("TerraVista server terrain assistance ready (radius {0}, concurrent columns {1}).", limit, concurrency);
    }

    private void HandleSettings(IServerPlayer player, ServerSettingsRequest request)
    {
        bool canEdit = player.HasPrivilege(Privilege.controlserver);
        var result = SettingsResult.Read;
        if (request.Update is {} update)
        {
            if (!canEdit) result = SettingsResult.Denied;
            else if (request.Revision != settingsRevision) result = SettingsResult.Conflict;
            else
            {
                update = update.Normalized();
                if (TerraVistaSettings.TryWrite(api, SettingsFile, update))
                {
                    savedSettings = update;
                    settingsRevision++;
                    result = SettingsResult.Saved;
                }
                else result = SettingsResult.WriteFailed;
            }
        }
        settingsChannel.SendPacket(new ServerSettingsReply
        {
            Id = request.Id, Config = savedSettings, Revision = settingsRevision, CanEdit = canEdit,
            RestartPending = savedSettings != activeSettings, Result = result
        }, player);
    }

    private bool InRange(IServerPlayer player, ColumnPos key,int margin=32)
    {
        var p = player.Entity?.Pos;
        if (p == null || p.Dimension != 0 || !key.InWorld(api.WorldManager.MapSizeX,api.WorldManager.MapSizeZ)) return false;
        double dx = key.X * 32+16 - p.X, dz = key.Z * 32+16 - p.Z, radius = limit + margin;
        return dx * dx + dz * dz <= radius * radius;
    }

    private void ReceivePatch(IServerPlayer player,SurfacePatchRequest message)
    {
        const int width=HorizonView.PatchWidth;
        var origin=new ColumnPos(message.X,message.Z);
        if (closed || ((origin.X|origin.Z)&(width-1))!=0 || !InRange(player,origin,width*48)) return;
        string uid=player.PlayerUID;
        int n=patchReads.GetValueOrDefault(uid);
        if (n>=4) return;
        ulong detail=message.DetailMask;
        for (int i=0;detail!=0 && i<width*width;i++)
            if (!AllowDetail(player,new(origin.X+i%width,origin.Z+i/width))) detail&=~(1UL<<i);
        if (Reader.TryReadPatch(origin,detail,message.RayVersion,reply=>
        {
            if (closed) return;
            if (!reply.More && --patchReads[uid]==0) patchReads.Remove(uid);
            if (api.World.PlayerByUid(uid) is not IServerPlayer target || !InRange(target,origin,width*48)) return;
            reply.Columns.RemoveAll(c=>!InRange(target,new(c.X,c.Z)));
            reply.Oceans.RemoveAll(c=>!InRange(target,new(origin.X+(c.Offset&7),origin.Z+(c.Offset>>3))));
            if (!reply.More)
            {
                for (int i=0;i<64;i++)
                    if (!InRange(target,new(origin.X+(i&7),origin.Z+(i>>3))))
                    {
                        ulong bit=1UL<<i;
                        reply.UnreadMask|=bit; reply.AbsentMask&=~bit; reply.IncompleteMask&=~bit;
                    }
                reply.GeneratesMissing=generateMissing;
            }
            reply.Ticket=message.Ticket;
            channel.SendPacket(reply,target);
        })) patchReads[uid]=n+1;
    }

    private bool AllowDetail(IServerPlayer player,ColumnPos key)
    {
        int native=player.WorldData.LastApprovedViewDistance>0 ? player.WorldData.LastApprovedViewDistance : player.WorldData.DesiredViewDistance;
        double radius=Math.Min(limit+32,HorizonView.VolumeRadius(Math.Clamp(native,32,16384))+64);
        double dx=key.X*32+16-player.Entity.Pos.X,dz=key.Z*32+16-player.Entity.Pos.Z;
        return dx*dx+dz*dz<=radius*radius;
    }

    private void Receive(IServerPlayer player, SurfaceRequest message)
    {
        var key = new ColumnPos(message.X, message.Z);
        if (closed || !InRange(player, key)) return;
        rayVersions[player.PlayerUID]=message.RayVersion;
        if (!pending.TryGetValue(player.PlayerUID, out var queue))
        {
            pending[player.PlayerUID] = queue = new();
            players.Enqueue(player.PlayerUID);
        }
        if (queue.Count < 20 && !queue.Contains(key))
        {
            queue.Enqueue(key);
            if (message.Detailed && AllowDetail(player,key)) detailedRequests.Add(key);
        }
    }

    private void Tick(float dt)
    {
        long now=Environment.TickCount64;
        foreach (var (key,since) in loading)
            if (now-since>60000) { loading.Remove(key); Finish(key,null); }
        if (api.WorldManager.CurrentGeneratingChunkCount > 350) return;
        for (int i = 0; i < concurrency && running.Count < concurrency && players.TryDequeue(out string? uid); i++)
        {
            var queue = pending[uid];
            var key = queue.Dequeue();
            var player = api.World.PlayerByUid(uid) as IServerPlayer;
            if (queue.Count == 0 || player == null) pending.Remove(uid); else players.Enqueue(uid);
            if (player == null || !InRange(player, key)) { if (!running.ContainsKey(key)) detailedRequests.Remove(key); continue; }
            if (running.TryGetValue(key, out var waiters))
            {
                if (!waiters.Contains(uid)) waiters.Add(uid);
                continue;
            }
            running[key] = [uid];
            var loaded = LoadSurface(key);
            if (loaded != null) { Finish(key, loaded); continue; }
            Reader.Read(key,detailedRequests.Contains(key));
        }
    }

    private SurfaceColumn? LoadSurface(ColumnPos key)
    {
        var map = api.WorldManager.GetMapChunk(key.X, key.Z);
        if (map==null || map.CurrentPass <= EnumWorldGenPass.Vegetation) return null;
        return SurfaceCapture.Read(api.World, key, map, y => api.World.BlockAccessor.GetChunk(key.X, y, key.Z),
            SurfaceSource.Saved, includeVolume:detailedRequests.Contains(key));
    }

    private void OnSavedRead(ColumnPos key, SurfaceColumn? snapshot, bool? exists)
    {
        if (closed) return;
        var live=LoadSurface(key);
        if (live != null || snapshot != null)
        {
            Finish(key,live ?? snapshot);
            return;
        }
        if (exists.HasValue || generateMissing) { LoadColumn(key,exists==true); return; }
        api.WorldManager.TestMapChunkExists(key.X,key.Z,onDisk =>
            api.Event.EnqueueMainThreadTask(() => LoadColumn(key,onDisk), "terravista-check-save"));
    }

    private void LoadColumn(ColumnPos key, bool exists)
    {
        if (closed) return;
        if (!generateMissing && !exists) { Finish(key,null); return; }
        long started=Environment.TickCount64;
        loading[key]=started;
        // 1.22.7 invokes OnLoaded on the server thread, including the synchronous
        // already-loaded path. A late completion must not finish a later attempt.
        api.WorldManager.LoadChunkColumnPriority(key.X,key.Z,new ChunkLoadOptions
        {
            KeepLoaded=false,
            OnLoaded=() =>
            {
                if (closed || !loading.TryGetValue(key,out long current) || current!=started) return;
                loading.Remove(key);
                Finish(key,LoadSurface(key));
            }
        });
    }

    private void Finish(ColumnPos key, SurfaceColumn? column)
    {
        var reply = new SurfaceReply { X = key.X, Z = key.Z, Limit = limit,
            Source = column == null ? 0 : (int)column.Source, Samples = column?.Encode(false), Skylight=column?.Volume?.EncodeSky() };
        if (column!=null)
        {
            var accessor=api.World.BlockAccessor;
            reply.Climate=SurfaceClimate.Sample(SurfaceClimate.Origin(key),accessor.RegionSize,
                (x,z)=>accessor.GetMapRegion(x,z)?.ClimateMap);
        }
        detailedRequests.Remove(key);
        if (!running.Remove(key, out var waiters)) return;
        byte[]? current=reply.Samples,legacy=null;
        foreach (var uid in waiters)
            if (api.World.PlayerByUid(uid) is IServerPlayer p && InRange(p, key))
            {
                reply.Samples=column?.FarVoxels!=null && rayVersions.GetValueOrDefault(uid)<FarSurface.Version
                    ? legacy??=column.Encode(false,2) : current;
                channel.SendPacket(reply, p);
            }
    }

    public override void Dispose()
    {
        closed = true;
        if (listener != 0) api.Event.UnregisterGameTickListener(listener);
        reader?.Dispose();
        base.Dispose();
    }
}

[ProtoContract]
public sealed record HorizonServerConfig
{
    // The JSON defaults are true. Include false explicitly when serializing a saved configuration.
    [ProtoMember(1, IsRequired = true)] public bool EnableWorldgenAssistance { get; set; } = true;
    [ProtoMember(2, IsRequired = true)] public bool GenerateMissingColumns { get; set; } = true;
    [ProtoMember(3)] public int MaxDistanceBlocks { get; set; } = 32768;
    [ProtoMember(4)] public int ConcurrentColumns { get; set; } = 2;

    internal HorizonServerConfig Normalized() => this with
    {
        MaxDistanceBlocks = Math.Clamp(MaxDistanceBlocks, 256, 32768),
        ConcurrentColumns = Math.Clamp(ConcurrentColumns, 1, 6)
    };
}

[ProtoContract]
internal sealed class ServerSettingsRequest
{
    [ProtoMember(1)] public int Id { get; set; }
    [ProtoMember(2)] public int Revision { get; set; }
    [ProtoMember(3)] public HorizonServerConfig? Update { get; set; }
}

internal enum SettingsResult { Read, Saved, Denied, Conflict, WriteFailed }

[ProtoContract]
internal sealed class ServerSettingsReply
{
    [ProtoMember(1)] public int Id { get; set; }
    [ProtoMember(2)] public HorizonServerConfig Config { get; set; } = new();
    [ProtoMember(3)] public int Revision { get; set; }
    [ProtoMember(4)] public bool CanEdit { get; set; }
    [ProtoMember(5)] public bool RestartPending { get; set; }
    [ProtoMember(6)] public SettingsResult Result { get; set; }
}
