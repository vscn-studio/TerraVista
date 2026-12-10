namespace TerraVista;

// One owner per chunk footprint. A newly selected LOD may initially have only
// part of its data. Keep either its old children or its old parent in the gaps.
internal sealed class HorizonOwnership
{
    private HorizonView? layout;
    private byte[] wanted = [];
    private int[] revisions = [];
    private byte[] quality = [];
    private byte[] fidelity = [];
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

    internal bool FillsGap(TileGeometry mesh)
    {
        int span=mesh.Tile.Step;
        for (int z=0;z<span;z++)
        for (int x=0;x<span;x++)
        {
            int i=z*span+x;
            if (mesh.ColumnCoverage?[i]==0 || mesh.Revisions?[i]<0) continue;
            if (!Covers(new((mesh.Tile.X>>5)+x,(mesh.Tile.Z>>5)+z))) return true;
        }
        return false;
    }

    internal static ColumnPos Region(HorizonTile t)=>new(t.X/HorizonTile.MaxSize,t.Z/HorizonTile.MaxSize);
    internal static bool TryCoverageBufferLength(int width,int height,out int bytes)
    {
        bytes=0;
        if (width<=0 || height<=0) return false;
        long pixels=(long)width*height;
        if (pixels>Array.MaxLength/4) return false;
        bytes=(int)(pixels*4);
        return true;
    }

    // Native range culling uses horizontal distance. A section below a flying
    // camera can pass that test even when the native projection clips it.
    internal static bool InsideNativeFarPlane(double dx,double dy,double dz,float farPlane)
    {
        return dx*dx+dy*dy+dz*dz<(double)farPlane*farPlane;
    }

    // Upload replaces one entire GPU tile, even when only a single column
    // changed. Preserve its usable cells until the replacements are ready.
    internal static bool CanReplace(byte[]? oldMask,int[]? oldVersions,byte[]? nextMask,int[]? nextVersions,bool hasFaces,bool allowCoarser=false,
        byte[]? oldSamples=null,byte[]? nextSamples=null,int fittingSurveyStep=0)
    {
        int count=nextMask?.Length??nextVersions?.Length??oldMask?.Length??oldVersions?.Length??nextSamples?.Length??oldSamples?.Length??0;
        for (int i=0;i<count;i++)
        {
            int oldVersion=oldVersions?[i]??0,nextVersion=nextVersions?[i]??0;
            byte oldQuality=oldVersion<0 ? (byte)0 : oldMask?[i]??2;
            byte nextQuality=nextVersion<0 ? (byte)0 : nextMask?[i]??2;
            if (nextVersion<0)
            {
                if (-nextVersion<Math.Abs(oldVersion) || oldQuality>0 && -nextVersion<=Math.Abs(oldVersion)) return false;
                continue;
            }
            // A rebuild can temporarily contain no faces while its block models
            // or source columns are still arriving. Keep the published tile until
            // a drawable replacement is ready. Only the explicit withdrawal
            // branch above may remove previously visible coverage.
            if (!hasFaces && nextMask!=null && nextQuality>0 && oldQuality>0) return false;
            // No faces from a newer observation can mean models are pending.
            // Only an explicit withdrawal is allowed to erase old geometry.
            if (nextQuality==0) { if (oldQuality>0 || oldVersion<0) return false; continue; }
            if (nextVersion<Math.Abs(oldVersion) || oldVersion<0 && nextVersion==Math.Abs(oldVersion)) return false;
            byte nextStep=nextSamples?[i]??0;
            // Survey mesh quality 2 at a sampled step requires a local
            // comparison with exact terrain, including model/interval tests.
            bool verified=nextQuality==2 && nextStep>1 && nextStep<=fittingSurveyStep;
            if(oldQuality>0 && nextVersion==oldVersion &&
                (nextQuality<oldQuality || !verified && LosesFidelity(oldSamples?[i]??0,nextStep))) return false;
            if (oldQuality==0 || nextQuality==2) continue;
            if (!hasFaces || oldQuality==2 && !allowCoarser) return false;
        }
        return true;
    }

    internal static bool CanHandOff(HorizonTile child,byte[]? childMask,int[]? childVersions,byte[] parentMask,int[]? parentVersions,
        byte[]? childSamples=null,byte[]? parentSamples=null,bool allowCoarser=false)
    {
        int parentSpan=(int)Math.Sqrt(parentMask.Length);
        int span=child.Size/32,x0=child.X/32&(parentSpan-1),z0=child.Z/32&(parentSpan-1);
        for (int z=0;z<span;z++) for (int x=0;x<span;x++)
        {
            int i=z*span+x,p=(z0+z)*parentSpan+x0+x;
            int childVersion=childVersions?[i]??0,parentVersion=parentVersions?[p]??0;
            bool childCovered=childVersion>=0 && (childMask?[i]??2)>0;
            if ((childCovered || childVersion<0) && parentMask[p]==0 && parentVersion>=0 ||
                Math.Abs(childVersion)>Math.Abs(parentVersion) ||
                childVersion<0 && parentVersion>=0 && -childVersion==parentVersion) return false;
            bool sampledFallback=allowCoarser && parentMask[p]==1;
            if(childCovered && childVersion==parentVersion && parentMask[p]<(childMask?[i]??2) && !sampledFallback) return false;
            if(childCovered && childVersion==parentVersion && LosesFidelity(childSamples?[i]??0,parentSamples?[p]??0) && !sampledFallback) return false;
        }
        return true;
    }

    private static bool LosesFidelity(byte previous,byte next)=>previous>0 && (next==0 || next>previous);

    internal static bool CanPublish(HorizonView view,TileGeometry next,byte[]? previousMask,int[]? previousVersions,byte[]? previousSamples)=>
        CanReplace(previousMask,previousVersions,next.ColumnCoverage,next.Revisions,next.SurfaceTriangles>0,
            allowCoarser:!view.Refines(next.Tile),oldSamples:previousSamples,nextSamples:next.SampleSteps,
            fittingSurveyStep:FittingSurveyStep(view,next));

    internal static int FittingSurveyStep(HorizonView view,TileGeometry mesh)
    {
        if(!mesh.Survey || view.ProjectionScale<=0 || view.AtNativeHandoff(mesh.Tile)) return 0;
        int step=view.SurveyResolution(mesh.Tile);
        double distance=view.SurfaceDistance(mesh.Tile.X,mesh.Tile.Z,mesh.Tile.Size,mesh.MinY,mesh.MaxY);
        return view.ProjectedPixels(step,distance)<=WorldSurvey.VoxelPixels ? step : 0;
    }

    // Shared by the renderer and the streaming regression harness. GPU-backed
    // parents must be published before any child is retired; ownership is then
    // selected before dropping unused resources under memory pressure.
    public HashSet<ColumnPos>? SelectRenderable(HorizonView view,Dictionary<HorizonTile,byte[]?> ready,
        Dictionary<HorizonTile,int[]> versions,Dictionary<HorizonTile,byte[]> samples,
        Func<HorizonTile,bool> uploaded,HashSet<ColumnPos> changed,bool layoutChanged,bool needsSpace,Action<HorizonTile> release)
    {
        fallback.Clear();
        if(!view.Overview)
            foreach(var (tile,mask) in ready)
            {
                var parent=view.SurveyTile(ColumnPos.At(tile.X,tile.Z));
                if(tile.Size>=parent.Size || view.Refines(tile) || !layoutChanged && !changed.Contains(Region(tile))) continue;
                if(uploaded(parent) && ready.TryGetValue(parent,out var broad) && broad!=null &&
                    CanHandOff(tile,mask,versions.GetValueOrDefault(tile),broad,versions.GetValueOrDefault(parent),
                        samples.GetValueOrDefault(tile),samples.GetValueOrDefault(parent),allowCoarser:!view.Refines(parent))) fallback.Add(tile);
            }
        foreach(var tile in fallback) { changed.Add(Region(tile)); release(tile); }
        var updates=Select(view,ready,versions,changed,samples);
        fallback.Clear();
        foreach(var tile in ready.Keys)
            if(needsSpace && !Owners.Contains(tile)) fallback.Add(tile);
        foreach(var tile in fallback) release(tile);
        return updates;
    }

    public HashSet<ColumnPos>? Select(HorizonView view, Dictionary<HorizonTile, byte[]?> ready, Dictionary<HorizonTile,int[]> versions,
        HashSet<ColumnPos>? changed=null,Dictionary<HorizonTile,byte[]>? samples=null)
    {
        // Allocate coverage for available geometry, not an empty radius of
        // millions of columns. Root alignment amortizes streaming growth.
        var bounds=ReadyBounds(view,ready.Keys);
        if(Width>0 && X>=view.Bounds.X && Z>=view.Bounds.Z &&
            X+Width*32<=view.Bounds.X+view.Bounds.Width*32 && Z+Height*32<=view.Bounds.Z+view.Bounds.Height*32 &&
            X<=bounds.X && Z<=bounds.Z && X+Width*32>=bounds.X+bounds.Width*32 && Z+Height*32>=bounds.Z+bounds.Height*32 &&
            Width<=bounds.Width+128 && Height<=bounds.Height+128) bounds=(X,Z,Width,Height);
        bool moved=(X,Z,Width,Height)!=bounds;
        if (layout==null || !layout.HasSameSelectedTiles(view) || moved)
        {
            if (layout==null || moved) changed=null;
            (X,Z,Width,Height)=bounds;
            if (wanted.Length != (long)Width * Height)
            {
                wanted = new byte[Width * Height];
                Steps = new byte[wanted.Length];
                revisions = new int[wanted.Length];
                quality = new byte[wanted.Length];
                fidelity = new byte[wanted.Length];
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
            Array.Clear(Steps); Array.Clear(revisions); Array.Clear(quality); Array.Clear(fidelity);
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
                    Array.Clear(Steps,i,end-start); Array.Clear(revisions,i,end-start); Array.Clear(quality,i,end-start); Array.Clear(fidelity,i,end-start);
                }
            }
            foreach (var t in counts.Keys)
                if (changed.Contains(Region(t))) { counts.Remove(t); Owners.Remove(t); }
        }
        fallback.Clear();
        foreach (var (tile, mask) in ready)
        {
            if (changed!=null && !changed.Contains(Region(tile))) continue;
            if (view.Selected.Contains(tile)) Claim(tile, mask, versions.GetValueOrDefault(tile),samples?.GetValueOrDefault(tile));
            else fallback.Add(tile);
        }
        fallback.Sort(static (a, b) => a.Size.CompareTo(b.Size));
        foreach (var t in fallback) Claim(t, ready[t],versions.GetValueOrDefault(t),samples?.GetValueOrDefault(t));
        foreach (var (tile, count) in counts)
            if (count>0) Owners.Add(tile);
        Revision++;
        return changed;
    }

    private void SetWanted(HorizonTile tile,byte step)
    {
        int x=(tile.X-X)/32, z=(tile.Z-Z)/32, span=tile.Size/32;
        int left=Math.Max(0,x),right=Math.Min(Width,x+span);
        if(left>=right) return;
        for (int row=Math.Max(0,z);row<Math.Min(Height,z+span);row++)
            Array.Fill(wanted,step,row*Width+left,right-left);
    }

    private static (int X,int Z,int Width,int Height) ReadyBounds(HorizonView view,IEnumerable<HorizonTile> ready)
    {
        var limit=view.Bounds;
        int right=limit.X+limit.Width*32,bottom=limit.Z+limit.Height*32;
        int x0=right,z0=bottom,x1=limit.X,z1=limit.Z;
        foreach(var t in ready)
        {
            if(t.X>=right || t.Z>=bottom || t.X+t.Size<=limit.X || t.Z+t.Size<=limit.Z) continue;
            x0=Math.Min(x0,t.X); z0=Math.Min(z0,t.Z);
            x1=Math.Max(x1,t.X+t.Size); z1=Math.Max(z1,t.Z+t.Size);
        }
        if(x0>=x1 || z0>=z1) return (limit.X,limit.Z,Math.Min(1,limit.Width),Math.Min(1,limit.Height));
        const int root=HorizonTile.MaxSize;
        x0=Math.Max(limit.X,x0 & -root); z0=Math.Max(limit.Z,z0 & -root);
        x1=Math.Min(right,(x1+root-1)&-root); z1=Math.Min(bottom,(z1+root-1)&-root);
        return (x0,z0,(x1-x0)/32,(z1-z0)/32);
    }

    private void Claim(HorizonTile tile, byte[]? mask,int[]? versions,byte[]? samples)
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
            int version=versions?[local]??0;
            int revision=Math.Abs(version);
            byte available=mask?[local]??2; // 1 has ground but is waiting for native models.
            bool covered=available!=0 && version>=0;
            byte sample=samples?[local]??0;
            if (!covered && version>=0) continue;
            // Only a source withdrawal can erase an older mesh. Missing models
            // and partial remeshes retain the previous drawable coverage.
            bool finer=sample>0 && (fidelity[i]==0 || sample<fidelity[i]);
            if (covered ? revision<revisions[i] || revision==revisions[i] &&
                            (quality[i]==byte.MaxValue || available<quality[i] || LosesFidelity(fidelity[i],sample) ||
                                !finer && available==quality[i])
                        : revision==0 || revision<revisions[i] || revision==revisions[i] && quality[i]==byte.MaxValue) continue;
            if (Steps[i]!=0)
            {
                int previousSize=Steps[i]*32;
                counts[new((X+32*x)&-previousSize,(Z+32*z)&-previousSize,previousSize)]--;
            }
            Steps[i] = covered ? (byte)tile.Step : (byte)0;
            revisions[i]=revision;
            // A withdrawal wins ties over any stale covered tile.
            quality[i]=covered ? available : byte.MaxValue;
            fidelity[i]=covered ? sample : (byte)0;
            if (covered) owned++;
        }
        if (owned>0) counts[tile]=owned;
    }
}
