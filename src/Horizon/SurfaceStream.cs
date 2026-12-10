using System.Collections.Concurrent;
using System.Diagnostics;
using Vintagestory.API.Client;
using Vintagestory.API.Common;

namespace TerraVista;

internal readonly record struct ViewRequest(int X, int Z, int Radius, int Native, int Heading, bool Assist, int ServerLimit,
    float FineModelDistance,int Altitude,bool Overview,int Pitch,int HeightAboveGround,int Preload,float FarModelDistance,int ProjectionScale,bool SurveyAssistance,int CameraHeight,bool FullWorldLoad,
    int ViewportWidth=0,int ViewportHeight=0);

internal readonly record struct SurveyMeshQuality(double Scale,int MinY,int MaxY,bool Exact,bool ModelDetail,bool MixedModelDetail=false,
    bool HadExactColumns=false);

internal static class HorizonUploadBudget
{
    internal static int Bytes(double frameMilliseconds) =>
        frameMilliseconds <= 16.67 ? 2 << 20 : frameMilliseconds <= 33.34 ? 1 << 20 : 512 << 10;
}

internal sealed class SurfaceStream : IDisposable
{
    internal static bool NeedsSurveyQualityUpdate(HorizonView view,HorizonTile tile,SurveyMeshQuality previous)
    {
        var current=SurveyQuality(view,tile,previous.MinY,previous.MaxY,previous.Exact);
        if(previous.Exact) return previous.MixedModelDetail || current.MixedModelDetail || current.ModelDetail!=previous.ModelDetail;
        return current.Scale>previous.Scale*1.25 || current.Scale<previous.Scale/1.5;
    }
    internal static SurveyMeshQuality SurveyQuality(HorizonView view,HorizonTile tile,int minY,int maxY,bool exact)
    {
        double scale=view.ProjectedPixels(1,view.SurfaceDistance(tile.X,tile.Z,tile.Size,minY,maxY));
        double dx=Math.Max(Math.Abs((double)tile.X-view.CenterX),Math.Abs((double)tile.X+tile.Size-view.CenterX));
        double dz=Math.Max(Math.Abs((double)tile.Z-view.CenterZ),Math.Abs((double)tile.Z+tile.Size-view.CenterZ));
        double dy=view.CameraHeight==int.MinValue ? view.Altitude :
            Math.Max(Math.Abs((double)minY-view.CameraHeight),Math.Abs((double)maxY-view.CameraHeight));
        bool mixed=scale>=2 && view.ProjectedPixels(1,Math.Sqrt(dx*dx+dy*dy+dz*dz))<2;
        return new(scale,minY,maxY,exact,scale>=2,mixed);
    }
    private readonly ILogger log;
    private readonly int mapX, mapZ;
    private readonly string path;
    private readonly VoxelModels models;
    private readonly bool[] surveyMaterials;
    public volatile bool PackGpuMeshes;
    private long pressureUntil;
    public void SlowFrame()=>Interlocked.Exchange(ref pressureUntil,Environment.TickCount64+250);
    public bool UnderFramePressure=>Environment.TickCount64<Interlocked.Read(ref pressureUntil);
    private int modelsChanged;
    public void ModelsChanged() { Interlocked.Exchange(ref modelsChanged,1); wake.Set(); }
    private readonly Thread thread;
    private readonly AutoResetEvent wake = new(false);
    private readonly object gate = new();
    private readonly Dictionary<ColumnPos, SurfaceColumn> pending = [];
    private long pendingBytes,cacheBytes;
    public long CacheBytes=>Interlocked.Read(ref cacheBytes);
    private readonly Queue<ColumnPos> order = [];
    private readonly ConcurrentQueue<TileGeometry> meshes = new();
    private readonly ConcurrentQueue<HorizonTile> reduce=new(),retry=new(),evicted=new();
    public void Reduce(HorizonTile tile) { reduce.Enqueue(tile); wake.Set(); }
    public void Retry(HorizonTile tile) { retry.Enqueue(tile); wake.Set(); }
    public void Evicted(HorizonTile tile) { evicted.Enqueue(tile); wake.Set(); }
    internal readonly record struct ColumnRequest(ColumnPos Pos,double Priority,bool Detailed=false,bool Gap=false);
    private readonly ConcurrentQueue<ColumnRequest> requests = new();
    private readonly ConcurrentQueue<ColumnPos> patchRequests=new();
    private readonly ConcurrentQueue<SurfacePatchReply> archives=new();
    private readonly ConcurrentQueue<SurfaceReply> replies=new();
    private readonly ConcurrentQueue<SurveyReply> surveys=new();
    public bool CanSurvey=>surveys.Count<8;
    public void Receive(SurveyReply reply) { surveys.Enqueue(reply); wake.Set(); }
    private readonly ConcurrentQueue<(ColumnPos Pos,byte[] Data)> localClimate=new(), climateUpdates=new();
    public void OfferClimate(ColumnPos p,byte[] data) { localClimate.Enqueue((p,data)); wake.Set(); }
    public bool TryClimate(out (ColumnPos Pos,byte[] Data) update)=>climateUpdates.TryDequeue(out update);
    public bool TryRequestPatch(out ColumnPos pos)
    {
        pos=default;
        return archives.Count<8 && patchRequests.TryDequeue(out pos);
    }
    // At most four requested patches are in flight. All parts precede the final
    // survey mask, which is only meaningful once those parts have been imported.
    public void Receive(SurfacePatchReply patch) { archives.Enqueue(patch); wake.Set(); }
    public void Receive(SurfaceReply reply) { if (replies.Count<128) { replies.Enqueue(reply); wake.Set(); } }
    private ViewRequest? nextView;
    private volatile bool closing;
    internal SurfaceMap Map { get; }
    private HorizonView? view;
    private int restored, writes;
    private long meshBuilds,meshBuildMicroseconds;
    public HorizonView? View => Volatile.Read(ref view);
    public int Restored => Volatile.Read(ref restored);
    public int Writes => Volatile.Read(ref writes);
    public long MeshBuilds=>Interlocked.Read(ref meshBuilds);
    public long MeshBuildMicroseconds=>Interlocked.Read(ref meshBuildMicroseconds);
    public int PendingMeshes=>meshes.Count;
    public int PendingRequests=>requests.Count+groundRequests.Count+gapRequests.Count+aheadRequests.Count+surveys.Count+replies.Count+archives.Count;
    public int PendingColumns { get { lock(gate) return pending.Count; } }
    private void RecordMeshBuild(long started)
    {
        Interlocked.Increment(ref meshBuilds);
        Interlocked.Add(ref meshBuildMicroseconds,(long)(Stopwatch.GetElapsedTime(started).TotalMilliseconds*1000));
    }
    public bool TryGetMesh(out TileGeometry mesh)
    {
        if (!meshes.TryDequeue(out mesh!)) return false;
        wake.Set();
        return true;
    }
    private readonly ConcurrentQueue<ColumnRequest> groundRequests=new();
    private readonly ConcurrentQueue<ColumnRequest> gapRequests=new();
    private readonly ConcurrentQueue<ColumnRequest> aheadRequests=new();
    private int foregroundRequests;
    private readonly object requestGate=new();
    internal readonly record struct RequestQueuePlan(ColumnRequest[] Detailed,ColumnRequest[] Ground,
        ColumnRequest[] Gaps,ColumnRequest[] Ahead,ColumnPos[] Discarded);
    internal static ColumnRequest? ReprioritizeRequest(HorizonView plan,ColumnRequest request,bool gap)
    {
        if (!plan.CanRequest(request.Pos) || plan.Requests.Length==0 && plan.Patches.Length==0) return null;
        bool detailed=!gap && plan.NeedsVolume(request.Pos);
        double priority=detailed ? plan.TilePriority(new(request.Pos.X*32,request.Pos.Z*32,32)) : plan.RequestPriority(request.Pos);
        return new(request.Pos,priority,detailed,gap);
    }
    internal static RequestQueuePlan PlanRequestsForView(HorizonView plan,IEnumerable<ColumnRequest> queued,
        System.Func<ColumnPos,bool> isGap,System.Func<ColumnPos,bool> isScheduled)
    {
        var detailed=new List<ColumnRequest>();
        var ground=new List<ColumnRequest>();
        var gaps=new List<ColumnRequest>();
        var ahead=new List<ColumnRequest>();
        var discarded=new List<ColumnPos>();
        foreach(var request in queued)
        {
            if(!isScheduled(request.Pos)) continue;
            var updated=ReprioritizeRequest(plan,request,isGap(request.Pos));
            if(updated is not {} retained) { discarded.Add(request.Pos); continue; }
            if(plan.IsAhead(retained.Pos)) ahead.Add(retained);
            else if(retained.Gap) gaps.Add(retained);
            else if(retained.Detailed) detailed.Add(retained);
            else ground.Add(retained);
        }
        static ColumnRequest[] Order(List<ColumnRequest> requests)=>requests
            .OrderBy(item=>item.Priority).ThenBy(item=>item.Pos.Z).ThenBy(item=>item.Pos.X).ToArray();
        return new(Order(detailed),Order(ground),Order(gaps),Order(ahead),discarded.ToArray());
    }
    public bool TryRequest(out ColumnPos pos)
    {
        lock(requestGate)
        {
            if (foregroundRequests>=7 && aheadRequests.TryDequeue(out var ahead))
            {
                foregroundRequests=0; pos=ahead.Pos; return true;
            }
            ConcurrentQueue<ColumnRequest>? next=null;
            double best=double.PositiveInfinity;
            void Consider(ConcurrentQueue<ColumnRequest> queue)
            {
                if (queue.TryPeek(out var head) && head.Priority<best) { best=head.Priority; next=queue; }
            }
            Consider(gapRequests); Consider(groundRequests); Consider(requests);
            if (next!=null && next.TryDequeue(out var chosen)) { foregroundRequests=Math.Min(7,foregroundRequests+1); pos=chosen.Pos; return true; }
            if (aheadRequests.TryDequeue(out ahead)) { foregroundRequests=0; pos=ahead.Pos; return true; }
            pos=default; return false;
        }
    }

    public SurfaceStream(string path, int mapX, int mapZ, ILogger log, VoxelModels models,bool[] surveyMaterials)
    {
        this.path = path; this.mapX = mapX/32*32; this.mapZ = mapZ/32*32; this.log = log; this.models=models;
        this.surveyMaterials=surveyMaterials;
        Map=new(this.mapX,this.mapZ);
        thread = new Thread(Work) { Name = "TerraVista terrain cache and mesher", IsBackground = true };
        thread.Start();
    }

    public void SetView(ViewRequest request)
    {
        lock (gate) nextView = request;
        wake.Set();
    }

    public bool Offer(ColumnPos p, SurfaceColumn column)
    {
        lock (gate)
        {
            if (closing) return false;
            if (pending.TryGetValue(p, out var previous))
            {
                column=SurfaceColumn.Prefer(previous,column);
                pendingBytes-=previous.ReservedBytes;
            }
            else
            {
                if (pending.Count>=64 || pending.Count>0 && pendingBytes+column.ReservedBytes>32L<<20) return false;
                order.Enqueue(p);
            }
            pending[p] = column;
            pendingBytes+=column.ReservedBytes;
        }
        wake.Set();
        return true;
    }

    private void Work()
    {
        try
        {
            SurfaceStore store;
            try { store = new(path,surveyMaterials:surveyMaterials,voxelPriorities:models.VoxelPriorities); }
            catch (Exception e)
            {
                log.Warning("TerraVista could not open its persistent cache ({0}). Using a session cache.", e.Message);
                store = new(null,surveyMaterials:surveyMaterials,voxelPriorities:models.VoxelPriorities);
            }
            using (store) Pump(store);
        }
        catch (Exception e) { log.Error("TerraVista surface stream stopped: {0}", e); }
    }

    private void Pump(SurfaceStore store)
    {
        MeshData? buildBuffer=null;
        var dirty = new HashSet<HorizonTile>();
        var surveyDirty=new Dictionary<HorizonTile,(long Ticket,bool Coverage)>();
        var surveyQueue=new PriorityQueue<(HorizonTile Tile,long Ticket),double>();
        var surveyUpdates=new PriorityQueue<(HorizonTile Tile,long Ticket),double>();
        var surveyDrawn=new HashSet<HorizonTile>();
        var surveyCoverage=new Dictionary<HorizonTile,byte[]?>();
        long surveyTicket=0;
        var changedColumns=new HashSet<ColumnPos>();
        bool surveyUpdateTurn=false;
        var surveyQuality=new Dictionary<HorizonTile,SurveyMeshQuality>();
        void QueueSurvey(HorizonTile t,ColumnPos? arriving=null)
        {
            if(view is not {SurveyRendering:true} || !view.Resident.Contains(t)) return;
            bool coverage=!surveyDrawn.Contains(t);
            if(!coverage && arriving is {} p && surveyCoverage.TryGetValue(t,out var mask) && mask!=null)
            {
                int x=p.X-(t.X>>5),z=p.Z-(t.Z>>5),span=t.Size>>5;
                coverage=(uint)x<span && (uint)z<span && mask[z*span+x]==0;
            }
            if(surveyDirty.TryGetValue(t,out var pending) && (pending.Coverage || !coverage)) return;
            // New data in an undrawn column is first coverage, even when a
            // neighbouring column of the same tile already has a GPU mesh.
            // Promotion leaves an obsolete update entry; its ticket must not
            // consume a later invalidation when it reaches the queue head.
            long ticket=++surveyTicket;
            surveyDirty[t]=(ticket,coverage);
            (coverage ? surveyQueue : surveyUpdates).Enqueue((t,ticket),view.TilePriority(t));
        }
        var built = new HashSet<HorizonTile>();
        var reduced=new HashSet<HorizonTile>();
        var updates = new PriorityQueue<HorizonTile,double>();
        var queued = new HashSet<HorizonTile>();
        bool updateTurn = true;
        var scheduled = new Dictionary<ColumnPos, long>();
        var gaps = new IncompleteColumns();
        void ReprioritizeRequests(HorizonView next)
        {
            lock(requestGate)
            {
                var queuedColumns=new List<ColumnRequest>(requests.Count+groundRequests.Count+gapRequests.Count+aheadRequests.Count);
                void Drain(ConcurrentQueue<ColumnRequest> queue)
                {
                    while(queue.TryDequeue(out var request)) queuedColumns.Add(request);
                }
                Drain(requests); Drain(groundRequests); Drain(gapRequests); Drain(aheadRequests);

                var plan=PlanRequestsForView(next,queuedColumns,gaps.Contains,scheduled.ContainsKey);
                foreach(var discarded in plan.Discarded)
                {
                    scheduled.Remove(discarded);
                    gaps.Retry(discarded);
                }
                foreach(var request in plan.Detailed) requests.Enqueue(request);
                foreach(var request in plan.Ground) groundRequests.Enqueue(request);
                foreach(var request in plan.Gaps) gapRequests.Enqueue(request);
                foreach(var request in plan.Ahead) aheadRequests.Enqueue(request);
            }
        }
        var patchSent=new Dictionary<ColumnPos,long>();
        var patchRead=new HashSet<ColumnPos>();
        var refresh=new Queue<ColumnPos>();
        var refreshKeys=new HashSet<ColumnPos>();
        bool refreshTurn=false;
        var unavailable=new Dictionary<ColumnPos,ulong>();
        void QueueUpdate(HorizonTile tile)
        {
            if (view!=null && queued.Add(tile))
                updates.Enqueue(tile,view.TilePriority(tile));
        }
        var climates=new Dictionary<ColumnPos,byte[]>();
        foreach (var item in store.ReadClimates())
        {
            climates[item.Pos]=item.Data;
            climateUpdates.Enqueue(item);
        }
        void Climate(ColumnPos p,byte[]? data)
        {
            if (data is not {Length:SurfaceClimate.Bytes} ||
                climates.TryGetValue(p,out var old) && old.AsSpan().SequenceEqual(data)) return;
            store.PutClimate(p,data);
            climates[p]=data;
            climateUpdates.Enqueue((p,data));
        }
        int cursor=0,patchCursor=0,aheadCursor=0,surveyCount=0,groundPatch=0,groundColumn=0,meshCursor=0;
        long nextGroundPass=0;
        void Invalidate(ColumnPos key)
        {
            Map.Invalidate(key);
            if (closing || view==null) return;
            void Touch(int cx,int cz)
            {
                int x=cx*32,z=cz*32,size=view.StepAt(x,z,0)*32;
                if (size==0) return;
                var t=new HorizonTile(x & -size,z & -size,size);
                if (!view.Overview || view.FullWorldLoad)
                {
                    QueueSurvey(view.SurveyTile(new(cx,cz)),key);
                    if (size==WorldSurvey.Size || !view.Refines(t)) return;
                }
                dirty.Add(t);
                QueueUpdate(t);
            }
            // Adjacent meshes compare face occupancy across their shared border.
            for (int z=key.Z-1;z<=key.Z+1;z++)
                for (int x=key.X-1;x<=key.X+1;x++) Touch(x,z);
        }
        void Import(SurfaceReply reply,bool archive)
        {
            var key=new ColumnPos(reply.X,reply.Z);
            Climate(SurfaceClimate.Origin(key),reply.Climate);
            if (!archive && (reply.Samples==null || reply.Source!=(int)SurfaceSource.Saved))
            {
                if (scheduled.ContainsKey(key)) scheduled[key]=Environment.TickCount64-HorizonView.ColumnTimeout+3000;
                return;
            }
            if (!archive) scheduled.Remove(key);
            if (reply.Samples==null || reply.Source!=(int)SurfaceSource.Saved &&
                !(archive && reply.Source==(int)SurfaceSource.TerrainSnapshot)) return;
            try
            {
                var data=SurfaceColumn.Decode((SurfaceSource)reply.Source,reply.Samples);
                bool hasLight=reply.Skylight is {Length:>0 and <=196608} && data.Volume!=null;
                if (hasLight)
                {
                    using var bytes=new MemoryStream(reply.Skylight!,false);
                    using var sky=new System.IO.Compression.BrotliStream(bytes,System.IO.Compression.CompressionMode.Decompress);
                    data.Volume!.ReadSky(sky);
                }
                if (store.Put(key,data,hasLight?null:reply.Samples,archive)) Invalidate(key);
                if (!data.Legacy && !data.HasUnknownTerrain) gaps.Complete(key);
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or InvalidDataException)
            {
                if (!archive) gaps.Retry(key);
                log.Warning("TerraVista received an unreadable surface at {0},{1}: {2}",key.X,key.Z,e.Message);
            }
        }
        bool Request(ColumnPos p,long now,bool detailed,bool gap=false)
        {
            var origin=new ColumnPos(p.X & -8,p.Z & -8);
            if (scheduled.ContainsKey(p) || !view!.CanRequest(p) ||
                !patchRead.Contains(origin) || (unavailable.GetValueOrDefault(origin)&(1UL<<((p.Z&7)*8+(p.X&7))))!=0) return false;
            if (view.SurveyAssistance && !view.Refines(new(p.X*32,p.Z*32,32))) return false;
            if (view.IsAhead(p) && aheadRequests.Count>=2 || !gap && store.HasVerifiedWater(p)) return false;
            if (detailed ? store.Get(p)?.Volume!=null : store.HasSurface(p)) return false;
            // An upgrade to an already drawn surface can wait behind an empty
            // column in the same part of the view.
            double priority=detailed ? view.TilePriority(new(p.X*32,p.Z*32,32)) : view.RequestPriority(p);
            scheduled[p]=now;
            (view.IsAhead(p)?aheadRequests:gap?gapRequests:detailed?requests:groundRequests).Enqueue(new(p,priority,detailed,gap));
            return true;
        }
        long nextPass=0,lastExpiry=0,nextRefinement=0;
        while (true)
        {
            // Release only GPU completion state. Cached source data remains;
            // process this before planning so a newly required parent rebuilds.
            // Do not immediately refill an unused duplicate under pressure.
            while(evicted.TryDequeue(out var retired))
            {
                built.Remove(retired); dirty.Remove(retired); queued.Remove(retired);
                surveyDirty.Remove(retired); surveyDrawn.Remove(retired);
                surveyCoverage.Remove(retired); surveyQuality.Remove(retired);
            }
            ViewRequest? next;
            lock (gate) { next = nextView; nextView = null; }
            if (!closing && next is {} v)
            {
                double angle = v.Heading * Math.PI / 16;
                var plan = new HorizonView(v.X, v.Z, v.Radius, v.Native, Math.Sin(angle), Math.Cos(angle),
                    mapX, mapZ, v.Assist, v.ServerLimit,v.FineModelDistance,v.Altitude,v.Overview,
                    v.Pitch*Math.PI/32,v.HeightAboveGround,v.Preload,view,v.FarModelDistance,v.ProjectionScale,v.SurveyAssistance,v.CameraHeight,v.FullWorldLoad,
                    v.ViewportWidth,v.ViewportHeight);
                var previous=view;
                bool sameLayout=previous?.Selected==plan.Selected;
                bool priorityChanged=previous!=null && !previous.SamePriorityOrder(plan);
                built.RemoveWhere(t=>!plan.Selected.Contains(t) || !plan.Refines(t));
                dirty.RemoveWhere(t=>!plan.Selected.Contains(t) || !plan.Refines(t));
                reduced.IntersectWith(plan.Selected);
                if (!sameLayout || priorityChanged) { updates.Clear(); queued.Clear(); }
                foreach (var tile in plan.BuildOrder)
                {
                    if (reduced.Count!=0 && plan.AtNativeHandoff(tile) && reduced.Remove(tile))
                    {
                        dirty.Add(tile);
                        continue;
                    }
                    if (!built.Contains(tile)) { dirty.Add(tile); continue; }
                    if (view==null || view.Selected==plan.Selected && view.ProjectionScale==plan.ProjectionScale && view.FineModelDistance==plan.FineModelDistance &&
                        view.FarModelDistance==plan.FarModelDistance) continue;
                    if (view.ProfileStride(tile)!=plan.ProfileStride(tile) || view.NeedsFineModels(tile)!=plan.NeedsFineModels(tile) ||
                        view.UsesDetailedMesh(tile)!=plan.UsesDetailedMesh(tile) || view.UsesFarModels(tile)!=plan.UsesFarModels(tile))
                    { dirty.Add(tile); continue; }
                    for (int side=0; side<4; side++)
                        if (view.BorderDetail(tile,side,0)!=plan.BorderDetail(tile,side,0) ||
                            view.BorderDetail(tile,side,tile.Size/2)!=plan.BorderDetail(tile,side,tile.Size/2))
                        { dirty.Add(tile); break; }
                }
                ReprioritizeRequests(plan);
                Volatile.Write(ref view, plan);
                if (priorityChanged)
                {
                    surveyQueue.Clear();
                    surveyUpdates.Clear();
                    foreach (var (tile,pending) in surveyDirty)
                        (pending.Coverage ? surveyQueue : surveyUpdates)
                            .Enqueue((tile,pending.Ticket),plan.TilePriority(tile));
                }
                if (!sameLayout || previous!.ProjectionScale!=plan.ProjectionScale || previous.CameraHeight!=plan.CameraHeight ||
                    previous.CenterX!=plan.CenterX || previous.CenterZ!=plan.CenterZ)
                {
                    surveyDrawn.IntersectWith(plan.Resident);
                    foreach(var tile in surveyCoverage.Keys)
                        if(!plan.Resident.Contains(tile)) surveyCoverage.Remove(tile);
                    foreach (var page in surveyQuality.Keys)
                        if (!plan.Resident.Contains(page)) surveyQuality.Remove(page);
                    foreach (var page in plan.SurveyTiles)
                    {
                        if (!surveyDrawn.Contains(page) && store.Survey.KnownEmpty(WorldSurvey.Tile(ColumnPos.At(page.X,page.Z))))
                            continue;
                        bool qualityChanged=false;
                        if (surveyQuality.TryGetValue(page,out var quality))
                        {
                            qualityChanged=NeedsSurveyQualityUpdate(plan,page,quality);
                        }
                        // Resident includes every ancestor even when it has never
                        // been meshed. A newly selected parent needs a build when
                        // retreating, just as a newly selected child does on approach.
                        if (previous==null || previous.Overview || !previous.SurveySelected.Contains(page) ||
                            !surveyDrawn.Contains(page) && !plan.Refines(page) || qualityChanged ||
                            surveyDrawn.Contains(page) && (previous.SurveyResolution(page)!=plan.SurveyResolution(page) ||
                                !quality.Exact && previous.SurveyStride(page)!=plan.SurveyStride(page))) QueueSurvey(page);
                    }
                }
                gaps.SetView(plan);
                while (patchRequests.TryDequeue(out var obsoletePatch)) patchSent.Remove(obsoletePatch);
                refresh.Clear();
                refreshKeys.Clear();
                refreshTurn=false;
                foreach (var p in patchSent.Keys.ToArray())
                    if (!plan.Patches.Contains(p)) patchSent.Remove(p);
                if (!sameLayout || priorityChanged) meshCursor=0;
                cursor=patchCursor=aheadCursor=surveyCount=groundPatch=groundColumn=0; nextPass=nextGroundPass=0;
            }

            bool worked = false;
            while (localClimate.TryDequeue(out var item)) Climate(item.Pos,item.Data);
            for (int i=0;i<8 && surveys.TryDequeue(out var page);i++)
            {
                changedColumns.Clear();
                if (store.Survey.Merge(page,changedColumns) && view!=null)
                {
                    foreach (var p in changedColumns)
                    {
                        var t=view.SurveyTile(p);
                        QueueSurvey(t,p);
                        foreach (var (dx,dz) in SurveyNeighbours)
                        {
                            var other=view.SurveyTile(new(p.X+dx,p.Z+dz));
                            if (other!=t && surveyDrawn.Contains(other)) QueueSurvey(other);
                        }
                    }
                }
                worked=true;
            }
            for (int i = 0; i < 2; i++)
            {
                ColumnPos p; SurfaceColumn column;
                lock (gate)
                {
                    if (!order.TryDequeue(out p)) break;
                    column = pending[p]; pending.Remove(p); pendingBytes-=column.ReservedBytes;
                }
                scheduled.Remove(p);
                column.CompactTallVolume();
                if (store.Put(p,column)) Invalidate(p);
                gaps.Complete(p);
                worked=true;
            }
            for (int i=0;i<8 && replies.TryDequeue(out var reply);i++) { Import(reply,false); worked=true; }
            if (archives.TryDequeue(out var archive))
            {
                var origin=new ColumnPos(archive.X,archive.Z);
                if (archive.More) patchSent[origin]=Environment.TickCount64;
                else
                {
                    patchSent.Remove(origin);
                    if (patchRead.Add(origin) && cursor==0) nextPass=0;
                    ulong holes=archive.GeneratesMissing ? archive.AbsentMask : 0;
                    gaps.Register(origin,archive.IncompleteMask|holes);
                    if (!archive.GeneratesMissing && archive.AbsentMask!=0) unavailable[origin]=archive.AbsentMask;
                    else unavailable.Remove(origin);
                }
                store.BeginBatch();
                try
                {
                    ulong waterMask=0;
                    foreach (var ocean in archive.Oceans)
                    {
                        waterMask|=1UL<<ocean.Offset;
                        var key=new ColumnPos(origin.X+(ocean.Offset&7),origin.Z+(ocean.Offset>>3));
                        if (store.UseOcean(key,ocean.Top,ocean.Block)) Invalidate(key);
                    }
                    foreach (var column in archive.Columns) Import(column,true);
                    Climate(origin,archive.Climate);
                    if (archive.OceanSurvey && !archive.More)
                        for (int i=0;i<64;i++)
                        {
                            var key=new ColumnPos(origin.X+(i&7),origin.Z+(i>>3));
                            ulong bit=1UL<<i;
                            if ((archive.UnreadMask&bit)!=0 || (archive.IncompleteMask & bit)!=0 &&
                                ((waterMask | archive.TerrainMask) & bit)==0) continue;
                            if ((waterMask & bit)==0 && store.ForgetOcean(key)) Invalidate(key);
                            if ((archive.TerrainMask & bit)==0 && store.ForgetTerrain(key)) Invalidate(key);
                        }
                }
                finally { store.EndBatch(); }
                worked=true;
            }
            if (closing)
            {
                lock (gate) { if (order.Count==0 && archives.IsEmpty && replies.IsEmpty && surveys.IsEmpty) return; }
                continue;
            }

            long now = Environment.TickCount64;
            while (retry.TryDequeue(out var again))
                if (view is {SurveyRendering:true} && again==view.SurveyTile(ColumnPos.At(again.X,again.Z))) QueueSurvey(again);
                else if (view?.Selected.Contains(again)==true && view.Refines(again)) dirty.Add(again);
            while (reduce.TryDequeue(out var smaller))
                if (view?.Selected.Contains(smaller)==true && !view.AtNativeHandoff(smaller) &&
                    smaller!=view.SurveyTile(ColumnPos.At(smaller.X,smaller.Z)) && view.Refines(smaller) && reduced.Add(smaller))
                {
                    dirty.Add(smaller); QueueUpdate(smaller);
                }
            if (view!=null && Interlocked.Exchange(ref modelsChanged,0)!=0)
                while (models.TryChanged(out var t))
                {
                    if (t==view.SurveyTile(ColumnPos.At(t.X,t.Z))) QueueSurvey(t);
                    if (view.Selected.Contains(t) && view.Refines(t)) dirty.Add(t);
                }
            if (now - lastExpiry >= 1000)
            {
                foreach (var item in scheduled.ToArray())
                    if (now - item.Value > HorizonView.ColumnTimeout+500) { scheduled.Remove(item.Key); gaps.Retry(item.Key); }
                foreach (var pair in patchSent.ToArray()) if (now-pair.Value>HorizonView.PatchTimeout+500) { patchSent.Remove(pair.Key); patchCursor=0; }
                store.Survey.Flush(4);
                lastExpiry = now;
            }
            if (view is {Patches.Length:>0})
            {
                int patchSlots=view.PatchSlots;
                // Interleave new coverage with re-reading old surfaces. Older
                // snapshots lack cliff sides and off-grid cave occupancy.
                for (int scan=0;scan<128 && patchSent.Count<patchSlots;scan++)
                {
                    ColumnPos p;
                    if (surveyCount>=7 && aheadCursor<view.AheadPatches.Length)
                    {
                        p=view.AheadPatches[aheadCursor++];
                        if (patchRead.Contains(p) || patchSent.ContainsKey(p)) continue;
                        surveyCount=0;
                    }
                    else if (refresh.Count>0 && (refreshTurn || patchCursor>=view.Patches.Length))
                    {
                        p=refresh.Dequeue();
                        refreshKeys.Remove(p);
                        refreshTurn=false;
                    }
                    else if (patchCursor<view.Patches.Length)
                    {
                        p=view.Patches[patchCursor++];
                        if (patchRead.Contains(p) || patchSent.ContainsKey(p)) continue;
                        if (new HorizonTile(p.X*32,p.Z*32,256).Distance(view.CenterX,view.CenterZ)>view.Native+256 &&
                            store.PatchCovered(p,mapX,mapZ))
                        {
                            if (refreshKeys.Add(p)) refresh.Enqueue(p);
                            continue;
                        }
                        refreshTurn=true;
                    }
                    else break;
                    if (!patchRead.Contains(p) && patchSent.TryAdd(p,now)) { patchRequests.Enqueue(p); surveyCount++; }
                }
                FillGaps(false);
                FillGaps(true);
                void FillGaps(bool ahead)
                {
                    for (int i=0;i<64 && (ahead?aheadRequests.Count<2:gapRequests.Count<10) && gaps.TryTake(out var gap,ahead);i++)
                    {
                        if (store.HasSurface(gap) && store.Get(gap,true)!=null) { gaps.Complete(gap); continue; }
                        Request(gap,now,false,true);
                    }
                }
                // Independent queues let disk reads fill the bay while the engine supplies
                // detailed volumes and generates contiguous columns outside the saved area.
                if (view.Requests.Length>0 && now>=nextPass)
                    for (int i=0;i<64 && requests.Count<8;i++)
                    {
                        Request(view.Requests[cursor++],now,true);
                        if (cursor==view.Requests.Length) { cursor=0; nextPass=now+3500; break; }
                    }
                if (now>=nextGroundPass)
                    for (int scan=0;scan<192 && groundRequests.Count<8;scan++)
                    {
                        var origin=view.Patches[groundPatch];
                        if (!patchRead.Contains(origin))
                        {
                            groundColumn=0;
                            if (++groundPatch==view.Patches.Length) { groundPatch=0; nextGroundPass=now+1000; break; }
                            continue;
                        }
                        int cx=origin.X+groundColumn%HorizonView.PatchWidth,cz=origin.Z+groundColumn/HorizonView.PatchWidth;
                        var key=new ColumnPos(cx,cz);
                        if ((uint)cx<(mapX+31)/32 && (uint)cz<(mapZ+31)/32 && !gaps.Contains(key) &&
                            (!view.IsAhead(key) || aheadRequests.Count<2)) Request(key,now,false);
                        if (++groundColumn!=HorizonView.PatchWidth*HorizonView.PatchWidth) continue;
                        groundColumn=0;
                        if (++groundPatch==view.Patches.Length)
                        { groundPatch=0; nextGroundPass=now+30000; break; }
                    }
            }
            for (int scan=0;scan<24 && meshes.Count<2;scan++)
            {
                bool canRefine=!UnderFramePressure || now>=nextRefinement;
                var nextQueue=canRefine && (surveyUpdateTurn && surveyUpdates.Count>0 || surveyQueue.Count==0) ? surveyUpdates : surveyQueue;
                if (!nextQueue.TryDequeue(out var scheduledSurvey,out _)) break;
                surveyUpdateTurn=nextQueue==surveyQueue;
                var pageTile=scheduledSurvey.Tile;
                if(!surveyDirty.TryGetValue(pageTile,out var pending) || pending.Ticket!=scheduledSurvey.Ticket) continue;
                surveyDirty.Remove(pageTile);
                if (view is not {SurveyRendering:true} || !view.Resident.Contains(pageTile) || view.SurveyTile(ColumnPos.At(pageTile.X,pageTile.Z))!=pageTile) continue;
                if (!store.Survey.HasPage(WorldSurvey.Tile(ColumnPos.At(pageTile.X,pageTile.Z))) && !surveyDrawn.Contains(pageTile)) continue;
                // Share the refinement allowance with detailed meshes while the
                // render thread is under pressure. First coverage still proceeds.
                if (!pending.Coverage) nextRefinement=now+50;
                bool pack=PackGpuMeshes;
                var buffer=pack ? buildBuffer??=new MeshData(128,192,withUv:true,withRgba:true,withFlags:true) : null;
                long meshStart=Stopwatch.GetTimestamp();
                bool replacingExact=surveyQuality.TryGetValue(pageTile,out var previousQuality) && previousQuality.HadExactColumns;
                var mesh=SurveyMesher.Build(store.Survey,pageTile,mapX,mapZ,models,pack,view.SurveyStride(pageTile),view.SurveyResolution(pageTile),view,buffer,
                    replacingExact:replacingExact);
                RecordMeshBuild(meshStart);
                if (buffer?.SizeInBytes()>(64<<20)) buildBuffer=null;
                if (mesh.SurfaceTriangles>0)
                {
                    surveyDrawn.Add(pageTile);
                    surveyCoverage[pageTile]=mesh.ColumnCoverage;
                    bool exact=mesh.SampleSteps!=null && mesh.SampleSteps.All(s=>s is 0 or 1);
                    surveyQuality[pageTile]=SurveyQuality(view,pageTile,mesh.MinY,mesh.MaxY,exact) with
                        {HadExactColumns=replacingExact || mesh.SampleSteps.AsSpan().Contains((byte)1)};
                    if (!pack) mesh=mesh with {DrawData=TileDrawData.Prepare(mesh.Mesh,models)};
                }
                else
                {
                    surveyCoverage.Remove(pageTile);
                    surveyQuality.Remove(pageTile);
                    if (!surveyDrawn.Remove(pageTile)) continue;
                }
                meshes.Enqueue(mesh with {Revisions=store.SnapshotRevisions(pageTile)}); worked=true;
                break;
            }
            if (dirty.Count > 0 && view is {BuildOrder.Length:>0} && meshes.Count < 2 && (!UnderFramePressure || now>=nextRefinement))
            {
                HorizonTile? nextTile=null;
                if (updateTurn)
                    while (updates.TryDequeue(out var updated,out _))
                    {
                        queued.Remove(updated);
                        if (dirty.Remove(updated)) { nextTile=updated; break; }
                    }
                updateTurn=!updateTurn;
                for (int scan = 0; nextTile==null && scan < view.BuildOrder.Length; scan++)
                {
                    var tile = view.BuildOrder[meshCursor++];
                    if (meshCursor == view.BuildOrder.Length) meshCursor = 0;
                    if (!dirty.Remove(tile)) continue;
                    nextTile=tile;
                }
                if (nextTile is {} selected)
                {
                    built.Add(selected);
                    // The first arriving column will invalidate this tile. Regions
                    // with withdrawn observations also remain in the source index.
                    if (!store.MayHaveRegion(selected)) continue;
                    nextRefinement=now+250;
                    // Only the packed path publishes a detached copy. Tile draws keep their
                    // source arrays until the render thread has uploaded them.
                    bool pack=PackGpuMeshes;
                    var buffer=pack ? buildBuffer??=new MeshData(128,192,withUv:true,withRgba:true,withFlags:true) : null;
                    long meshStart=Stopwatch.GetTimestamp();
                    var mesh = reduced.Contains(selected) ? FarMesher.Build(store,selected,mapX,mapZ,view,models,true,buffer,pack) :
                        SurfaceMesher.Build(store,selected,mapX,mapZ,view,models,buffer,pack);
                    RecordMeshBuild(meshStart);
                    if (pack)
                    {
                        mesh=mesh with { Packed=mesh.Packed??(mesh.SurfaceTriangles>0 ? GpuGeometry.Pack(mesh,models) : null), SourceMesh=null };
                        if (buffer!.SizeInBytes()>(64<<20)) buildBuffer=null;
                    }
                    else if (mesh.SurfaceTriangles>0) mesh=mesh with { DrawData=TileDrawData.Prepare(mesh.Mesh,models) };
                    var revisions=store.SnapshotRevisions(selected);
                    if (revisions!=null || mesh.ColumnCoverage==null || mesh.ColumnCoverage.AsSpan().ContainsAnyExcept((byte)0))
                        meshes.Enqueue(mesh with { Revisions = revisions });
                    else mesh.Packed?.Dispose();
                    worked=true;
                }
            }
            if (Map.ProcessNext(store)) worked = true;
            store.Survey.Trim();
            Volatile.Write(ref restored, store.Restored+store.Survey.DiskHits); Volatile.Write(ref writes, store.Writes);
            Interlocked.Exchange(ref cacheBytes,store.CachedBytes+store.Survey.ResidentBytes);
            if (!worked) wake.WaitOne(12);
        }
    }

    private static readonly (int X,int Z)[] SurveyNeighbours=[(0,-1),(-1,0),(1,0),(0,1)];

    public void Dispose()
    {
        lock (gate) closing = true;
        wake.Set();
        thread.Join();
        while (meshes.TryDequeue(out var mesh)) mesh.Packed?.Dispose();
        wake.Dispose();
    }
}
