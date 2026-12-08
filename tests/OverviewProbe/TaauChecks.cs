using System.Reflection;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;

namespace TerraVista.Tests;

// Runs after timed movement: exercises the real dialog callbacks and renderer.
internal sealed class TaauChecks
{
    private const BindingFlags Members=BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public;
    private static object? Field(object o,string key)=>o.GetType().GetField(key,Members)!.GetValue(o);
    private int step;
    private GuiDialog dialog=null!;
    private object renderer=null!;
    public bool Step(ICoreClientAPI api,ClientMain game,string output)
    {
        void Check(bool value,string message) { if(!value) throw new Exception(message); }
        void Apply()=>dialog.GetType().GetMethod("Apply",Members)!.Invoke(dialog,null);
        switch(step++)
        {
            case 0:
                var system=api.ModLoader.Systems.Single(s=>s.GetType().FullName=="TerraVista.TerraVistaSystem");
                renderer=Field(Field(system,"horizon")!,"renderer")!;
                CheckVisibilityAdapter(Field(renderer,"nativeSections")!,output);
                var primary=api.Render.FrameBuffers[(int)EnumFrameBuffer.Primary];
                OcclusionChecks.Run(renderer,primary.Width,primary.Height,output);
                var view=api.Render.CameraMatrixOriginf;
                var inverse=new float[16];
                Vintagestory.API.MathTools.Mat4f.Invert(inverse,view);
                foreach(var point in new[]{new[]{0f,0f,-100f,1f},new[]{45f,-30f,-2000f,1f}})
                {
                    float[] Transform(float[] matrix,float[] p)=>Enumerable.Range(0,4)
                        .Select(row=>Enumerable.Range(0,4).Sum(col=>matrix[col*4+row]*p[col])).ToArray();
                    var roundtrip=Transform(view,Transform(inverse,point));
                    Check(roundtrip.Zip(point,(a,b)=>Math.Abs(a-b)).Max()<0.001f,"Translated origin-view position did not round-trip");
                }
                Check(Field(renderer,"taau") is {} active && (bool)Field(active,"valid")!,"No active accumulated TAAU history");
                Check(GL.GetError()==ErrorCode.NoError,"OpenGL error before TAAU dialog check");
                dialog=(GuiDialog)Field(system,"settingsDialog")!;
                game.ShouldRender2DOverlays=true;
                dialog.TryOpen();
                Check(dialog.SingleComposer.GetSwitch("taau").On,"TAAU switch did not start enabled");
                return false;
            case 1: return false;
            case 2:
                var platform=ScreenManager.Platform;
                platform.LoadFrameBuffer((EnumFrameBuffer)(-1));
                try { platform.SaveScreenshot(output,Path.Combine(output,"taau-settings.png"),false,true,null); }
                finally { platform.UnloadFrameBuffer((EnumFrameBuffer)(-1)); }
                dialog.SingleComposer.GetSwitch("taau").OnMouseDownOnElement(api,new MouseEvent(0,0));
                Apply();
                return false;
            case 3: return false;
            case 4:
                Check(Field(renderer,"taau")==null && !(bool)Field(renderer,"taauEnabled")!,"TAAU off did not release buffers");
                dialog.TryOpen();
                Check(!dialog.SingleComposer.GetSwitch("taau").On,"Dialog did not retain TAAU off");
                Check(File.ReadAllText(Path.Combine(output,"ModConfig","terravista.json")).Contains("\"TaauEnabled\": false"),"TAAU off not saved");
                dialog.SingleComposer.GetSwitch("taau").OnMouseDownOnElement(api,new MouseEvent(0,0));
                Apply();
                return false;
            case 5: return false;
            case 6:
                Check(Field(renderer,"taau") is {} activeAgain && (bool)Field(activeAgain,"valid")!,"TAAU did not resume after Apply");
                Check(GL.GetError()==ErrorCode.NoError,"OpenGL error after TAAU toggle");
                File.WriteAllText(Path.Combine(output,"taau-check.txt"),"PASS active history, default switch, Apply off/buffer disposal, persisted off, Apply on/history restart, GL state, settings screenshot");
                game.ShouldRender2DOverlays=false;
                break;
        }
        return true;
    }

    private static void CheckVisibilityAdapter(object native,string output)
    {
        var type=typeof(ModelDataPoolLocation);
        var index=type.GetField("VisibleBufIndex",BindingFlags.Static|BindingFlags.Public|BindingFlags.NonPublic)!;
        var read=(Func<ModelDataPoolLocation,bool>)native.GetType().GetField("ReadCullVisible",BindingFlags.Static|BindingFlags.NonPublic)!.GetValue(null)!;
        var part=(ModelDataPoolLocation)Activator.CreateInstance(type)!;
        var property=type.GetProperty("CullVisible")!;
        var bits=property.GetValue(part)??Activator.CreateInstance(property.PropertyType)!;
        var item=bits.GetType().GetProperty("Item")!;
        item.SetValue(bits,true,[0]); item.SetValue(bits,false,[1]); property.SetValue(part,bits);
        int before=(int)index.GetValue(null)!;
        try
        {
            index.SetValue(null,0); bool first=read(part);
            index.SetValue(null,1); bool second=read(part);
            if(!first || second) throw new Exception("Native visibility adapter captured a stale buffer index");
            File.WriteAllText(Path.Combine(output,"native-visibility-check.txt"),"PASS rotated native visibility buffer: index 0 true, index 1 false.");
        }
        finally { index.SetValue(null,before); }
    }
}
