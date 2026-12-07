using System.Numerics;

namespace TerraVista;

// Keep 64 missing columns in one mask. Only patches competing for the next
// request need their individual columns scored, even at the largest radius.
internal sealed class IncompleteColumns
{
    private readonly Dictionary<ColumnPos,(ulong Missing,ulong Available)> patches=[];
    private sealed class Queue
    {
        public readonly PriorityQueue<ColumnPos,double> Order=new();
        public readonly HashSet<ColumnPos> Queued=[];
        public void Add(ColumnPos p,double lowerBound)
        {
            if (Queued.Add(p)) Order.Enqueue(p,lowerBound);
        }
        public void Clear() { Order.Clear(); Queued.Clear(); }
    }
    private readonly Queue visible=new(), ahead=new();
    private HorizonView? view;

    public void SetView(HorizonView next)
    {
        view=next;
        visible.Clear(); ahead.Clear();
        foreach (var origin in next.Patches)
            if (patches.TryGetValue(origin,out var patch) && patch.Available!=0) Schedule(origin);
    }

    public void Register(ColumnPos origin,ulong mask)
    {
        if (mask==0) return;
        var (missing,available)=patches.GetValueOrDefault(origin);
        patches[origin]=(missing|mask,available|(mask & ~missing));
        Schedule(origin);
    }

    private void Schedule(ColumnPos origin)
    {
        if (view==null || view.Patches.Length==0) return;
        int x=origin.X*32+128,z=origin.Z*32+128;
        // The centre of any column is at most 159 blocks from its patch centre.
        // Both distance metrics change by less than twice that displacement.
        double bound=view.Priority(x,z)-320;
        if (!view.IsAheadPatch(origin)) visible.Add(origin,bound);
        if (view.HasPreload && view.IsAhead(new(
            origin.X+(x>=view.CenterX ? 7 : 0),origin.Z+(z>=view.CenterZ ? 7 : 0)))) ahead.Add(origin,bound);
    }

    public bool TryTake(out ColumnPos pos,bool preload=false)
    {
        var queue=preload ? ahead : visible;
        pos=default;
        while (view!=null && queue.Order.TryDequeue(out var origin,out _))
        {
            queue.Queued.Remove(origin);
            if (!patches.TryGetValue(origin,out var patch)) continue;
            ulong bits=patch.Available,bestBit=0;
            double best=double.PositiveInfinity;
            while (bits!=0)
            {
                int bit=BitOperations.TrailingZeroCount(bits);
                bits&=bits-1;
                var p=new ColumnPos(origin.X+(bit&7),origin.Z+(bit>>3));
                if (!view.CanRequest(p) || view.IsAhead(p)!=preload) continue;
                double cost=view.RequestPriority(p);
                if (cost>=best) continue;
                best=cost; bestBit=1UL<<bit; pos=p;
            }
            if (bestBit==0) continue;
            if (queue.Order.TryPeek(out _,out double next) && next<best)
            {
                queue.Add(origin,best);
                continue;
            }
            patch.Available &= ~bestBit;
            patches[origin]=patch;
            if (patch.Available!=0) queue.Add(origin,best);
            return true;
        }
        return false;
    }

    private static ColumnPos Origin(ColumnPos pos)=>new(pos.X & -8,pos.Z & -8);
    private static ulong Bit(ColumnPos pos)=>1UL<<((pos.Z&7)*8+(pos.X&7));
    public bool Contains(ColumnPos pos)=>(patches.GetValueOrDefault(Origin(pos)).Missing & Bit(pos))!=0;
    public void Complete(ColumnPos pos)
    {
        var origin=Origin(pos);
        if (!patches.TryGetValue(origin,out var patch)) return;
        ulong keep=~Bit(pos);
        if ((patch.Missing & keep)==0) patches.Remove(origin);
        else patches[origin]=(patch.Missing & keep,patch.Available & keep);
    }
    public void Retry(ColumnPos pos)
    {
        var origin=Origin(pos);
        if (!patches.TryGetValue(origin,out var patch) || (patch.Missing & Bit(pos))==0) return;
        patches[origin]=(patch.Missing,patch.Available|Bit(pos));
        Schedule(origin);
    }
}
