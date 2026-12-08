using System.Diagnostics;
using HarmonyLib;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;

namespace TerraVista.Tests;

// Timestamp queries never wait for the GPU. Sampling every eighth frame and
// checking availability later bounds profiler overhead and avoids glFinish.
internal sealed class RenderCosts : IDisposable
{
    private readonly ICoreClientAPI api;
    private readonly string directory;
    private readonly Func<string> phase;
    private readonly List<(IRenderer Renderer,EnumRenderStage Stage)> hooks=[];
    private readonly Queue<(int A,int B,string Phase,string Pass,double Cpu,int Frame)> pending=[];
    private readonly List<(string Phase,string Pass,double Cpu,double Gpu,int Frame)> rows=[];
    private int frame,a,b;
    private long begin;
    private string sampledPhase="";
    private readonly Harmony profiler=new("terravista.tests.render-costs");
    private static RenderCosts? current;
    private readonly int depthArgument=-1;
    private readonly List<(string Phase,string Method,double Ms,int Thread)> slowWork=[];
    private sealed record DrawSample(int A,int B,long Start,string Phase,string Pass,int Frame);
    public RenderCosts(ICoreClientAPI api,string directory,Func<string> phase)
    {
        this.api=api; this.directory=directory; this.phase=phase;
        Hook(EnumRenderStage.Before,-.2,()=>{ frame++; Poll(); });
        Hook(EnumRenderStage.Opaque,.379,()=>Begin("opaque"));
        Hook(EnumRenderStage.Opaque,.381,()=>End("opaque"));
        Hook(EnumRenderStage.OIT,.379,()=>Begin("transparent"));
        Hook(EnumRenderStage.OIT,.381,()=>End("transparent"));
        var batch=AccessTools.TypeByName("TerraVista.HorizonBatch");
        if(batch!=null)
        {
            current=this;
            var draw=AccessTools.Method(batch,"Draw");
            depthArgument=Array.FindIndex(draw.GetParameters(),p=>p.Name=="horizonDepth");
            profiler.Patch(draw,
                prefix:new HarmonyMethod(typeof(RenderCosts),nameof(BeginDraw)),
                postfix:new HarmonyMethod(typeof(RenderCosts),nameof(EndDraw)));
        }
        foreach(var (typeName,methodName) in new[]{("HorizonRenderer","PrepareTiles"),("HorizonRenderer","RebuildSelection"),
            ("HorizonCoverage","Upload"),("HorizonBatch","Reserve"),("HorizonBatch","SetSelection"),
            ("HorizonBatch+Page","Upload"),("HorizonMaterials","Prepare"),("VoxelModels","ResolveNext"),
            ("HorizonClient","Capture")})
        {
            var type=AccessTools.TypeByName("TerraVista."+typeName);
            var method=type==null?null:AccessTools.Method(type,methodName);
            if(method!=null) profiler.Patch(method,prefix:new HarmonyMethod(typeof(RenderCosts),nameof(BeginWork)),
                postfix:new HarmonyMethod(typeof(RenderCosts),nameof(EndWork)));
        }
    }
    private static void BeginWork(out long __state)=>__state=Stopwatch.GetTimestamp();
    private static void EndWork(long __state,System.Reflection.MethodBase __originalMethod)
    {
        double ms=Stopwatch.GetElapsedTime(__state).TotalMilliseconds;
        if(ms>2 && current is {} p) p.slowWork.Add((p.phase(),__originalMethod.DeclaringType!.Name+"."+__originalMethod.Name,ms,Environment.CurrentManagedThreadId));
    }
    private static void BeginDraw(bool cull,bool transparent,object[] __args,out DrawSample? __state)
    {
        __state=null;
        if(current is not {} p || p.frame%8!=0 || p.pending.Count>=32) return;
        int a=GL.GenQuery(),b=GL.GenQuery();
        GL.QueryCounter(a,QueryCounterTarget.Timestamp);
        bool color=p.depthArgument>=0 ? (int)__args[p.depthArgument]>0 : !cull;
        __state=new(a,b,Stopwatch.GetTimestamp(),p.phase(),transparent?"draw-transparent":color?"draw-color":"draw-depth",p.frame);
    }
    private static void EndDraw(DrawSample? __state)
    {
        if(__state is not {} q || current is not {} p) return;
        double cpu=Stopwatch.GetElapsedTime(q.Start).TotalMilliseconds;
        GL.QueryCounter(q.B,QueryCounterTarget.Timestamp);
        p.pending.Enqueue((q.A,q.B,q.Phase,q.Pass,cpu,q.Frame));
    }
    private void Hook(EnumRenderStage stage,double order,Action action)
    {
        var hook=new DummyRenderer {RenderOrder=order,RenderRange=100000,action=_=>action()};
        api.Event.RegisterRenderer(hook,stage,"terravista-cost-"+stage+order);
        hooks.Add((hook,stage));
    }
    private void Begin(string pass)
    {
        if(frame%8!=0 || pending.Count>=32) return;
        a=GL.GenQuery(); b=GL.GenQuery(); sampledPhase=phase();
        GL.QueryCounter(a,QueryCounterTarget.Timestamp);
        begin=Stopwatch.GetTimestamp();
    }
    private void End(string pass)
    {
        if(a==0) return;
        double cpu=Stopwatch.GetElapsedTime(begin).TotalMilliseconds;
        GL.QueryCounter(b,QueryCounterTarget.Timestamp);
        pending.Enqueue((a,b,sampledPhase,pass,cpu,frame)); a=b=0;
    }
    private void Poll()
    {
        while(pending.TryPeek(out var q))
        {
            GL.GetQueryObject(q.B,GetQueryObjectParam.QueryResultAvailable,out int available);
            if(available==0) break;
            GL.GetQueryObject(q.A,GetQueryObjectParam.QueryResult,out long start);
            GL.GetQueryObject(q.B,GetQueryObjectParam.QueryResult,out long end);
            rows.Add((q.Phase,q.Pass,q.Cpu,(end-start)/1e6,q.Frame));
            GL.DeleteQuery(q.A); GL.DeleteQuery(q.B); pending.Dequeue();
        }
    }
    public void Dispose()
    {
        profiler.UnpatchAll(profiler.Id); current=null;
        foreach(var hook in hooks) api.Event.UnregisterRenderer(hook.Renderer,hook.Stage);
        Poll();
        using var csv=File.CreateText(Path.Combine(directory,"render-costs.csv"));
        csv.WriteLine("phase,pass,cpu_submit_ms,gpu_interval_ms,frame");
        foreach(var r in rows) csv.WriteLine(FormattableString.Invariant($"{r.Phase},{r.Pass},{r.Cpu:F4},{r.Gpu:F4},{r.Frame}"));
        using var work=File.CreateText(Path.Combine(directory,"slow-render-work.csv"));
        work.WriteLine("phase,method,ms,thread");
        foreach(var r in slowWork) work.WriteLine(FormattableString.Invariant($"{r.Phase},{r.Method},{r.Ms:F4},{r.Thread}"));
        while(pending.TryDequeue(out var q)) { GL.DeleteQuery(q.A); GL.DeleteQuery(q.B); }
        if(a!=0) { GL.DeleteQuery(a); GL.DeleteQuery(b); a=b=0; }
    }
}
