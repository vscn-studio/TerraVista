using ProtoBuf;

namespace TerraVista;

// Checkpoint only the contiguous prefix of completed columns. Interrupted batches
// can be replayed through the world's normal, idempotent column loader.
[ProtoContract]
internal sealed class PreloadArea
{
    [ProtoMember(1)] public int Width { get; set; }
    [ProtoMember(2)] public int Length { get; set; }
    [ProtoMember(3)] public int Radius { get; set; }
    [ProtoMember(4)] public long Completed { get; set; }
    [ProtoMember(5)] public bool Active { get; set; }

    private int MaxRing => Radius==0 ? Math.Max(Width/2,Length/2) : Math.Min(Radius,Math.Max(Width/2,Length/2));
    private long Area(int ring) => ring<0 ? 0 :
        (long)(Math.Min(ring,Width/2)+Math.Min(ring,Width-1-Width/2)+1) *
        (Math.Min(ring,Length/2)+Math.Min(ring,Length-1-Length/2)+1);
    public long Total => Area(MaxRing);

    // Walk rectangular, clipped rings from the map centre. Binary search lets a
    // restarted server resume even a large rectangular map without a work list.
    public ColumnPos Column(long index)
    {
        int lo=0,hi=MaxRing;
        while (lo<hi)
        {
            int mid=lo+(hi-lo)/2;
            if (index<Area(mid)) hi=mid; else lo=mid+1;
        }
        int r=lo,cx=Width/2,cz=Length/2;
        if (r==0) return new(cx,cz);
        long i=index-Area(r-1);
        int x0=Math.Max(0,cx-r),x1=Math.Min(Width-1,cx+r),w=x1-x0+1;
        if (cz-r>=0) { if (i<w) return new(x0+(int)i,cz-r); i-=w; }
        if (cz+r<Length) { if (i<w) return new(x1-(int)i,cz+r); i-=w; }
        int z0=Math.Max(0,cz-r+1),z1=Math.Min(Length-1,cz+r-1),h=z1-z0+1;
        if (cx-r>=0) { if (i<h) return new(cx-r,z0+(int)i); i-=h; }
        return new(cx+r,z1-(int)i);
    }
}
