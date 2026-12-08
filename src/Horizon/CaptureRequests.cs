namespace TerraVista;

// The caller holds its capture lock. One reserved retry preserves an active
// observation invalidated while the bounded waiting queue is full.
internal sealed class CaptureRequests(int capacity=8192)
{
    private readonly Queue<ColumnPos> queue=[];
    private readonly HashSet<ColumnPos> keys=[];
    private ColumnPos active,retry;
    private bool hasActive,hasRetry,invalidated;
    public int Count=>queue.Count+(hasRetry ? 1 : 0);
    public bool Invalidated=>hasActive && invalidated;

    public bool Enqueue(ColumnPos pos)
    {
        if(hasActive && active==pos) invalidated=true;
        if(hasRetry && retry==pos) return true;
        if(queue.Count>=capacity || !keys.Add(pos)) return false;
        queue.Enqueue(pos);
        return true;
    }

    public bool TryBegin(out ColumnPos pos)
    {
        if(hasActive) throw new InvalidOperationException("A capture is already active.");
        if(hasRetry) { pos=retry; hasRetry=false; }
        else
        {
            if(!queue.TryDequeue(out pos)) return false;
            keys.Remove(pos);
        }
        active=pos; hasActive=true; invalidated=false;
        return true;
    }

    public void Complete()
    {
        if(hasActive && invalidated && !keys.Contains(active)) { retry=active; hasRetry=true; }
        hasActive=false; invalidated=false;
    }

    public void Clear()
    {
        queue.Clear(); keys.Clear(); hasActive=hasRetry=invalidated=false;
    }
}
