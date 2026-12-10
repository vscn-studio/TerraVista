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
    private readonly Func<double> elapsed;
    private readonly List<(IRenderer Renderer,EnumRenderStage Stage)> hooks=[];
    private readonly Queue<(int A,int B,string Phase,string Pass,double Cpu,int Frame)> pending=[];
    private readonly List<(string Phase,string Pass,double Cpu,double Gpu,int Frame)> rows=[];
    private int frame,a,b;
    private long begin;
    private string sampledPhase="";
    private readonly Harmony profiler=new("terravista.tests.render-costs");
    private static RenderCosts? current;
    private readonly int depthArgument=-1;
    private readonly List<(string Phase,string Method,double Ms,int Thread,int Frame,double End)> slowWork=[];
    private readonly Dictionary<System.Reflection.MethodBase,WorkStats> workStats=[];
    private readonly System.Reflection.FieldInfo? captureAccess,batchBudget;
    private readonly System.Reflection.PropertyInfo? captureStage,captureStageMs,batchReserved;
    private readonly List<(string Phase,int Frame,int Records,long Reserved,long Budget)> reserveFailures=[];
    private long reserveCalls,reserveFailed,reservedPeak,budgetSeen;
    private int largestReservation;
    private readonly long requestedBudget;
    private readonly NativeHandoffSamples? handoff;
    private sealed record DrawSample(int A,int B,long Start,string Phase,string Pass,int Frame);
    private readonly record struct WorkStart(long Timestamp,long AllocatedBytes);
    private sealed class WorkStats(string method)
    {
        public readonly string Method=method;
        public long Calls,TotalBytes,MaxBytes;
        public double TotalMs,MaxMs;
    }
    public RenderCosts(ICoreClientAPI api,string directory,Func<string> phase,Func<double> elapsed)
    {
        this.api=api; this.directory=directory; this.phase=phase; this.elapsed=elapsed;
        Hook(EnumRenderStage.Before,-.2,()=>{ frame++; Poll(); });
        Hook(EnumRenderStage.ShadowFar,.379,()=>Begin("shadow-far"));
        Hook(EnumRenderStage.ShadowFar,.381,()=>End("shadow-far"));
        Hook(EnumRenderStage.ShadowNear,.379,()=>Begin("shadow-near"));
        Hook(EnumRenderStage.ShadowNear,.381,()=>End("shadow-near"));
        Hook(EnumRenderStage.Opaque,.379,()=>Begin("opaque"));
        Hook(EnumRenderStage.Opaque,.381,()=>End("opaque"));
        Hook(EnumRenderStage.OIT,.379,()=>Begin("transparent"));
        Hook(EnumRenderStage.OIT,.381,()=>End("transparent"));
        var batch=AccessTools.TypeByName("TerraVista.HorizonBatch");
        if(batch!=null)
        {
            current=this;
            if(int.TryParse(Environment.GetEnvironmentVariable("TERRAVISTA_TEST_GEOMETRY_MIB"),out int mib) && mib is >=1 and <=512)
            {
                requestedBudget=(long)mib<<20;
                profiler.Patch(AccessTools.Method(batch,"GeometryBudget"),postfix:new HarmonyMethod(typeof(RenderCosts),nameof(CapGeometryBudget)));
                handoff=new NativeHandoffSamples(api,directory);
                Hook(EnumRenderStage.Opaque,.375,()=>{ if(phase()!="joining") handoff.Before(elapsed(),phase()); });
                Hook(EnumRenderStage.Opaque,.385,handoff.After);
            }
            batchBudget=AccessTools.Field(batch,"budget"); batchReserved=AccessTools.Property(batch,"ReservedBytes");
            profiler.Patch(AccessTools.Method(batch,"Reserve"),postfix:new HarmonyMethod(typeof(RenderCosts),nameof(ReserveFinished)));
            var draw=AccessTools.Method(batch,"Draw");
            depthArgument=Array.FindIndex(draw.GetParameters(),p=>p.Name=="horizonDepth");
            profiler.Patch(draw,
                prefix:new HarmonyMethod(typeof(RenderCosts),nameof(BeginDraw)),
                postfix:new HarmonyMethod(typeof(RenderCosts),nameof(EndDraw)));
        }
        var client=AccessTools.TypeByName("TerraVista.HorizonClient");
        if(client!=null)
        {
            captureAccess=AccessTools.Field(client,"captureAccess");
            if(captureAccess!=null)
            {
                captureStage=AccessTools.Property(captureAccess.FieldType,"LastSlowStage");
                captureStageMs=AccessTools.Property(captureAccess.FieldType,"LastSlowMilliseconds");
            }
        }
        foreach(var (typeName,methodName) in new[]{("HorizonRenderer","PrepareTiles"),("HorizonRenderer","RebuildSelection"),
            ("HorizonCoverage","Upload"),("HorizonBatch","Reserve"),("HorizonBatch","SetSelection"),
            ("HorizonBatch+Page","Upload"),("HorizonMaterials","Prepare"),("VoxelModels","ResolveNext"),
            ("HorizonTextureCache","Prepare"),("HorizonSwatches","Prepare"),("HorizonSwatches","Collect"),
            ("HorizonSwatches","PollFence"),("HorizonSwatches","IssueReadback"),
            ("HorizonSwatches","ReadBuffer"),("HorizonSwatches","Accumulate"),
            ("HorizonSwatches","CaptureReadbackState"),("HorizonSwatches","ConfigureReadback"),
            ("HorizonSwatches","RestoreReadbackState"),("HorizonSwatches","EnsureTransferBuffer"),
            ("HorizonSwatches","AttachSource"),("HorizonSwatches","CreateReadFramebuffer"),
            ("HorizonClient","Capture")})
        {
            var type=AccessTools.TypeByName("TerraVista."+typeName);
            var method=type==null?null:AccessTools.Method(type,methodName);
            if(method!=null)
            {
                workStats[method]=new($"{typeName}.{methodName}");
                profiler.Patch(method,prefix:new HarmonyMethod(typeof(RenderCosts),nameof(BeginWork)),
                    postfix:new HarmonyMethod(typeof(RenderCosts),nameof(EndWork)));
            }
        }
    }
    private static void CapGeometryBudget(ref long __result)=>__result=Math.Min(__result,current!.requestedBudget);
    private static void BeginWork(out WorkStart __state)=>__state=new(Stopwatch.GetTimestamp(),GC.GetAllocatedBytesForCurrentThread());
    private static void EndWork(object __instance,WorkStart __state,System.Reflection.MethodBase __originalMethod)
    {
        if(current is not {} p || !p.workStats.TryGetValue(__originalMethod,out var stats)) return;
        double ms=Stopwatch.GetElapsedTime(__state.Timestamp).TotalMilliseconds;
        long bytes=Math.Max(0,GC.GetAllocatedBytesForCurrentThread()-__state.AllocatedBytes);
        stats.Calls++;
        stats.TotalBytes+=bytes;
        stats.MaxBytes=Math.Max(stats.MaxBytes,bytes);
        stats.TotalMs+=ms;
        stats.MaxMs=Math.Max(stats.MaxMs,ms);
        if(ms<=2) return;
        string method=stats.Method;
        double end=p.elapsed();
        int thread=Environment.CurrentManagedThreadId;
        p.slowWork.Add((p.phase(),method,ms,thread,p.frame,end));
        if(method=="HorizonClient.Capture" && p.captureAccess?.GetValue(__instance) is {} access &&
            p.captureStage?.GetValue(access) is string stage && stage.Length>0 && p.captureStageMs?.GetValue(access) is double stageMs)
            // The stage summary belongs to this enclosing capture's frame/end.
            p.slowWork.Add((p.phase(),method+"/"+stage,stageMs,thread,p.frame,end));
    }
    private static void ReserveFinished(object __instance,int __0,object? __result)
    {
        if(current is not {} p) return;
        p.reserveCalls++; p.largestReservation=Math.Max(p.largestReservation,__0);
        long reserved=(long)(p.batchReserved?.GetValue(__instance)??0L),budget=(long)(p.batchBudget?.GetValue(__instance)??0L);
        p.reservedPeak=Math.Max(p.reservedPeak,reserved); p.budgetSeen=budget;
        if(__result==null)
        {
            p.reserveFailed++;
            p.reserveFailures.Add((p.phase(),p.frame,__0,reserved,budget));
        }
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
        handoff?.Dispose();
        Poll();
        using var csv=File.CreateText(Path.Combine(directory,"render-costs.csv"));
        csv.WriteLine("phase,pass,cpu_submit_ms,gpu_interval_ms,frame");
        foreach(var r in rows) csv.WriteLine(FormattableString.Invariant($"{r.Phase},{r.Pass},{r.Cpu:F4},{r.Gpu:F4},{r.Frame}"));
        using var work=File.CreateText(Path.Combine(directory,"slow-render-work.csv"));
        work.WriteLine("phase,method,ms,thread,frame,end_s");
        foreach(var r in slowWork) work.WriteLine(FormattableString.Invariant($"{r.Phase},{r.Method},{r.Ms:F4},{r.Thread},{r.Frame},{r.End:F5}"));
        using var allocations=File.CreateText(Path.Combine(directory,"render-work-allocations.csv"));
        allocations.WriteLine("method,calls,total_allocated_bytes,average_bytes_per_call,max_allocated_bytes,total_ms,max_ms");
        foreach(var r in workStats.Values.OrderByDescending(s=>s.TotalBytes))
            allocations.WriteLine(FormattableString.Invariant($"{r.Method},{r.Calls},{r.TotalBytes},{(r.Calls==0?0:(double)r.TotalBytes/r.Calls):F1},{r.MaxBytes},{r.TotalMs:F3},{r.MaxMs:F3}"));
        File.WriteAllText(Path.Combine(directory,"gpu-reservations.txt"),FormattableString.Invariant($"calls={reserveCalls} failed={reserveFailed} reserved_peak_bytes={reservedPeak} budget_bytes={budgetSeen} largest_request_records={largestReservation}\n"));
        using var reservations=File.CreateText(Path.Combine(directory,"gpu-reservation-failures.csv"));
        reservations.WriteLine("phase,frame,requested_records,reserved_bytes,budget_bytes");
        foreach(var r in reserveFailures) reservations.WriteLine(FormattableString.Invariant($"{r.Phase},{r.Frame},{r.Records},{r.Reserved},{r.Budget}"));
        while(pending.TryDequeue(out var q)) { GL.DeleteQuery(q.A); GL.DeleteQuery(q.B); }
        if(a!=0) { GL.DeleteQuery(a); GL.DeleteQuery(b); a=b=0; }
    }
}
