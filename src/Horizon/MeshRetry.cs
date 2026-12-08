namespace TerraVista;

// A full GPU budget must not turn an already finished mesh into another
// expensive worker build. Retain one candidate, while smaller uploads can
// continue during its allocation backoff. Active uploads have their own slot.
internal sealed class MeshRetry : IDisposable
{
    public TileGeometry? Mesh { get; private set; }
    private long retryAt;
    private bool fillsGap;
    public bool Holds(TileGeometry mesh)=>ReferenceEquals(Mesh,mesh);
    public void Nudge()=>retryAt=0;
    public void Published(HorizonView view,TileGeometry published)
    {
        if(Mesh is {} previous && previous.Tile==published.Tile &&
            HorizonOwnership.CanPublish(view,published,previous.ColumnCoverage,previous.Revisions,previous.SampleSteps)) Dispose();
    }
    public void CancelObsolete(HorizonView view)
    {
        if(Mesh is {} mesh && !view.Resident.Contains(mesh.Tile)) Dispose();
    }
    public bool TryTake(long now,out TileGeometry mesh)
    {
        mesh=null!;
        if(Mesh==null || now<retryAt) return false;
        mesh=Mesh; Mesh=null;
        return true;
    }
    public void Keep(TileGeometry candidate,HorizonView view,bool coverage,long now)
    {
        if(Mesh is {} previous)
        {
            if(previous.Tile==candidate.Tile)
            {
                if(!HorizonOwnership.CanPublish(view,candidate,previous.ColumnCoverage,previous.Revisions,previous.SampleSteps)) return;
            }
            else if(!coverage && fillsGap || coverage==fillsGap &&
                view.Priority(candidate.Tile.X+candidate.Tile.Size/2,candidate.Tile.Z+candidate.Tile.Size/2)>=
                view.Priority(previous.Tile.X+previous.Tile.Size/2,previous.Tile.Z+previous.Tile.Size/2)) return;
            previous.Packed?.Dispose();
        }
        Mesh=candidate; fillsGap=coverage; retryAt=now+50;
    }
    public void Dispose()
    {
        Mesh?.Packed?.Dispose(); Mesh=null;
    }
}

// One bounded sweep per release event. Unfinished sweeps continue next frame;
// requests that fail again wait for new space instead of rebuilding forever.
internal sealed class SpaceRetryQueue
{
    private readonly Queue<HorizonTile> queued=[];
    public void Reclaimed(HorizonView view,IEnumerable<HorizonTile> waiting)
    {
        queued.Clear();
        foreach(var tile in waiting.OrderBy(t=>view.Priority(t.X+t.Size/2,t.Z+t.Size/2))) queued.Enqueue(tile);
    }
    public bool TryTake(HorizonView view,HashSet<HorizonTile> waiting,HorizonTile? deferred,HorizonTile? active,out HorizonTile tile)
    {
        while(queued.TryDequeue(out tile))
        {
            if(tile==deferred || tile==active) continue;
            if(waiting.Remove(tile) && view.Resident.Contains(tile)) return true;
        }
        tile=default; return false;
    }
}
