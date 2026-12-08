using ProtoBuf;
using System.Collections.Concurrent;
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
    [ProtoMember(5)] public bool Background { get; set; }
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
    [ProtoMember(8)] public byte[]? Coarse { get; set; }
}

[ProtoContract]
internal sealed class SurfacePatchRequest
{
    [ProtoMember(1)] public int X { get; set; }
    [ProtoMember(2)] public int Z { get; set; }
    [ProtoMember(3)] public ulong DetailMask { get; set; }
    [ProtoMember(4)] public long Ticket { get; set; }
    [ProtoMember(5)] public int RayVersion { get; set; }
    [ProtoMember(6)] public ulong SkipMask { get; set; }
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
    internal const string SurveyChannelName = "terravista-survey-v2";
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
    private readonly Dictionary<ColumnPos,long> awaitingGeneration=[];
    private readonly Queue<(ColumnPos Pos,long Ticket)> generationQueue=[];
    private long generationTicket;
    private readonly GenerationBudget generationBudget=new();
    private NativeGenerationPressure? nativePressure;
    private int ActiveColumns=>running.Count-awaitingGeneration.Count;
    private sealed class BackgroundColumn(ColumnPos pos,string player,int layer,long deadline)
    {
        public readonly ColumnPos Pos=pos;
        public readonly string Player=player;
        public readonly long Deadline=deadline;
        public int Layer=layer;
        public byte Rays=15;
        public readonly byte[] Samples=new byte[WorldSurvey.ColumnBytes];
    }
    private BackgroundColumn? background;
    private long nextBackground;
    private readonly Queue<(ColumnPos Pos,IEnumerator<SurfaceColumn?> Steps,bool ReadSaveOnMiss)> captures=[];
    private sealed record Payload(ColumnPos Pos,SurfaceReply Reply,byte[]? Legacy,string? Error=null);
    private readonly ConcurrentQueue<Payload> encoded=new();
    private SavedSurfaceReader? reader;
    private SavedSurveyReader? surveyReader;
    private IServerNetworkChannel surveyChannel=null!;
    private readonly Dictionary<string,int> surveyReads=[];
    private readonly Dictionary<string,int> patchReads=[];
    private SavedSurfaceReader Reader => reader??=new(api,OnSavedRead,limit);
    private long listener;
    private ServerPreload? preload;
    private int limit, concurrency;
    private bool closed,generateMissing;
    private WorldgenBackpressure? worldgenBackpressure;

    public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;
    public override void StartServerSide(ICoreServerAPI api)
    {
        this.api = api;
        nativePressure=new(api.World);
        if(!nativePressure.Supported)
            api.Logger.Warning("TerraVista optional terrain generation paused: native pending-queue layout is unsupported. Saved terrain reads remain available.");
        worldgenBackpressure=new(api.Logger);
        var config = TerraVistaSettings.Read(api, SettingsFile, new HorizonServerConfig()).Normalized();
        savedSettings = activeSettings = config;
        concurrency = config.ConcurrentColumns;
        preload=new(api,config);
        preload.Register();
        listener = api.Event.RegisterGameTickListener(Tick, 90);
        settingsChannel = api.Network.RegisterChannel(SettingsChannelName)
            .RegisterMessageType<ServerSettingsRequest>().RegisterMessageType<ServerSettingsReply>()
            .SetMessageHandler<ServerSettingsRequest>(HandleSettings);
        if (!config.EnableWorldgenAssistance) return;
        limit = config.MaxDistanceBlocks;
        generateMissing=config.GenerateMissingColumns;
        surveyChannel=api.Network.RegisterChannel(SurveyChannelName)
            .RegisterMessageType<SurveyRequest>().RegisterMessageType<SurveyReply>().SetMessageHandler<SurveyRequest>(ReceiveSurvey);
        channel = api.Network.RegisterChannel(ChannelName)
            .RegisterMessageType<SurfaceRequest>().RegisterMessageType<SurfaceReply>()
            .RegisterMessageType<SurfacePatchRequest>().RegisterMessageType<SurfacePatchReply>()
            .SetMessageHandler<SurfaceRequest>(Receive).SetMessageHandler<SurfacePatchRequest>(ReceivePatch);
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
            RestartPending = savedSettings != activeSettings, Result = result,
            Preload = request.Update == null ? preload?.Handle(request.PreloadAction, request.RadiusBlocks, canEdit) : null
        }, player);
    }

    private void ReceiveSurvey(IServerPlayer player,SurveyRequest request)
    {
        var pos=player.Entity?.Pos;
        int width=api.WorldManager.MapSizeX/32,length=api.WorldManager.MapSizeZ/32;
        if (closed || pos==null || pos.Dimension!=0 || ((request.X|request.Z)&(WorldSurvey.Size-1))!=0 ||
            (uint)(request.X>>5)>=width || (uint)(request.Z>>5)>=length || request.Radius<256 || request.Step is not (1 or 2 or 4 or 8 or 16) ||
            request.Step<4 && !request.IncludeVoxels || request.Columns is {} columns && columns.Length!=WorldSurvey.Count/8) return;
        if (request.Step<16 && request.IncludeVoxels && (request.Columns==null ||
            request.Columns.Sum(b=>System.Numerics.BitOperations.PopCount((uint)b))>WorldSurvey.FineBatch)) return;
        string uid=player.PlayerUID;
        int inFlight=surveyReads.GetValueOrDefault(uid);
        if (inFlight>=WorldSurvey.MaxInFlight) return;
        int radius=Math.Min(request.Radius,limit);
        int cx=request.X/32,cz=request.Z/32;
        var mask=new byte[WorldSurvey.Count/8];
        void Filter(double px,double pz,bool initial)
        {
            for (int i=0;i<WorldSurvey.Count;i++)
            {
                int x=cx+i%WorldSurvey.Columns,z=cz+i/WorldSurvey.Columns;
                bool allowed=x<width && z<length && WorldSurvey.InRange(x,z,px,pz,radius) &&
                    (request.Columns==null || WorldSurvey.Has(request.Columns,i));
                if (initial && allowed) WorldSurvey.Mark(mask,i);
                if (!allowed) mask[i>>3]&=(byte)~(1<<(i&7));
            }
        }
        Filter(pos.X,pos.Z,true);
        if (!mask.AsSpan().ContainsAnyExcept((byte)0))
        {
            surveyChannel.SendPacket(new SurveyReply{X=request.X,Z=request.Z,Ticket=request.Ticket,Limit=limit,Checked=mask,Step=request.Step},player);
            return;
        }
        surveyReader??=new(api);
        if (surveyReader.TryRead(request,mask,reply=>
        {
            if (closed) return;
            if (--surveyReads[uid]==0) surveyReads.Remove(uid);
            if (api.World.PlayerByUid(uid) is not IServerPlayer target || target.Entity?.Pos is not {Dimension:0} p) return;
            Filter(p.X,p.Z,false);
            if (reply.Missing is {} absent)
                for (int i=0;i<absent.Length;i++) absent[i]&=mask[i];
            if (reply.Samples is {} samples)
            {
                int size=WorldSurvey.ColumnSize(request.Step);
                for (int i=0;i<WorldSurvey.Count;i++)
                    if (!WorldSurvey.Has(mask,i)) Array.Clear(samples,i*size,size);
            }
            reply.Limit=limit;
            reply.GeneratesMissing=generateMissing;
            surveyChannel.SendPacket(reply,target);
        })) surveyReads[uid]=inFlight+1;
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
        if (Reader.TryReadPatch(origin,detail,message.RayVersion,message.SkipMask,reply=>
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
        if (message.Background)
        {
            long now=Environment.TickCount64;
            if (!generateMissing || background!=null || running.Count!=0 || pending.Count!=0 || now<nextBackground ||
                AvailableGeneration(now,1)==0)
            {
                channel.SendPacket(new SurfaceReply {X=key.X,Z=key.Z,Limit=limit},player);
                return;
            }
            // Normal engine priority, one job across all players, never kept loaded.
            nextBackground=now+10000;
            background=new(key,player.PlayerUID,(api.WorldManager.MapSizeY-1)/32,now+60000);
            api.WorldManager.LoadChunkColumn(key.X,key.Z,false);
            return;
        }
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

    private int AvailableGeneration(long now,int slots)=>generationBudget.Available(now,
        api.World.AllOnlinePlayers.Length,api.WorldManager.CurrentGeneratingChunkCount,slots,nativePressure?.Pending??true);

    private void Tick(float dt)
    {
        long now=Environment.TickCount64;
        int preloadSlots=Math.Max(0,concurrency-ActiveColumns-(background!=null ? 1 : 0));
        if (pending.Count>0) preloadSlots=Math.Max(0,preloadSlots-1);
        int generationSlots=AvailableGeneration(now,preloadSlots);
        preload?.Tick(now,awaitingGeneration.Count>0 ? 0 : generationSlots);
        while (encoded.TryDequeue(out var payload)) Send(payload);
        if (background is {} quiet) PollBackground(quiet,now);
        long start=System.Diagnostics.Stopwatch.GetTimestamp();
        while (captures.TryPeek(out var capture))
        {
            bool advanced=capture.Steps.MoveNext();
            if (!advanced || capture.Steps.Current!=null)
            {
                var result=advanced ? capture.Steps.Current : null;
                captures.Dequeue(); capture.Steps.Dispose();
                if (result==null && capture.ReadSaveOnMiss) Reader.Read(capture.Pos,detailedRequests.Contains(capture.Pos));
                else Finish(capture.Pos,result);
            }
            if (System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds>=1) break;
        }
        foreach (var (key,since) in loading)
        {
            bool canCapture=GenerationBudget.CanCapture(ActiveColumns,concurrency,awaitingGeneration.ContainsKey(key));
            if (canCapture && GenerationReady(key) && QueueLiveSurface(key,false)) { loading.Remove(key); awaitingGeneration.Remove(key); }
            else if (now-since>60000) { loading.Remove(key); awaitingGeneration.Remove(key); Finish(key,null); }
        }
        // Saved reads can continue while worldgen is busy. Only missing terrain
        // joins the ordinary engine queue, never its player-priority queue.
        while(generationQueue.TryPeek(out var obsolete) &&
            (!awaitingGeneration.TryGetValue(obsolete.Pos,out long ticket) || ticket!=obsolete.Ticket)) generationQueue.Dequeue();
        if(AvailableGeneration(now,concurrency-ActiveColumns)>0 &&
            generationQueue.TryDequeue(out var generated))
        {
            var key=generated.Pos;
            awaitingGeneration.Remove(key);
            if(running.TryGetValue(key,out var waiters) && waiters.Any(uid=>
                api.World.PlayerByUid(uid) is IServerPlayer p && InRange(p,key)))
            {
                loading[key]=now;
                api.WorldManager.LoadChunkColumn(key.X,key.Z,false);
            }
            else { loading.Remove(key); Finish(key,null); }
        }
        // Waiting for optional worldgen must not monopolize the slots used to
        // restore existing terrain. The deferred backlog has its own bound.
        for (int i = 0; i < concurrency && ActiveColumns < concurrency && players.TryDequeue(out string? uid); i++)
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
            if (QueueLiveSurface(key)) continue;
            Reader.Read(key,detailedRequests.Contains(key));
        }
    }

    private void PollBackground(BackgroundColumn job,long now)
    {
        var p=job.Pos;
        if (api.World.PlayerByUid(job.Player) is not IServerPlayer target || !InRange(target,p))
        { background=null; return; }
        if (now<job.Deadline)
        {
            if (api.WorldManager.GetMapChunk(p.X,p.Z) is not {CurrentPass:>EnumWorldGenPass.Vegetation} ||
                api.World.BlockAccessor.GetChunk(p.X,job.Layer,p.Z) is not {} chunk) return;
            chunk.AcquireBlockReadLock();
            try
            {
                if (chunk.Data is Vintagestory.Common.ChunkData blocks)
                {
                    surveyReader??=new(api);
                    SavedSurfaceReader.SampleRays(blocks,job.Layer,api.WorldManager.MapSizeY,surveyReader.Visible,ref job.Rays,job.Samples);
                }
                else { background=null; return; }
            }
            finally { chunk.ReleaseBlockReadLock(); }
            if (--job.Layer>=0 && job.Rays!=0) return;
        }
        background=null;
        channel.SendPacket(new SurfaceReply {X=p.X,Z=p.Z,Limit=limit,Coarse=job.Layer<0 || job.Rays==0 ? job.Samples : null},target);
    }

    private bool QueueLiveSurface(ColumnPos key,bool readSaveOnMiss=true)
    {
        var map = api.WorldManager.GetMapChunk(key.X, key.Z);
        if (map==null || map.CurrentPass<=EnumWorldGenPass.Vegetation ||
            api.World.BlockAccessor.GetChunk(key.X,map.YMax>>5,key.Z)==null) return false;
        var steps=SurfaceCapture.ReadSteps(api.WorldManager.MapSizeY,api.World.Blocks,key,map,
            y=>api.World.BlockAccessor.GetChunk(key.X,y,key.Z),SurfaceSource.Saved,null,includeVolume:true);
        captures.Enqueue((key,steps.GetEnumerator(),readSaveOnMiss));
        return true;
    }

    private void OnSavedRead(ColumnPos key, SurfaceColumn? snapshot, bool? exists)
    {
        if (closed) return;
        if (snapshot!=null) { Finish(key,snapshot); return; }
        // Saved-only assistance must not enqueue the engine worldgen pipeline
        // for an incomplete/unreadable saved column. Even an existing column
        // can require neighbor generation and repeated stage retries there.
        // Live captures and later committed snapshots can fill it normally.
        if (!generateMissing) { Finish(key,null); return; }
        LoadColumn(key,exists==true);
    }

    private void LoadColumn(ColumnPos key, bool exists)
    {
        if (closed) return;
        if (!generateMissing && !exists) { Finish(key,null); return; }
        if(awaitingGeneration.Count>=Math.Max(8,concurrency*4)) { Finish(key,null); return; }
        loading[key]=Environment.TickCount64;
        if(awaitingGeneration.TryAdd(key,++generationTicket)) generationQueue.Enqueue((key,generationTicket));
    }

    private bool GenerationReady(ColumnPos key)
    {
        if(api.WorldManager.GetMapChunk(key.X,key.Z) is not {CurrentPass:>=EnumWorldGenPass.PreDone}) return false;
        for(int y=0;y<(api.WorldManager.MapSizeY+31)/32;y++)
            if(api.WorldManager.GetChunk(key.X,y,key.Z)==null) return false;
        return true;
    }

    private void Finish(ColumnPos key, SurfaceColumn? column)
    {
        var reply=new SurfaceReply {X=key.X,Z=key.Z,Limit=limit};
        if (column==null) { Send(new(key,reply,null)); return; }
        bool detailed=detailedRequests.Contains(key);
        // The snapshot owns its arrays. Keep game objects on the server thread
        // and count this encoding job against the normal concurrency limit.
        _=Task.Run(()=>
        {
            try
            {
                column.CompactTallVolume();
                if (!detailed && column.Volume!=null) { column.FarVoxels=FarSurface.From(column); column.Volume=null; }
                reply.Source=(int)column.Source;
                reply.Samples=column.Encode(false);
                reply.Skylight=column.Volume?.EncodeSky();
                encoded.Enqueue(new(key,reply,column.FarVoxels!=null ? column.Encode(false,2) : null));
            }
            catch (Exception e) { encoded.Enqueue(new(key,new(){X=key.X,Z=key.Z,Limit=limit},null,e.Message)); }
        });
    }

    private void Send(Payload payload)
    {
        var key=payload.Pos; var reply=payload.Reply;
        if (payload.Error!=null) api.Logger.Warning("TerraVista could not encode column {0},{1}: {2}",key.X,key.Z,payload.Error);
        detailedRequests.Remove(key);
        if (!running.Remove(key, out var waiters)) return;
        byte[]? current=reply.Samples;
        if (current!=null)
        {
            var accessor=api.World.BlockAccessor;
            reply.Climate=SurfaceClimate.Sample(SurfaceClimate.Origin(key),accessor.RegionSize,(x,z)=>accessor.GetMapRegion(x,z)?.ClimateMap);
        }
        foreach (var uid in waiters)
            if (api.World.PlayerByUid(uid) is IServerPlayer p && InRange(p, key))
            {
                reply.Samples=payload.Legacy!=null && rayVersions.GetValueOrDefault(uid)<FarSurface.Version ? payload.Legacy : current;
                channel.SendPacket(reply, p);
            }
    }

    public override void Dispose()
    {
        closed = true;
        worldgenBackpressure?.Dispose();
        if (listener != 0) api.Event.UnregisterGameTickListener(listener);
        reader?.Dispose();
        surveyReader?.Dispose();
        while (captures.TryDequeue(out var capture)) capture.Steps.Dispose();
        base.Dispose();
    }
}

[ProtoContract]
public sealed record HorizonServerConfig
{
    // The JSON defaults are true. Include false explicitly when serializing a saved configuration.
    [ProtoMember(1, IsRequired = true)] public bool EnableWorldgenAssistance { get; set; } = true;
    [ProtoMember(2, IsRequired = true)] public bool GenerateMissingColumns { get; set; } = true;
    [ProtoMember(3)] public int MaxDistanceBlocks { get; set; } = TerraVistaConfig.MaxRadius;
    [ProtoMember(4)] public int ConcurrentColumns { get; set; } = 4;

    internal HorizonServerConfig Normalized() => this with
    {
        MaxDistanceBlocks = Math.Clamp(MaxDistanceBlocks, 256, TerraVistaConfig.MaxRadius),
        ConcurrentColumns = Math.Clamp(ConcurrentColumns, 1, 6)
    };
}

[ProtoContract]
internal sealed class ServerSettingsRequest
{
    [ProtoMember(1)] public int Id { get; set; }
    [ProtoMember(2)] public int Revision { get; set; }
    [ProtoMember(3)] public HorizonServerConfig? Update { get; set; }
    [ProtoMember(4)] public PreloadAction PreloadAction { get; set; }
    [ProtoMember(5)] public int RadiusBlocks { get; set; }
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
    [ProtoMember(7)] public PreloadProgress? Preload { get; set; }
}
