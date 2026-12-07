namespace TerraVista;

internal readonly record struct HorizonTile(int X, int Z, int Size)
{
    public const int MinSize = 32, MaxSize = 2048, Cells = 32;
    public int Step => Size / Cells;
    public HorizonTile Parent => new(X & - (Size * 2), Z & - (Size * 2), Size * 2);
    public double Distance(double x,double z) => Math.Sqrt(DistanceSquared(x,z));
    public double DistanceSquared(double x, double z, int margin=0)
    {
        double dx = Math.Max(Math.Max(X - x, x - (X + Size))-margin, 0);
        double dz = Math.Max(Math.Max(Z - z, z - (Z + Size))-margin, 0);
        return dx * dx + dz * dz;
    }
    public bool Intersects(int x0, int z0, int x1, int z1) =>
        X <= x1 && Z <= z1 && X + Size >= x0 && Z + Size >= z0;
}

internal sealed class HorizonView
{
    public const int PatchWidth=8;
    public const int PatchTimeout=15000;
    public const int ColumnTimeout=75000;
    // The plan is reused until the camera leaves its 32-block column.
    private const int CameraMargin=16;
    public readonly ColumnPos[] Patches;
    public readonly ColumnPos[] AheadPatches;
    public readonly int RequestRadius;
    public bool HasPreload=>!Overview && RequestRadius>halfWidth;
    private readonly int halfWidth;
    public readonly HorizonTile[] Tiles;
    public readonly (int X,int Z,int Width,int Height) Bounds;
    public readonly HashSet<HorizonTile> Selected;
    public readonly HorizonTile[] BuildOrder;
    public readonly HashSet<HorizonTile> Resident;
    public readonly ColumnPos[] Requests;
    public readonly int CenterX, CenterZ, Native, MapX, MapZ, Altitude, CullRadius;
    public readonly bool Overview;
    public readonly float FineModelDistance;
    public readonly float FarModelDistance;
    internal readonly int ProjectionScale;
    private readonly double forwardX, forwardZ;
    private readonly double focusDistance, horizontalWeight;
    private readonly bool elevated;

    // The view center is snapped to a chunk. Keep a margin for the real camera
    // and protruding branches. The shader fades only the extra native LOD0 mesh.
    public bool NeedsFineModels(HorizonTile tile) => Altitude<FineModelDistance && FineModelDistance>0 &&
        tile.Distance(CenterX,CenterZ)<=FineModelDistance*0.8+32;
    // The native far pool omits the interior of collapse-material foliage.
    // Use the nearest edge and account for snapping the camera to a column.
    public bool UsesFarModels(HorizonTile tile) =>
        tile.DistanceSquared(CenterX,CenterZ,CameraMargin)>(double)FarModelDistance*FarModelDistance;

    public double Priority(int px, int pz)
    {
        double dx = px - CenterX, dz = pz - CenterZ;
        double distance = Math.Sqrt(dx*dx+dz*dz);
        if (!elevated) return distance - horizontalWeight * (dx*forwardX+dz*forwardZ);
        double fx=dx-focusDistance*forwardX, fz=dz-focusDistance*forwardZ;
        return Math.Sqrt(fx*fx+fz*fz) + 0.12*distance;
    }
    public double RequestPriority(ColumnPos pos)
    {
        int x=pos.X*32+16,z=pos.Z*32+16;
        double dx=x-CenterX,dz=z-CenterZ;
        double distance=Math.Sqrt(dx*dx+dz*dz);
        // Native chunks already cover the interior. Spend the first worldgen
        // slots on continuous coverage just beyond the visible native edge.
        return Priority(x,z)+(elevated ? 0 : 3*Math.Clamp(Native+16-distance,0,128));
    }
    internal static int VolumeRadius(int native)=>Math.Max(1024,native+384);
    public bool UsesDetailedMesh(HorizonTile tile)=>tile.Step<8 || tile.Step==8 &&
        Altitude<VolumeRadius(Native) && tile.Distance(CenterX,CenterZ)<=VolumeRadius(Native);
    public bool DetailedAt(int x,int z,int step)=>step<8 || step==8 && UsesDetailedMesh(new(x & -256,z & -256,256));
    // Approximate the projected width of one block at the nearest edge.
    public int ProfileStride(HorizonTile tile)
    {
        if (Overview || ProjectionScale<=0 || tile.Step<8) return 0;
        double distance=tile.Distance(CenterX,CenterZ);
        if (distance<Math.Max(VolumeRadius(Native)+256,2*ProjectionScale)) return 0;
        return distance>=8*ProjectionScale ? 8 : distance>=4*ProjectionScale ? 4 : 2;
    }
    public bool NeedsVolume(ColumnPos p)
    {
        double dx=p.X*32+16-CenterX,dz=p.Z*32+16-CenterZ;
        double d=Math.Sqrt(dx*dx+dz*dz);
        return !IsAhead(p) && Altitude<VolumeRadius(Native) && d>=Math.Max(0,Native*0.72-64) &&
            d<=VolumeRadius(Native) && StepAt(p.X*32,p.Z*32,64)<=8;
    }

    public int StepAt(int x, int z, int fallback)
    {
        for (int s=HorizonTile.MinSize; s<=HorizonTile.MaxSize; s*=2)
            if (Selected.Contains(new(x & -s,z & -s,s))) return s / HorizonTile.Cells;
        return fallback;
    }

    public int BorderStep(HorizonTile tile,int side,int along)
    {
        int x=side==0 ? tile.X-1 : side==1 ? tile.X+tile.Size : tile.X+along;
        int z=side==2 ? tile.Z-1 : side==3 ? tile.Z+tile.Size : tile.Z+along;
        return StepAt(x,z,tile.Step);
    }

    public (int Step,int Profile) BorderDetail(HorizonTile tile,int side,int along)
    {
        int x=side==0 ? tile.X-1 : side==1 ? tile.X+tile.Size : tile.X+along;
        int z=side==2 ? tile.Z-1 : side==3 ? tile.Z+tile.Size : tile.Z+along;
        int step=StepAt(x,z,tile.Step), size=step*HorizonTile.Cells;
        return (step,ProfileStride(new(x & -size,z & -size,size)));
    }

    public HorizonView(int x, int z, int radius, int native, double forwardX, double forwardZ,
        int mapX, int mapZ, bool assistance, int serverLimit = 32768, float fineModelDistance = 0, int altitude=0,
        bool overview=false, double pitch=0, int heightAboveGround=0, int preloadBlocks=0,HorizonView? previous=null,
        float farModelDistance=float.PositiveInfinity,int projectionScale=0)
    {
        CenterX=x; CenterZ=z; Native=native;
        MapX=mapX=mapX/32*32; MapZ=mapZ=mapZ/32*32; Altitude=altitude; Overview=overview; halfWidth=radius;
        CullRadius=overview ? (int)Math.Ceiling(radius*Math.Sqrt(2))+64 : radius;
        FineModelDistance=fineModelDistance;
        FarModelDistance=farModelDistance;
        ProjectionScale=projectionScale;
        this.forwardX=forwardX;
        this.forwardZ=forwardZ;
        double horizontal=Math.Max(0,Math.Cos(pitch));
        horizontalWeight=0.85*horizontal;
        elevated=heightAboveGround>=96 && pitch < -Math.PI/36;
        if (elevated)
            focusDistance=Math.Min(Math.Min(radius,serverLimit)*0.9,heightAboveGround*horizontal/-Math.Sin(pitch));
        var tiles = new List<HorizonTile>();

        void Visit(HorizonTile t)
        {
            double near = t.Distance(x, z);
            if ((!overview && t.DistanceSquared(x,z,CameraMargin)>(double)radius*radius) ||
                t.X >= mapX || t.Z >= mapZ || t.X + t.Size <= 0 || t.Z + t.Size <= 0) return;
            near=Math.Sqrt(near*near+(double)altitude*altitude);
            double far=Math.Sqrt(Math.Pow(Math.Max(Math.Abs(t.X-x),Math.Abs(t.X+t.Size-x)),2)+
                Math.Pow(Math.Max(Math.Abs(t.Z-z),Math.Abs(t.Z+t.Size-z)),2));
            bool handoff=far>=Math.Max(0,native*0.72-64);
            // Face detail is independent of tile size. Limit the amount of
            // exact geometry rebuilt and uploaded for a single column edit.
            if (t.Size > HorizonTile.MinSize && (t.Size>512 || (near<t.Size*2.5 && (handoff || t.Size>256)) ||
                handoff && t.Size>128 && near<=VolumeRadius(native) ||
                handoff && (near<native+112 || t.Size>64 && near<native+224)))
            {
                int s = t.Size / 2;
                Visit(new(t.X, t.Z, s)); Visit(new(t.X + s, t.Z, s));
                Visit(new(t.X, t.Z + s, s)); Visit(new(t.X + s, t.Z + s, s));
            }
            else tiles.Add(t);
        }

        if (previous!=null && previous.CenterX==x && previous.CenterZ==z && previous.halfWidth==radius &&
            previous.Native==native && previous.Altitude==altitude && previous.Overview==overview &&
            previous.MapX==mapX && previous.MapZ==mapZ)
        {
            Tiles=previous.Tiles; Selected=previous.Selected; Resident=previous.Resident; Bounds=previous.Bounds;
        }
        else
        {
            int tileReach=radius+CameraMargin;
            for (int iz = (z - tileReach) & -HorizonTile.MaxSize; iz <= z + tileReach; iz += HorizonTile.MaxSize)
            for (int ix = (x - tileReach) & -HorizonTile.MaxSize; ix <= x + tileReach; ix += HorizonTile.MaxSize)
                Visit(new(ix, iz, HorizonTile.MaxSize));
            Tiles=tiles.ToArray();
            if (Tiles.Length>0)
            {
                int x0=Tiles.Min(t=>t.X), z0=Tiles.Min(t=>t.Z);
                Bounds=(x0,z0,(Math.Min(mapX,Tiles.Max(t=>t.X+t.Size))-x0)/32,
                    (Math.Min(mapZ,Tiles.Max(t=>t.Z+t.Size))-z0)/32);
            }
            Selected = [.. Tiles];
            Resident = [.. Selected];
            foreach (var t in Tiles)
            {
                var p=t;
                while (p.Size<HorizonTile.MaxSize) { p=p.Parent; Resident.Add(p); }
            }
        }
        // Keep previously uploaded ancestors while a leaf is loading. Build current leaves
        // first so an incoming column does not trigger a remesh of a 2048-block ancestor.
        BuildOrder=Tiles.OrderBy(t=>Priority(t.X+t.Size/2,t.Z+t.Size/2)).ToArray();
        RequestRadius=Math.Min(overview ? (int)Math.Ceiling(radius*Math.Sqrt(2)) : radius+preloadBlocks,serverLimit);
        if (!assistance) { Requests=[]; Patches=[]; AheadPatches=[]; return; }
        var detail=new List<ColumnPos>();
        int band=Math.Min(RequestRadius,VolumeRadius(native));
        for (int cz=Math.Max(0,(z-band)>>5);cz<=Math.Min((mapZ-1)>>5,(z+band)>>5);cz++)
        for (int cx=Math.Max(0,(x-band)>>5);cx<=Math.Min((mapX-1)>>5,(x+band)>>5);cx++)
            if (CanRequest(new(cx,cz)) && NeedsVolume(new(cx,cz))) detail.Add(new(cx,cz));
        Requests=detail.OrderBy(RequestPriority).ToArray();

        int span=PatchWidth*32;
        var patches=new List<ColumnPos>();
        int reach=(overview ? Math.Min(radius,RequestRadius) : RequestRadius)+CameraMargin;
        for (int pz=Math.Max(0,(z-reach)&-span);pz<mapZ && pz<=z+reach;pz+=span)
        for (int px=Math.Max(0,(x-reach)&-span);px<mapX && px<=x+reach;px+=span)
        {
            double nearSquared=new HorizonTile(px,pz,span).DistanceSquared(x,z,CameraMargin);
            if (nearSquared<=(double)RequestRadius*RequestRadius && (overview || nearSquared<=(double)radius*radius ||
                InPreloadDirection(px+span/2-x,pz+span/2-z,span))) patches.Add(ColumnPos.At(px,pz));
        }
        Patches=patches.OrderBy(p=>Priority(p.X*32+span/2,p.Z*32+span/2)).ToArray();
        AheadPatches=overview || RequestRadius<=radius ? [] : Patches.Where(IsAheadPatch).ToArray();
    }

    public bool IsAheadPatch(ColumnPos p) => !Overview &&
        new HorizonTile(p.X*32,p.Z*32,PatchWidth*32).DistanceSquared(CenterX,CenterZ,CameraMargin)>(double)halfWidth*halfWidth;
    public bool IsAhead(ColumnPos p)
    {
        return !Overview && new HorizonTile(p.X*32,p.Z*32,32)
            .DistanceSquared(CenterX,CenterZ,CameraMargin)>(double)halfWidth*halfWidth;
    }
    private bool InPreloadDirection(double dx,double dz,int margin) =>
        horizontalWeight<0.22 || dx*forwardX+dz*forwardZ+margin>=0.5*Math.Sqrt(dx*dx+dz*dz);

    public bool CanRequest(ColumnPos p)
    {
        if (!p.InWorld(MapX,MapZ)) return false;
        double dx=p.X*32+16-CenterX,dz=p.Z*32+16-CenterZ;
        double squared=new HorizonTile(p.X*32,p.Z*32,32).DistanceSquared(CenterX,CenterZ,CameraMargin);
        return squared<=(double)RequestRadius*RequestRadius && (Overview ? Math.Max(Math.Abs(dx),Math.Abs(dz))<=halfWidth+16+CameraMargin :
            squared<=(double)halfWidth*halfWidth || InPreloadDirection(dx,dz,0));
    }
}
