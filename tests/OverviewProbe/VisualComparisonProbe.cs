using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;

namespace TerraVista.Tests;

// Optional fixed-camera comparison. It also runs without TerraVista, so the
// reference uses only the game's renderer and its normal graphics settings.
public sealed class VisualComparisonProbe : ModSystem
{
    private ICoreClientAPI api=null!;
    private ClientMain game=null!;
    private string output="";
    private readonly Stopwatch watch=new();
    private bool ready,capture,captured,finished;
    private int width,height,frames;
    private float[]? before;
    private double nextTeleport;
    private const double X=2048,Y=384,Z=2848;
    private const float Pitch=0.95f,Yaw=MathF.PI;
    private const BindingFlags Members=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance;

    public override void StartClientSide(ICoreClientAPI client)
    {
        if(Environment.GetEnvironmentVariable("TERRAVISTA_VISUAL_COMPARE") is not {Length:>0} directory) return;
        api=client;game=(ClientMain)client.World;output=directory;
        Register(EnumRenderStage.Before,-.2,"camera",Pose);
        Register(EnumRenderStage.Opaque,.375,"before",Before);
        Register(EnumRenderStage.Opaque,.385,"after",After);
        Register(EnumRenderStage.Done,2.03,"snapshot",Finish);
    }

    private void Register(EnumRenderStage stage,double order,string name,Action action)=>
        api.Event.RegisterRenderer(new DummyRenderer {RenderOrder=order,RenderRange=100000,action=_=>{
            if(finished)return;
            try{action();}catch(Exception e){finished=true;OverviewProbe.ExitAfterSave(game,()=>File.WriteAllText(Path.Combine(output,"result.txt"),"FAIL "+e));}
        }},stage,"terravista-comparison-"+name);

    private void Pose()
    {
        if(api.World.Player?.Entity is not {} player)return;
        if(!ready)
        {
            var dialog=api.Gui.OpenedGuis.FirstOrDefault(d=>d.GetType().Name=="GuiDialogCreateCharacter");
            if(dialog!=null){dialog.GetType().GetMethod("OnConfirm",Members)!.Invoke(dialog,null);return;}
            if(!game.BlocksReceivedAndLoaded)return;
            if(game.IsPaused)api.PauseGame(false);
            game.ShouldRender2DOverlays=false;
            api.SendChatMessage("/gamemode 3");
            api.SendChatMessage("/time set 9");
            api.SendChatMessage("/time speed 0");
            api.SendChatMessage("/weather set clearsky");
            api.SendChatMessage("/weather setprecip -1");
            api.SendChatMessage($"/tp ={X} ={Y} ={Z}");
            api.Settings.Int["fieldOfView"]=70;
            api.Settings.Int["cloudRenderMode"]=0;
            watch.Start();ready=true;
        }
        if(watch.Elapsed.TotalSeconds>=nextTeleport && watch.Elapsed.TotalSeconds<25)
        {
            api.SendChatMessage($"/tp ={X} ={Y} ={Z}");nextTeleport=watch.Elapsed.TotalSeconds+5;
        }
        player.Pos.SetPos(X,Y,Z);player.Pos.Motion.Set(0,0,0);player.Controls.StopAllMovement();
        api.Input.MousePitch=player.Pos.Pitch=MathF.PI+Pitch;
        api.Input.MouseYaw=player.Pos.Yaw=Yaw;
        frames++;
        if(watch.Elapsed.TotalSeconds>=90 && frames>120)capture=true;
    }

    private void Before()
    {
        if(!capture||captured)return;
        var fb=api.Render.FrameBuffers[(int)EnumFrameBuffer.Primary];width=fb.Width;height=fb.Height;
        before=new float[width*height];
        GL.ReadPixels(0,0,width,height,PixelFormat.DepthComponent,PixelType.Float,before);
    }

    private void After()
    {
        if(before==null||captured)return;
        float[] depth=new float[width*height],positions=new float[width*height*4],colors=new float[width*height*4];
        GL.ReadPixels(0,0,width,height,PixelFormat.DepthComponent,PixelType.Float,depth);
        int read=GL.GetInteger(GetPName.ReadBuffer);
        try
        {
            GL.ReadBuffer(ReadBufferMode.ColorAttachment3);
            GL.ReadPixels(0,0,width,height,PixelFormat.Rgba,PixelType.Float,positions);
            GL.ReadBuffer(ReadBufferMode.ColorAttachment0);
            GL.ReadPixels(0,0,width,height,PixelFormat.Rgba,PixelType.Float,colors);
        }
        finally{GL.ReadBuffer((ReadBufferMode)read);}
        Write("depth-before.f32",before);Write("depth-after.f32",depth);Write("positions.f32",positions);Write("opaque-colors.f32",colors);
        int changed=Enumerable.Range(0,depth.Length).Count(i=>depth[i]!=before[i]&&depth[i]>=0&&depth[i]<1);
        var system=api.ModLoader.Systems.FirstOrDefault(s=>s.GetType().FullName=="TerraVista.TerraVistaSystem");
        object? Field(object? o,string name)=>o?.GetType().GetField(name,Members)?.GetValue(o);
        var renderer=Field(Field(system,"horizon"),"renderer");
        var shader=Field(renderer,"shader") as IShaderProgram;
        float Uniform(string name)
        {
            if(shader==null)return -1;
            int location=GL.GetUniformLocation(shader.ProgramId,name);
            if(location<0)return -1;
            GL.GetUniform(shader.ProgramId,location,out float value);return value;
        }
        var shadow=api.Render.FrameBuffers[(int)EnumFrameBuffer.ShadowmapFar];
        var camera=api.World.Player.Entity.CameraPos;
        File.WriteAllText(Path.Combine(output,"comparison.json"),JsonSerializer.Serialize(new {
            Width=width,Height=height,Elapsed=watch.Elapsed.TotalSeconds,Frames=frames,
            Camera=new[]{camera.X,camera.Y,camera.Z},Pitch=api.Input.MousePitch,Yaw=api.Input.MouseYaw,
            Projection=api.Render.CurrentProjectionMatrix,View=api.Render.CameraMatrixOriginf,
            World=api.World.SavegameIdentifier,MapHeight=api.World.BlockAccessor.MapSizeY,
            NativeDistance=api.Settings.Int["viewDistance"],Fov=api.Settings.Int["fieldOfView"],
            Hour=api.World.Calendar.HourOfDay,Daylight=api.World.Calendar.DayLightStrength,
            Shadows=api.Settings.Int["shadowMapQuality"],Ssao=api.Settings.Int["ssaoQuality"],
            SmoothShadows=api.Settings.Bool["smoothShadows"],Clouds=api.Settings.Int["cloudRenderMode"],
            Ambient=new[]{api.Ambient.BlendedAmbientColor[0],api.Ambient.BlendedAmbientColor[1],api.Ambient.BlendedAmbientColor[2]},FogDensity=api.Ambient.BlendedFogDensity,FogMinimum=api.Ambient.BlendedFogMin,
            TerraVista=system!=null,LodChangedPixels=changed,ShadowTexture=shadow.DepthTextureId,ShadowWidth=shadow.Width,
            NativeShadowIntensity=api.Render.ShaderUniforms.DropShadowIntensity,LodShadowIntensity=Uniform("shadowIntensity"),
            LodOutdoorLight=Uniform("outdoorLight"),Shader=shader?.ProgramId??0,
            Mods=api.ModLoader.Mods.Select(m=>m.Info?.ModID+"@"+m.Info?.Version).ToArray()
        },new JsonSerializerOptions{WriteIndented=true}));
        if(system!=null&&changed<1000)throw new InvalidOperationException($"Only {changed} TerraVista pixels were found in the fixed camera.");
        captured=true;
    }

    private void Finish()
    {
        if(!captured)return;
        var platform=ScreenManager.Platform;
        platform.LoadFrameBuffer((EnumFrameBuffer)(-1));
        try{platform.SaveScreenshot(output,Path.Combine(output,"comparison.png"),false,true,null);}
        finally{platform.UnloadFrameBuffer((EnumFrameBuffer)(-1));}
        finished=true;
        OverviewProbe.ExitAfterSave(game,()=>File.WriteAllText(Path.Combine(output,"result.txt"),"PASS fixed-camera capture; metrics require joint surface comparison"));
    }

    private void Write(string name,float[] values)
    {
        using var outputFile=File.Create(Path.Combine(output,name));
        outputFile.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan()));
    }
}
