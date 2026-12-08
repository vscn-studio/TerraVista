using System.Collections.Concurrent;
using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;
using Microsoft.Data.Sqlite;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace TerraVista.Tests;

// Observe accepted native captures, including columns created after the route
// starts. CPU draw ownership alone cannot prove that a pixel was rendered.
internal sealed class RetreatFlightChecks : IDisposable
{
    internal readonly record struct Anchor(int X,int Z,double Y,int ColumnX,int ColumnZ,bool New,bool Covered,double OfferedAt);
    internal readonly record struct Summary(int Observed,int New,int Compared,int FarCompared,int Matched,
        int Missing,int Repeated,int CpuMissing,double MaximumDistance);
    private readonly record struct Sample(Anchor Anchor,int X,int Y,double Distance,double Expected,int Tile,int Profile);
    private sealed record Readback(int Buffer,IntPtr Fence,int Frame,double Time,string Phase,Sample[] Samples);
    private readonly record struct Result(int Frame,double Time,string Phase,Sample Sample,float Depth,float Primary,
        bool Missing,bool Repeated,bool Occluded);
    private const int Limit=24,Footprint=9,DepthCount=Limit*Footprint;
    private readonly ICoreClientAPI api;
    private readonly System.Func<double> elapsed;
    private readonly Harmony patch=new("terravista.tests.retreat-flight");
    private static RetreatFlightChecks? current;
    private readonly HashSet<(int X,int Z)> initiallyKnown=[];
    private readonly HashSet<(int X,int Z)> observed=[];
    private readonly ConcurrentQueue<(int X,int Z,Anchor[] Points)> offered=new();
    private readonly ConcurrentDictionary<string,int> eligibility=new();
    private string anchorSelection="not attempted";
    private readonly Dictionary<(int X,int Z),double> firstCpuOwned=[],firstGpuMatched=[],lastSnapshot=[];
    private readonly List<object> stateSnapshots=[];
    private readonly StreamWriter stateLog;
    private readonly RetreatStreamTimeline timeline;
    private readonly Type tileType,posType;
    private readonly List<Anchor> anchors=[];
    private readonly HashSet<(int X,int Z)> captured=[];
    private readonly object captureLock=new();
    private readonly System.Func<object,int> columnX,columnZ,source;
    private readonly System.Func<object,ushort[]> heights;
    private readonly System.Func<object,int[]> materials;
    private readonly System.Func<object,int,int,bool> noCover;
    private readonly List<Result> results=[];
    private readonly Dictionary<(int X,int Z),double> previousMissing=[];
    private readonly Stack<int> free=[];
    private readonly Queue<Readback> pending=[];
    private readonly float[] depths=new float[DepthCount*2];
    private int framebuffer,newColumns,scan;
    private double nextSample;
    private Anchor? focus;

    public RetreatFlightChecks(ICoreClientAPI api,System.Func<double> elapsed)
    {
        this.api=api; this.elapsed=elapsed;
        stateLog=new StreamWriter(new FileStream(Path.Combine(Environment.GetEnvironmentVariable("TERRAVISTA_MOTION_OUTPUT")!,
            "retreat-missing-state.jsonl"),FileMode.Create,FileAccess.Write,FileShare.Read)) {AutoFlush=true};
        timeline=new(elapsed,Environment.GetEnvironmentVariable("TERRAVISTA_MOTION_OUTPUT")!);
        var stream=AccessTools.TypeByName("TerraVista.SurfaceStream")!;
        var column=AccessTools.TypeByName("TerraVista.SurfaceColumn")!;
        var pos=posType=AccessTools.TypeByName("TerraVista.ColumnPos")!;
        tileType=AccessTools.TypeByName("TerraVista.HorizonTile")!;
        columnX=Getter<int>(pos,"X"); columnZ=Getter<int>(pos,"Z"); source=Getter<int>(column,"Source");
        heights=Getter<ushort[]>(column,"heights"); materials=Getter<int[]>(column,"materials");
        var instance=Expression.Parameter(typeof(object));
        var x=Expression.Parameter(typeof(int));
        var z=Expression.Parameter(typeof(int));
        var method=AccessTools.Method(column,"CoverAt");
        var layer=method.GetParameters()[2].ParameterType;
        Expression clear=Expression.Constant(true);
        for(int i=0;i<3;i++)
        {
            var cover=Expression.Call(Expression.Convert(instance,column),method,x,z,Expression.Constant(Enum.ToObject(layer,i),layer));
            clear=Expression.AndAlso(clear,Expression.LessThanOrEqual(Expression.Property(cover,"Height"),Expression.Constant(0f)));
        }
        noCover=Expression.Lambda<System.Func<object,int,int,bool>>(clear,instance,x,z).Compile();
        string root=Path.Combine(GamePaths.DataPath,".TerraVista");
        foreach(string file in Directory.Exists(root)?Directory.GetFiles(root,"surface-v1.sqlite",SearchOption.AllDirectories):[])
        {
            using var db=new SqliteConnection(new SqliteConnectionStringBuilder {DataSource=file,Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString());
            db.Open(); using var q=db.CreateCommand();
            q.CommandText="SELECT x,z FROM surface WHERE source>=2 UNION SELECT x/32+c%32,z/32+c/32 FROM surveycolumn";
            using var rows=q.ExecuteReader();
            while(rows.Read()) initiallyKnown.Add((rows.GetInt32(0),rows.GetInt32(1)));
        }
        current=this;
        patch.Patch(AccessTools.Method(stream,"Offer"),postfix:new HarmonyMethod(typeof(RetreatFlightChecks),nameof(Offered)));
    }

    private static System.Func<object,T> Getter<T>(Type type,string name)
    {
        var obj=Expression.Parameter(typeof(object));
        return Expression.Lambda<System.Func<object,T>>(Expression.Convert(Expression.PropertyOrField(Expression.Convert(obj,type),name),typeof(T)),obj).Compile();
    }

    private static void Offered(object __instance,object __0,object __1,bool __result)
    {
        if(!__result || current is not {} check || check.source(__1)!=3) return;
        int cx=check.columnX(__0),cz=check.columnZ(__0);
        check.timeline.Offered(cx,cz,__1,__instance);
        lock(check.captureLock) if(!check.captured.Add((cx,cz))) return;
        var height=check.heights(__1); var block=check.materials(__1);
        double offeredAt=check.elapsed();
        var points=new List<Anchor>();
        bool fresh=!check.initiallyKnown.Contains((cx,cz));
        for(int z=4;z<32;z+=8)
        for(int x=4;x<32;x+=8)
        {
            int top=height[z*32+x];
            if(top<=0) { check.Count("unknown-height"); continue; }
            bool solid=true,covered=false;
            // A 3x3 opaque plateau is a useful distant sample. Avoid treating
            // transparent surfaces or plant models as solid reference pixels.
            for(int dz=-1;dz<=1 && solid;dz++)
            for(int dx=-1;dx<=1;dx++)
            {
                int i=(z+dz)*32+x+dx,id=block[i];
                var b=id>0 ? check.api.World.GetBlock(id) : null;
                if(height[i]!=top) { check.Count("sloped"); solid=false; break; }
                if(id<0) { check.Count("liquid"); solid=false; break; }
                if(b==null || b.IsMissing || !b.SideOpaque.All ||
                    b.DrawType is not (EnumDrawType.Cube or EnumDrawType.TopSoil) ||
                    b.RenderPass is not (EnumChunkRenderPass.Opaque or EnumChunkRenderPass.TopSoil))
                { check.Count("non-opaque-model:"+(b?.Code?.ToString()??id.ToString())); solid=false; break; }
                covered|=!check.noCover(__1,x+dx,z+dz);
            }
            if(solid)
            {
                // Grass above a known solid ground face does not erase that
                // face. Keep it as a reference; a closer vegetation depth is
                // classified as an occluder by the unchanged pixel oracle.
                check.Count(covered ? "eligible-covered-ground" : "eligible-bare-ground");
                points.Add(new(cx*32+x,cz*32+z,top,cx,cz,fresh,covered,offeredAt));
            }
        }
        if(fresh && points.Count>0 && check.timeline.TrackFresh(cx,cz)) check.timeline.Offered(cx,cz,__1,__instance);
        check.offered.Enqueue((cx,cz,points.ToArray()));
    }
    private void Count(string name)=>eligibility.AddOrUpdate(name,1,(_,n)=>n+1);

    public void Drain()
    {
        while(offered.TryDequeue(out var item))
        {
            if(!observed.Add((item.X,item.Z))) continue;
            if(!initiallyKnown.Contains((item.X,item.Z))) newColumns++;
            anchors.AddRange(item.Points);
        }
    }

    public Anchor? ChooseAnchor(Vec3d camera,float yaw)
    {
        Drain();
        double dx=Math.Sin(yaw),dz=Math.Cos(yaw),best=double.NegativeInfinity;
        Anchor? result=null;
        int fresh=0,ahead=0,lateral=0,below=0;
        foreach(var a in anchors)
        {
            double x=a.X-camera.X,z=a.Z-camera.Z,along=x*dx+z*dz,across=x*dz-z*dx;
            if(!a.New) continue;
            fresh++;
            if(along<16 || along>160) continue;
            ahead++;
            if(Math.Abs(across)>48) continue;
            lateral++;
            if(a.Y>=camera.Y-12) continue;
            below++;
            double score=along-Math.Abs(across)*2;
            if(score>best) { best=score; result=a; }
        }
        focus=result;
        if(result is {} chosen) timeline.TrackFocus(chosen.ColumnX,chosen.ColumnZ);
        anchorSelection=FormattableString.Invariant($"camera={camera.X:F2},{camera.Y:F2},{camera.Z:F2} yaw={yaw:F4} anchors={anchors.Count} new_anchors={fresh} ahead_16_to_160={ahead} lateral_within_48={lateral} below_camera={below} chosen={result}");
        return result;
    }

    public void Capture(int frame,double time,string phase,Vec3d camera,float[] view,float[] projection,
        int primary,int horizonTexture,int width,int height,int native,System.Func<int,int,(int TileStep,int ProfileStep)> detail,object renderer)
    {
        Drain();
        if(pending.Count==0 && (time<nextSample || !phase.StartsWith("retreat-",StringComparison.Ordinal))) return;
        int pack=GL.GetInteger(GetPName.PixelPackBufferBinding),read=GL.GetInteger(GetPName.ReadFramebufferBinding);
        int readBuffer=GL.GetInteger(GetPName.ReadBuffer),alignment=GL.GetInteger(GetPName.PackAlignment);
        int row=GL.GetInteger(GetPName.PackRowLength),skipRows=GL.GetInteger(GetPName.PackSkipRows),skipPixels=GL.GetInteger(GetPName.PackSkipPixels);
        try
        {
            Poll();
            if(time<nextSample || !phase.StartsWith("retreat-",StringComparison.Ordinal)) return;
            nextSample=time+.2;
            if(framebuffer==0)
            {
                framebuffer=GL.GenFramebuffer();
                for(int i=0;i<3;i++)
                {
                    int b=GL.GenBuffer(); GL.BindBuffer(BufferTarget.PixelPackBuffer,b);
                    GL.BufferData(BufferTarget.PixelPackBuffer,depths.Length*sizeof(float),IntPtr.Zero,BufferUsageHint.StreamRead); free.Push(b);
                }
            }
            if(!free.TryPop(out int buffer)) return;
            var samples=new List<Sample>();
            int count=anchors.Count;
            for(int i=-1;i<count && samples.Count<Limit;i++)
            {
                if(i<0 && focus==null) continue;
                var a=i<0 ? focus!.Value : anchors[(scan+i)%count];
                if(i>=0 && focus==a) continue;
                if(!a.New) continue;
                double x=a.X+.5-camera.X,y=a.Y-camera.Y,z=a.Z+.5-camera.Z;
                double distance=Math.Sqrt(x*x+z*z),eye=-(view[2]*x+view[6]*y+view[10]*z+view[14]);
                if(distance<native+64 || distance>4096 || eye<=0 || 3*height*projection[5]/(2*eye)<1) continue;
                double sx=(view[0]*x+view[4]*y+view[8]*z+view[12])/eye*projection[0];
                double sy=(view[1]*x+view[5]*y+view[9]*z+view[13])/eye*projection[5];
                if(Math.Abs(sx)>.85 || Math.Abs(sy)>.85) continue;
                int px=(int)((sx+1)*width/2),py=(int)((sy+1)*height/2);
                var cpu=detail(a.ColumnX,a.ColumnZ);
                if(cpu.TileStep>0) firstCpuOwned.TryAdd((a.ColumnX,a.ColumnZ),time);
                else Snapshot(renderer,a,frame,time,phase);
                samples.Add(new(a,px,py,distance,eye,cpu.TileStep,cpu.ProfileStep));
            }
            scan=count==0 ? 0 : (scan+Limit)%count;
            if(samples.Count==0) { free.Push(buffer); return; }
            GL.PixelStore(PixelStoreParameter.PackAlignment,1); GL.PixelStore(PixelStoreParameter.PackRowLength,0);
            GL.PixelStore(PixelStoreParameter.PackSkipRows,0); GL.PixelStore(PixelStoreParameter.PackSkipPixels,0);
            GL.BindBuffer(BufferTarget.PixelPackBuffer,buffer);
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,framebuffer);
            GL.FramebufferTexture2D(FramebufferTarget.ReadFramebuffer,FramebufferAttachment.ColorAttachment0,TextureTarget.Texture2D,horizonTexture,0);
            GL.ReadBuffer(ReadBufferMode.ColorAttachment0);
            for(int i=0;i<samples.Count;i++) GL.ReadPixels(samples[i].X-1,samples[i].Y-1,3,3,PixelFormat.Red,PixelType.Float,(IntPtr)(i*Footprint*sizeof(float)));
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,primary);
            for(int i=0;i<samples.Count;i++) GL.ReadPixels(samples[i].X-1,samples[i].Y-1,3,3,PixelFormat.DepthComponent,PixelType.Float,(IntPtr)((DepthCount+i*Footprint)*sizeof(float)));
            pending.Enqueue(new(buffer,GL.FenceSync(SyncCondition.SyncGpuCommandsComplete,WaitSyncFlags.None),frame,time,phase,samples.ToArray()));
        }
        finally
        {
            GL.PixelStore(PixelStoreParameter.PackAlignment,alignment); GL.PixelStore(PixelStoreParameter.PackRowLength,row);
            GL.PixelStore(PixelStoreParameter.PackSkipRows,skipRows); GL.PixelStore(PixelStoreParameter.PackSkipPixels,skipPixels);
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,read); GL.ReadBuffer((ReadBufferMode)readBuffer);
            GL.BindBuffer(BufferTarget.PixelPackBuffer,pack);
        }
    }

    private void Poll()
    {
        while(pending.TryPeek(out var batch))
        {
            var status=GL.ClientWaitSync(batch.Fence,ClientWaitSyncFlags.None,0);
            if(status==WaitSyncStatus.TimeoutExpired) return;
            if(status==WaitSyncStatus.WaitFailed) throw new InvalidOperationException("Retreat coverage readback failed.");
            pending.Dequeue(); GL.DeleteSync(batch.Fence); GL.BindBuffer(BufferTarget.PixelPackBuffer,batch.Buffer);
            GL.GetBufferSubData(BufferTarget.PixelPackBuffer,IntPtr.Zero,depths.Length*sizeof(float),depths);
            for(int i=0;i<batch.Samples.Length;i++)
            {
                var sample=batch.Samples[i]; float actual=float.MaxValue,primary=1;
                for(int j=0;j<Footprint;j++)
                {
                    float d=depths[i*Footprint+j],p=depths[DepthCount+i*Footprint+j];
                    if(d>0 && float.IsFinite(d)) actual=Math.Min(actual,d);
                    if(p>=0 && p<primary) primary=p;
                }
                // Allow a small footprint around a surface anchor. A closer
                // hill/tree is an occluder, not evidence that this anchor drew.
                double tolerance=Math.Max(8,sample.Expected*.025);
                bool occluded=actual<sample.Expected-tolerance;
                bool missing=actual>sample.Expected+tolerance || primary>=1;
                if(!missing && !occluded) firstGpuMatched.TryAdd((sample.Anchor.ColumnX,sample.Anchor.ColumnZ),batch.Time);
                var key=(sample.Anchor.X,sample.Anchor.Z);
                bool repeated=missing && previousMissing.TryGetValue(key,out double prior) && batch.Time-prior is >=.1 and <=1.5;
                if(missing) previousMissing[key]=batch.Time; else previousMissing.Remove(key);
                results.Add(new(batch.Frame,batch.Time,batch.Phase,sample,actual,primary,missing,repeated,occluded));
            }
            free.Push(batch.Buffer);
        }
    }

    public Summary Write(string output)
    {
        Drain();
        timeline.Flush();
        int old=GL.GetInteger(GetPName.PixelPackBufferBinding);
        try { Poll(); } finally { GL.BindBuffer(BufferTarget.PixelPackBuffer,old); }
        using var csv=File.CreateText(Path.Combine(output,"retreat-pixels.csv"));
        csv.WriteLine("frame,t_s,phase,column_x,column_z,world_x,world_y,world_z,new_column,covered_ground,offered_t_s,distance_blocks,pixel_x,pixel_y,expected_eye_depth,horizon_depth_3x3,primary_depth_3x3,cpu_tile_step,cpu_profile_step,occluded,missing_candidate,repeated_candidate");
        foreach(var r in results)
        {
            var s=r.Sample; var a=s.Anchor;
            csv.WriteLine(FormattableString.Invariant($"{r.Frame},{r.Time:F5},{r.Phase},{a.ColumnX},{a.ColumnZ},{a.X+.5:F1},{a.Y:F1},{a.Z+.5:F1},{a.New},{a.Covered},{a.OfferedAt:F5},{s.Distance:F2},{s.X},{s.Y},{s.Expected:F3},{r.Depth:R},{r.Primary:R},{s.Tile},{s.Profile},{r.Occluded},{r.Missing},{r.Repeated}"));
        }
        var far=results.Where(r=>r.Sample.Distance>512).ToArray();
        var summary=new Summary(observed.Count,newColumns,results.Count,far.Length,far.Count(r=>!r.Missing&&!r.Occluded),
            results.Count(r=>r.Missing),results.Count(r=>r.Repeated),results.Count(r=>r.Sample.Tile==0),results.Select(r=>r.Sample.Distance).DefaultIfEmpty(0).Max());
        File.WriteAllText(Path.Combine(output,"retreat-pixels.txt"),summary+Environment.NewLine+
            "Accepted Observed native-capture columns, sampled opaque 3x3 surface plateaus, newly absent from the initial cache. " +
            "Asynchronous 3x3 GPU horizon/primary depth; closer occluders excluded from matches. No blocking fences. " +
            "Subpixel plateaus, liquids, authored shapes and off-screen targets excluded; zero samples cannot pass.\n");
        File.WriteAllLines(Path.Combine(output,"retreat-anchor-diagnostics.txt"),new[]{anchorSelection}.Concat(
            eligibility.OrderBy(e=>e.Key).Select(e=>$"{e.Key}={e.Value}")));
        using var candidates=File.CreateText(Path.Combine(output,"retreat-anchor-candidates.csv"));
        candidates.WriteLine("column_x,column_z,world_x,world_y,world_z,new_column,covered_ground,offered_t_s,first_cpu_owned_t_s,first_gpu_matched_t_s");
        foreach(var a in anchors) candidates.WriteLine(FormattableString.Invariant($"{a.ColumnX},{a.ColumnZ},{a.X+.5:F1},{a.Y:F1},{a.Z+.5:F1},{a.New},{a.Covered},{a.OfferedAt:F5},{firstCpuOwned.GetValueOrDefault((a.ColumnX,a.ColumnZ),-1):F5},{firstGpuMatched.GetValueOrDefault((a.ColumnX,a.ColumnZ),-1):F5}"));
        File.WriteAllText(Path.Combine(output,"retreat-missing-state.json"),System.Text.Json.JsonSerializer.Serialize(stateSnapshots,
            new System.Text.Json.JsonSerializerOptions {WriteIndented=true}));
        return summary;
    }

    private static object? Member(object? obj,string name)
    {
        if(obj==null) return null;
        const BindingFlags flags=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance;
        return obj.GetType().GetField(name,flags)?.GetValue(obj) ?? obj.GetType().GetProperty(name,flags)?.GetValue(obj);
    }
    private static bool Contains(object? set,object key)=>set?.GetType().GetMethod("Contains")?.Invoke(set,[key]) is true;
    private static int? Cell(object? value,int index)=>value is Array array && (uint)index<array.Length ? Convert.ToInt32(array.GetValue(index)) : null;
    // HorizonTile is a record with a computed Parent. Its generated ToString
    // recursively prints Parent forever; serialize only these three primitives.
    private static object? TileCoordinates(object? tile)=>tile==null ? null : new {
        X=Convert.ToInt32(Member(tile,"X")),Z=Convert.ToInt32(Member(tile,"Z")),Size=Convert.ToInt32(Member(tile,"Size"))};
    private void RecordState(object value)
    {
        stateSnapshots.Add(value);
        stateLog.WriteLine(System.Text.Json.JsonSerializer.Serialize(value));
    }

    // Only collect on a zero CPU owner, once per column per second, and never
    // enumerate the entire tile set. Seven quadtree ancestors bound this work.
    private void Snapshot(object renderer,Anchor anchor,int frame,double time,string phase)
    {
        var key=(anchor.ColumnX,anchor.ColumnZ);
        if(stateSnapshots.Count>=128 || lastSnapshot.TryGetValue(key,out double last) && time-last<1) return;
        lastSnapshot[key]=time;
        try
        {
            object? view=Member(renderer,"previousView"),owners=Member(renderer,"ownership");
            object? stream=Member(renderer,"stream"),streamView=Member(stream,"View");
            var ready=(IDictionary)Member(renderer,"ready")!;
            var uploaded=(IDictionary)Member(renderer,"uploaded")!;
            var versions=(IDictionary)Member(renderer,"versions")!;
            var samples=(IDictionary)Member(renderer,"samples")!;
            int ox=(int)Member(owners,"X")!>>5,oz=(int)Member(owners,"Z")!>>5,w=(int)Member(owners,"Width")!;
            int dx=anchor.ColumnX-ox,dz=anchor.ColumnZ-oz,h=(int)Member(owners,"Height")!;
            int at=(uint)dx<w && (uint)dz<h ? dz*w+dx : -1;
            object pos=Activator.CreateInstance(posType,anchor.ColumnX,anchor.ColumnZ)!;
            object? survey=view?.GetType().GetMethod("SurveyTile")?.Invoke(view,[pos]);
            object? streamSurvey=streamView?.GetType().GetMethod("SurveyTile")?.Invoke(streamView,[pos]);
            var covering=new List<object>();
            for(int size=32;size<=2048;size*=2)
            {
                int tx=anchor.ColumnX*32&-size,tz=anchor.ColumnZ*32&-size,span=size>>5;
                object tile=Activator.CreateInstance(tileType,tx,tz,size)!;
                int index=(anchor.ColumnZ-(tz>>5))*span+anchor.ColumnX-(tx>>5);
                bool isReady=ready.Contains(tile),isUploaded=uploaded.Contains(tile);
                object? mesh=isUploaded?uploaded[tile]:null;
                covering.Add(new {X=tx,Z=tz,Size=size,Selected=Contains(Member(view,"Selected"),tile),
                    Resident=Contains(Member(view,"Resident"),tile),Refines=view?.GetType().GetMethod("Refines")?.Invoke(view,[tile]),
                    Survey=Equals(survey,tile),StreamSelected=Contains(Member(streamView,"Selected"),tile),
                    Ready=isReady,Uploaded=isUploaded,Mask=isReady ? Cell(ready[tile],index)??2 : -1,
                    Version=versions.Contains(tile)?Cell(versions[tile],index):null,
                    Sample=samples.Contains(tile)?Cell(samples[tile],index):null,
                    MeshSample=Cell(Member(mesh,"SampleSteps"),index),MeshVolume=Member(mesh,"Volume"),
                    WaitingForSpace=Contains(Member(renderer,"waitingForSpace"),tile)});
            }
            RecordState(new {Frame=frame,Time=time,Phase=phase,ColumnX=anchor.ColumnX,ColumnZ=anchor.ColumnZ,
                Offered=anchor.OfferedAt,Age=time-anchor.OfferedAt,FirstCpuOwned=firstCpuOwned.GetValueOrDefault(key,-1),
                FirstGpuMatched=firstGpuMatched.GetValueOrDefault(key,-1),OwnerWanted=Cell(Member(owners,"wanted"),at),
                OwnerStep=Cell(Member(owners,"Steps"),at),OwnerQuality=Cell(Member(owners,"quality"),at),
                OwnerRevision=Cell(Member(owners,"revisions"),at),OwnerFidelity=Cell(Member(owners,"fidelity"),at),
                ViewCenterX=Member(view,"CenterX"),ViewCenterZ=Member(view,"CenterZ"),DetailRadius=Member(view,"DetailRadius"),
                SurveyTile=TileCoordinates(survey),StreamSurveyTile=TileCoordinates(streamSurvey),
                StreamCenterX=Member(streamView,"CenterX"),StreamCenterZ=Member(streamView,"CenterZ"),
                PendingUpload=TileCoordinates(Member(Member(Member(renderer,"pendingUpload"),"Mesh"),"Tile")),
                PendingObserved=timeline.Pending(stream,anchor.ColumnX,anchor.ColumnZ),Covering=covering});
        }
        catch(Exception e) { RecordState(new {Frame=frame,Time=time,ColumnX=anchor.ColumnX,ColumnZ=anchor.ColumnZ,Error=e.ToString()}); }
    }

    public void Dispose()
    {
        patch.UnpatchAll(patch.Id); if(current==this) current=null;
        timeline.Dispose();
        stateLog.Dispose();
        foreach(var job in pending) { GL.DeleteSync(job.Fence); GL.DeleteBuffer(job.Buffer); }
        foreach(int b in free) GL.DeleteBuffer(b);
        if(framebuffer!=0) GL.DeleteFramebuffer(framebuffer);
    }
}
