using System.Diagnostics;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;

namespace TerraVista;

internal sealed class HorizonClient : IDisposable
{
    private readonly ICoreClientAPI api;
    private TerraVistaConfig config;
    internal TerraVistaConfig Settings => config;
    private readonly ClientMain game;
    private readonly ServerPacketHandler<Packet_Server> originalChannels;
    private IClientNetworkChannel? channel;
    private IClientNetworkChannel? settingsChannel;
    public event Action<ServerSettingsReply>? ServerSettingsReceived;
    private readonly long tick,captureTick;
    private IEnumerator<SurfaceColumn?>? capture;
    private SurfaceColumn? captured;
    private ColumnPos activeColumn;
    private SurfaceStream? stream;
    internal SurfaceStream? Stream => stream;
    private HorizonRenderer? renderer;
    private readonly Queue<ColumnPos> captures = [];
    private readonly HashSet<ColumnPos> captureKeys = [];
    private readonly Dictionary<ColumnPos, long> awaiting = [];
    private readonly Dictionary<ColumnPos,(long Sent,long Ticket)> awaitingPatches=[];
    private long patchTicket;
    private ViewRequest? previous;
    private int observed, saved, serverLimit = 32768;
    private bool overview;
    private bool disposed;

    public HorizonClient(ICoreClientAPI api, TerraVistaConfig config)
    {
        this.api = api; this.config = config.Normalized();
        // 1.22.7 closes registration when it processes the server's channel list. Handle
        // that one announcement so a client-only installation needs no unmatched channel.
        game = (ClientMain)api.World;
        originalChannels = game.PacketHandlers[Packet_Server.NetworkChannelsFieldID];
        game.PacketHandlers[Packet_Server.NetworkChannelsFieldID] = OnChannels;
        api.Event.LevelFinalize += Open;
        api.Event.LeaveWorld += Close;
        api.Event.BlockTexturesLoaded += AtlasChanged;
        api.Event.ReloadTextures += AtlasChanged;
        api.Event.ChunkDirty += ChunkDirty;
        api.Event.BlockChanged += BlockChanged;
        tick = api.Event.RegisterGameTickListener(Tick, 80);
        captureTick=api.Event.RegisterGameTickListener(Capture,16);
    }

    private void AtlasChanged()
    {
        if (renderer == null) return;
        // Drain the worker before retiring its atlas generation. Persisted block IDs
        // are reusable, baked UVs and GPU meshes belong to the old atlas.
        Close();
        Open();
    }

    private void OnChannels(Packet_Server packet)
    {
        if (game.PacketHandlers[Packet_Server.NetworkChannelsFieldID] == OnChannels)
            game.PacketHandlers[Packet_Server.NetworkChannelsFieldID] = originalChannels;
        try
        {
            var list = packet.NetworkChannels;
            if (disposed || list?.ChannelNames is not {} names) return;
            bool Advertised(string name) => Array.IndexOf(names, name, 0, Math.Min(list.ChannelNamesCount, names.Length)) >= 0;
            if (channel == null && Advertised(HorizonServer.ChannelName))
                channel = api.Network.RegisterChannel(HorizonServer.ChannelName)
                    .RegisterMessageType<SurfaceRequest>().RegisterMessageType<SurfaceReply>()
                    .RegisterMessageType<SurfacePatchRequest>().RegisterMessageType<SurfacePatchReply>()
                    .SetMessageHandler<SurfaceReply>(Receive).SetMessageHandler<SurfacePatchReply>(ReceivePatch);
            if (settingsChannel == null && Advertised(HorizonServer.SettingsChannelName))
                settingsChannel = api.Network.RegisterChannel(HorizonServer.SettingsChannelName)
                    .RegisterMessageType<ServerSettingsRequest>().RegisterMessageType<ServerSettingsReply>()
                    .SetMessageHandler<ServerSettingsReply>(ReceiveSettings);
        }
        finally { originalChannels(packet); }
    }

    private void Open()
    {
        if (disposed || stream != null || string.IsNullOrWhiteSpace(api.World.SavegameIdentifier)) return;
        var b = api.World.BlockAccessor;
        string path = SurfaceStore.DatabasePath(Path.Combine(GamePaths.Cache, "TerraVista"), api.World.SavegameIdentifier);
        var models=new VoxelModels(api);
        stream = new(path, b.MapSizeX, b.MapSizeZ, api.Logger,models);
        renderer = new(api, stream, config.HorizonDistanceBlocks,models,config.TextureOptimization);
        api.Logger.Notification("TerraVista horizon ready (radius {0} blocks).", config.HorizonDistanceBlocks);
    }

    private readonly HashSet<ColumnPos> observedClimate=[];

    private void QueueCapture(ColumnPos p)
    {
        var world=api.World.BlockAccessor;
        if (!p.InWorld(world.MapSizeX,world.MapSizeZ)) return;
        lock (captures)
            if (!disposed && captureKeys.Count < 8192 && captureKeys.Add(p)) captures.Enqueue(p);
    }
    private void ChunkDirty(Vec3i pos, IWorldChunk chunk, EnumChunkDirtyReason reason)
    {
        if (pos.Y >= 0 && pos.Y < (api.World.BlockAccessor.MapSizeY + 31) / 32) QueueCapture(new(pos.X, pos.Z));
    }
    private void BlockChanged(BlockPos pos, Block oldBlock)
    {
        if (pos.dimension == 0) QueueCapture(ColumnPos.At(pos.X, pos.Z));
    }

    private void Receive(SurfaceReply reply)
    {
        var key = new ColumnPos(reply.X, reply.Z);
        if (disposed || stream == null || !awaiting.Remove(key)) return;
        serverLimit = Math.Clamp(reply.Limit, 256, 32768);
        stream.Receive(reply);
        if (reply.Samples!=null && reply.Source==(int)SurfaceSource.Saved) saved++;
    }

    private void ReceivePatch(SurfacePatchReply reply)
    {
        var origin=new ColumnPos(reply.X,reply.Z);
        if (disposed || stream==null || !awaitingPatches.TryGetValue(origin,out var request) ||
            reply.Ticket!=0 && reply.Ticket!=request.Ticket) return;
        serverLimit=Math.Clamp(reply.Limit,256,32768);
        int width=HorizonView.PatchWidth;
        if (reply.Columns.Count>width*width || reply.Columns.Any(c=>c.Source is not ((int)SurfaceSource.Saved or (int)SurfaceSource.TerrainSnapshot) ||
            (uint)(c.X-reply.X)>=width || (uint)(c.Z-reply.Z)>=width || c.Samples is not {Length:>0 and <=SurfaceColumn.MaxArchiveBytes})) return;
        if (reply.Columns.Count>1 && reply.Columns.Sum(c=>(long)c.Samples!.Length+(c.Skylight?.Length??0))>192*1024) return;
        if (reply.Oceans.Count>width*width || reply.Oceans.Any(o=>(uint)o.Offset>=width*width ||
            o.Top!=api.World.SeaLevel || o.Block<=0 || o.Block>=api.World.Blocks.Count || api.World.Blocks[o.Block] is not
                {IsMissing:false,DrawType:EnumDrawType.Liquid,BlockMaterial:EnumBlockMaterial.Water,LiquidLevel:7})) return;
        if (reply.More) awaitingPatches[origin]=(Environment.TickCount64,request.Ticket); else awaitingPatches.Remove(origin);
        stream.Receive(reply);
        saved+=reply.Columns.Count(c=>c.Source==(int)SurfaceSource.Saved);
    }

    private void Tick(float dt)
    {
        if (disposed || api.World.Player?.Entity is not {} player || player.Pos.Dimension != 0) return;
        if (renderer == null || stream == null) return;
        var w = api.World.Player.WorldData;
        int native = Math.Max(32, w.LastApprovedViewDistance > 0 ? Math.Min(w.DesiredViewDistance, w.LastApprovedViewDistance) : w.DesiredViewDistance);
        renderer.Native = native; renderer.Distance = config.HorizonDistanceBlocks;
        bool assist = config.UseServerAssistance && channel?.Connected == true;
        var cam = player.CameraPos;
        var b = api.World.BlockAccessor;
        var cameraColumn=b.GetMapChunk((int)cam.X>>5,(int)cam.Z>>5);
        if (previous==null && !game.BlocksReceivedAndLoaded && cameraColumn==null) return;
        var heights=cameraColumn?.WorldGenTerrainHeightMap;
        int ground=heights is {Length:1024} ? heights[(((int)cam.Z&31)<<5)+((int)cam.X&31)] : api.World.SeaLevel;
        var cameraMatrix = api.Render.CameraMatrixOriginf;
        double forwardX=-cameraMatrix[2], forwardZ=-cameraMatrix[10];
        int heading=forwardX*forwardX+forwardZ*forwardZ < 0.001 ? previous?.Heading ?? 0 :
            ((int)Math.Round(Math.Atan2(forwardX,forwardZ)*16/Math.PI)+32)%32;
        int pitch=(int)Math.Round(Math.Asin(Math.Clamp(-cameraMatrix[6],-1,1))*32/Math.PI);
        var view = new ViewRequest(((int)cam.X & -32) + 16, ((int)cam.Z & -32) + 16,
            config.HorizonDistanceBlocks, native, heading, assist, serverLimit,MathF.Sqrt(game.frustumCuller.lod0BiasSq),
            Math.Max(0,((int)cam.Y-b.MapSizeY)&-128),overview,pitch,Math.Max(0,((int)cam.Y-ground)&-32),
            config.PreloadDistanceBlocks,(float)Math.Sqrt(game.frustumCuller.lod2BiasSq),renderer.ProjectionScale);
        if (view != previous)
        {
            previous = view;
            stream.SetView(view);
        }
        if (!assist || channel == null) return;
        long now = Environment.TickCount64;
        int requestRadius=Math.Min(serverLimit,overview ? (int)Math.Ceiling(view.Radius*Math.Sqrt(2)) : view.Radius+view.Preload);
        double radius=requestRadius+32;
        foreach (var pair in awaiting)
        {
            double dx=cam.X-(pair.Key.X*32+16),dz=cam.Z-(pair.Key.Z*32+16);
            if (now-pair.Value>HorizonView.ColumnTimeout || dx*dx+dz*dz>radius*radius) awaiting.Remove(pair.Key);
        }
        foreach (var pair in awaitingPatches)
            if (now-pair.Value.Sent>HorizonView.PatchTimeout || new HorizonTile(pair.Key.X*32,pair.Key.Z*32,HorizonView.PatchWidth*32)
                .Distance(cam.X,cam.Z)>radius+32) awaitingPatches.Remove(pair.Key);
        if (stream.View is not {} plan || plan.CenterX!=view.X || plan.CenterZ!=view.Z ||
            plan.RequestRadius!=requestRadius || plan.Overview!=overview) return;
        int patchSlots=requestRadius>=8192 ? 4 : 2;
        while (awaitingPatches.Count<patchSlots && stream.TryRequestPatch(out var origin))
        {
            long ticket=++patchTicket;
            if (!awaitingPatches.TryAdd(origin,(now,ticket))) continue;
            ulong detail=0;
            for (int i=0;i<64;i++)
                if (plan.NeedsVolume(new(origin.X+i%8,origin.Z+i/8))) detail|=1UL<<i;
            channel.SendPacket(new SurfacePatchRequest {X=origin.X,Z=origin.Z,DetailMask=detail,Ticket=ticket,RayVersion=FarSurface.Version});
        }
        for (int i = 0; i < 6 && awaiting.Count < 12 && stream.TryRequest(out var p); i++)
        {
            double dx = cam.X - (p.X*32+16), dz = cam.Z - (p.Z*32+16);
            if (dx*dx + dz*dz > radius*radius || !awaiting.TryAdd(p, now)) continue;
            channel.SendPacket(new SurfaceRequest { X = p.X, Z = p.Z,
                Detailed=plan.NeedsVolume(p),RayVersion=FarSurface.Version });
        }
    }

    private void Capture(float dt)
    {
        if (disposed || stream==null || api.World.Player?.Entity?.Pos.Dimension!=0) return;
        var b=api.World.BlockAccessor;
        long start=Stopwatch.GetTimestamp();
        do
        {
            if (capture==null && captured==null)
            {
                ColumnPos key;
                lock (captures)
                {
                    if (!captures.TryDequeue(out key)) break;
                    captureKeys.Remove(key);
                }
                activeColumn=key;
                capture=SurfaceCapture.ReadSteps(b.MapSizeY,api.World.Blocks,key,b.GetMapChunk(key.X,key.Z),
                    y=>b.GetChunk(key.X,y,key.Z),SurfaceSource.Observed,api).GetEnumerator();
            }
            if (capture!=null)
            {
                bool advanced=capture.MoveNext();
                captured=advanced ? capture.Current : null;
                if (advanced && captured==null) continue;
                capture.Dispose(); capture=null;
            }
            if (captured==null) continue;
            // A dirty event during a sliced read already queued a fresh sample.
            lock (captures) if (captureKeys.Contains(activeColumn)) { captured=null; continue; }
            // Keep a completed observation through worker backpressure.
            if (!stream.Offer(activeColumn,captured)) break;
            captured=null; observed++;
            var patch=SurfaceClimate.Origin(activeColumn);
            if (!observedClimate.Contains(patch) &&
                SurfaceClimate.Sample(patch,b.RegionSize,(x,z)=>b.GetMapRegion(x,z)?.ClimateMap) is {} climate)
            {
                stream.OfferClimate(patch,climate);
                observedClimate.Add(patch);
            }
        } while (Stopwatch.GetElapsedTime(start).TotalMilliseconds<0.8);
    }

    public string SetOverview(bool enabled)
    {
        overview=enabled;
        return enabled ? "TerraVista clear square overview enabled." : "TerraVista normal view enabled.";
    }

    public TextCommandResult SetDistance(int blocks)
    {
        return ApplySettings(config with { HorizonDistanceBlocks = blocks })
            ? TextCommandResult.Success($"TerraVista horizon distance = {config.HorizonDistanceBlocks} blocks.")
            : TextCommandResult.Error(Lang.Get("terravista:client-save-failed"));
    }

    public bool ApplySettings(TerraVistaConfig draft)
    {
        var next = draft.Normalized();
        if (config == next) return true;
        if (!TerraVistaSettings.TryWrite(api, "terravista.json", next)) return false;
        bool texturesChanged = next.TextureOptimization != config.TextureOptimization;
        config = next;
        if (texturesChanged) renderer?.SetTextureSettings(next.TextureOptimization);
        return true;
    }

    public bool RequestServerSettings(ServerSettingsRequest request)
    {
        if (settingsChannel?.Connected != true) return false;
        settingsChannel.SendPacket(request);
        return true;
    }

    private void ReceiveSettings(ServerSettingsReply reply)
    {
        if (disposed) return;
        if (reply.Result != SettingsResult.Read)
        {
            string message = reply.Result switch
            {
                SettingsResult.Saved => reply.RestartPending ? "server-saved-restart" : "server-saved",
                SettingsResult.Denied => "server-denied",
                SettingsResult.Conflict => "server-conflict",
                _ => "server-save-failed"
            };
            api.ShowChatMessage(Lang.Get("terravista:" + message));
        }
        ServerSettingsReceived?.Invoke(reply);
    }

    public string Statistics() => $"TerraVista | {renderer?.Statistics() ?? "waiting for world"} | " +
        $"captured={observed}, server columns={saved}, cache reads={stream?.Restored ?? 0}, " +
        $"writes={stream?.Writes ?? 0}, assistance={(config.UseServerAssistance && channel?.Connected == true ? "on" : "off")}, preload={config.PreloadDistanceBlocks} blocks";

    private void Close()
    {
        capture?.Dispose(); capture=null; captured=null;
        renderer?.Dispose(); renderer = null;
        stream?.Dispose(); stream = null;
        lock (captures) { captures.Clear(); captureKeys.Clear(); }
        awaiting.Clear(); awaitingPatches.Clear(); previous = null;
        observedClimate.Clear();
        observed = saved = 0; serverLimit = 32768; overview=false;
    }
    public void Dispose()
    {
        disposed = true;
        if (game.PacketHandlers[Packet_Server.NetworkChannelsFieldID] == OnChannels)
            game.PacketHandlers[Packet_Server.NetworkChannelsFieldID] = originalChannels;
        api.Event.LevelFinalize -= Open; api.Event.LeaveWorld -= Close;
        api.Event.BlockTexturesLoaded -= AtlasChanged; api.Event.ReloadTextures -= AtlasChanged;
        api.Event.ChunkDirty -= ChunkDirty; api.Event.BlockChanged -= BlockChanged;
        api.Event.UnregisterGameTickListener(tick);
        api.Event.UnregisterGameTickListener(captureTick);
        Close();
    }
}
