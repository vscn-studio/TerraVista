using System.Diagnostics;
using System.Reflection;
using Microsoft.Data.Sqlite;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;

namespace TerraVista.Tests;

public sealed class MotionProbe : ModSystem
{
    private ICoreClientAPI api=null!;
    private ClientMain game=null!;
    private string output="",phase="joining";
    private bool flight,ready,started,finished,forward,pickTargets,applyZoom;
    private readonly Stopwatch clock=new();
    private readonly FrameTimings timings=new();
    private long lastFrame;
    private int frame,seconds,groundFrames,oldFov,oldCloudRenderMode;
    private double start,nextCheck,nextTelemetry,distance,x,z,checkedX,checkedZ;
    private double lastProgress,nextTurn,jumpAt=double.NegativeInfinity,jumpY,longestStall;
    private bool jumpDown,awaitTakeoff;
    private int jumps,takeoffs,turns;
    private DryWalkPath path=null!;
    private double nextPathCheck,holdUntil,nextFlightMode;
    private double flightStableAt=-1;
    private bool flightTargetsPrepared;
    private bool canWalk;
    private int shorelineTurns,startMoves,wetFrames;
    private double lowestY=double.PositiveInfinity,highestY=double.NegativeInfinity;
    private float yaw=MathF.PI,normalScale,zoomScale,wideScale;
    private int cacheHits,initialCacheHits;
    private object? renderer;
    private System.Func<int> readCache=null!;
    private System.Func<int,int,(int TileStep,int ProfileStep)> detail=null!;
    private WalkDepth? skyline;
    private NearCoverageChecks? nearCoverage;
    private readonly record struct Movement(int Frame,double Time,string Phase,double X,double Y,double Z,double CameraY,
        float Pitch,float Yaw,bool Ground,bool Forward,int Fov,float Focal,int Cache,double Distance,bool Jump,bool JumpControl,
        bool Wall,int Attempts,int Takeoffs,int Turns,bool Wet,bool Swimming,int ShoreTurns);
    private readonly List<Movement> telemetry=new();
    private readonly List<(double Time,string Phase,int Distance,int X,int Z,int Tile,int Profile)> ahead=new();
    private readonly List<(double Time,string Phase,int X,int Z,double Distance,int OldTile,int OldProfile,int Tile,int Profile)> lod=new();
    private readonly HashSet<(int,int)> lostInHold=new();
    private readonly Dictionary<(int X,int Z),(int Tile,int Profile)> targets=new();
    private readonly HashSet<(int X,int Z)> initiallyFinest=[];
    private readonly Dictionary<(int,int),double> refined=new();
    private readonly List<(int X,int Z)> cachedColumns=[];
    private readonly Dictionary<(int X,int Z),double> wideTargets=[];
    private readonly Dictionary<(int X,int Z),double> wideReady=[];
    private float narrowX,narrowY;
    private double widenedAt;
    private bool pickedWide;
    private Vec3d? flightStart;
    private double zoomAt=-1,stoppedAt,projectionLatency=-1,readyAt,launchToProbe;
    private int width,height;
    private string? finalReport;
    private RenderCosts? renderCosts;
    private TemporalFrames? temporalFrames;
    private bool temporalAudit;
    private float temporalHeading;
    private double temporalHoldAt;
    private IEnumerator<bool>? materialAudit;
    private bool auditStarted,auditDone;
    private bool zoomImageSaved,wideImageSaved;
    private bool streamingFlight;
    private bool retreatFlight,backward;
    private RetreatFlightChecks? retreatChecks;
    private RetreatFlightChecks.Anchor? retreatAnchor;
    private double retreatMaximum,returnMinimum=double.PositiveInfinity;
    private readonly Dictionary<(int X,int Z),double> seenColumns=[];
    private readonly List<(double Time,int Seen,int Retreating,int Missing)> residency=[];
    private int lostRetreatSamples;
    private readonly List<(double Time,double Moved,bool Loaded,bool Ahead,bool Collision)> flightWalls=[];
    private double flightProgressAt,flightBlockedSeconds;
    private int unloadedFlightSamples;
    private readonly TaauChecks taauChecks=new();
    private LightingChecks? lightingChecks;
    private bool lightingDone;
    private const BindingFlags Members=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
    private static object? Field(object? o,string name)=>o?.GetType().GetField(name,Members)?.GetValue(o);

    public override void StartClientSide(ICoreClientAPI client)
    {
        if (Environment.GetEnvironmentVariable("TERRAVISTA_MOTION_OUTPUT") is not {Length:>0} directory) return;
        output=directory; api=client; game=(ClientMain)api.World;
        renderCosts=new(api,output,()=>phase,()=>clock.Elapsed.TotalSeconds);
        using var process=Process.GetCurrentProcess();
        launchToProbe=(DateTime.UtcNow-process.StartTime.ToUniversalTime()).TotalSeconds;
        clock.Start();
        flight=Environment.GetEnvironmentVariable("TERRAVISTA_MOTION_ROUTE")=="Flight";
        temporalAudit=flight && Environment.GetEnvironmentVariable("TERRAVISTA_TEMPORAL_AUDIT")=="1";
        streamingFlight=flight && Environment.GetEnvironmentVariable("TERRAVISTA_STREAMING_FLIGHT")=="1";
        retreatFlight=streamingFlight && Environment.GetEnvironmentVariable("TERRAVISTA_RETREAT_FLIGHT")=="1";
        if(retreatFlight) retreatChecks=new(api,()=>clock.Elapsed.TotalSeconds);
        seconds=int.Parse(Environment.GetEnvironmentVariable("TERRAVISTA_TEST_SECONDS")??"60");
        telemetry.EnsureCapacity(Math.Min(32768,seconds*(flight?12:250)));
        oldFov=api.Settings.Int["fieldOfView"];
        oldCloudRenderMode=api.Settings.Int["cloudRenderMode"];
        var pos=Environment.GetEnvironmentVariable("TERRAVISTA_FLIGHT_START")?.Split(',');
        if (pos?.Length==3) flightStart=new(int.Parse(pos[0]),int.Parse(pos[1]),int.Parse(pos[2]));
        Register(EnumRenderStage.Before,-0.1,"movement",Update);
        Register(EnumRenderStage.Opaque,0.39,"terrain",Observe);
        if(Environment.GetEnvironmentVariable("TERRAVISTA_LIGHTING_AUDIT")=="1")
            api.Event.RegisterRenderer(new DummyRenderer { RenderOrder=-.11,RenderRange=100000,
                action=_=>lightingChecks?.Hold(api) },EnumRenderStage.Before,"terravista-lighting-camera");
        api.Event.RegisterRenderer(new DummyRenderer { RenderOrder=2.02,RenderRange=100000,action=_=>
        {
            bool captureTransitions=Environment.GetEnvironmentVariable("TERRAVISTA_CAPTURE_TRANSITIONS")=="1";
            if (captureTransitions && flight && started && zoomAt>=0 && phase=="zoom-hold" && !zoomImageSaved)
            {
                SaveFrame("flight-zoom.png");
                zoomImageSaved=true;
            }
            if (captureTransitions && flight && started && phase=="fly-wide" && !wideImageSaved && clock.Elapsed.TotalSeconds-start>17)
            {
                SaveFrame("flight-wide.png");
                wideImageSaved=true;
            }
            if (finalReport is not {} report) return;
            if(Environment.GetEnvironmentVariable("TERRAVISTA_TAAU_CHECK")=="1")
            {
                try { if(!taauChecks.Step(api,game,output)) return; }
                catch(Exception e) { report="FAIL TAAU "+e; }
            }
            if (!auditDone && Environment.GetEnvironmentVariable("TERRAVISTA_MATERIAL_AUDIT")=="1")
            {
                if(!auditStarted) { materialAudit=MaterialCatalog.Write(api,output).GetEnumerator(); auditStarted=true; }
                long begin=Stopwatch.GetTimestamp();
                try
                {
                    do
                    {
                        if(!materialAudit!.MoveNext()) { materialAudit.Dispose(); materialAudit=null; auditDone=true; break; }
                    } while(Stopwatch.GetElapsedTime(begin).TotalMilliseconds<2);
                }
                catch(Exception e)
                {
                    materialAudit?.Dispose(); materialAudit=null; auditDone=true;
                    File.WriteAllText(Path.Combine(output,"material-audit-error.txt"),e.ToString());
                }
                if(!auditDone) return;
            }
            if(!lightingDone && Environment.GetEnvironmentVariable("TERRAVISTA_LIGHTING_AUDIT")=="1")
            {
                lightingChecks??=new LightingChecks();
                try
                {
                    if(!lightingChecks.Step(api,output)) return;
                }
                catch(Exception e)
                {
                    try { lightingChecks.Restore(api); }
                    catch(Exception restore) { e=new AggregateException(e,restore); }
                    File.WriteAllText(Path.Combine(output,"lighting-audit-error.txt"),e.ToString());
                    report="FAIL lighting audit "+e+"; route: "+report;
                }
                lightingDone=true;
                lightingChecks=null;
            }
            finalReport=null;
            try
            {
                SaveFrame(flight?"flight.png":"walk.png");
            }
            finally
            {
                api.Settings.Int["fieldOfView"]=oldFov;
                api.Settings.Int["cloudRenderMode"]=oldCloudRenderMode;
                OverviewProbe.ExitAfterSave(game,()=>File.WriteAllText(Path.Combine(output,"result.txt"),report));
            }
            void SaveFrame(string name)
            {
                var platform=ScreenManager.Platform;
                platform.LoadFrameBuffer((EnumFrameBuffer)(-1));
                try { platform.SaveScreenshot(output,Path.Combine(output,name),false,true,null); }
                finally { platform.UnloadFrameBuffer((EnumFrameBuffer)(-1)); }
            }
        }},EnumRenderStage.Done,"terravista-route-snapshot");
    }

    private void Register(EnumRenderStage stage,double order,string name,Action action)=>
        api.Event.RegisterRenderer(new DummyRenderer {RenderOrder=order,RenderRange=100000,action=_=>{
            if (finished) return;
            try { action(); } catch (Exception ex) { Finish(false,ex.ToString()); }
        }},stage,"terravista-route-"+name);

    private void Update()
    {
        double now=clock.Elapsed.TotalSeconds;
        long stamp=Stopwatch.GetTimestamp();
        if (lastFrame!=0) timings.Add(now,Stopwatch.GetElapsedTime(lastFrame,stamp).TotalMilliseconds,phase);
        lastFrame=stamp; frame++;
        if (api.World.Player?.Entity is not {} player) return;
        if (!ready)
        {
            var dialog=api.Gui.OpenedGuis.FirstOrDefault(d=>d.GetType().Name=="GuiDialogCreateCharacter");
            if (dialog!=null) { dialog.GetType().GetMethod("OnConfirm",Members)!.Invoke(dialog,null); return; }
            if (!game.BlocksReceivedAndLoaded) return;
            if (game.IsPaused) api.PauseGame(false);
            var system=api.ModLoader.Systems.Single(s=>s.GetType().FullName=="TerraVista.TerraVistaSystem");
            var horizon=Field(system,"horizon");
            if ((renderer=Field(horizon,"renderer"))==null) return;
            var stream=Field(horizon,"stream")!;
            readCache=stream.GetType().GetProperty("Restored")!.GetMethod!.CreateDelegate<System.Func<int>>(stream);
            detail=renderer.GetType().GetMethod("RenderedDetail",Members)!
                .CreateDelegate<System.Func<int,int,(int,int)>>(renderer);
            game.ShouldRender2DOverlays=false;
            api.Settings.Int["fieldOfView"]=70;
            api.Settings.Int["cloudRenderMode"]=0;
            api.SendChatMessage("/time set 12");
            api.SendChatMessage("/time speed 0");
            api.SendChatMessage("/weather set clearsky");
            api.SendChatMessage("/weather setprecip -1");
            ready=true; readyAt=now;
            path=new(api.World.BlockAccessor);
            if (flight)
            {
                api.SendChatMessage(streamingFlight ? "/gamemode 2" : "/gamemode 3");
                if (flightStart==null)
                {
                    var cam=player.CameraPos;
                    flightStart=CachedFlightStart(Math.Max(cam.Y,api.World.SeaLevel)+72) ??
                        new(cam.X,Math.Max(cam.Y,api.World.SeaLevel)+72,cam.Z);
                }
                flightStart.Y=Math.Max(flightStart.Y,streamingFlight ? api.World.SeaLevel+48 : api.World.BlockAccessor.MapSizeY+128);
                yaw=MathF.Atan2(api.World.BlockAccessor.MapSizeX/2f-(float)flightStart.X,
                    api.World.BlockAccessor.MapSizeZ/2f-(float)flightStart.Z);
                if(double.TryParse(Environment.GetEnvironmentVariable("TERRAVISTA_FLIGHT_HEADING"),
                    System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out double heading))
                    yaw=(float)(heading*Math.PI/180);
                temporalHeading=yaw;
                Teleport();
            }
        }
        if (game.IsPaused) api.PauseGame(false);
        if (flight && !streamingFlight && started && flightStart is {} flightLevel) player.Pos.Y=flightLevel.Y;
        var pos=player.Pos;
        if (!started && flight)
        {
            if(streamingFlight)
            {
                SetForward(false);
                SetKey(GlKeys.S,false,ref backward);
            }
            cacheHits=readCache();
            if (now-readyAt>100) { Finish(false,$"Flight setup timed out at {pos}, cache_reads={cacheHits}"); return; }
            if (api.World.Player.WorldData.CurrentGameMode!=(streamingFlight ? EnumGameMode.Creative : EnumGameMode.Spectator) ||
                pos.SquareDistanceTo(flightStart!)>36 || cacheHits==0)
            {
                flightStableAt=-1;
                if (now>=nextCheck) { Teleport(); nextCheck=now+5; }
                return;
            }
            var data=api.World.Player.WorldData;
            // Saved worlds may already have Y-locked flight. Speed must not
            // depend on entering the lock-command branch below.
            data.MoveSpeedMultiplier=retreatFlight ? 2 : streamingFlight ? 6 : 2;
            if(streamingFlight)
            {
                data.FreeMove=true;
                data.NoClip=false;
            }
            if (data.FreeMovePlaneLock!=EnumFreeMovAxisLock.Y || player.Controls.FlyPlaneLock!=EnumFreeMovAxisLock.Y)
            {
                flightStableAt=-1;
                if (now>=nextFlightMode)
                {
                    api.ChatCommands.ExecuteUnparsed(".lockfly 2",new TextCommandCallingArgs {
                        Caller=Caller.FromPlayer(api.World.Player,privileges:["*"]) });
                    nextFlightMode=now+2;
                }
                return;
            }
            if(streamingFlight)
            {
                // Initial teleport and mode packets may arrive in different
                // frames. Start the measured route only after the real player
                // physics stays at the destination with flying controls ready.
                // Do not pin Y during flight: loading walls must remain visible.
                bool atStart=pos.SquareDistanceTo(flightStart!)<=.75*.75;
                bool settled=atStart && pos.Motion.LengthSq()<.0001 &&
                    player.Controls.IsFlying && !player.Controls.NoClip &&
                    Math.Abs(player.Controls.MovespeedMultiplier-data.MoveSpeedMultiplier)<.001;
                if(!settled)
                {
                    flightStableAt=-1;
                    if(!atStart && now>=nextCheck) { Teleport(); nextCheck=now+5; }
                    return;
                }
                if(flightStableAt<0) flightStableAt=now;
                if(now-flightStableAt<1) return;
            }
        }
        if (!started)
        {
            if (!flight && (!player.OnGround || path.Wet(player) || !path.ChooseHeading(player,ref yaw,out _)))
            {
                if (now-readyAt>30) { Finish(false,"No loaded, dry starting route near the survival spawn."); return; }
                if (now>=nextCheck && now-readyAt>2)
                {
                    if (path.FindDryStart(player) is {} land)
                    {
                        api.SendChatMessage(FormattableString.Invariant($"/tp ={land.X:F2} ={land.Y:F2} ={land.Z:F2}"));
                        startMoves++;
                    }
                    nextCheck=now+3;
                }
                return;
            }
            if (flight && !flightTargetsPrepared)
            {
                var file=Directory.GetFiles(Path.Combine(GamePaths.DataPath,".TerraVista"),"surface-v1.sqlite",SearchOption.AllDirectories).Single();
                using var db=new SqliteConnection(new SqliteConnectionStringBuilder {DataSource=file,Mode=SqliteOpenMode.ReadOnly}.ToString());
                db.Open();
                using var q=db.CreateCommand();
                // Server preloads may live in per-column survey storage rather
                // than the older full-surface table. Track both cache paths.
                q.CommandText="""
                    SELECT x,z FROM surface WHERE source>=2 AND x BETWEEN $x-64 AND $x+64 AND z BETWEEN $z-64 AND $z+64
                    UNION
                    SELECT (x/32)+(c%32) AS cx,(z/32)+(c/32) AS cz FROM surveycolumn
                    WHERE cx BETWEEN $x-64 AND $x+64 AND cz BETWEEN $z-64 AND $z+64
                    """;
                q.Parameters.AddWithValue("$x",(int)flightStart!.X>>5); q.Parameters.AddWithValue("$z",(int)flightStart.Z>>5);
                using var rows=q.ExecuteReader();
                while (rows.Read()) cachedColumns.Add((rows.GetInt32(0),rows.GetInt32(1)));
                File.WriteAllText(Path.Combine(output,"flight-movement-settings.txt"),
                    $"world_speed_multiplier={api.World.Player.WorldData.MoveSpeedMultiplier} control_speed_multiplier={player.Controls.MovespeedMultiplier} free_move={api.World.Player.WorldData.FreeMove} no_clip={api.World.Player.WorldData.NoClip} plane_lock={api.World.Player.WorldData.FreeMovePlaneLock} runtime={Environment.Version}\n");
                flightTargetsPrepared=true;
                // Target discovery is probe setup, not gameplay. Yield a frame
                // so its SQL/I/O time remains in joining and cannot become an
                // artificial first movement frame or loading-wall stall.
                return;
            }
            start=lastProgress=flightProgressAt=now; x=checkedX=pos.X; z=checkedZ=pos.Z; nextTurn=now+2; started=true;
            initialCacheHits=cacheHits;
            if (!flight && api.World.Player.WorldData.CurrentGameMode!=EnumGameMode.Survival)
                throw new InvalidDataException("The fresh walk world must use survival movement.");
        }
        if (path.Wet(player))
        {
            wetFrames++;
            Finish(false,FormattableString.Invariant($"Route entered liquid at {pos.X:F2},{pos.Y:F2},{pos.Z:F2}, wet_frames={wetFrames}"));
            return;
        }
        lowestY=Math.Min(lowestY,pos.Y); highestY=Math.Max(highestY,pos.Y);
        double dx=pos.X-x,dz=pos.Z-z;
        double moved=Math.Sqrt(dx*dx+dz*dz);
        if(streamingFlight)
        {
            if(!(forward||backward) || moved>.005) flightProgressAt=now;
            else flightBlockedSeconds=Math.Max(flightBlockedSeconds,now-flightProgressAt);
            if(frame%12==0)
            {
                bool Loaded(double bx,double bz)=>api.World.BlockAccessor.GetChunk((int)Math.Floor(bx)>>5,
                    (int)Math.Floor(pos.Y)>>5,(int)Math.Floor(bz)>>5)!=null;
                int direction=backward ? -1 : 1;
                bool loaded=Loaded(pos.X,pos.Z),aheadLoaded=Loaded(pos.X+direction*Math.Sin(yaw)*40,pos.Z+direction*Math.Cos(yaw)*40);
                if(!loaded || !aheadLoaded) unloadedFlightSamples++;
                flightWalls.Add((now,moved,loaded,aheadLoaded,player.CollidedHorizontally));
            }
        }
        if ((forward||backward) && moved<32) distance+=moved;
        x=pos.X; z=pos.Z;
        if (player.OnGround) groundFrames++;
        double t=(now-start)/seconds;
        string nextPhase=retreatFlight ? t<.30 ? "explore-outbound" : t<.52 ? "retreat-normal" :
            t<.64 ? "retreat-zoom" : t<.80 ? "retreat-wide" : "explore-return" :
            flight ? t<.30 ? "fly-normal" : t<.56 ? "zoom-hold" : t<.80 ? "fly-zoom" : "fly-wide" : "walk";
        if (nextPhase!=phase)
        {
            phase=nextPhase;
            if (phase=="zoom-hold")
            {
                pickTargets=true; stoppedAt=now;
                if(temporalAudit)
                {
                    temporalHoldAt=now;
                    SetForward(false); SetKey(GlKeys.S,false,ref backward);
                    Teleport();
                    File.WriteAllText(Path.Combine(output,"temporal-anchor.txt"),FormattableString.Invariant(
                        $"feet={flightStart!.X:F3},{flightStart.Y:F3},{flightStart.Z:F3} heading={temporalHeading:F9} look_down=1.200000000\n"));
                }
            }
            if (phase=="fly-wide") { widenedAt=now; api.Settings.Int["fieldOfView"]=95; }
            if(retreatFlight) api.Settings.Int["fieldOfView"]=phase=="retreat-zoom" ? 25 : phase=="retreat-wide" ? 95 : 70;
        }
        if (applyZoom)
        {
            applyZoom=false;
            zoomAt=now;
            api.Settings.Int["fieldOfView"]=25;
        }
        if (!flight) WalkPastObstacles(player,now);
        // Keep the surface in frame at every flight zoom level. A high camera
        // looking along the horizon produces sky-only captures and invalidates
        // the terrain detail checks.
        float flightLookDown=flight ? 1.20f : 0f;
        if(retreatFlight)
        {
            retreatChecks!.Drain();
            flightLookDown=.20f;
            if(t>=.30 && retreatAnchor==null)
            {
                retreatAnchor=retreatChecks.ChooseAnchor(player.CameraPos,yaw);
                if(retreatAnchor==null) { Finish(false,"No newly observed opaque surface ahead for the retreat route; no pixel coverage claim is possible."); return; }
                var a=retreatAnchor.Value;
                File.WriteAllText(Path.Combine(output,"retreat-anchor.txt"),
                    FormattableString.Invariant($"column={a.ColumnX},{a.ColumnZ} world={a.X+.5:F1},{a.Y:F1},{a.Z+.5:F1} new={a.New}\n"));
            }
            if(retreatAnchor is {} anchor)
            {
                var camera=player.CameraPos;
                double ax=anchor.X+.5-camera.X,az=anchor.Z+.5-camera.Z,range=Math.Sqrt(ax*ax+az*az);
                yaw=(float)Math.Atan2(ax,az);
                flightLookDown=(float)Math.Atan2(camera.Y-anchor.Y,range);
                if(phase.StartsWith("retreat-",StringComparison.Ordinal)) retreatMaximum=Math.Max(retreatMaximum,range);
                if(phase=="explore-return") returnMinimum=Math.Min(returnMinimum,range);
            }
        }
        api.Input.MousePitch=player.Pos.Pitch=MathF.PI+(flight ? flightLookDown : .015f);
        api.Input.MouseYaw=player.Pos.Yaw=yaw;
        if(temporalAudit && phase=="zoom-hold")
        {
            // The preceding moving phase can cover a different distance in A/B
            // runs. Pin the audit to its explicit starting point and discard
            // velocity so loading walls or frame rate cannot move the camera.
            player.Pos.X=flightStart!.X;
            player.Pos.Y=flightStart.Y;
            player.Pos.Z=flightStart.Z;
            player.Pos.Motion.Set(0,0,0);
            api.Input.MouseYaw=player.Pos.Yaw=yaw=temporalHeading;
        }
        bool retreating=retreatFlight && phase.StartsWith("retreat-",StringComparison.Ordinal);
        SetForward(flight ? phase!="zoom-hold" && !retreating : canWalk && now>=holdUntil);
        SetKey(GlKeys.S,retreating,ref backward);
        if (t>=1)
        {
            string result=FormattableString.Invariant($"world={api.World.SavegameIdentifier} client_seed={api.World.Seed} map={api.World.BlockAccessor.MapSizeX}x{api.World.BlockAccessor.MapSizeZ} framebuffer={width}x{height} shadows={api.Settings.Int["shadowMapQuality"]} launch_to_ready_s={launchToProbe+readyAt:F2} launch_to_motion_s={launchToProbe+start:F2} path_blocks={distance:F1} ground_frames={groundFrames} frames={frame}");
            result+=FormattableString.Invariant($" wet_frames={wetFrames} min_feet_y={lowestY:F2} max_feet_y={highestY:F2}");
            bool ok=distance>=(flight ? 64 : 8);
            if(retreatFlight)
            {
                var c=retreatChecks!.Write(output);
                result+=FormattableString.Invariant($" retreat=True observed_columns={c.Observed} new_observed_columns={c.New} pixel_samples={c.Compared} far_pixel_samples={c.FarCompared} far_matches={c.Matched} missing_pixels={c.Missing} repeated_missing={c.Repeated} cpu_missing={c.CpuMissing} max_pixel_distance={c.MaximumDistance:F1} max_retreat_distance={retreatMaximum:F1} return_distance={returnMinimum:F1} loading_stall_s={flightBlockedSeconds:F3}");
                ok &= c.New>=16 && c.FarCompared>=50 && c.Matched>=25 && c.Missing==0 && c.Repeated==0 && c.MaximumDistance>=768 &&
                    retreatMaximum>=768 && returnMinimum<retreatMaximum-128 && flightBlockedSeconds<2 &&
                    !player.Controls.NoClip && player.Controls.IsFlying && highestY-lowestY<.75;
            }
            else if (flight)
            {
                double latestRefinement=refined.Count==0 ? 0 : refined.Values.Max();
                result+=FormattableString.Invariant($" initial_cache_reads={initialCacheHits} cache_reads={readCache()} focal_normal={normalScale:F0} focal_zoom={zoomScale:F0} focal_wide={wideScale:F0} sampled_targets={targets.Count} initially_finest={initiallyFinest.Count} refined_in_hold={refined.Count} latest_refinement_s={latestRefinement:F4} lost_in_hold={lostInHold.Count} projection_change_s={projectionLatency:F4}");
                double wideLatency=wideReady.Values.DefaultIfEmpty(-1).Max();
                result+=FormattableString.Invariant($" wide_new_cached={wideTargets.Count} wide_ready={wideReady.Count} wide_latest_s={wideLatency:F4}");
                result+=FormattableString.Invariant($" streaming={streamingFlight} tracked_cached={seenColumns.Count} retreat_missing_samples={lostRetreatSamples} loading_stall_s={flightBlockedSeconds:F3} unloaded_flight_samples={unloadedFlightSamples}");
                ok &= initialCacheHits>0 && lostRetreatSamples==0 && (streamingFlight || targets.Count+initiallyFinest.Count>0) && zoomScale>1.6*normalScale && wideScale<.85*normalScale &&
                    projectionLatency>=0 && lostInHold.Count==0 && refined.Count==targets.Count && latestRefinement<=2.0 &&
                    (streamingFlight || wideTargets.Count>0) && wideReady.Count==wideTargets.Count && wideLatency<=2.0 &&
                    highestY-lowestY<.75 && lowestY>=(streamingFlight ? api.World.SeaLevel+48 : api.World.BlockAccessor.MapSizeY+1);
                if(streamingFlight) ok &= !player.Controls.NoClip && player.Controls.IsFlying && flightBlockedSeconds<2;
            }
            else
            {
                var checks=skyline!.Write(output);
                var coverage=nearCoverage?.Write(output)??default;
                ok &= groundFrames>5 && checks.Comparable>10 && longestStall<8 && coverage.Compared>0 && coverage.Repeated==0;
                result+=$" nearby_compared={coverage.Compared} nearby_missing={coverage.Missing} nearby_repeated={coverage.Repeated}";
                result+=FormattableString.Invariant($" jump_attempts={jumps} jump_takeoffs={takeoffs} avoidance_turns={turns} shoreline_turns={shorelineTurns} dry_start_moves={startMoves} longest_stall_s={longestStall:F2} depth_frames={checks.Samples} comparable_frames={checks.Comparable} reversal_candidates={checks.Candidates} jump_candidates={checks.JumpCandidates} skipped_depth_frames={skyline.Dropped}");
            }
            Finish(ok,result);
        }
    }

    private void Teleport()=>api.SendChatMessage($"/tp ={(int)flightStart!.X} ={(int)flightStart.Y} ={(int)flightStart.Z}");

    private Vec3d? CachedFlightStart(double y)
    {
        string root=Path.Combine(GamePaths.DataPath,".TerraVista");
        if (!Directory.Exists(root)) return null;
        string[] databases=Directory.GetFiles(root,"surface-v1.sqlite",SearchOption.AllDirectories);
        if (databases.Length==0) return null;
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder {DataSource=databases[0],Mode=SqliteOpenMode.ReadOnly}.ToString());
        db.Open();
        using var page=db.CreateCommand();
        page.CommandText="SELECT x>>5,z>>5 FROM surface WHERE source>=2 GROUP BY x>>5,z>>5 ORDER BY count(*) DESC LIMIT 1";
        int pageX,pageZ;
        using (var row=page.ExecuteReader())
        {
            if (!row.Read()) return null;
            pageX=row.GetInt32(0); pageZ=row.GetInt32(1);
        }
        using var center=db.CreateCommand();
        center.CommandText="SELECT avg(x),avg(z) FROM surface WHERE source>=2 AND (x>>5)=$x AND (z>>5)=$z";
        center.Parameters.AddWithValue("$x",pageX); center.Parameters.AddWithValue("$z",pageZ);
        using var average=center.ExecuteReader();
        if (!average.Read() || average.IsDBNull(0) || average.IsDBNull(1)) return null;
        double x=(average.GetDouble(0)+0.5)*32,z=(average.GetDouble(1)+0.5)*32;
        return new(x,y,z);
    }

    private void WalkPastObstacles(EntityPlayer player,double now)
    {
        double sinceJump=now-jumpAt;
        if (jumpDown && sinceJump>=.18) SetKey(GlKeys.Space,false,ref jumpDown);
        if (awaitTakeoff && !player.OnGround && player.Pos.Y>jumpY+.10) { takeoffs++; awaitTakeoff=false; }
        if (sinceJump>.7) awaitTakeoff=false;

        double dx=x-checkedX,dz=z-checkedZ;
        if (dx*dx+dz*dz>=.5*.5)
        {
            checkedX=x; checkedZ=z; lastProgress=now; nextTurn=now+2;
        }
        double stalled=now-lastProgress;
        longestStall=Math.Max(longestStall,stalled);
        if (now>=nextTurn && (player.OnGround || stalled>=3))
        {
            yaw+=MathF.PI/3; turns++; nextTurn=now+1.6; nextPathCheck=0;
        }
        if (now>=nextPathCheck)
        {
            float oldYaw=yaw;
            canWalk=path.ChooseHeading(player,ref yaw,out bool water);
            if (oldYaw!=yaw) { holdUntil=now+.12; turns++; if (water) shorelineTurns++; }
            nextPathCheck=now+.15;
        }
        if (canWalk && now>=holdUntil && player.OnGround && sinceJump>=.8 && (player.CollidedHorizontally || stalled>=.55))
        {
            jumpAt=now; jumpY=player.Pos.Y; jumps++; awaitTakeoff=player.OnGround;
            SetKey(GlKeys.Space,true,ref jumpDown);
        }
    }

    private void SetForward(bool down)=>SetKey(GlKeys.W,down,ref forward);

    private void SetKey(GlKeys code,bool down,ref bool held)
    {
        if (down==held && (!down || game.KeyboardState[(int)code])) return;
        var key=new KeyEvent {KeyCode=(int)code};
        if (down) game.OnKeyDown(key); else game.OnKeyUp(key);
        held=down;
    }

    private void Observe()
    {
        if (!started) return;
        double now=clock.Elapsed.TotalSeconds;
        var entity=api.World.Player.Entity;
        var cam=entity.CameraPos;
        var fb=api.Render.FrameBuffers[(int)EnumFrameBuffer.Primary];
        var proj=api.Render.CurrentProjectionMatrix;
        var rot=api.Render.CameraMatrixOriginf;
        width=fb.Width; height=fb.Height;
        float focal=fb.Height*proj[5]/2;
        if (flight && zoomAt>=0 && projectionLatency<0 && focal>1.6*normalScale) projectionLatency=now-zoomAt;
        if (flight && phase=="fly-normal") normalScale=focal;
        if (flight && phase=="fly-zoom") { zoomScale=focal; narrowX=proj[0]; narrowY=proj[5]; }
        if (flight && phase=="fly-wide")
        {
            wideScale=focal;
            if (wideScale<.85*normalScale) ObserveWide(cam,rot,proj,now);
        }
        if (!flight)
        {
            skyline??=new(fb.Height);
            skyline.Capture(new(frame,now,cam.X,cam.Y,cam.Z,yaw,fb.Height/2d+focal*rot[6]/rot[5],
                -0.25*focal*rot[4]/(rot[5]*proj[0]),fb.Height,entity.OnGround,jumpDown),fb.Width);
            nearCoverage??=new(api);
            nearCoverage.Capture(frame,now,fb.FboId,fb.Width,fb.Height,cam,rot,proj,api.Settings.Int["viewDistance"]);
        }
        if(retreatChecks!=null)
        {
            var depth=Field(renderer,"depth")!;
            int texture=(int)depth.GetType().GetProperty("Texture")!.GetValue(depth)!;
            retreatChecks.Capture(frame,now,phase,cam,rot,proj,fb.FboId,texture,fb.Width,fb.Height,
                api.Settings.Int["viewDistance"],detail,renderer!);
        }
        if (pickTargets && now-stoppedAt>=.5)
        {
            pickTargets=false;
            SelectVisibleTargets(proj,rot,cam);
            applyZoom=true;
        }
        if (phase=="zoom-hold")
        {
            if(temporalAudit && now-temporalHoldAt>=1 && zoomAt>=temporalHoldAt &&
                api.Settings.Int["fieldOfView"]==25)
            {
                if(temporalFrames==null)
                    File.WriteAllText(Path.Combine(output,"temporal-camera.txt"),
                        "view="+string.Join(",",rot)+"\nprojection="+string.Join(",",proj));
                temporalFrames??=new(output);
                var depth=Field(renderer,"depth")!;
                int texture=(int)depth.GetType().GetProperty("Texture")!.GetValue(depth)!;
                var taa=Field(renderer,"taau");
                int resolved=0,color=0,normal=0,position=0,taaWidth=0,taaHeight=0;
                float jitterX=0,jitterY=0;
                if(taa!=null)
                {
                    var history=(int[])Field(taa,"history")!;
                    var colors=(int[])Field(taa,"colors")!;
                    int index=(int)Field(taa,"index")!;
                    resolved=history[1-index]; color=colors[0]; normal=colors[2]; position=colors[3];
                    taaWidth=(int)taa.GetType().GetProperty("Width")!.GetValue(taa)!;
                    taaHeight=(int)taa.GetType().GetProperty("Height")!.GetValue(taa)!;
                    jitterX=(float)taa.GetType().GetProperty("JitterX")!.GetValue(taa)!;
                    jitterY=(float)taa.GetType().GetProperty("JitterY")!.GetValue(taa)!;
                }
                temporalFrames.Capture(frame,fb.FboId,fb.Width,fb.Height,texture,resolved,color,normal,position,
                    taaWidth,taaHeight,jitterX,jitterY,cam.X,cam.Y,cam.Z,entity.Pos.Pitch,entity.Pos.Yaw,
                    api.Settings.Int["fieldOfView"],proj[5],phase);
            }
            foreach(var p in initiallyFinest)
            {
                var current=detail(p.X,p.Z);
                if(current.TileStep==0 || current.ProfileStep!=1) lostInHold.Add(p);
            }
            foreach (var (p,old) in targets)
            {
                var current=detail(p.X,p.Z);
                if (current.TileStep==0) lostInHold.Add(p);
                else if (zoomAt>=0 && focal>normalScale*1.6 && current.ProfileStep>0 && current.ProfileStep<old.Profile)
                    refined.TryAdd(p,now-zoomAt);
            }
        }
        if (flight && now<nextTelemetry) return;
        if(flight)
        {
            int retreating=0,missing=0;
            foreach(var p in cachedColumns)
            {
                double distance=Math.Sqrt(Math.Pow(p.X*32+16-cam.X,2)+Math.Pow(p.Z*32+16-cam.Z,2));
                var actual=detail(p.X,p.Z);
                if(actual.TileStep>0 && (!seenColumns.TryGetValue(p,out double nearest) || distance<nearest)) seenColumns[p]=distance;
                if(!seenColumns.TryGetValue(p,out double first) || distance<first+128 || distance<api.Settings.Int["viewDistance"]+128 || distance>16000) continue;
                retreating++;
                if(actual.TileStep==0) missing++;
            }
            lostRetreatSamples+=missing;
            residency.Add((now,seenColumns.Count,retreating,missing));
        }
        if (now>=nextTelemetry) { cacheHits=readCache(); nextTelemetry=now+.1; }
        telemetry.Add(new(frame,now,phase,entity.Pos.X,entity.Pos.Y,entity.Pos.Z,cam.Y,entity.Pos.Pitch,entity.Pos.Yaw,
            entity.OnGround,entity.Controls.Forward,api.Settings.Int["fieldOfView"],focal,cacheHits,distance,jumpDown,entity.Controls.Jump,
            entity.CollidedHorizontally,jumps,takeoffs,turns,entity.FeetInLiquid,entity.Swimming,shorelineTurns));
        if (!flight) return;
        double horizontal=Math.Max(1e-6,Math.Sqrt(rot[2]*rot[2]+rot[10]*rot[10]));
        for (int d=160;d<=2560;d*=2)
        {
            int cx=(int)Math.Floor((cam.X-rot[2]*d/horizontal)/32),cz=(int)Math.Floor((cam.Z-rot[10]*d/horizontal)/32);
            if (cx<0 || cz<0 || cx>=api.World.BlockAccessor.MapSizeX/32 || cz>=api.World.BlockAccessor.MapSizeZ/32) continue;
            var q=detail(cx,cz);
            ahead.Add((now,phase,d,cx,cz,q.TileStep,q.ProfileStep));
        }
        foreach (var (p,old) in targets)
        {
            var actual=detail(p.X,p.Z);
            double d=Math.Sqrt(Math.Pow(32*p.X+16-cam.X,2)+Math.Pow(32*p.Z+16-cam.Z,2));
            lod.Add((now,phase,p.X,p.Z,d,old.Tile,old.Profile,actual.TileStep,actual.ProfileStep));
        }
    }

    private void ObserveWide(Vec3d cam,float[] rot,float[] proj,double now)
    {
        if (!pickedWide)
        {
            pickedWide=true;
            foreach (var p in cachedColumns)
            {
                double x=p.X*32+16-cam.X,z=p.Z*32+16-cam.Z;
                bool inside=true, outside=true;
                double nearest=double.MaxValue;
                for (int y=0;y<=api.World.BlockAccessor.MapSizeY;y+=api.World.BlockAccessor.MapSizeY)
                {
                    double dy=y-cam.Y;
                    double depth=-(rot[2]*x+rot[6]*dy+rot[10]*z+rot[14]);
                    double u=Math.Abs((rot[0]*x+rot[4]*dy+rot[8]*z+rot[12])/depth);
                    double v=Math.Abs((rot[1]*x+rot[5]*dy+rot[9]*z+rot[13])/depth);
                    inside &= depth>0 && u*proj[0]<.9 && v*proj[5]<.9;
                    outside &= u*narrowX>1.05 || v*narrowY>1.05;
                    nearest=Math.Min(nearest,depth);
                }
                if (inside && outside) wideTargets[p]=Math.Max(1,4*nearest/wideScale);
            }
        }
        foreach (var (p,maximum) in wideTargets)
        {
            if (wideReady.ContainsKey(p)) continue;
            var actual=detail(p.X,p.Z);
            if (actual.TileStep>0 && actual.ProfileStep>0 && actual.ProfileStep<=maximum)
                wideReady.Add(p,now-widenedAt);
        }
    }

    // Select cached columns from the zoom's central screen region. The horizon
    // depth buffer is rendered after this callback on 1.23, so reading it here
    // can silently produce an empty target set.
    private void SelectVisibleTargets(float[] projection,float[] rotation,Vec3d camera)
    {
        double surfaceY=api.World.SeaLevel-camera.Y;
        foreach (var p in cachedColumns)
        {
            double x=p.X*32+16-camera.X,z=p.Z*32+16-camera.Z;
            double depth=-(rotation[2]*x+rotation[6]*surfaceY+rotation[10]*z+rotation[14]);
            if (depth<=0) continue;
            double screenX=(rotation[0]*x+rotation[4]*surfaceY+rotation[8]*z+rotation[12])/depth*projection[0];
            double screenY=(rotation[1]*x+rotation[5]*surfaceY+rotation[9]*z+rotation[13])/depth*projection[5];
            if (Math.Abs(screenX)>.4 || Math.Abs(screenY)>.4) continue;
            var q=detail(p.X,p.Z);
            if(q.TileStep>0 && q.ProfileStep==1) initiallyFinest.Add(p);
            if (q.TileStep>0 && q.ProfileStep>1) targets.TryAdd((p.X,p.Z),q);
        }
    }

    private void Finish(bool ok,string message)
    {
        if (finished) return;
        finished=true; SetForward(false); SetKey(GlKeys.S,false,ref backward); SetKey(GlKeys.Space,false,ref jumpDown);
        if(retreatChecks!=null) { retreatChecks.Write(output); retreatChecks.Dispose(); retreatChecks=null; }
        var pressure=typeof(MotionProbe).Assembly.GetType("TerraVista.WorldgenBackpressure")??
            AppDomain.CurrentDomain.GetAssemblies().Select(a=>a.GetType("TerraVista.WorldgenBackpressure")).FirstOrDefault(t=>t!=null);
        if(pressure!=null)
            File.WriteAllText(Path.Combine(output,"worldgen-backpressure.txt"),
                $"stalled_scans={pressure.GetProperty("Passes",BindingFlags.NonPublic|BindingFlags.Static)!.GetValue(null)} yields={pressure.GetProperty("Yields",BindingFlags.NonPublic|BindingFlags.Static)!.GetValue(null)}");
        var packing=AppDomain.CurrentDomain.GetAssemblies().Select(a=>a.GetType("TerraVista.GpuGeometry")).FirstOrDefault(t=>t!=null);
        if(packing?.GetProperty("PackedModelQuads",BindingFlags.NonPublic|BindingFlags.Static)!=null)
            File.WriteAllLines(Path.Combine(output,"model-packing.txt"),new[]{"PackedModelQuads","SharedModelQuads","ModelRecordsSaved"}
                .Select(name=>$"{name}={packing.GetProperty(name,BindingFlags.NonPublic|BindingFlags.Static)!.GetValue(null)}"));
        renderCosts?.Dispose(); renderCosts=null;
        temporalFrames?.Dispose(); temporalFrames=null;
        timings.Write(output);
        using(var walls=File.CreateText(Path.Combine(output,"flight-loading-walls.csv")))
        {
            walls.WriteLine("t_s,moved_blocks,current_loaded,ahead_loaded,collided");
            foreach(var row in flightWalls) walls.WriteLine(FormattableString.Invariant($"{row.Time:F4},{row.Moved:F4},{row.Loaded},{row.Ahead},{row.Collision}"));
        }
        using(var outputResidency=File.CreateText(Path.Combine(output,"retreat-coverage.csv")))
        {
            outputResidency.WriteLine("t_s,seen_cached_columns,retreating_columns,missing_columns");
            foreach(var row in residency) outputResidency.WriteLine(FormattableString.Invariant($"{row.Time:F4},{row.Seen},{row.Retreating},{row.Missing}"));
        }
        using (var csv=File.CreateText(Path.Combine(output,"movement.csv")))
        {
            csv.WriteLine("frame,t_s,phase,feet_x,feet_y,feet_z,camera_y,pitch,yaw,on_ground,forward,fov_setting,projection_y_px,cache_reads,path_blocks,jump_key,jump_control,hit_wall,jump_attempts,jump_takeoffs,avoidance_turns,feet_in_liquid,swimming,shoreline_turns");
            foreach (var m in telemetry)
                csv.WriteLine(FormattableString.Invariant($"{m.Frame},{m.Time:F5},{m.Phase},{m.X:F3},{m.Y:F4},{m.Z:F3},{m.CameraY:F4},{m.Pitch:F4},{m.Yaw:F4},{m.Ground},{m.Forward},{m.Fov},{m.Focal:F1},{m.Cache},{m.Distance:F3},{m.Jump},{m.JumpControl},{m.Wall},{m.Attempts},{m.Takeoffs},{m.Turns},{m.Wet},{m.Swimming},{m.ShoreTurns}"));
        }
        if (flight)
        {
            using (var csv=File.CreateText(Path.Combine(output,"flight-lod.csv")))
            {
                csv.WriteLine("t_s,phase,column_x,column_z,horizontal_blocks,initial_tile_step,initial_profile_step,tile_step,profile_step");
                foreach (var t in lod)
                    csv.WriteLine(FormattableString.Invariant($"{t.Time:F4},{t.Phase},{t.X},{t.Z},{t.Distance:F1},{t.OldTile},{t.OldProfile},{t.Tile},{t.Profile}"));
            }
            using (var csv=File.CreateText(Path.Combine(output,"flight-ahead.csv")))
            {
                csv.WriteLine("t_s,phase,forward_blocks,column_x,column_z,tile_step,profile_step");
                foreach (var a in ahead)
                    csv.WriteLine(FormattableString.Invariant($"{a.Time:F4},{a.Phase},{a.Distance},{a.X},{a.Z},{a.Tile},{a.Profile}"));
            }
            using var f=File.CreateText(Path.Combine(output,"refinement.csv"));
            f.WriteLine("column_x,column_z,initial_tile_step,initial_profile_step,first_finer_s");
            foreach (var (p,initial) in targets)
            {
                string elapsed=refined.TryGetValue(p,out double time) ? FormattableString.Invariant($"{time:F4}") : "";
                f.WriteLine($"{p.X},{p.Z},{initial.Tile},{initial.Profile},{elapsed}");
            }
            using var wide=File.CreateText(Path.Combine(output,"wide-fov.csv"));
            wide.WriteLine("column_x,column_z,maximum_profile_step,first_ready_s");
            foreach (var (p,maximum) in wideTargets)
                wide.WriteLine(FormattableString.Invariant($"{p.X},{p.Z},{maximum:F2},{wideReady.GetValueOrDefault(p,-1):F4}"));
        }
        skyline?.Dispose();
        nearCoverage?.Dispose(); nearCoverage=null;
        finalReport=(ok?"PASS ":"FAIL ")+message;
    }
}
