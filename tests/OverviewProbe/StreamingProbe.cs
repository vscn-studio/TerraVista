using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;

namespace TerraVista.Tests;

// Enabled only for an isolated offline save with the indicated output folder.
public sealed class StreamingProbe : ModSystem
{
    private readonly Stopwatch clock=new();
    private string output="";
    private ICoreClientAPI api=null!;
    private ClientMain game=null!;
    private int stage,x,z,ground,high;
    private float yaw,pitch=MathF.PI;
    private double since,nextReport;
    private (int X,int Z) first,second,preloaded;
    private HashSet<(int X,int Z)> beforeTurn=[];
    private int samples,holes,overheadColumns;

    public override void StartClientSide(ICoreClientAPI client)
    {
        if (Environment.GetEnvironmentVariable("TERRAVISTA_STREAM_TEST") is not {Length:>0} dir) return;
        api=client; output=dir; game=(ClientMain)api.World;
        api.Event.RegisterRenderer(new DummyRenderer {RenderOrder=-0.1,RenderRange=100000,action=_=>
        {
            if (stage<12 && api.World.Player?.Entity!=null)
            {
                var creation=api.Gui.OpenedGuis.FirstOrDefault(d=>d.GetType().Name=="GuiDialogCreateCharacter");
                if (creation!=null) creation.GetType().GetMethod("OnConfirm",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(creation,null);
                else if (game.IsPaused && game.BlocksReceivedAndLoaded) api.PauseGame(false);
            }
            if (stage>0 && stage<12 && api.World.Player?.Entity is {} e)
            {
                api.Input.MouseYaw=e.Pos.Yaw=yaw;
                api.Input.MousePitch=e.Pos.Pitch=pitch;
            }
        }},EnumRenderStage.Before,"stream-test-pose");
        api.Event.RegisterRenderer(new DummyRenderer {RenderOrder=0.385,RenderRange=100000,action=_=>
        {
            if (stage!=11 || samples>=5 || clock.Elapsed.TotalSeconds-since<1) return;
            var fb=api.Render.FrameBuffers[(int)EnumFrameBuffer.Primary];
            var pixels=new float[32*32];
            GL.ReadPixels(fb.Width/2-16,fb.Height/2-16,32,32,PixelFormat.DepthComponent,PixelType.Float,pixels);
            holes+=pixels.Count(d=>!(d>=0 && d<1)); samples++;
        }},EnumRenderStage.Opaque,"stream-test-depth");
        api.Event.RegisterGameTickListener(_=>
        {
            try { Tick(); } catch (Exception e) { End(false,e.ToString()); }
        },250);
    }

    private static object? Field(object? o,string name)=>o?.GetType().GetField(name,
        BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public)?.GetValue(o);
    private void Log(string text)=>File.AppendAllText(Path.Combine(output,"stream.txt"),$"{clock.Elapsed.TotalSeconds:F1}s {text}\n");
    private void Next(string text) { Log(text); since=clock.Elapsed.TotalSeconds; stage++; }
    private void Teleport(int px,int y,int pz)=>api.SendChatMessage($"/tp ={px} ={y} ={pz}");
    private void Distance(int blocks)=>api.ChatCommands.ExecuteUnparsed($".terravista distance {blocks}",
        new TextCommandCallingArgs { Caller=new Caller { Player=api.World.Player,CallerPrivileges=["*"] } },
        result=>Log(result.StatusMessage));
    private void PressV()
    {
        game.OnKeyDown(new KeyEvent{KeyCode=(int)GlKeys.V});
        game.OnKeyUp(new KeyEvent{KeyCode=(int)GlKeys.V});
    }
    private GuiDialog Dialog()=>api.Gui.OpenedGuis.Single(d=>d.ToggleKeyCombinationCode=="terravista-settings");
    private void Press(GuiElement element,GlKeys key)
    {
        element.OnFocusGained();
        element.OnKeyDown(api,new KeyEvent {KeyCode=(int)key});
    }
    private void End(bool ok,string details)
    {
        if (stage==12) return;
        stage=12;
        OverviewProbe.ExitAfterSave(game,()=>File.WriteAllText(Path.Combine(output,"result.txt"),(ok?"PASS ":"FAIL ")+details));
    }
    private void Tick()
    {
        if (stage==12 || api.World.Player?.Entity is not {} player) return;
        if (stage==0)
        {
            if (!game.BlocksReceivedAndLoaded || game.IsPaused) return;
            api.PauseGame(false);
            x=(api.World.BlockAccessor.MapSizeX/2+8192 & -32)+16;
            z=(api.World.BlockAccessor.MapSizeZ/2+8192 & -32)+16;
            high=api.World.BlockAccessor.MapSizeY+2304;
            api.SendChatMessage("/gamemode 3");
            Teleport(x,220,z);
            clock.Start(); Next($"cold target {x},{z}");
            return;
        }
        var cam=player.CameraPos;
        if (clock.Elapsed.TotalSeconds-since>240) throw new TimeoutException($"stage {stage} at {cam}");
        var system=api.ModLoader.Systems.First(s=>s.GetType().FullName=="TerraVista.TerraVistaSystem");
        var horizon=Field(system,"horizon");
        var renderer=Field(horizon,"renderer");
        var view=Field(renderer,"previousView");
        if (view==null) return;
        if (clock.Elapsed.TotalSeconds>nextReport)
        {
            nextReport=clock.Elapsed.TotalSeconds+15;
            Log($"stage {stage} cam {cam} "+horizon?.GetType().GetMethod("Statistics")?.Invoke(horizon,null));
        }
        int expectedX=stage==9?x+1536:x;
        if (Math.Abs(cam.X-expectedX)>1 || Math.Abs(cam.Z-z)>1)
        {
            if ((int)(clock.Elapsed.TotalSeconds-since)%6==5) Teleport(expectedX,stage>=7?high:ground>0?ground:220,z);
            return;
        }
        var vg=api.Render.CameraMatrixOriginf;
        switch (stage)
        {
            case 1:
                var map=api.World.BlockAccessor.GetMapChunk(x>>5,z>>5);
                if (map?.WorldGenTerrainHeightMap is not {Length:1024} heights) return;
                ground=Math.Max((int)heights[16*32+16],api.World.SeaLevel)+7;
                Teleport(x,ground,z);
                PressV(); Next("V dispatched through client input");
                break;
            case 2:
                var c=Dialog().SingleComposer;
                if (c.GetSlider("distance").GetValue()!=511 || c.GetSlider("preload").GetValue()!=127 || c.GetSwitch("assist").On)
                    throw new InvalidDataException("initial dialog values");
                Press(c.GetSlider("distance"),GlKeys.Right);
                Press(c.GetSlider("preload"),GlKeys.Right);
                Press(c.GetSwitch("assist"),GlKeys.Enter);
                Press(c.GetButton("apply"),GlKeys.Enter);
                using (var config=JsonDocument.Parse(File.ReadAllText(Path.Combine(GamePaths.ModConfig,"terravista.json"))))
                    if (config.RootElement.GetProperty("HorizonDistanceBlocks").GetInt32()!=512 ||
                        config.RootElement.GetProperty("PreloadDistanceBlocks").GetInt32()!=128 ||
                        !config.RootElement.GetProperty("UseServerAssistance").GetBoolean()) throw new Exception("settings did not persist");
                PressV();
                var reopened=Dialog().SingleComposer;
                if (!reopened.GetSwitch("assist").On || reopened.GetSlider("preload").GetValue()!=128 ||
                    reopened.GetSlider("distance").GetValue()!=512) throw new Exception("reopened values");
                Next("V reopened with saved radius 512, preload 128 and assistance on");
                break;
            case 3:
                PressV();
                if (api.Gui.OpenedGuis.Any(d=>d.ToggleKeyCombinationCode=="terravista-settings")) throw new Exception("V did not close");
                Next("starting stationary heading");
                break;
            case 4:
            case 5:
                var owned=Covered(renderer!);
                var target=owned.Where(p=>!beforeTurn.Contains(p)).FirstOrDefault(p=>
                {
                    int dx=p.X*32+16-x,dz=p.Z*32+16-z;
                    double dot=-vg[2]*dx-vg[10]*dz;
                    return dot>=288 && dot<=480 && Math.Abs(dx*vg[10]-dz*vg[2])<110 && Remote(p);
                });
                if (target==default) return;
                if (stage==4)
                {
                    first=target; beforeTurn=owned; yaw+=MathF.PI;
                    Next($"forward beyond native {first}, turning 180 degrees in place");
                }
                else { second=target; Next($"newly covered after turn {second}"); }
                break;
            case 6:
                // Check actual persisted columns beyond the drawn radius.
                var files=Directory.GetFiles(Path.Combine(GamePaths.DataPath,".TerraVista"),"surface-v1.sqlite",SearchOption.AllDirectories);
                if (files.Length!=1) return;
                using (var db=new SqliteConnection($"Data Source={files[0]};Mode=ReadOnly;Pooling=False"))
                {
                    db.Open(); using var q=db.CreateCommand();
                    q.CommandText="SELECT x,z FROM surface WHERE source>=2 AND ((x-$x)*(x-$x)+(z-$z)*(z-$z)) BETWEEN 307 AND 400";
                    q.Parameters.AddWithValue("$x",x>>5); q.Parameters.AddWithValue("$z",z>>5);
                    using var rows=q.ExecuteReader();
                    while (rows.Read())
                    {
                        var p=(X:rows.GetInt32(0),Z:rows.GetInt32(1));
                        int dx=p.X*32+16-x,dz=p.Z*32+16-z;
                        if (-vg[2]*dx-vg[10]*dz<0.5*Math.Sqrt(dx*dx+dz*dz) || !Remote(p)) continue;
                        preloaded=p; break;
                    }
                }
                if (preloaded==default) return;
                pitch=MathF.PI+MathF.PI/4; Teleport(x,high,z);
                Next($"persisted preload {preloaded} beyond radius; ascending");
                break;
            case 7:
                if (Math.Abs(cam.Y-high)>4 || Field(view,"focusDistance") is not double d || d<400 || vg[6]<0.5) return;
                pitch=MathF.PI+1.5706f;
                Distance(256);
                Next($"oblique camera ground focus {d:F0} blocks");
                break;
            case 8:
                if (Field(view,"focusDistance") is not double nadir || nadir>1 || vg[6]<0.99 || Field(renderer,"Distance") is not 256) return;
                var center=Covered(renderer!);
                overheadColumns=0;
                for (int dz=-8;dz<=8;dz++)
                for (int dx=-8;dx<=8;dx++)
                {
                    int nx=Math.Max(0,Math.Abs(dx)*32-16),nz=Math.Max(0,Math.Abs(dz)*32-16);
                    if (nx*nx+nz*nz>256*256) continue;
                    if (!center.Contains(((x>>5)+dx,(z>>5)+dz))) return;
                    overheadColumns++;
                }
                PressV(); var cfg=Dialog().SingleComposer;
                Press(cfg.GetSwitch("assist"),GlKeys.Enter); Press(cfg.GetButton("apply"),GlKeys.Enter);
                Distance(512);
                Teleport(x+1536,high,z);
                Next($"vertical view covers all {overheadColumns} columns; assistance off, leaving area");
                break;
            case 9:
                if (Field(view,"CenterX") is not int away || away!=expectedX || Covered(renderer!).Contains(first)) return;
                Teleport(x,high,z); Next("old area outside GPU selection, returning with assistance off");
                break;
            case 10:
                var back=Covered(renderer!);
                if (!back.Contains(first) || !back.Contains(second) || !Remote(first) || !Remote(second)) return;
                Next("both previously remote columns regained draw ownership from cache");
                break;
            case 11:
                if (samples<5) return;
                End(holes==0,$"native={Field(renderer,"Native")} radius=512 preload=128 first={first} turned={second} ahead={preloaded} high={high} complete_disk={overheadColumns} empty_depth={holes}/{samples*1024}");
                break;
        }
    }

    private bool Remote((int X,int Z) p)
    {
        var b=api.World.BlockAccessor;
        for (int y=0;y<b.MapSizeY/32;y++)
            if (b.GetChunk(p.X,y,p.Z) is IClientChunk {LoadedFromServer:true}) return false;
        return true;
    }
    private static HashSet<(int X,int Z)> Covered(object renderer)
    {
        var map=Field(renderer,"ownership")!;
        object Value(string name)=>map.GetType().GetProperty(name)!.GetValue(map)!;
        var result=new HashSet<(int,int)>();
        var steps=(byte[])Value("Steps"); int w=(int)Value("Width"),x=(int)Value("X")>>5,z=(int)Value("Z")>>5;
        for (int i=0;i<steps.Length;i++) if (steps[i]!=0) result.Add((x+i%w,z+i/w));
        return result;
    }
}
