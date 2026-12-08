namespace TerraVista;

// One owner per chunk footprint. A newly selected LOD may initially have only
// part of its data. Keep either its old children or its old parent in the gaps.
internal sealed class HorizonOwnership
{
    private HorizonView? layout;
    private byte[] wanted = [];
    private int[] revisions = [];
    private byte[] quality = [];
    private readonly List<HorizonTile> fallback = [];
    private readonly Dictionary<HorizonTile,int> counts = [];
    public byte[] Steps { get; private set; } = [];
    public readonly HashSet<HorizonTile> Owners = [];
    public int X { get; private set; }
    public int Z { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    public int Revision { get; private set; }
    public int OwnedColumns=>counts.Values.Sum();
    public bool Covers(ColumnPos p)
    {
        int x=p.X-(X>>5),z=p.Z-(Z>>5);
        return (uint)x<Width && (uint)z<Height && Steps[z*Width+x]!=0;
    }

    internal static ColumnPos Region(HorizonTile t)=>new(t.X/HorizonTile.MaxSize,t.Z/HorizonTile.MaxSize);
    internal static bool TryCoverageBufferLength(int width,int height,out int bytes)
    {
        bytes=0;
        if (width<=0 || height<=0) return false;
        long pixels=(long)width*height;
        if (pixels>Array.MaxLength/(4L*sizeof(ushort))) return false;
        bytes=(int)(pixels*4*sizeof(ushort));
        return true;
    }

    // Native range culling uses horizontal distance. A section below a flying
    // camera can pass that test even when the native projection clips it.
    internal static bool InsideNativeRange(double dx,double dy,double dz,int native,float farPlane)
    {
        double limit=Math.Min(native,farPlane)*0.9;
        return dx*dx+dy*dy+dz*dz<limit*limit;
    }

    // Upload replaces one entire GPU tile, even when only a single column
    // changed. Preserve its usable cells until the replacements are ready.
    internal static bool CanReplace(byte[]? oldMask,int[]? oldVersions,byte[]? nextMask,int[]? nextVersions,bool hasFaces)
    {
        if (nextMask==null) return true;
        for (int i=0;i<nextMask.Length;i++)
        {
            byte oldQuality=oldMask?[i]??2;
            if (oldQuality==0 || nextMask[i]==2) continue;
            if (nextMask[i]==1)
            {
                if (!hasFaces || oldQuality==2) return false;
            }
            else if ((nextVersions?[i]??0)<=(oldVersions?[i]??0)) return false;
        }
        return true;
    }

    internal static bool CanHandOff(HorizonTile child,byte[]? childMask,int[]? childVersions,byte[] parentMask,int[]? parentVersions)
    {
        int parentSpan=(int)Math.Sqrt(parentMask.Length);
        int span=child.Size/32,x0=child.X/32&(parentSpan-1),z0=child.Z/32&(parentSpan-1);
        for (int z=0;z<span;z++) for (int x=0;x<span;x++)
        {
            int i=z*span+x,p=(z0+z)*parentSpan+x0+x;
            if ((childMask?[i]??2)>0 && parentMask[p]==0 || (childVersions?[i]??0)>(parentVersions?[p]??0)) return false;
        }
        return true;
    }

    public HashSet<ColumnPos>? Select(HorizonView view, Dictionary<HorizonTile, byte[]?> ready, Dictionary<HorizonTile,int[]> versions,
        HashSet<ColumnPos>? changed=null)
    {
        if (layout?.Selected != view.Selected)
        {
            if (layout==null || layout.Bounds!=view.Bounds) changed=null;
            (X,Z,Width,Height)=view.Bounds;
            if (wanted.Length != (long)Width * Height)
            {
                wanted = new byte[Width * Height];
                Steps = new byte[wanted.Length];
                revisions = new int[wanted.Length];
                quality = new byte[wanted.Length];
            }
            else if (changed==null) Array.Clear(wanted);
            if (changed!=null)
                foreach (var tile in layout!.Tiles)
                {
                    if (view.Selected.Contains(tile)) continue;
                    SetWanted(tile,0);
                    changed.Add(Region(tile));
                }
            foreach (var t in view.Tiles)
            {
                if (changed!=null && layout!.Selected.Contains(t)) continue;
                SetWanted(t,(byte)t.Step);
                changed?.Add(Region(t));
            }
            layout=view;
        }

        if (changed==null)
        {
            Array.Clear(Steps); Array.Clear(revisions); Array.Clear(quality);
            Owners.Clear(); counts.Clear();
        }
        else
        {
            foreach (var region in changed)
            {
                int x0=region.X*64-(X>>5),z0=region.Z*64-(Z>>5),start=Math.Max(x0,0),end=Math.Min(x0+64,Width);
                if (start>=end) continue;
                for (int z=Math.Max(0,z0);z<Math.Min(Height,z0+64);z++)
                {
                    int i=z*Width+start;
                    Array.Clear(Steps,i,end-start); Array.Clear(revisions,i,end-start); Array.Clear(quality,i,end-start);
                }
            }
            foreach (var t in counts.Keys)
                if (changed.Contains(Region(t))) { counts.Remove(t); Owners.Remove(t); }
        }
        fallback.Clear();
        foreach (var (tile, mask) in ready)
        {
            if (changed!=null && !changed.Contains(Region(tile))) continue;
            if (view.Selected.Contains(tile)) Claim(tile, mask, versions.GetValueOrDefault(tile));
            else fallback.Add(tile);
        }
        fallback.Sort(static (a, b) => a.Size.CompareTo(b.Size));
        foreach (var t in fallback) Claim(t, ready[t],versions.GetValueOrDefault(t));
        foreach (var (tile, count) in counts)
            if (count>0) Owners.Add(tile);
        Revision++;
        return changed;
    }

    private void SetWanted(HorizonTile tile,byte step)
    {
        int x=(tile.X-X)/32, z=(tile.Z-Z)/32, span=tile.Size/32;
        for (int row=z;row<Math.Min(Height,z+span);row++)
            Array.Fill(wanted,step,row*Width+x,Math.Min(span,Width-x));
    }

    private void Claim(HorizonTile tile, byte[]? mask,int[]? versions)
    {
        int x0 = (tile.X - X) >> 5, z0 = (tile.Z - Z) >> 5, span = tile.Size / 32;
        int x1 = Math.Min(Width, x0 + span), z1 = Math.Min(Height, z0 + span);
        int owned = 0;
        for (int z = Math.Max(0, z0); z < z1; z++)
        for (int x = Math.Max(0, x0); x < x1; x++)
        {
            int i = z * Width + x;
            int local=(z-z0)*span+x-x0;
            if (wanted[i] == 0) continue;
            int revision=versions?[local]??0;
            byte available=mask?[local]??2; // 1 has ground but is waiting for native models.
            bool covered=available!=0;
            // A positive revision on a missing column withdraws a previously
            // drawn survey. A stale parent must not fill that cell again.
            if (covered ? revision<revisions[i] || revision==revisions[i] && available<=quality[i]
                        : revision==0 || revision<=revisions[i]) continue;
            if (Steps[i]!=0)
            {
                int previousSize=Steps[i]*32;
                counts[new((X+32*x)&-previousSize,(Z+32*z)&-previousSize,previousSize)]--;
            }
            Steps[i] = covered ? (byte)tile.Step : (byte)0;
            revisions[i]=revision;
            quality[i]=available;
            if (covered) owned++;
        }
        if (owned>0) counts[tile]=owned;
    }
}
