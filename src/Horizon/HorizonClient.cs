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
    private IClientNetworkChannel? surveyChannel;
    private readonly Dictionary<(HorizonTile Tile,int Step),(long Ticket,long Sent,byte[]? Columns)> surveyPending=[];
    private readonly HashSet<(HorizonTile Tile,int Step)> surveyed=[],surveyPartial=[];
    private readonly Dictionary<(HorizonTile Tile,int Step),byte[]> surveyAttempted=[];
    private readonly HashSet<(HorizonTile Tile,int Step)> surveyDetailDone=[];
    private readonly Dictionary<HorizonTile,byte[]> missingPages=[];
    private HorizonTile[]? surveyPlan;
    private HorizonTile[] surveyDetails=[];
    private int detailSurveyCursor;
    private int surveyCursor,surveyRadius,surveyX,surveyZ;
    private int surveyHeading=int.MinValue,surveyPitch=int.MinValue;
    private int surveyProjectionScale=int.MinValue;
    private long detailBoostUntil;
    private long nextSurveyRefresh;
    private long detailAfter;
    private long nextBackground;
    private bool generatesMissing;
    private ColumnPos? background;
    private int extended;
    private IClientNetworkChannel? settingsChannel;
    public event Action<ServerSettingsReply>? ServerSettingsReceived;
    private readonly long tick,captureTick;
    private IEnumerator<SurfaceColumn?>? capture;
    private NativeCaptureAccess? captureAccess;
    private SurfaceColumn? captured;
    private ColumnPos activeColumn;
    private SurfaceStream? stream;
    private VoxelModels? models;
    internal SurfaceStream? Stream => stream;
    private HorizonRenderer? renderer;
    private bool diagnosticsVisible;
    private readonly CaptureRequests captures = new();
    private readonly Dictionary<ColumnPos, long> awaiting = [];
    private readonly Dictionary<ColumnPos,(long Sent,long Ticket)> awaitingPatches=[];
    private long patchTicket;
    private ViewRequest? previous;
    private int observed, saved, serverLimit = TerraVistaConfig.MaxRadius;
    private bool overview;
    private bool disposed;
    private long debugAllocatedBytes,debugSampleTime;
    private double debugAllocationMiBPerSecond;
    private int debugGen0,debugGen1,debugGen2;
    private string debugGcRate="0/0/0";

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
        tick = api.Event.RegisterGameTickListener(Tick, 33);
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
            if (surveyChannel==null && Advertised(HorizonServer.SurveyChannelName))
                surveyChannel=api.Network.RegisterChannel(HorizonServer.SurveyChannelName)
                    .RegisterMessageType<SurveyRequest>().RegisterMessageType<SurveyReply>().SetMessageHandler<SurveyReply>(ReceiveSurvey);
        }
        finally { originalChannels(packet); }
    }

    private void Open()
    {
        if (disposed || stream != null || string.IsNullOrWhiteSpace(api.World.SavegameIdentifier)) return;
        var b = api.World.BlockAccessor;
        string path = SurfaceStore.DatabasePathWithMigration(Path.Combine(GamePaths.DataPath,".TerraVista"),
            Path.Combine(GamePaths.Cache,"TerraVista"),api.World.SavegameIdentifier,
            message=>api.Logger.Warning("TerraVista could not migrate its surface cache. Continuing from the previous location ({0}).",message));
        models=new VoxelModels(api);
        var worldGate=NativeCaptureAccess.WorldGate(game.WorldMap);
        captureAccess=worldGate==null ? null : new(message=>api.Logger.Warning(message),worldGate);
        if(captureAccess==null) api.Logger.Warning("TerraVista client capture paused: the native chunk lookup lock is unavailable.");
        stream = new(path, b.MapSizeX, b.MapSizeZ, api.Logger,models,WorldSurvey.VisibleBlocks(api.World.Blocks));
        renderer = new(api, stream, config.HorizonDistanceBlocks,models,config.TextureOptimization,config.DistantCloudsWeather);
        renderer.MeasureGpu = diagnosticsVisible;
        api.Logger.Notification("TerraVista horizon ready (radius {0} blocks).", config.HorizonDistanceBlocks);
    }

    private readonly HashSet<ColumnPos> observedClimate=[];

    private void QueueCapture(ColumnPos p)
    {
        var world=api.World.BlockAccessor;
        if (!p.InWorld(world.MapSizeX,world.MapSizeZ)) return;
        lock (captures)
            if (!disposed) captures.Enqueue(p);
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
        serverLimit = Math.Clamp(reply.Limit, 256, TerraVistaConfig.MaxRadius);
        if (background==key)
        {
            background=null;
            if (reply.Coarse is {Length:WorldSurvey.ColumnBytes} cell && ValidSamples(cell))
            {
                var t=WorldSurvey.Tile(key); int i=WorldSurvey.Index(key);
                var page=new SurveyReply {X=t.X,Z=t.Z,Checked=new byte[WorldSurvey.Count/8],Samples=new byte[WorldSurvey.Bytes]};
                WorldSurvey.Mark(page.Checked,i); cell.CopyTo(page.Samples,i*WorldSurvey.ColumnBytes);
                stream.Receive(page); extended++; return;
            }
        }
        stream.Receive(reply);
        if (reply.Samples!=null && reply.Source==(int)SurfaceSource.Saved) saved++;
    }

    private void ReceivePatch(SurfacePatchReply reply)
    {
        var origin=new ColumnPos(reply.X,reply.Z);
        if (disposed || stream==null || !awaitingPatches.TryGetValue(origin,out var request) ||
            reply.Ticket!=0 && reply.Ticket!=request.Ticket) return;
        serverLimit=Math.Clamp(reply.Limit,256,TerraVistaConfig.MaxRadius);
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

    private void ReceiveSurvey(SurveyReply reply)
    {
        var tile=new HorizonTile(reply.X,reply.Z,WorldSurvey.Size);
        var key=(tile,reply.Step);
        if (disposed || stream==null || reply.Step is not (1 or 2 or 4 or 8 or 16) ||
            !surveyPending.TryGetValue(key,out var pending) || pending.Ticket!=reply.Ticket) return;
        surveyPending.Remove(key);
        serverLimit=Math.Clamp(reply.Limit,256,TerraVistaConfig.MaxRadius);
        if (!config.UseServerAssistance) return;
        if (reply.Checked is not {Length:WorldSurvey.Count/8} mask ||
            reply.Voxels is {Length:>SurveyVoxels.MaxPayload} ||
            reply.Samples is {} values && values.Length!=WorldSurvey.PageSize(reply.Step))
        { surveyPartial.Add(key); return; }
        generatesMissing=reply.GeneratesMissing;
        var b=api.World.BlockAccessor;
        if (reply.Samples is {} samples && !ValidSamples(samples)) return;
        if (pending.Columns is {} requested)
        {
            if (!surveyAttempted.TryGetValue(key,out var attempted)) surveyAttempted[key]=attempted=new byte[WorldSurvey.Count/8];
            for (int i=0;i<requested.Length;i++) attempted[i]|=requested[i];
        }
        bool complete=true;
        for (int z=0;z<WorldSurvey.Columns && tile.Z/32+z<b.MapSizeZ/32 && complete;z++)
        for (int x=0;x<WorldSurvey.Columns && tile.X/32+x<b.MapSizeX/32;x++)
            if (!WorldSurvey.Has(mask,z*WorldSurvey.Columns+x)) { complete=false; break; }
        if (complete) surveyed.Add(key); else surveyPartial.Add(key);
        missingPages.TryGetValue(tile,out var missing);
        for (int i=0;i<mask.Length;i++)
        {
            byte absent=reply.Missing is {Length:WorldSurvey.Count/8} missingBits ? missingBits[i] : (byte)0;
            if (absent!=0 && missing==null) missingPages[tile]=missing=new byte[mask.Length];
            if (missing!=null) missing[i]=(byte)((missing[i]&~mask[i])|absent);
        }
        if (missing!=null && !missing.AsSpan().ContainsAnyExcept((byte)0)) missingPages.Remove(tile);
        stream.Receive(reply);
    }

    private bool ValidSamples(byte[] samples)
    {
        int height=api.World.BlockAccessor.MapSizeY,blocks=api.World.Blocks.Count;
        for (int i=0;i<samples.Length/6;i++)
        {
            var s=WorldSurvey.Read(samples,i);
            if (s.Height>height || (uint)s.Block>=blocks || (s.Height==0)!=(s.Block==0)) return false;
        }
        return true;
    }

    private void ExtendSavedArea(HorizonView plan,long now,int radius)
    {
        if (!generatesMissing || now<nextBackground || stream!.UnderFramePressure || awaiting.Count!=0 || surveyPending.Count!=0 ||
            surveyCursor<plan.SurveyPages.Length || missingPages.Count==0) return;
        nextBackground=now+10000;
        // Grow from the nearest missing column outside the handoff band. No
        // generation request is sent for intentional air or unreadable data.
        double best=(double)radius*radius;
        HorizonTile? nearest=null;
        foreach (var t in plan.SurveyPages)
        {
            double near=t.DistanceSquared(plan.CenterX,plan.CenterZ);
            if (near<best && missingPages.ContainsKey(t)) { best=near; nearest=t; }
        }
        if (nearest is not {} tile) return;
        var bits=missingPages[tile];
        ColumnPos? first=null;
        best=(double)radius*radius;
        for (int group=0;group<bits.Length;group++)
        {
            uint available=bits[group];
            while (available!=0)
            {
                int i=8*group+System.Numerics.BitOperations.TrailingZeroCount(available);
                available&=available-1;
                var p=new ColumnPos(tile.X/32+i%WorldSurvey.Columns,tile.Z/32+i/WorldSurvey.Columns);
                double dx=p.X*32+16-plan.CenterX,dz=p.Z*32+16-plan.CenterZ,d=dx*dx+dz*dz;
                if (d>=best || d<=(double)(plan.Native+128)*(plan.Native+128)) continue;
                first=p; best=d;
            }
        }
        if (first is not {} key) { missingPages.Remove(tile); nextBackground=now+250; return; }
        int index=WorldSurvey.Index(key);
        missingPages[WorldSurvey.Tile(key)][index>>3]&=(byte)~(1<<(index&7));
        awaiting[key]=now;
        background=key;
        channel!.SendPacket(new SurfaceRequest {X=key.X,Z=key.Z,Background=true,RayVersion=FarSurface.Version});
    }

    private void Survey(HorizonView plan,long now,int radius)
    {
        if (surveyChannel==null || stream==null || !stream.CanSurvey) return;
        // Revisit changes saved outside the player's native view, including
        // previously empty regions populated by another player or a pregenerator.
        if (nextSurveyRefresh==0) nextSurveyRefresh=now+120000;
        if (now>=nextSurveyRefresh && surveyPending.Count==0 && surveyCursor>=plan.SurveyPages.Length)
        {
            surveyed.Clear(); surveyPartial.Clear(); surveyAttempted.Clear(); surveyDetailDone.Clear();
            surveyCursor=detailSurveyCursor=0; nextSurveyRefresh=now+120000;
        }
        bool changedProjection=surveyProjectionScale!=plan.ProjectionScale;
        bool changedPlan=surveyPlan!=plan.SurveyPages || surveyRadius!=radius || surveyX!=plan.CenterX ||
            surveyZ!=plan.CenterZ || changedProjection;
        bool changedDirection=surveyHeading!=plan.Heading || surveyPitch!=plan.Pitch;
        if (changedPlan)
        {
            if (surveyRadius!=radius || surveyX!=plan.CenterX || surveyZ!=plan.CenterZ) surveyPartial.Clear();
            surveyPlan=plan.SurveyPages; surveyCursor=0; surveyRadius=radius; surveyX=plan.CenterX; surveyZ=plan.CenterZ;
            detailSurveyCursor=0; surveyDetailDone.Clear();
        }
        else if (changedDirection) detailSurveyCursor=0;
        surveyDetails=plan.DetailPages;
        surveyHeading=plan.Heading;
        surveyPitch=plan.Pitch;
        if (changedProjection && surveyProjectionScale>0) detailBoostUntil=now+4000;
        surveyProjectionScale=plan.ProjectionScale;
        var pages=surveyPlan!;
        foreach (var (t,job) in surveyPending)
            if (now-job.Sent>30000) { surveyPending.Remove(t); surveyCursor=0; }
        // Broad coverage and fine column batches share four bounded server slots.
        // Finish nearby pages before spending fine reads on smaller projections.
        bool boosting=now<detailBoostUntil && !stream.UnderFramePressure;
        int slots=boosting ? 1 : 2;
        int broad=surveyPending.Count(j=>j.Key.Step==16);
        for (int scan=0;scan<48 && broad<slots && surveyPending.Count<WorldSurvey.MaxInFlight && surveyCursor<pages.Length;scan++)
        {
            var t=pages[surveyCursor++];
            var key=(t,16);
            if (surveyed.Contains(key) || surveyPartial.Contains(key) || surveyPending.ContainsKey(key) ||
                t.DistanceSquared(plan.CenterX,plan.CenterZ,16)>(double)radius*radius) continue;
            long ticket=++patchTicket;
            surveyPending[key]=(ticket,now,null);
            broad++;
            surveyChannel.SendPacket(new SurveyRequest {X=t.X,Z=t.Z,Ticket=ticket,Radius=radius,IncludeVoxels=true});
        }
        int fineSlots=stream.UnderFramePressure ? 1 : WorldSurvey.MaxInFlight-slots;
        int cursor=detailSurveyCursor;
        for (int scan=0;scan<Math.Min(8,surveyDetails.Length) && surveyPending.Count<WorldSurvey.MaxInFlight &&
            surveyPending.Count-broad<fineSlots;scan++)
        {
            int index=cursor;
            var t=surveyDetails[cursor++];
            if (cursor==surveyDetails.Length) cursor=0;
            if (!surveyed.Contains((t,16)) && !surveyPartial.Contains((t,16))) continue;
            bool unfinished=false;
            for (int step=WorldSurvey.MinStep;step<16;step*=2)
            {
                var key=(t,step);
                if (surveyDetailDone.Contains(key)) continue;
                unfinished=true;
                if (surveyPending.ContainsKey(key)) break;
                surveyAttempted.TryGetValue(key,out var attempted);
                var columns=plan.SurveyColumns(t,step,attempted,unavailable:missingPages.GetValueOrDefault(t));
                if (columns==null) { surveyDetailDone.Add(key); unfinished=false; continue; }
                long ticket=++patchTicket;
                surveyPending[key]=(ticket,now,columns);
                surveyChannel.SendPacket(new SurveyRequest {X=t.X,Z=t.Z,Ticket=ticket,Radius=radius,Step=step,IncludeVoxels=true,Columns=columns});
                break;
            }
            if (!unfinished && index==detailSurveyCursor) detailSurveyCursor=cursor;
        }
    }

    private void Tick(float dt)
    {
        if (disposed || api.World.Player?.Entity is not {} player || player.Pos.Dimension != 0) return;
        if (renderer == null || stream == null) return;
        var w = api.World.Player.WorldData;
        int native = Math.Max(32, w.LastApprovedViewDistance > 0 ? Math.Min(w.DesiredViewDistance, w.LastApprovedViewDistance) : w.DesiredViewDistance);
        renderer.Native = native; renderer.Distance = config.HorizonDistanceBlocks;
        bool assist = config.UseServerAssistance && channel?.Connected == true;
        bool surveyAssist=assist && surveyChannel?.Connected==true && (!overview || config.FullWorldLoad);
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
        int cx=((int)cam.X & -32)+16,cz=((int)cam.Z & -32)+16;
        int renderRadius=config.RenderRadius(cx,cz,b.MapSizeX,b.MapSizeZ);
        renderer.Distance=renderRadius;
        var view = new ViewRequest(cx,cz,
            renderRadius, native, heading, assist, serverLimit,MathF.Sqrt(game.frustumCuller.lod0BiasSq),
            Math.Max(0,((int)cam.Y-b.MapSizeY)&-128),overview,pitch,Math.Max(0,((int)cam.Y-ground)&-32),
            config.PreloadDistanceBlocks,(float)Math.Sqrt(game.frustumCuller.lod2BiasSq),renderer.ProjectionScale,
            surveyAssist,((int)cam.Y & -32)+16,config.FullWorldLoad,api.Render.FrameWidth,api.Render.FrameHeight);
        if (view != previous)
        {
            if (surveyAssist && (previous is not {} oldView || Math.Abs((long)oldView.X-cx)>native+128 ||
                Math.Abs((long)oldView.Z-cz)>native+128)) detailAfter=Environment.TickCount64+1000;
            previous = view;
            stream.SetView(view);
        }
        if (!assist || channel == null) return;
        long now = Environment.TickCount64;
        int requestRadius=Math.Min(serverLimit,overview && !config.FullWorldLoad
            ? (int)Math.Ceiling(view.Radius*Math.Sqrt(2)) : view.Radius+view.Preload);
        double requestRange=requestRadius+32;
        foreach (var pair in awaiting)
        {
            double dx=cam.X-(pair.Key.X*32+16),dz=cam.Z-(pair.Key.Z*32+16);
            if (now-pair.Value>HorizonView.ColumnTimeout || dx*dx+dz*dz>requestRange*requestRange) awaiting.Remove(pair.Key);
        }
        foreach (var pair in awaitingPatches)
            if (now-pair.Value.Sent>HorizonView.PatchTimeout || new HorizonTile(pair.Key.X*32,pair.Key.Z*32,HorizonView.PatchWidth*32)
                .Distance(cam.X,cam.Z)>requestRange+32) awaitingPatches.Remove(pair.Key);
        if (stream.View is not {} plan || plan.CenterX!=view.X || plan.CenterZ!=view.Z ||
            plan.RequestRadius!=requestRadius || plan.Overview!=overview || plan.ProjectionScale!=view.ProjectionScale) return;
        if (plan.SurveyAssistance)
        {
            Survey(plan,now,Math.Min(view.Radius,serverLimit));
            if (now<detailAfter) return;
            ExtendSavedArea(plan,now,Math.Min(view.Radius,serverLimit));
            if (stream.UnderFramePressure) detailAfter=now+300;
        }
        while (awaitingPatches.Count<plan.PatchSlots && stream.TryRequestPatch(out var origin))
        {
            long ticket=++patchTicket;
            if (!awaitingPatches.TryAdd(origin,(now,ticket))) continue;
            ulong detail=0,skip=0;
            for (int i=0;i<64;i++)
            {
                var p=new ColumnPos(origin.X+i%8,origin.Z+i/8);
                if (plan.SurveyAssistance && !plan.Refines(new(p.X*32,p.Z*32,32))) skip|=1UL<<i;
                else if (plan.NeedsVolume(p)) detail|=1UL<<i;
            }
            channel.SendPacket(new SurfacePatchRequest {X=origin.X,Z=origin.Z,DetailMask=detail,SkipMask=skip,Ticket=ticket,RayVersion=FarSurface.Version});
        }
        int slots=plan.SurveyAssistance ? 3 : 12;
        for (int i=0;i<6 && awaiting.Count<slots && stream.TryRequest(out var p);i++)
        {
            double dx = cam.X - (p.X*32+16), dz = cam.Z - (p.Z*32+16);
            if (dx*dx + dz*dz > requestRange*requestRange || !awaiting.TryAdd(p, now)) continue;
            channel.SendPacket(new SurfaceRequest { X = p.X, Z = p.Z,
                Detailed=plan.NeedsVolume(p),RayVersion=FarSurface.Version });
        }
    }

    private void Capture(float dt)
    {
        if (disposed || stream==null || captureAccess==null || api.World.Player?.Entity?.Pos.Dimension!=0) return;
        var b=api.World.BlockAccessor;
        long start=Stopwatch.GetTimestamp();
        captureAccess.BeginTick();
        try
        {
        do
        {
            captureAccess.Stage("capture-queue");
            lock(captures)
                if(capture!=null && captures.Invalidated)
                { capture.Dispose(); capture=null; captured=null; captures.Complete(); }
            if (capture==null && captured==null)
            {
                ColumnPos key;
                lock (captures)
                {
                    if (!captures.TryBegin(out key)) break;
                    activeColumn=key;
                }
                capture=SurfaceCapture.ReadSteps(b.MapSizeY,api.World.Blocks,key,b.GetMapChunk(key.X,key.Z),
                    y=>b.GetChunk(key.X,y,key.Z),SurfaceSource.Observed,api,access:captureAccess).GetEnumerator();
            }
            if (capture!=null)
            {
                if(!captureAccess.TryAdvance(capture,out bool advanced)) break;
                captured=advanced ? capture.Current : null;
                if (advanced && captured==null) { if(captureAccess.Waiting) break; continue; }
                capture.Dispose(); capture=null;
            }
            captureAccess.Stage("publish");
            lock(captures)
            {
                // An invalidation is independent of queue capacity and remains
                // active while a completed snapshot waits for worker capacity.
                if(captured==null || captures.Invalidated)
                {
                    captured=null; captures.Complete(); continue;
                }
                // Publish and finish under the same lock as dirty events.
                if(!stream.Offer(activeColumn,captured)) break;
                models?.RefreshInstances(activeColumn);
                captures.Complete(); captured=null; observed++;
            }
            var patch=SurfaceClimate.Origin(activeColumn);
            captureAccess.Stage("climate-sample");
            if (!observedClimate.Contains(patch) &&
                SurfaceClimate.Sample(patch,b.RegionSize,(x,z)=>b.GetMapRegion(x,z)?.ClimateMap) is {} climate)
            {
                stream.OfferClimate(patch,climate);
                observedClimate.Add(patch);
            }
        } while (Stopwatch.GetElapsedTime(start).TotalMilliseconds<0.8);
        }
        finally { captureAccess.Stage(null); }
    }

    public string SetOverview(bool enabled)
    {
        overview=enabled;
        return enabled ? "TerraVista clear square overview enabled." : "TerraVista normal view enabled.";
    }

    internal bool SetCullDiagnosticMode(string mode)=>renderer?.SetCullDiagnosticMode(mode)??false;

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
        bool cloudsChanged = next.DistantCloudsWeather != config.DistantCloudsWeather;
        config = next;
        if (texturesChanged) renderer?.SetTextureSettings(next.TextureOptimization);
        if (cloudsChanged) renderer?.SetDistantCloudsWeather(next.DistantCloudsWeather);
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
        $"writes={stream?.Writes ?? 0}, assistance={(config.UseServerAssistance && channel?.Connected == true ? "on" : "off")}, preload={config.PreloadDistanceBlocks} blocks"+
        (stream?.View is {SurveyAssistance:true} ? $", saved-world survey={surveyed.Count+surveyPartial.Count} pages visited, background columns={extended}" : "");

    internal void SetDiagnosticsVisible(bool visible)
    {
        diagnosticsVisible = visible;
        debugSampleTime = 0;
        if (renderer != null) renderer.MeasureGpu = visible;
    }

    internal string DebugStatistics()
    {
        long now=api.ElapsedMilliseconds;
        long allocated=GC.GetTotalAllocatedBytes(false);
        if(debugSampleTime!=0 && now>debugSampleTime)
        {
            debugAllocationMiBPerSecond=Math.Max(0,allocated-debugAllocatedBytes)*1000d/(now-debugSampleTime)/(1<<20);
            int gen0=GC.CollectionCount(0),gen1=GC.CollectionCount(1),gen2=GC.CollectionCount(2);
            debugGcRate=$"{gen0-debugGen0}/{gen1-debugGen1}/{gen2-debugGen2}";
        }
        debugAllocatedBytes=allocated;
        debugSampleTime=now;
        debugGen0=GC.CollectionCount(0); debugGen1=GC.CollectionCount(1); debugGen2=GC.CollectionCount(2);
        long managed=GC.GetTotalMemory(false)>>20;
        return $"TerraVista | {renderer?.DebugStatistics() ?? "renderer starting"}\n"+
            $"capture queued/active={captures.Count}/{(capture!=null || captured!=null ? 1 : 0)}, server requests={awaiting.Count}, survey requests={surveyPending.Count}, " +
            $"captured/saved={observed}/{saved}, cache read/write={stream?.Restored??0}/{stream?.Writes??0}, managed={managed} MiB, allocated={debugAllocationMiBPerSecond:F1} MiB/s, GC 0/1/2 per 0.5s={debugGcRate}\n"+
            $"settings radius/native/preload={config.HorizonDistanceBlocks}/{api.Settings.Int["viewDistance"]}/{config.PreloadDistanceBlocks}, " +
            $"FOV={api.Settings.Int["fieldOfView"]}, assistance={config.UseServerAssistance && channel?.Connected==true}, frame pressure={stream?.UnderFramePressure??false}";
    }

    private void Close()
    {
        capture?.Dispose(); capture=null; captured=null;
        captureAccess?.Dispose(); captureAccess=null;
        renderer?.Dispose(); renderer = null;
        stream?.Dispose(); stream = null;
        models=null;
        lock (captures) captures.Clear();
        awaiting.Clear(); awaitingPatches.Clear(); previous = null;
        observedClimate.Clear();
        surveyPending.Clear(); surveyed.Clear(); surveyPartial.Clear(); surveyAttempted.Clear(); surveyDetailDone.Clear();
        missingPages.Clear(); surveyPlan=null; nextSurveyRefresh=nextBackground=0;
        surveyDetails=[]; surveyCursor=detailSurveyCursor=surveyRadius=0;
        surveyHeading=surveyPitch=surveyProjectionScale=int.MinValue;
        detailBoostUntil=0;
        observed = saved = 0; serverLimit = TerraVistaConfig.MaxRadius; overview=false;
        background=null; extended=0; generatesMissing=false;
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
