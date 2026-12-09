using System.Diagnostics;
using System.Reflection;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;

namespace TerraVista.Tests;

// Natural ridge fixture. Time every playable frame, including the teleport and
// initial streaming. The depth readback is made after the timed interval.
public sealed class RotationProbe : ModSystem
{
    private static object? Field(object? obj,string name) => obj?.GetType()
        .GetField(name,BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public)?.GetValue(obj);

    public override void StartClientSide(ICoreClientAPI api)
    {
        if (Environment.GetEnvironmentVariable("TERRAVISTA_ROTATION_TEST") is not {Length:>0} output) return;
        var game=(ClientMain)api.World;
        var system=api.ModLoader.Systems.FirstOrDefault(s=>s.GetType().FullName=="TerraVista.TerraVistaSystem");
        bool ground=Environment.GetEnvironmentVariable("TERRAVISTA_ROTATION_ROUTE")=="ground";
        bool centerView=Environment.GetEnvironmentVariable("TERRAVISTA_ROTATION_CENTER_VIEW")=="1";
        int altitude=int.TryParse(Environment.GetEnvironmentVariable("TERRAVISTA_ROTATION_ALTITUDE"),out int requestedAltitude)
            ? requestedAltitude : centerView ? 1500 : ground ? 252 : 1540;
        float pitchOffset=float.TryParse(Environment.GetEnvironmentVariable("TERRAVISTA_ROTATION_PITCH_DEGREES"),
            System.Globalization.NumberStyles.Float,System.Globalization.CultureInfo.InvariantCulture,out float requestedPitch)
            ? requestedPitch*MathF.PI/180 : centerView ? MathF.PI/4 : ground ? 0.015f : 0.119f;
        int targetX=centerView ? api.World.BlockAccessor.MapSizeX/64+(int)(altitude/32*0.9)-24 : 400;
        int targetZ=centerView ? api.World.BlockAccessor.MapSizeZ/64-16 : 384;
        const int seconds=60;
        var frames=new List<(double End,double Ms,double GcMs)>(100000);
        var coverage=new List<(double Time,int Owned,int World)>(64);
        var clock=new Stopwatch();
        var resize=Stopwatch.StartNew();
        long last=0,allocated=0,pause=0,previousPause=0;
        double next=0;
        int stage=0;
        object? renderer=null;
        api.Event.RegisterRenderer(new DummyRenderer {RenderOrder=-0.1,RenderRange=100000,action=_=>
        {
            if (stage>1 || api.World.Player?.Entity is not {} entity) return;
            if (stage==0)
            {
                if (!game.BlocksReceivedAndLoaded) return;
                if (game.IsPaused) api.PauseGame(false);
                var creation=api.Gui.OpenedGuis.FirstOrDefault(d=>d.GetType().Name=="GuiDialogCreateCharacter");
                if (creation!=null) { creation.GetType().GetMethod("OnConfirm",BindingFlags.Instance|BindingFlags.NonPublic)?.Invoke(creation,null); return; }
                var fb=api.Render.FrameBuffers[(int)EnumFrameBuffer.Primary];
                if (fb?.Width!=1920 || fb.Height!=1080)
                {
                    if (resize.Elapsed.TotalSeconds>=1)
                    {
                        var window=Field(ScreenManager.Platform,"window");
                        var state=window?.GetType().GetProperty("WindowState");
                        if (state?.GetValue(window)?.ToString()=="Minimized") state.SetValue(window,Enum.Parse(state.PropertyType,"Normal"));
                        ScreenManager.Platform.SetWindowSize(1920,1080); resize.Restart();
                    }
                    return;
                }
                renderer=Field(Field(system,"horizon"),"renderer");
                game.ShouldRender2DOverlays=false;
                api.SendChatMessage("/gamemode 3"); api.SendChatMessage("/time set 8"); api.SendChatMessage("/time speed 0");
                api.SendChatMessage("/weather set clearsky"); api.SendChatMessage("/weather setprecip -1");
                int centerX=centerView ? api.World.BlockAccessor.MapSizeX/2 : 13568;
                int centerZ=centerView ? api.World.BlockAccessor.MapSizeZ/2 : 23600;
                api.SendChatMessage($"/tp ={centerX} ={altitude} ={centerZ}");
                clock.Start(); allocated=GC.GetTotalAllocatedBytes(); pause=GC.GetTotalPauseDuration().Ticks;
                previousPause=pause;
                stage=1;
            }
            long now=Stopwatch.GetTimestamp();
            double t=clock.Elapsed.TotalSeconds;
            long gc=GC.GetTotalPauseDuration().Ticks;
            if (last!=0) frames.Add((t,Stopwatch.GetElapsedTime(last,now).TotalMilliseconds,(gc-previousPause)/10000d));
            previousPause=gc;
            last=now;
            // One full turn in sixty seconds, ending facing the known ridge.
            api.Input.MouseYaw=entity.Pos.Yaw=MathF.PI+(float)(Math.Tau*Math.Min(t,seconds)/seconds);
            api.Input.MousePitch=entity.Pos.Pitch=MathF.PI+pitchOffset;
            if (t>=next)
            {
                next=Math.Floor(t)+1;
                int owned=0,world=0;
                if (Field(renderer,"ownership") is {} map && map.GetType().GetProperty("Steps")?.GetValue(map) is byte[] mask)
                {
                    int N(string key)=>(int)map.GetType().GetProperty(key)!.GetValue(map)!;
                    int ox=N("X")/32,oz=N("Z")/32,w=N("Width"),h=N("Height");
                    world=mask.Length-mask.AsSpan().Count((byte)0);
                    for(int z=targetZ;z<targetZ+32;z++) for(int x=targetX;x<targetX+48;x++)
                        if ((uint)(z-oz)<h && (uint)(x-ox)<w && mask[(z-oz)*w+x-ox]!=0) owned++;
                }
                coverage.Add((t,owned,world));
            }
            if (t>=seconds) { allocated=GC.GetTotalAllocatedBytes()-allocated; pause=gc-pause; stage=2; }
        }},EnumRenderStage.Before,"rotation-loading");
        api.Event.RegisterRenderer(new DummyRenderer {RenderOrder=2.02,RenderRange=100000,action=_=>
        {
            if (stage!=2) return;
            stage=3;
            int pixels=0;
            if (Field(Field(renderer,"depth"),"framebuffer") is int fbo && fbo>0)
            {
                int old=GL.GetInteger(GetPName.ReadFramebufferBinding);
                var d=new float[1920*1080];
                GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,fbo);
                try { GL.ReadPixels(0,0,1920,1080,PixelFormat.Red,PixelType.Float,d); }
                finally { GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,old); }
                pixels=d.Count(v=>v>=10000 && v<32768);
            }
            using (var f=File.CreateText(Path.Combine(output,"frames.csv")))
            {
                f.WriteLine("end_seconds,frame_ms,gc_ms");
                foreach (var row in frames) f.WriteLine(FormattableString.Invariant($"{row.End:F5},{row.Ms:F4},{row.GcMs:F4}"));
            }
            using (var f=File.CreateText(Path.Combine(output,"coverage.csv")))
            {
                f.WriteLine("seconds,target_columns_of_1536,world_columns");
                foreach (var row in coverage) f.WriteLine(FormattableString.Invariant($"{row.Time:F3},{row.Owned},{row.World}"));
            }
            File.WriteAllLines(Path.Combine(output,"blocks.tsv"),api.World.Blocks.Select(b=>
                string.Join('\t',b.Id,b.Code,!b.IsMissing,b.BlockMaterial,b.DrawType,b.SideOpaque.All)));
            var client=Field(system,"horizon");
            File.WriteAllText(Path.Combine(output,"bench.txt"),$"camera={api.World.Player.Entity.CameraPos} pitchDegrees={pitchOffset*180/Math.PI:F1} depthPixels10000={pixels} allocatedGiB={allocated/(double)(1L<<30):F2} GCms={pause/10000d:F0} backgroundColumns={Field(client,"extended")}\n{renderer?.GetType().GetMethod("Statistics")?.Invoke(renderer,null)}");
            if (Field(renderer,"ownership") is {} ownership && ownership.GetType().GetProperty("Steps")!.GetValue(ownership) is byte[] mask)
                File.WriteAllBytes(Path.Combine(output,"ownership.bin"),mask);
            var platform=ScreenManager.Platform;
            platform.LoadFrameBuffer((EnumFrameBuffer)(-1));
            try { platform.SaveScreenshot(output,Path.Combine(output,"surface.png"),false,true,null); }
            finally { platform.UnloadFrameBuffer((EnumFrameBuffer)(-1)); }
            game.EnqueueMainThreadTask(()=>{ game.SendLeave(0); game.DestroyGameSession(false,EnumExitMode.SoftExit);
                File.WriteAllText(Path.Combine(output,"result.txt"),"complete"); },"rotation-test-exit");
        }},EnumRenderStage.Done,"rotation-depth");
    }
}
