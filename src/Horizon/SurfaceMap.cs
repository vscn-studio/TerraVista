namespace TerraVista;

internal readonly record struct MapArea(int X, int Z, int EndX, int EndZ)
{
    public bool Contains(ColumnPos page) => page.X>=X && page.X<EndX && page.Z>=Z && page.Z<EndZ;
}

internal sealed record MapPalette(int[]? Colors, int WaterEdge);

// Each page matches one 3x3 group in the native map. The UI publishes its
// viewport; only the terrain worker reads the store or rasterizes a page.
internal sealed class SurfaceMap(int mapX,int mapZ)
{
    internal const int Columns=3, Size=32*Columns;
    private const int Stride=Size+2;
    private readonly object gate=new();
    private readonly Queue<ColumnPos> work=[];
    private readonly HashSet<ColumnPos> queued=[];
    private readonly HashSet<ColumnPos> populated=[];
    private readonly Dictionary<ColumnPos,int[]?> ready=[];
    private MapArea area;
    private MapPalette? palette;
    private SurfacePoint[]? samples;

    public void SetView(MapArea next, MapPalette? style)
    {
        lock (gate)
        {
            if (area==next && ReferenceEquals(style,palette)) return;
            if (!ReferenceEquals(style,palette)) { area=default; queued.Clear(); ready.Clear(); populated.Clear(); }
            else
            {
                queued.RemoveWhere(p=>!next.Contains(p));
                populated.RemoveWhere(p=>!next.Contains(p));
                foreach (var p in ready.Keys.Where(p=>!next.Contains(p)).ToArray()) ready.Remove(p);
            }
            for (int z=next.Z; z<next.EndZ; z++)
            for (int x=next.X; x<next.EndX; x++)
            {
                var p=new ColumnPos(x,z);
                if (!area.Contains(p)) queued.Add(p);
            }
            work.Clear();
            int cx=(next.X+next.EndX-1)/2, cz=(next.Z+next.EndZ-1)/2;
            foreach (var p in queued.OrderBy(p=>Math.Abs(p.X-cx)+Math.Abs(p.Z-cz))) work.Enqueue(p);
            area=next; palette=style;
        }
    }

    public void Invalidate(ColumnPos column)
    {
        lock (gate)
        {
            if (palette==null) return;
            // Relief and shorelines also sample a one-block border.
            for (int z=Math.Max(0,column.Z-1)/Columns; z<=(column.Z+1)/Columns; z++)
            for (int x=Math.Max(0,column.X-1)/Columns; x<=(column.X+1)/Columns; x++)
            {
                var p=new ColumnPos(x,z);
                if (area.Contains(p) && queued.Add(p)) { ready.Remove(p); work.Enqueue(p); }
            }
        }
    }

    public bool ProcessNext(SurfaceStore store)
    {
        ColumnPos page;
        MapPalette style;
        lock (gate)
        {
            if (palette==null || ready.Count>=8 || !work.TryDequeue(out page)) return false;
            queued.Remove(page);
            style=palette;
        }
        var pixels=Rasterize(store,page,style);
        lock (gate)
        {
            if (area.Contains(page) && ReferenceEquals(style,palette))
            {
                if (pixels!=null || populated.Contains(page)) ready[page]=pixels;
                else ready.Remove(page);
            }
        }
        return true;
    }

    public bool TryTake(out ColumnPos page, out int[]? pixels)
    {
        lock (gate)
        {
            if (ready.Count==0) { page=default; pixels=null; return false; }
            var first=ready.First();
            page=first.Key; pixels=first.Value; ready.Remove(page);
            if (pixels==null) populated.Remove(page); else populated.Add(page);
            return true;
        }
    }

    private int[]? Rasterize(SurfaceStore store, ColumnPos page, MapPalette style)
    {
        int cx=page.X*Columns, cz=page.Z*Columns;
        bool covered=false;
        for (int z=0;z<Columns && !covered;z++)
        for (int x=0;x<Columns;x++)
        {
            var pos=new ColumnPos(cx+x,cz+z);
            covered |= pos.InWorld(mapX,mapZ) && store.HasCoverage(pos);
        }
        if (!covered) return null;

        samples??=new SurfacePoint[Stride*Stride];
        Array.Clear(samples);
        for (int dz=-1; dz<=Columns; dz++)
        for (int dx=-1; dx<=Columns; dx++)
        {
            var pos=new ColumnPos(cx+dx,cz+dz);
            if (!pos.InWorld(mapX,mapZ)) continue;
            var col=store.Get(pos,surfaceOnly:true);
            if (col==null) continue;
            for (int z=Math.Max(-1,dz*32); z<Math.Min(Size+1,(dz+1)*32); z++)
            for (int x=Math.Max(-1,dx*32); x<Math.Min(Size+1,(dx+1)*32); x++)
            {
                var ground=col.Sample(x,z);
                var cover=col.CoverAt(x,z);
                samples[(z+1)*Stride+x+1]=cover.Height>ground.Height ? cover : ground;
            }
        }
        int[]? pixels=null;
        for (int z=0;z<Size;z++)
        for (int x=0;x<Size;x++)
        {
            int i=(z+1)*Stride+x+1;
            var point=samples[i];
            if (point.Height==0) continue;
            int id=Math.Abs(point.Material), rgb=point.Rgb;
            int color=(rgb>>16) | (rgb&0xff00) | ((rgb&255)<<16);
            if (style.Colors is {} colors)
            {
                if ((uint)id>=colors.Length) continue;
                color=colors[id];
                if (point.Material<0 && (Land(i-1) || Land(i+1) || Land(i-Stride) || Land(i+Stride))) color=style.WaterEdge;
            }
            float delta=0;
            if (point.Material>=0)
            {
                float nw=Rise(i-Stride-1), w=Rise(i-1), n=Rise(i-Stride);
                int sign=Math.Sign(nw)+Math.Sign(w)+Math.Sign(n);
                delta=Math.Sign(sign)*(0.08f+Math.Min(0.4f,Math.Max(Math.Abs(nw),Math.Max(Math.Abs(w),Math.Abs(n)))*0.08f));
            }
            int Shade(int channel) => Math.Clamp((int)((color>>channel & 255)*(1+delta)),0,255)<<channel;
            (pixels??=new int[Size*Size])[z*Size+x]=unchecked((int)0xff000000)|Shade(0)|Shade(8)|Shade(16);
            float Rise(int k) => samples[k].Height==0 ? 0 : point.Height-samples[k].Height;
        }
        return pixels;
        bool Land(int i) => samples[i].Height>0 && samples[i].Material>=0;
    }
}
