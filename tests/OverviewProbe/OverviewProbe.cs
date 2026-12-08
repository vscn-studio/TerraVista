using System.Diagnostics;
using System.Reflection;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;

namespace TerraVista.Tests;

// Loaded only in the test client. Read actual primary depth on either side of
// TerraVista's opaque pass, on the same frame and from the same framebuffer.
public sealed class OverviewProbe : ModSystem
{
    private OverviewArea area;
    private int altitude, owned;
    private readonly Stopwatch timer = new();
    private ICoreClientAPI api = null!;
    private int radius, oldCloud, oldFov;
    private bool oldOverlays;
    private string output = "";
    private bool sample, finished, automated;
    private int readyFrames;
    private FrameTimings timings = new();
    private object? owners;
    private int measureSeconds, shadowFrames, lastRevision;
    private bool fullyCovered;
    private int startShadowQuality;
    private long lastFrame;
    private int native,timeoutMinutes;
    private int cameraOffsetX;
    private double coveredAt;
    private long terrainBytes;
    private float[]? before;
    private int regionWidth, regionHeight, left, bottom, framebuffer;
    private int positionBuffer,originalPositionTexture;
    private DrawBuffersEnum[]? previousDrawBuffers;
    private double nextPositionCheck;
    private double nextCoverageReport=15;

    public override void StartClientSide(ICoreClientAPI client)
    {
        api = client;
        automated = Environment.GetEnvironmentVariable("TERRAVISTA_OVERVIEW_OUTPUT") is { Length: > 0 };
        api.ChatCommands.Create("tvcheckoverview").WithDescription("Measure the saved world footprint from above.")
            .WithArgs(api.ChatCommands.Parsers.Int("radius")).HandleWith(args => Start((int)args[0]));
        Register(EnumRenderStage.Before, -0.1, "overhead-camera", Pose);
        Register(EnumRenderStage.ShadowFar, 0.9, "native-shadow", () => { if (timer.IsRunning) shadowFrames++; });
        Register(EnumRenderStage.Opaque, 0.375, "depth-before", ReadBefore);
        Register(EnumRenderStage.Opaque, 0.385, "depth-after", ReadAfter);
        Register(EnumRenderStage.Done, 2.02, "snapshot", Capture);
        api.Event.RegisterGameTickListener(_ => Tick(), 500);
    }

    private void Register(EnumRenderStage stage, double order, string name, Action action) =>
        api.Event.RegisterRenderer(new DummyRenderer { RenderOrder = order, RenderRange = 100000,
            action = _ => action() }, stage, "terravista-test-" + name);

    private TextCommandResult Start(int requested)
    {
        if (requested is not (16384 or 32768)) return TextCommandResult.Error("Use 16384 or 32768 blocks.");
        if (timer.IsRunning) return TextCommandResult.Error("Overview test already running.");
        output = Environment.GetEnvironmentVariable("TERRAVISTA_OVERVIEW_OUTPUT") ??
            Path.Combine(GamePaths.DataPath, "TerraVistaOverview");
        Directory.CreateDirectory(output);
        var blocks = api.World.BlockAccessor;
        try
        {
            var expected = Environment.GetEnvironmentVariable("TERRAVISTA_TEST_WORLD_ID");
            if (!string.IsNullOrEmpty(expected) && api.World.SavegameIdentifier != expected)
                throw new InvalidDataException("The running world identifier differs from the audited save.");
            int side = int.TryParse(Environment.GetEnvironmentVariable("TERRAVISTA_TEST_COLUMNS"), out int count)
                ? count : 0;
            bool west = bool.TryParse(Environment.GetEnvironmentVariable("TERRAVISTA_TEST_WEST"), out bool enabled) && enabled;
            var x = Environment.GetEnvironmentVariable("TERRAVISTA_TEST_X");
            var z = Environment.GetEnvironmentVariable("TERRAVISTA_TEST_Z");
            (int, int)? origin = null;
            if (x != null || z != null)
            {
                if (!int.TryParse(x, out int cx) || !int.TryParse(z, out int cz))
                    throw new InvalidDataException("Both area coordinates are required.");
                origin = (cx, cz);
            }
            area = OverviewArea.Create(blocks.MapSizeX, blocks.MapSizeZ, side, west, origin);
            int.TryParse(Environment.GetEnvironmentVariable("TERRAVISTA_TEST_OFFSET_X"),out cameraOffsetX);
            if (cameraOffsetX>0)
            {
                if (area.Scope!="area" || area.CameraX+cameraOffsetX>=blocks.MapSizeX)
                    throw new InvalidDataException("Offset camera is outside the test world.");
                area=area with {CameraX=area.CameraX+cameraOffsetX};
            }
        }
        catch (InvalidDataException ex)
        {
            File.WriteAllText(Path.Combine(output, "result.txt"), "FAIL " + ex.Message);
            finished = true;
            return TextCommandResult.Error(ex.Message);
        }
        radius = requested;
        int span=Math.Max(area.Width,area.Depth)*32;
        altitude=Math.Max(area.Scope=="full" ? 2048+blocks.MapSizeY : 768,
            (int)Math.Ceiling(span*0.85)+blocks.MapSizeY);
        if (cameraOffsetX>0) altitude=Math.Max(altitude,cameraOffsetX+area.Width*16+blocks.MapSizeY);
        bool fixedAltitude=int.TryParse(Environment.GetEnvironmentVariable("TERRAVISTA_TEST_ALTITUDE"),out int requestedAltitude);
        if (fixedAltitude)
        {
            if (requestedAltitude<=blocks.MapSizeY)
            {
                const string message="Camera altitude must exceed the saved world height.";
                finished=true; File.WriteAllText(Path.Combine(output,"result.txt"),"FAIL "+message);
                return TextCommandResult.Error(message);
            }
            altitude=requestedAltitude;
        }
        timeoutMinutes=int.TryParse(Environment.GetEnvironmentVariable("TERRAVISTA_TEST_MINUTES"),out int minutes) && minutes>0 ? minutes:120;
        measureSeconds=int.TryParse(Environment.GetEnvironmentVariable("TERRAVISTA_TEST_SECONDS"),out int seconds) ? Math.Clamp(seconds,5,600) : 60;
        timings=new(); coveredAt=0; lastFrame=0; lastRevision=-1; owners=null; fullyCovered=false;
        shadowFrames=0; startShadowQuality=api.Settings.Int["shadowMapQuality"];
        missingPositions=0; nextCoverageReport=15;
        finished = false;
        oldCloud = api.Settings.Int["cloudRenderMode"];
        oldFov = api.Settings.Int["fieldOfView"];
        oldOverlays = ((ClientMain)api.World).ShouldRender2DOverlays;
        ((ClientMain)api.World).ShouldRender2DOverlays = false;
        api.Settings.Int["cloudRenderMode"] = 0;
        // Keep a small map large enough to measure at either camera altitude.
        int fov=area.Scope=="full" && !fixedAltitude ? (int)Math.Ceiling(2*Math.Atan(span*.65/(altitude-blocks.MapSizeY))*180/Math.PI) : oldFov;
        api.Settings.Int["fieldOfView"]=Math.Clamp(fov,10,90);
        api.SendChatMessage("/gamemode 3");
        api.SendChatMessage("/time set 12");
        api.SendChatMessage("/weather set clearsky");
        api.SendChatMessage("/weather setprecip -1");
        api.SendChatMessage($"/tp ={area.CameraX} ={altitude} ={area.CameraZ}");
        ClientCommand($".terravista distance {radius}");
        ClientCommand(".terravista overview on");
        nextPositionCheck = 5;
        timer.Restart();
        return TextCommandResult.Success("Testing full map coverage and primary depth.");
    }

    private void ClientCommand(string command) =>
        api.ChatCommands.ExecuteUnparsed(command, new TextCommandCallingArgs {
            Caller = Caller.FromPlayer(api.World.Player,privileges:["*"]) },
            result => api.Logger.Notification("TerraVista overview test command {0} {1}", command, result.StatusMessage));

    private void Pose()
    {
        if (automated && !timer.IsRunning && !finished && api.World.Player?.Entity!=null)
        {
            // A new survival save pauses its server until character selection
            // completes. Confirm the default test character through the game UI.
            var creation=api.Gui.OpenedGuis.FirstOrDefault(g=>g.GetType().FullName=="Vintagestory.GameContent.GuiDialogCreateCharacter");
            if (creation!=null)
            {
                creation.GetType().GetMethod("OnConfirm",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(creation,null);
                readyFrames=0;
            }
            else if (((ClientMain)api.World).BlocksReceivedAndLoaded)
            {
                // The first-join pause can be queued one frame after the
                // dialog's normal close/resume callback.
                if (((ClientMain)api.World).IsPaused) api.PauseGame(false);
                readyFrames++;
            }
        }
        if (!timer.IsRunning || api.World.Player?.Entity is not {} player) return;
        if (!sample && pendingResult==null)
        {
            long now=Stopwatch.GetTimestamp();
            if (lastFrame!=0) timings.Add(timer.Elapsed.TotalSeconds,Stopwatch.GetElapsedTime(lastFrame,now).TotalMilliseconds,fullyCovered ? "covered" : "loading");
            lastFrame=now;
        }
        api.Input.MousePitch = player.Pos.Pitch = MathF.PI + 1.5706f;
        api.Input.MouseYaw = player.Pos.Yaw = MathF.PI;
    }

    private static object? Field(object? instance, string name) => instance?.GetType()
        .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(instance);

    private void Tick()
    {
        if (finished || api.World.Player?.Entity is not {} player) return;
        var system = api.ModLoader.Systems.FirstOrDefault(s => s.GetType().FullName == "TerraVista.TerraVistaSystem");
        var renderer = Field(Field(system, "horizon"), "renderer");
        if (!timer.IsRunning)
        {
            if (automated && renderer != null && readyFrames>=10)
            {
                int.TryParse(Environment.GetEnvironmentVariable("TERRAVISTA_TEST_RADIUS"), out int target);
                Start(target == 32768 ? target : 16384);
            }
            return;
        }
        if (timer.Elapsed.TotalMinutes > timeoutMinutes) { End(false, "Timed out waiting for target coverage or depth capture."); return; }
        if (sample || renderer == null) return;
        if (Math.Abs(player.CameraPos.Y - altitude) > 4 || Math.Abs(player.CameraPos.X - area.CameraX) > 1 ||
            Math.Abs(player.CameraPos.Z - area.CameraZ) > 1)
        {
            // A late join-position packet can overtake the first teleport.
            if (timer.Elapsed.TotalSeconds >= nextPositionCheck)
            {
                api.Logger.Notification("TerraVista overview test moving camera from {0}", player.CameraPos);
                api.SendChatMessage($"/tp ={area.CameraX} ={altitude} ={area.CameraZ}");
                nextPositionCheck = timer.Elapsed.TotalSeconds + 5;
            }
            return;
        }
        var layout = Field(renderer, "previousView");
        if (Field(layout, "Overview") is not true || Field(renderer, "Distance") is not int distance || distance < radius) return;
        if (timer.Elapsed.TotalSeconds>=nextCoverageReport)
        {
            var mask=Field(renderer,"ownership");
            api.Logger.Notification("TerraVista overview at {0:F0}s, {1} owned columns",timer.Elapsed.TotalSeconds,
                mask?.GetType().GetProperty("OwnedColumns")?.GetValue(mask));
            nextCoverageReport=timer.Elapsed.TotalSeconds+15;
        }
        owners=Field(renderer,"ownership");
        if (!fullyCovered || timer.Elapsed.TotalSeconds-coveredAt<measureSeconds) return;
        if (area.Scope=="west" || cameraOffsetX>0)
        {
            var blocks=api.World.BlockAccessor;
            int firstX=cameraOffsetX>0?area.X:area.X+area.Width/2, lastX=cameraOffsetX>0?area.X+area.Width-1:firstX;
            int firstZ=cameraOffsetX>0?area.Z:area.Z+area.Depth/2, lastZ=cameraOffsetX>0?area.Z+area.Depth-1:firstZ;
            for (int cz=firstZ;cz<=lastZ;cz++)
            for (int cx=firstX;cx<=lastX;cx++)
            for (int cy=0;cy<(blocks.MapSizeY+31)/32;cy++)
                if (blocks.GetChunk(cx,cy,cz) is IClientChunk {LoadedFromServer:true})
                { End(false,"The remote test column was loaded by the native client."); return; }
        }
        owned=(int)owners!.GetType().GetProperty("OwnedColumns")!.GetValue(owners)!;
        native=(int)(Field(renderer,"Native")??0);
        terrainBytes=(long)(renderer.GetType().GetProperty("ReservedBytes",BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public)?.GetValue(renderer)??0L);
        sample = true;
    }

    private void CheckCoverage()
    {
        if (owners==null) return;
        var type=owners.GetType();
        int Int(string name)=>(int)type.GetProperty(name)!.GetValue(owners)!;
        int revision=Int("Revision");
        if (revision==lastRevision) return;
        lastRevision=revision;
        int w=Int("Width"), x=area.X-(Int("X")>>5), z=area.Z-(Int("Z")>>5);
        var mask=(byte[])type.GetProperty("Steps")!.GetValue(owners)!;
        bool covered=w>0 && x>=0 && z>=0 && x+area.Width<=w && z+area.Depth<=mask.Length/w;
        for (int row=0;covered && row<area.Depth;row++)
            covered=!mask.AsSpan((z+row)*w+x,area.Width).Contains((byte)0);
        if (covered && !fullyCovered) coveredAt=timer.Elapsed.TotalSeconds;
        fullyCovered=covered;
    }

    private void ReadBefore()
    {
        if (!timer.IsRunning) return;
        CheckCoverage();
        if (sample && !fullyCovered) sample=false;
        if (!sample || before != null) return;
        var fb = api.Render.FrameBuffers[(int)EnumFrameBuffer.Primary];
        // At the western edge perspective shifts the entire patch as its height
        // varies. Intersect the projections at both vertical world limits.
        var cam=api.World.Player.Entity.CameraPos;
        var projection=Array.ConvertAll(api.Render.CurrentProjectionMatrix,v=>(double)v);
        var rotation=Array.ConvertAll(api.Render.CameraMatrixOriginf,v=>(double)v);
        double minX=0,minY=0,maxX=fb.Width,maxY=fb.Height;
        foreach (int y in new[]{0,api.World.BlockAccessor.MapSizeY})
        {
            var corners=(from x in new[]{area.X,area.X+area.Width} from z in new[]{area.Z,area.Z+area.Depth}
                select MatrixToolsd.Project(new Vec3d(32*x-cam.X,y-cam.Y,32*z-cam.Z),projection,rotation,fb.Width,fb.Height)).ToArray();
            var xs=corners.Select(p=>p.X).Order().ToArray();
            var ys=corners.Select(p=>p.Y).Order().ToArray();
            if (xs[0]<0 || xs[3]>fb.Width || ys[0]<0 || ys[3]>fb.Height)
            { End(false,"The target region does not fit in the framebuffer."); return; }
            minX=Math.Max(minX,xs[1]); maxX=Math.Min(maxX,xs[2]);
            minY=Math.Max(minY,ys[1]); maxY=Math.Min(maxY,ys[2]);
        }
        int margin=area.Scope=="west"?1:8;
        left=(int)Math.Ceiling(minX)+margin; bottom=(int)Math.Ceiling(minY)+margin;
        regionWidth=(int)Math.Floor(maxX)-margin-left;
        regionHeight=(int)Math.Floor(maxY)-margin-bottom;
        if (regionWidth<=0 || regionHeight<=0)
        {
            End(false, "The target columns have no measurable interior in this framebuffer.");
            return;
        }
        framebuffer = GL.GetInteger(GetPName.ReadFramebufferBinding);
        before = ReadDepth();
        // At an altitude of 20,500 a half-float position has a 16-block ULP.
        // Capture the shipping shader's actual output in FP32 for this frame.
        previousDrawBuffers = new DrawBuffersEnum[GL.GetInteger(GetPName.MaxDrawBuffers)];
        for (int i=0;i<previousDrawBuffers.Length;i++)
            previousDrawBuffers[i]=(DrawBuffersEnum)GL.GetInteger((GetPName)((int)GetPName.DrawBuffer0+i));
        GL.GetFramebufferAttachmentParameter(FramebufferTarget.DrawFramebuffer,FramebufferAttachment.ColorAttachment3,
            FramebufferParameterName.FramebufferAttachmentObjectName,out originalPositionTexture);
        int previous=GL.GetInteger(GetPName.RenderbufferBinding);
        positionBuffer=GL.GenRenderbuffer();
        GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer,positionBuffer);
        GL.RenderbufferStorage(RenderbufferTarget.Renderbuffer,RenderbufferStorage.Rgba32f,fb.Width,fb.Height);
        GL.FramebufferRenderbuffer(FramebufferTarget.DrawFramebuffer,FramebufferAttachment.ColorAttachment3,
            RenderbufferTarget.Renderbuffer,positionBuffer);
        GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer,previous);
        var active=(DrawBuffersEnum[])previousDrawBuffers.Clone();
        active[3]=DrawBuffersEnum.ColorAttachment3;
        GL.DrawBuffers(active.Length,active);
        GL.ClearBuffer(ClearBuffer.Color,3,new float[4]);
    }

    private float[] ReadDepth()
    {
        var depth = new float[regionWidth * regionHeight];
        GL.ReadPixels(left, bottom, regionWidth, regionHeight, PixelFormat.DepthComponent, PixelType.Float, depth);
        return depth;
    }

    private string? pendingResult;
    private bool passed;
    private int missingPositions;
    private int lodPixels,nativePixels,unattributed;

    private void RecordWorldPositions(float[] depth)
    {
        var camera = api.World.Player.Entity.CameraPos;
        var rotation = Array.ConvertAll(api.Render.CameraMatrixOriginf, value => (double)value);
        var inverse = Mat4d.Invert(new double[16], rotation);
        var projection=api.Render.CurrentProjectionMatrix;
        var fb=api.Render.FrameBuffers[(int)EnumFrameBuffer.Primary];
        int columns = Math.Min(regionWidth, 32), rows = Math.Min(regionHeight, 64);
        var positions=new float[depth.Length*4];
        int mapHeight=api.World.BlockAccessor.MapSizeY;
        bool NativePixel(int i)
        {
            // Only an unchanged primary depth inside the native terrain footprint
            // can account for a pixel which the LOD shader did not write.
            if (area.Scope!="full" || before![i]!=depth[i] || !(depth[i]>=0 && depth[i]<1)) return false;
            double z=-projection[14]/(2d*depth[i]-1+projection[10]);
            double x=-(2*(left+i%regionWidth+.5)/fb.Width-1+projection[8])*z/projection[0];
            double y=-(2*(bottom+i/regionWidth+.5)/fb.Height-1+projection[9])*z/projection[5];
            double dx=inverse[0]*x+inverse[4]*y+inverse[8]*z+inverse[12];
            double dy=inverse[1]*x+inverse[5]*y+inverse[9]*z+inverse[13];
            double dz=inverse[2]*x+inverse[6]*y+inverse[10]*z+inverse[14];
            if (!(z<0 && dx*dx+dz*dz<=(native+32d)*(native+32d) && camera.Y+dy>=0 && camera.Y+dy<=mapHeight &&
                camera.X+dx>=area.X*32 && camera.X+dx<(area.X+area.Width)*32 &&
                camera.Z+dz>=area.Z*32 && camera.Z+dz<(area.Z+area.Depth)*32)) return false;
            positions[4*i]=(float)x; positions[4*i+1]=(float)y; positions[4*i+2]=(float)z;
            return true;
        }

        var previous = (ReadBufferMode)GL.GetInteger(GetPName.ReadBuffer);
        try
        {
            GL.ReadBuffer(ReadBufferMode.ColorAttachment3);
            GL.ReadPixels(left,bottom,regionWidth,regionHeight,PixelFormat.Rgba,PixelType.Float,positions);
            lodPixels=nativePixels=unattributed=0;
            for (int i=0;i<depth.Length;i++)
            {
                if (positions[i*4+2]<0) lodPixels++;
                else if (NativePixel(i)) nativePixels++;
                else unattributed++;
            }
            using var outputFile = File.CreateText(Path.Combine(output, "rendered-positions.csv"));
            outputFile.WriteLine("world_x,world_y,world_z");
            for (int row=0;row<rows;row++)
            for (int col=0;col<columns;col++)
            {
                int y=(2*row+1)*regionHeight/(2*rows), x=(2*col+1)*regionWidth/(2*columns);
                int i=4*(y*regionWidth+x);
                if (!(positions[i+2]<0)) { missingPositions++; continue; }
                var p=Mat4d.MulWithVec4(inverse,[positions[i],positions[i+1],positions[i+2],1]);
                outputFile.WriteLine(FormattableString.Invariant($"{p[0]+camera.X:F3},{p[1]+camera.Y:F3},{p[2]+camera.Z:F3}"));
            }
            var holes = Enumerable.Range(0, depth.Length).Where(i => !(depth[i] >= 0 && depth[i] < 1)).Take(16).ToArray();
            if (holes.Length > 0)
            {
                var system=api.ModLoader.Systems.First(s=>s.GetType().FullName=="TerraVista.TerraVistaSystem");
                var renderer=Field(Field(system,"horizon"),"renderer");
                var horizonFramebuffer=(int)Field(Field(renderer,"depth"),"framebuffer")!;
                var nearest=new float[holes.Length];
                GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,horizonFramebuffer);
                try
                {
                    var sample=new float[1];
                    for (int i=0;i<holes.Length;i++)
                    {
                        int hole=holes[i];
                        GL.ReadPixels(left+hole%regionWidth,bottom+hole/regionWidth,1,1,PixelFormat.Red,PixelType.Float,sample);
                        nearest[i]=sample[0];
                    }
                }
                finally { GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,framebuffer); }
                using var neighbours = File.CreateText(Path.Combine(output, "depth-hole-neighbours.csv"));
                neighbours.WriteLine("hole_x,hole_y,pixel_x,pixel_y,depth,world_x,world_y,world_z,hole_prepass_depth");
                var pixel = new float[4];
                for (int i=0;i<holes.Length;i++)
                {
                    int hole=holes[i];
                    int hx = hole % regionWidth, hy = hole / regionWidth;
                    for (int y = Math.Max(0,hy-2); y <= Math.Min(hy+2,regionHeight-1); y++)
                    for (int x = Math.Max(0,hx-2); x <= Math.Min(hx+2,regionWidth-1); x++)
                    {
                        GL.ReadPixels(left+x,bottom+y,1,1,PixelFormat.Rgba,PixelType.Float,pixel);
                        var p = Mat4d.MulWithVec4(inverse, [pixel[0], pixel[1], pixel[2], 1]);
                        neighbours.WriteLine(FormattableString.Invariant($"{left+hx},{bottom+hy},{left+x},{bottom+y},{depth[y*regionWidth+x]:R},{p[0]+camera.X:F3},{p[1]+camera.Y:F3},{p[2]+camera.Z:F3},{nearest[i]:R}"));
                    }
                }
            }
        }
        finally
        {
            GL.ReadBuffer(previous);
            if (previousDrawBuffers != null)
            {
                GL.DrawBuffers(previousDrawBuffers.Length, previousDrawBuffers);
                previousDrawBuffers = null;
            }
            if (positionBuffer != 0)
            {
                GL.FramebufferTexture2D(FramebufferTarget.DrawFramebuffer,FramebufferAttachment.ColorAttachment3,
                    TextureTarget.Texture2D,originalPositionTexture,0);
                GL.DeleteRenderbuffer(positionBuffer);
                positionBuffer = 0;
            }
        }
    }

    private void ReadAfter()
    {
        if (before == null) return;
        if (framebuffer != GL.GetInteger(GetPName.ReadFramebufferBinding)) { End(false, "Read framebuffer changed."); return; }
        var after = ReadDepth();
        int clear = before.Count(v => v == 1f), missing = after.Count(v => !(v >= 0f && v < 1f));
        try { RecordWorldPositions(after); }
        catch (Exception ex) { End(false, ex.Message); return; }
        int program = api.Shader.GetProgramByName("terravistahorizon").ProgramId;
        float Fog(string name)
        {
            int location = GL.GetUniformLocation(program, name);
            if (location < 0) return float.NaN;
            GL.GetUniform(program, location, out float value);
            return value;
        }
        float density = Fog("fogDensity"), minimum = Fog("fogMin");
        int layerLocation = GL.GetUniformLocation(program, "fogLayer");
        var layer = new float[] { float.NaN, float.NaN };
        if (layerLocation >= 0) GL.GetUniform(program, layerLocation, layer);
        int shadowQuality=api.Settings.Int["shadowMapQuality"];
        var shadowMap=api.Render.FrameBuffers[(int)EnumFrameBuffer.ShadowmapFar];
        float shadowIntensity=Fog("shadowIntensity"),texelWidth=Fog("shadowMapWidthInv");
        bool shadows=shadowQuality>0 && shadowQuality==startShadowQuality && shadowFrames>0 && shadowMap.DepthTextureId>0 &&
            GL.GetUniformLocation(program,"shadowMapFar")>=0 && shadowIntensity>0 &&
            Math.Abs(shadowIntensity-api.Render.ShaderUniforms.DropShadowIntensity)<0.001f && Math.Abs(texelWidth*shadowMap.Width-1)<0.001f;
        passed = shadows && api.Settings.Int["cloudRenderMode"]==0 && lodPixels>0 && unattributed==0 && missing==0 &&
            missingPositions==0 && density==0 && minimum==0 && layer[0]==0;
        var fb=api.Render.FrameBuffers[(int)EnumFrameBuffer.Primary];
        pendingResult = FormattableString.Invariant($"scope={area.Scope} radius={radius} columns={area.Width*area.Depth} owned_total={owned} x={area.X}..{area.X+area.Width-1} z={area.Z}..{area.Z+area.Depth-1} corners=4/4 altitude={altitude} elapsed_s={timer.Elapsed.TotalSeconds:F1} framebuffer={fb.Width}x{fb.Height} depth_region={left},{bottom},{regionWidth},{regionHeight} clear_before={clear} empty_after={missing} fog_density={density} fog_min={minimum} fog_layer_density={layer[0]}");
        using var process=Process.GetCurrentProcess();
        pendingResult+=FormattableString.Invariant($" native={native} coverage_s={coveredAt:F2} stable_s={timer.Elapsed.TotalSeconds-coveredAt:F2} terrain_mib={terrainBytes>>20} peak_workingset_mib={process.PeakWorkingSet64>>20} native_shadow_quality={shadowQuality} shadow_frames={shadowFrames} shadow_sampler={shadows} clouds={api.Settings.Int["cloudRenderMode"]}");
        pendingResult+=FormattableString.Invariant($" fov={api.Settings.Int["fieldOfView"]} shadow_map_w={shadowMap.Width} shadow_intensity={shadowIntensity:F3} lod_pixels={lodPixels} native_pixels={nativePixels} unattributed_pixels={unattributed} missing_positions={missingPositions}");
        if (area.Scope=="west" || cameraOffsetX>0) pendingResult+=$" target_distance={area.CameraX-(area.X*32+area.Width*16)} native_target=unloaded";
        if (missing>0)
        {
            var pixels=Enumerable.Range(0,after.Length).Where(i=>!(after[i]>=0f && after[i]<1f)).Take(16);
            pendingResult+=" empty_pixels_gl="+string.Join(" ",pixels.Select(i=>$"({left+i%regionWidth},{bottom+i/regionWidth})"));
        }
        sample = false;
        before = null;
    }

    private void Capture()
    {
        if (pendingResult == null) return;
        var platform = ScreenManager.Platform;
        platform.LoadFrameBuffer((EnumFrameBuffer)(-1));
        try { platform.SaveScreenshot(output, Path.Combine(output, "overview.png"), false, true, null); }
        finally { platform.UnloadFrameBuffer((EnumFrameBuffer)(-1)); }
        End(passed, pendingResult);
        pendingResult = null;
    }

    private void End(bool ok, string details)
    {
        string result = (ok ? "PASS " : "FAIL ") + details;
        api.Logger.Notification("TerraVista overview test {0}", result);
        finished = true;
        timings.Write(output);
        timer.Stop();
        sample = false;
        before = null;
        ClientCommand(".terravista overview off");
        api.Settings.Int["cloudRenderMode"] = oldCloud;
        api.Settings.Int["fieldOfView"] = oldFov;
        ((ClientMain)api.World).ShouldRender2DOverlays = oldOverlays;
        void Record() => File.WriteAllText(Path.Combine(output,"result.txt"),result+Environment.NewLine);
        if (automated) ExitAfterSave((ClientMain)api.World,Record);
        else Record();
    }

    internal static void ExitAfterSave(ClientMain game,Action record)
    {
        // The menu flag alone skips the engine's save-and-quit path. Leave
        // outside the render callback, then allow the launcher to close the menu.
        game.EnqueueMainThreadTask(()=>
        {
            game.SendLeave(0);
            game.DestroyGameSession(false,EnumExitMode.SoftExit);
            record();
        },"terravista-test-save-and-quit");
    }
}
