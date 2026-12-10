using System.Diagnostics;
using System.Reflection;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;

namespace TerraVista.Tests;

// Run with native view distance 32 in an isolated profile. Read the native OIT
// reveal buffer immediately before and after each cloud renderer's own draw.
public sealed class CloudCoverageProbe : ModSystem
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private ICoreClientAPI api = null!;
    private ClientMain game = null!;
    private string output = "";
    private readonly Stopwatch phase = new();
    private int step = -1;
    private bool finished, next;
    private double x, y, z;
    private double sampleAfter;
    private float cloudY;
    private byte[]? before;
    private object? renderer;
    private static object? Field(object? obj,string name) => obj?.GetType().GetField(name,Members)?.GetValue(obj);
    private int Mode => step < 3 ? 2 : 1;
    private bool Extended => step % 3 == 1;

    public override void StartClientSide(ICoreClientAPI client)
    {
        if (Environment.GetEnvironmentVariable("TERRAVISTA_CLOUD_TEST") is not {Length:>0} path) return;
        api=client; game=(ClientMain)api.World; output=path;
        Register(EnumRenderStage.Before,-0.21,Pose);
        foreach (var (mode,order) in new[] {(2,0.35),(1,0.31)})
        {
            Register(EnumRenderStage.OIT,order-0.002,()=>{ if(Mode==mode && Ready()) before=ReadReveal(); });
            Register(EnumRenderStage.OIT,order+0.002,()=>{ if(Mode==mode && before!=null) Measure(); });
        }
    }

    private void Register(EnumRenderStage stage,double order,Action run)
    {
        api.Event.RegisterRenderer(new DummyRenderer { RenderOrder=order,RenderRange=100000,action=_=>{
            if (finished) return;
            try { run(); } catch (Exception e) { Finish("FAIL "+e); }
        }},stage,"terravista-cloud-coverage");
    }

    private void Pose()
    {
        if (api.World.Player?.Entity is not {} player) return;
        if (step<0)
        {
            var dialog=api.Gui.OpenedGuis.FirstOrDefault(d=>d.GetType().Name=="GuiDialogCreateCharacter");
            if(dialog!=null) { dialog.GetType().GetMethod("OnConfirm",Members)!.Invoke(dialog,null); return; }
            if(!game.BlocksReceivedAndLoaded) return;
            if(game.IsPaused) api.PauseGame(false);
            var system=api.ModLoader.Systems.Single(s=>s.GetType().FullName=="TerraVista.TerraVistaSystem");
            renderer=Field(Field(system,"horizon"),"renderer");
            if (renderer==null) return;
            var weather=api.ModLoader.Systems.Single(s=>s.GetType().Name=="WeatherSystemClient");
            cloudY=(float)weather.GetType().GetProperty("CloudLevelRel")!.GetValue(weather)!*api.World.BlockAccessor.MapSizeY;
            x=player.Pos.X; z=player.Pos.Z; y=cloudY+1900;
            api.SendChatMessage("/gamemode 3");
            api.SendChatMessage("/weather set overcast");
            api.SendChatMessage(FormattableString.Invariant($"/tp ={x:F0} ={y:F0} ={z:F0}"));
            api.Settings.Int["fieldOfView"]=70;
            File.WriteAllText(Path.Combine(output,"clouds.csv"),"mode,extended,grid_width_blocks,all_pixels,far_pixels,far_pixels_tested,cloud_reach,camera_y\n");
            next=true;
        }
        if (next)
        {
            next=false;
            if (++step==6) { Finish("PASS extended cloud coverage and native range restored in simple and volumetric modes"); return; }
            api.Settings.Int["cloudRenderMode"]=Mode;
            renderer!.GetType().GetMethod("SetDistantCloudsWeather",Members)!.Invoke(renderer,new object[]{Extended});
            phase.Restart();
            sampleAfter=step==0 ? 6 : 2;
        }
        player.Pos.SetPos(x,y,z); player.Pos.Motion.Set(0,0,0); player.Controls.StopAllMovement();
        api.Input.MousePitch=player.Pos.Pitch=MathF.PI+1.5706f;
        api.Input.MouseYaw=player.Pos.Yaw=MathF.PI;
        if (phase.Elapsed.TotalSeconds>35) throw new TimeoutException($"Cloud mode {Mode}, extended={Extended} never reached the expected coverage.");
    }

    private bool Ready() => step>=0 && !next && phase.Elapsed.TotalSeconds>=sampleAfter;

    private byte[] ReadReveal()
    {
        var fb=api.Render.FrameBuffers[(int)EnumFrameBuffer.Primary];
        int read=GL.GetInteger(GetPName.ReadFramebufferBinding);
        GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,GL.GetInteger(GetPName.DrawFramebufferBinding));
        int buffer=GL.GetInteger(GetPName.ReadBuffer);
        try
        {
            GL.ReadBuffer(ReadBufferMode.ColorAttachment1);
            // A central scanline spans both sides of the weather grid.
            var pixels=new byte[fb.Width+3];
            GL.ReadPixels(0,fb.Height/2,fb.Width,1,PixelFormat.Red,PixelType.UnsignedByte,pixels);
            return pixels;
        }
        finally
        {
            GL.ReadBuffer((ReadBufferMode)buffer);
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,read);
        }
    }

    private void Measure()
    {
        var after=ReadReveal();
        var fb=api.Render.FrameBuffers[(int)EnumFrameBuffer.Primary];
        var shader=api.Shader.GetProgramByName(Mode==2?"clouds":"cloudvolumetric");
        string widthUniform=Mode==2 ? "cloudsLength" : "cloudMapWidth";
        GL.GetUniform(shader.ProgramId,GL.GetUniformLocation(shader.ProgramId,widthUniform),out float width);
        if(Mode==1) width*=50;
        float[] planes=new float[3];
        int location=GL.GetUniformLocation(shader.ProgramId,"terraCloudPlanes");
        if(location<0) throw new InvalidDataException("Native cloud shader did not receive the terrain depth extension.");
        GL.GetUniform(shader.ProgramId,location,planes);
        int nativeWidth=Math.Clamp(8*api.World.Player.WorldData.DesiredViewDistance/50,20,200)*50;
        int all=0,far=0,tested=0;
        float scale=api.Render.CurrentProjectionMatrix[0];
        for(int i=0;i<fb.Width;i++)
        {
            bool changed=before![i]-after[i]>1;
            if(changed) all++;
            // Yaw is axis-aligned. This horizontal scanline points along the grid's X
            // axis. The volume shader can bend the ray; simple clouds use a straight ray.
            double angle=Math.Atan(Math.Abs((2.0*(i+.5)/fb.Width-1)/scale))-(Mode==1 ? .10 : .005);
            double minRange=(api.World.Player.Entity.CameraPos.Y-cloudY-550)*Math.Tan(Math.Max(0,angle));
            if(minRange<=nativeWidth*.5+100) continue;
            tested++;
            if(changed) far++;
        }
        before=null;
        bool widthOk=Extended ? width>nativeWidth && width<=Math.Max(nativeWidth,3200) : Math.Abs(width-nativeWidth)<1;
        bool ok=widthOk && tested>10 && (Extended ? far>=8 && planes[2]>0 : far==0 && planes[2]==0);
        sampleAfter=phase.Elapsed.TotalSeconds+.5;
        if(!ok && phase.Elapsed.TotalSeconds<34) return;
        string row=FormattableString.Invariant($"{Mode},{Extended},{width},{all},{far},{tested},{planes[2]},{api.World.Player.Entity.CameraPos.Y}\n");
        File.AppendAllText(Path.Combine(output,"clouds.csv"),row);
        if(!ok) throw new InvalidDataException("Unmet cloud coverage check "+row.Trim());
        next=true;
    }

    private void Finish(string message)
    {
        finished=true;
        OverviewProbe.ExitAfterSave(game,()=>File.WriteAllText(Path.Combine(output,"result.txt"),message));
    }
}
