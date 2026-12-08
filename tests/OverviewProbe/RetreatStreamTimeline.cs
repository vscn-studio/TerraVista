using System.Collections;
using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;

namespace TerraVista.Tests;

// Targeted diagnostics only: no cache reads, blocking stream locks, or file I/O
// on either the renderer or mesher. A timer drains primitive events once a second.
internal sealed class RetreatStreamTimeline : IDisposable
{
    private readonly Func<double> elapsed;
    private readonly Harmony patch=new("terravista.tests.retreat-stream-timeline");
    private static RetreatStreamTimeline? current;
    private readonly ConcurrentDictionary<(int X,int Z),byte> targets=new();
    private volatile (int X,int Z)[] targetList=[(456,392),(457,392),(458,392),(459,392)];
    private readonly ConcurrentQueue<object> events=new();
    private readonly Dictionary<(int X,int Z),(double Time,int Step,bool Measured,int Floor)> finest=[];
    private readonly object targetGate=new(),logGate=new();
    private readonly StreamWriter log;
    private readonly Timer timer;
    private readonly Func<object,int> x,z,tileX,tileZ,tileSize,source,voxelStep,voxelFloor,triangles;
    private readonly Func<object,bool> measured;
    private readonly Func<object,byte[]?> coverage,samples;
    private readonly Func<object,int[]?> revisions;
    private readonly Func<object,object?> volume,far,streamGate,streamPending,streamOrder,meshTile;
    private readonly Func<object,object,bool> refines;
    private readonly Func<object,long> pendingBytes;
    private readonly Func<object,bool> farMeasured;
    private readonly Type posType;
    private int freshTargets;
    private bool disposed;

    public RetreatStreamTimeline(Func<double> elapsed,string output)
    {
        this.elapsed=elapsed;
        posType=AccessTools.TypeByName("TerraVista.ColumnPos")!;
        var tile=AccessTools.TypeByName("TerraVista.HorizonTile")!;
        var column=AccessTools.TypeByName("TerraVista.SurfaceColumn")!;
        var voxels=AccessTools.TypeByName("TerraVista.SurveyVoxels")!;
        var mesh=AccessTools.TypeByName("TerraVista.TileGeometry")!;
        var stream=AccessTools.TypeByName("TerraVista.SurfaceStream")!;
        x=Getter<int>(posType,"X"); z=Getter<int>(posType,"Z");
        tileX=Getter<int>(tile,"X"); tileZ=Getter<int>(tile,"Z"); tileSize=Getter<int>(tile,"Size");
        source=Getter<int>(column,"Source"); volume=Getter<object?>(column,"Volume"); far=Getter<object?>(column,"FarVoxels");
        farMeasured=Getter<bool>(AccessTools.TypeByName("TerraVista.FarSurface")!,"AllProfilesMeasured");
        voxelStep=Getter<int>(voxels,"Step"); voxelFloor=Getter<int>(voxels,"Floor"); measured=Getter<bool>(voxels,"MeasuredHeights");
        coverage=Getter<byte[]?>(mesh,"ColumnCoverage"); samples=Getter<byte[]?>(mesh,"SampleSteps"); triangles=Getter<int>(mesh,"SurfaceTriangles");
        revisions=Getter<int[]?>(mesh,"Revisions"); meshTile=Getter<object?>(mesh,"Tile");
        var view=AccessTools.TypeByName("TerraVista.HorizonView")!;
        var viewArg=Expression.Parameter(typeof(object)); var tileArg=Expression.Parameter(typeof(object));
        refines=Expression.Lambda<Func<object,object,bool>>(Expression.Call(Expression.Convert(viewArg,view),
            AccessTools.Method(view,"Refines"),Expression.Convert(tileArg,tile)),viewArg,tileArg).Compile();
        streamGate=Getter<object?>(stream,"gate"); streamPending=Getter<object?>(stream,"pending");
        streamOrder=Getter<object?>(stream,"order"); pendingBytes=Getter<long>(stream,"pendingBytes");
        for(int cx=456;cx<=459;cx++) targets.TryAdd((cx,392),0);
        log=new StreamWriter(new FileStream(Path.Combine(output,"retreat-stream-timeline.jsonl"),FileMode.Create,FileAccess.Write,FileShare.Read));
        current=this;
        var store=AccessTools.TypeByName("TerraVista.SurfaceStore")!;
        patch.Patch(AccessTools.Method(store,"Put"),prefix:new HarmonyMethod(typeof(RetreatStreamTimeline),nameof(PutStarting)),
            postfix:new HarmonyMethod(typeof(RetreatStreamTimeline),nameof(PutFinished)));
        patch.Patch(AccessTools.Method(AccessTools.TypeByName("TerraVista.SurveyMesher")!,"Build"),
            prefix:new HarmonyMethod(typeof(RetreatStreamTimeline),nameof(BuildStarting)),
            postfix:new HarmonyMethod(typeof(RetreatStreamTimeline),nameof(BuildFinished)));
        patch.Patch(AccessTools.Method(AccessTools.TypeByName("TerraVista.SurveyCache")!,"ReadFinest"),
            postfix:new HarmonyMethod(typeof(RetreatStreamTimeline),nameof(ReadFinest)));
        patch.Patch(AccessTools.Method(AccessTools.TypeByName("TerraVista.HorizonOwnership")!,"CanPublish"),
            prefix:new HarmonyMethod(typeof(RetreatStreamTimeline),nameof(PublishStarting)),
            postfix:new HarmonyMethod(typeof(RetreatStreamTimeline),nameof(PublishFinished)));
        timer=new Timer(_=>Flush(),null,1000,1000);
    }

    private static Func<object,T> Getter<T>(Type type,string name)
    {
        var o=Expression.Parameter(typeof(object));
        return Expression.Lambda<Func<object,T>>(Expression.Convert(Expression.PropertyOrField(Expression.Convert(o,type),name),typeof(T)),o).Compile();
    }
    private object ColumnState(object column)
    {
        var rays=far(column);
        return new {Source=source(column),Volume=volume(column)!=null,FarMeasured=rays!=null && farMeasured(rays)};
    }
    public bool TrackFresh(int cx,int cz)
    {
        lock(targetGate)
        {
            if(freshTargets>=4 || !targets.TryAdd((cx,cz),0)) return false;
            freshTargets++;
            targetList=[..targetList,(cx,cz)];
        }
        events.Enqueue(new {Event="track-first-fresh",Time=elapsed(),ColumnX=cx,ColumnZ=cz});
        return true;
    }
    public void TrackFocus(int cx,int cz)
    {
        lock(targetGate)
        {
            if(!targets.TryAdd((cx,cz),0)) return;
            targetList=[..targetList,(cx,cz)];
        }
        events.Enqueue(new {Event="track-focus",Time=elapsed(),ColumnX=cx,ColumnZ=cz});
    }
    public void Offered(int cx,int cz,object column,object stream)
    {
        if(!targets.ContainsKey((cx,cz))) return;
        events.Enqueue(new {Event="offer-accepted",Time=elapsed(),ColumnX=cx,ColumnZ=cz,Column=ColumnState(column),Pending=Pending(stream,cx,cz)});
    }

    public object Pending(object? stream,int cx,int cz)
    {
        if(stream==null) return new {Available=false};
        object gate=streamGate(stream)!;
        if(!Monitor.TryEnter(gate,0)) return new {Available=true,LockAcquired=false};
        try
        {
            var pending=(IDictionary)streamPending(stream)!;
            object pos=Activator.CreateInstance(posType,cx,cz)!;
            var queue=(ICollection)streamOrder(stream)!;
            int rank=-1,index=0;
            foreach(object item in queue)
            {
                if(x(item)==cx && z(item)==cz) { rank=index; break; }
                index++;
            }
            var value=pending.Contains(pos)?pending[pos]:null;
            return new {Available=true,LockAcquired=true,Count=pending.Count,Bytes=pendingBytes(stream),OrderCount=queue.Count,
                TargetRank=rank,TargetPresent=value!=null,Target=value==null?null:ColumnState(value)};
        }
        finally { Monitor.Exit(gate); }
    }

    private static void PutStarting(object __0,object __1,bool __3,out double __state)
    {
        __state=-1;
        if(current is not {} t) return;
        int cx=t.x(__0),cz=t.z(__0);
        if(!t.targets.ContainsKey((cx,cz))) return;
        __state=t.elapsed();
        t.events.Enqueue(new {Event="put-start",Time=__state,ColumnX=cx,ColumnZ=cz,Archive=__3,Column=t.ColumnState(__1)});
    }
    private static void PutFinished(object __0,object __1,bool __3,bool __result,double __state)
    {
        if(__state<0 || current is not {} t) return;
        double now=t.elapsed();
        t.events.Enqueue(new {Event="put-finish",Time=now,Started=__state,DurationMs=(now-__state)*1000,
            ColumnX=t.x(__0),ColumnZ=t.z(__0),Archive=__3,Result=__result,Column=t.ColumnState(__1)});
    }
    private static void BuildStarting(object __1,out double __state)
    {
        __state=-1;
        if(current is not {} t) return;
        int tx=t.tileX(__1),tz=t.tileZ(__1),size=t.tileSize(__1);
        foreach(var p in t.targetList)
            if(p.X*32>=tx && p.X*32<tx+size && p.Z*32>=tz && p.Z*32<tz+size)
            {
                __state=t.elapsed();
                t.events.Enqueue(new {Event="build-start",Time=__state,X=tx,Z=tz,Size=size});
                break;
            }
    }
    private static void BuildFinished(object __1,object __result,double __state)
    {
        if(__state<0 || current is not {} t) return;
        double now=t.elapsed();
        int tx=t.tileX(__1),tz=t.tileZ(__1),size=t.tileSize(__1),span=size>>5;
        byte[]? mask=t.coverage(__result),steps=t.samples(__result);
        var cells=new List<object>();
        foreach(var p in t.targetList)
        {
            int dx=p.X-(tx>>5),dz=p.Z-(tz>>5),i=dz*span+dx;
            if((uint)dx>=span || (uint)dz>=span) continue;
            cells.Add(new {ColumnX=p.X,ColumnZ=p.Z,Mask=mask==null?2:mask[i],Step=steps==null?-1:steps[i]});
        }
        t.events.Enqueue(new {Event="build-finish",Time=now,Started=__state,DurationMs=(now-__state)*1000,
            X=tx,Z=tz,Size=size,Triangles=t.triangles(__result),Cells=cells,Mask=Copy(mask),Steps=Copy(steps),
            Versions=Copy(t.revisions(__result))});
    }
    private bool Watches(object tile)
    {
        int tx=tileX(tile),tz=tileZ(tile),size=tileSize(tile);
        foreach(var p in targetList)
            if(p.X*32>=tx && p.X*32<tx+size && p.Z*32>=tz && p.Z*32<tz+size) return true;
        return false;
    }
    private static int[]? Copy(byte[]? values)=>values is {Length:<=64} ? Array.ConvertAll(values,b=>(int)b) : null;
    private static int[]? Copy(int[]? values)=>values is {Length:<=64} ? (int[])values.Clone() : null;
    private static void PublishStarting(object __1,out double __state)
    {
        __state=-1;
        if(current is {} t && t.Watches(t.meshTile(__1)!)) __state=t.elapsed();
    }
    private static void PublishFinished(object __0,object __1,byte[]? __2,int[]? __3,byte[]? __4,bool __result,double __state)
    {
        if(__state<0 || current is not {} t) return;
        object tile=t.meshTile(__1)!;
        t.events.Enqueue(new {Event="can-publish",Time=t.elapsed(),Started=__state,X=t.tileX(tile),Z=t.tileZ(tile),Size=t.tileSize(tile),
            Refines=t.refines(__0,tile),Result=__result,OldMask=Copy(__2),NewMask=Copy(t.coverage(__1)),
            OldSteps=Copy(__4),NewSteps=Copy(t.samples(__1)),OldVersions=Copy(__3),NewVersions=Copy(t.revisions(__1)),
            Triangles=t.triangles(__1)});
    }
    private static void ReadFinest(object __0,object? __result)
    {
        if(current is not {} t) return;
        int cx=t.x(__0),cz=t.z(__0);
        // Deliberately limit this frequent hook to the four reproduced columns.
        if(cz!=392 || cx<456 || cx>459) return;
        double now=t.elapsed();
        int step=__result==null?0:t.voxelStep(__result),floor=__result==null?-1:t.voxelFloor(__result);
        bool measured=__result!=null && t.measured(__result);
        var key=(cx,cz);
        if(t.finest.TryGetValue(key,out var old) && now-old.Time<.5 && old.Step==step && old.Floor==floor && old.Measured==measured) return;
        t.finest[key]=(now,step,measured,floor);
        t.events.Enqueue(new {Event="read-finest",Time=now,ColumnX=cx,ColumnZ=cz,Found=__result!=null,Step=step,Measured=measured,Floor=floor});
    }
    public void Flush()
    {
        lock(logGate)
        {
            if(disposed) return;
            while(events.TryDequeue(out var item)) log.WriteLine(System.Text.Json.JsonSerializer.Serialize(item));
            log.Flush();
        }
    }
    public void Dispose()
    {
        current=null;
        patch.UnpatchAll(patch.Id);
        timer.Dispose();
        lock(logGate)
        {
            Flush();
            disposed=true;
            log.Dispose();
        }
    }
}
