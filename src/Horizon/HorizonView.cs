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
    public readonly HorizonTile[] SurveyPages;
    public readonly HorizonTile[] DetailPages;
    public readonly HorizonTile[] SurveyTiles;
    public readonly HashSet<HorizonTile> SurveySelected;
    public readonly bool SurveyAssistance;
    // Cached observations need the same distant mesh path without a server
    // survey channel. Assistance controls network requests, not local display.
    public readonly bool SurveyRendering;
    public readonly HashSet<HorizonTile> Resident;
    public readonly ColumnPos[] Requests;
    public readonly int CenterX, CenterZ, Native, MapX, MapZ, Altitude, CullRadius, Heading, Pitch;
    public readonly bool Overview, FullWorldLoad;
    public readonly float FineModelDistance;
    public readonly float FarModelDistance;
    internal readonly int ProjectionScale;
    internal readonly int CameraHeight;
    internal readonly int DetailRadius;
    internal static int RefinementRange(int native)=>Math.Max(768,native+384);
    public int RefinementRadius=>Math.Max(RefinementRange(Native),DetailRadius+128);
    private int VolumeRange=>Math.Max(VolumeRadius(Native),DetailRadius+128);
    public int PatchSlots=>SurveyAssistance ? 1 : RequestRadius>=8192 ? 4 : 2;
    private readonly double forwardX, forwardZ;
    private readonly double focusDistance, horizontalWeight;
    private readonly double pitchCos,pitchSin,halfFovX,halfFovY;
    private readonly int groundDepth;
    private readonly bool elevated;

    // The view center is snapped to a chunk. Keep a margin for the real camera
    // and protruding branches. The shader fades only the extra native LOD0 mesh.
    public bool NeedsFineModels(HorizonTile tile) => ProjectionScale>0
        ? ProjectedPixels(1,Math.Sqrt(tile.DistanceSquared(CenterX,CenterZ,CameraMargin)+(double)Altitude*Altitude))>=2
        : Altitude<FineModelDistance && FineModelDistance>0 && tile.Distance(CenterX,CenterZ)<=FineModelDistance*0.8+32;
    // The native far pool omits the interior of collapse-material foliage.
    // Use the nearest edge and account for snapping the camera to a column.
    public bool UsesFarModels(HorizonTile tile)
    {
        double distance=ProjectionScale>0 ? Math.Min(FarModelDistance,ProjectionScale/8d) : FarModelDistance;
        return tile.DistanceSquared(CenterX,CenterZ,CameraMargin)>distance*distance;
    }

    public double Priority(int px, int pz)
    {
        double dx = px - CenterX, dz = pz - CenterZ;
        double distance = Math.Sqrt(dx*dx+dz*dz);
        if (!elevated) return distance - horizontalWeight * (dx*forwardX+dz*forwardZ);
        double fx=dx-focusDistance*forwardX, fz=dz-focusDistance*forwardZ;
        return Math.Sqrt(fx*fx+fz*fz) + 0.12*distance;
    }
    internal double TilePriority(HorizonTile tile)
    {
        int centerX=tile.X+tile.Size/2,centerZ=tile.Z+tile.Size/2;
        double x=centerX-CenterX,z=centerZ-CenterZ;
        double forward=x*forwardX+z*forwardZ;
        double lateral=Math.Abs(-x*forwardZ+z*forwardX);
        double priority=Priority(centerX,centerZ);
        double depth=forward;
        if (halfFovX>0)
        {
            // Project the tile at the observed ground height. Include its diagonal
            // and the snapped camera/height margins. This orders work only.
            depth=forward*pitchCos-groundDepth*pitchSin;
            double vertical=-groundDepth*pitchCos-forward*pitchSin;
            double extent=0.707107*tile.Size+CameraMargin;
            double far=depth+extent*pitchCos+32*Math.Abs(pitchSin);
            if (far<=0 || lateral>far*halfFovX+extent ||
                Math.Abs(vertical)>far*halfFovY+extent*Math.Abs(pitchSin)+32*pitchCos) return priority;
        }
        else if (elevated || forward+tile.Size*0.5<=0 ||
            lateral>(ProjectionScale>0 ? 1.8 : 1.6)*Math.Max(1,forward)+tile.Size*0.5) return priority;
        double projectedWidth=(ProjectionScale>0 ? ProjectionScale : 128d)*tile.Size/Math.Max(tile.Size,depth);
        double visibleBonus=96+Math.Min(160,projectedWidth*0.2);
        return priority-visibleBonus;
    }
    internal bool SamePriorityOrder(HorizonView other) => CenterX==other.CenterX && CenterZ==other.CenterZ &&
        Heading==other.Heading && Pitch==other.Pitch && horizontalWeight==other.horizontalWeight &&
        elevated==other.elevated && focusDistance==other.focusDistance && groundDepth==other.groundDepth &&
        ProjectionScale==other.ProjectionScale && halfFovX==other.halfFovX && halfFovY==other.halfFovY;
    public double RequestPriority(ColumnPos pos)
    {
        int x=pos.X*32+16,z=pos.Z*32+16;
        double dx=x-CenterX,dz=z-CenterZ;
        double distance=Math.Sqrt(dx*dx+dz*dz);
        // Generate broad continuous coverage just beyond the visible native edge
        // before spending requests on columns already covered by native chunks.
        return Priority(x,z)+(elevated ? 0 : 3*Math.Clamp(Native+16-distance,0,128));
    }
    internal static int VolumeRadius(int native)=>Math.Max(1024,native+384);
    public bool UsesDetailedMesh(HorizonTile tile)=>tile.Step<8 || tile.Step==8 &&
        Altitude<VolumeRange && tile.Distance(CenterX,CenterZ)<=VolumeRange;
    public bool DetailedAt(int x,int z,int step)=>step<8 || step==8 && UsesDetailedMesh(new(x & -256,z & -256,256));
    // Approximate the projected width of one block at the nearest edge.
    public int ProfileStride(HorizonTile tile)
    {
        if (Overview || ProjectionScale<=0 || tile.Step<8) return 0;
        double distance=tile.Distance(CenterX,CenterZ);
        if (distance<Math.Max(VolumeRange+256,2*ProjectionScale)) return 0;
        return distance>=8*ProjectionScale ? 8 : distance>=4*ProjectionScale ? 4 : 2;
    }

    // Focal length is measured in framebuffer pixels, including FOV and zoom.
    // Keep the surrounding geometry at the same quality during camera rotation.
    internal double ProjectedPixels(double size,double distance)=>ProjectionScale*size/Math.Max(1,distance);

    internal bool HasSameSelectedTiles(HorizonView other)=>Selected.SetEquals(other.Selected);

    internal int FarSampleStep(HorizonTile tile)
    {
        if (ProjectionScale<=0) return FarSurface.Unit;
        double distance=Math.Sqrt(tile.DistanceSquared(CenterX,CenterZ,CameraMargin)+(double)Altitude*Altitude);
        int step=FarSurface.Unit;
        // Keep projected sampling at roughly one framebuffer pixel. Subpixel
        // far profiles cannot add stable visible contour detail, while they
        // multiply CPU mesh work and GPU fragment/geometry cost over large radii.
        while(step<32 && ProjectedPixels(step*2,distance)<=1.0) step*=2;
        return step;
    }

    internal double SurfaceDistance(int x,int z,int size,double minY,double maxY)
    {
        double dy=CameraHeight==int.MinValue ? Altitude : Math.Max(Math.Max(minY-CameraHeight,CameraHeight-maxY),0);
        return Math.Max(1,Math.Sqrt(new HorizonTile(x,z,size).DistanceSquared(CenterX,CenterZ,CameraMargin)+dy*dy));
    }

    // Include one column beyond the native range so the approaching player
    // already has the full-detail replacement when the native edge reaches it.
    internal bool AtNativeHandoff(HorizonTile tile)
    {
        double reach=Native+32;
        return tile.DistanceSquared(CenterX,CenterZ,CameraMargin)+(double)Altitude*Altitude<=reach*reach;
    }

    public int SurveyStride(HorizonTile tile)
    {
        double d=tile.DistanceSquared(CenterX,CenterZ)+(double)Altitude*Altitude;
        if (ProjectionScale>0)
        {
            int stride=8;
            while (stride<128 && ProjectedPixels(stride*2,Math.Sqrt(d))<=32) stride*=2;
            return stride;
        }
        if (d<512d*512) return 8;
        int band=Math.Max(4096,ProjectionScale*4);
        return d>=16d*band*band ? 128 : d>=4d*band*band ? 64 : d>=(double)band*band ? 32 : 16;
    }
    public int SurveyResolution(HorizonTile tile)
    {
        double d=tile.DistanceSquared(CenterX,CenterZ,ProjectionScale>0 ? CameraMargin : 0)+(double)Altitude*Altitude;
        if (ProjectionScale>0)
        {
            double distance=Math.Sqrt(d);
            int step=WorldSurvey.MinStep;
            while (step<16 && ProjectedPixels(step*2,distance)<=WorldSurvey.VoxelPixels) step*=2;
            return step;
        }
        return d<1024d*1024 ? 1 : d<2048d*2048 ? 2 : d<4096d*4096 ? 4 : d<8192d*8192 ? 8 : 16;
    }
    // Fine columns can arrive independently. Keep their upload and rebuild
    // footprint small, while distant patches continue to batch many columns.
    public HorizonTile SurveyTile(ColumnPos p)
    {
        var page=WorldSurvey.Tile(p);
        if (!SurveyRendering) return page;
        var patch=WorldSurvey.MeshTile(p);
        int size=SurveyResolution(patch)<=2 ? 64 : patch.Size;
        return new(p.X*32 & -size,p.Z*32 & -size,size);
    }

    // Fine jobs cover only columns whose projected voxels need this level.
    // Bounding each job keeps nearby refinement from delaying the world survey.
    internal byte[]? SurveyColumns(HorizonTile tile,int step,byte[]? attempted,int limit=WorldSurvey.FineBatch,byte[]? unavailable=null)
    {
        var candidates=new List<(int Index,double Priority)>();
        for (int z=0;z<WorldSurvey.Columns;z++)
        for (int x=0;x<WorldSurvey.Columns;x++)
        {
            int i=z*WorldSurvey.Columns+x;
            var column=new HorizonTile(tile.X+x*32,tile.Z+z*32,32);
            if (attempted!=null && WorldSurvey.Has(attempted,i) || unavailable!=null && WorldSurvey.Has(unavailable,i) ||
                column.X>=MapX || column.Z>=MapZ ||
                column.DistanceSquared(CenterX,CenterZ)>(double)RequestRadius*RequestRadius || SurveyResolution(column)!=step) continue;
            candidates.Add((i,Priority(column.X+16,column.Z+16)));
        }
        if (candidates.Count==0) return null;
        candidates.Sort((a,b)=>a.Priority!=b.Priority ? a.Priority.CompareTo(b.Priority) : a.Index.CompareTo(b.Index));
        var mask=new byte[WorldSurvey.Count/8];
        for (int i=0;i<Math.Min(limit,candidates.Count);i++) WorldSurvey.Mark(mask,candidates[i].Index);
        return mask;
    }
    public bool NeedsVolume(ColumnPos p)
    {
        double dx=p.X*32+16-CenterX,dz=p.Z*32+16-CenterZ;
        double d=Math.Sqrt(dx*dx+dz*dz);
        return !IsAhead(p) && Altitude<VolumeRange && d>=Math.Max(0,Native*0.72-64) &&
            d<=(SurveyAssistance ? DetailRadius : VolumeRange) && StepAt(p.X*32,p.Z*32,64)<=8;
    }

    // Inside the native renderer we only need fine geometry for the handoff.
    // Elsewhere the survey parent remains the owner until a leaf is in this band.
    public bool Refines(HorizonTile t)
    {
        if (!SurveyRendering && (Overview || halfWidth<RefinementRadius)) return true;
        double near=t.DistanceSquared(CenterX,CenterZ);
        double dx=Math.Max(Math.Abs(t.X-CenterX),Math.Abs(t.X+t.Size-CenterX));
        double dz=Math.Max(Math.Abs(t.Z-CenterZ),Math.Abs(t.Z+t.Size-CenterZ));
        double inner=Math.Max(0,Native*0.72-64);
        return near+(double)Altitude*Altitude<=(double)DetailRadius*DetailRadius && dx*dx+dz*dz>=inner*inner;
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
        float farModelDistance=float.PositiveInfinity,int projectionScale=0,bool surveyAssistance=false,int cameraHeight=int.MinValue,
        bool fullWorldLoad=false,int viewportWidth=0,int viewportHeight=0)
    {
        CenterX=x; CenterZ=z; Native=native;
        MapX=mapX=mapX/32*32; MapZ=mapZ=mapZ/32*32; Altitude=altitude; Overview=overview; halfWidth=radius;
        Heading=((int)Math.Round(Math.Atan2(forwardX,forwardZ)*16/Math.PI)+32)%32;
        Pitch=(int)Math.Round(pitch*32/Math.PI);
        FullWorldLoad=fullWorldLoad;
        CullRadius=overview ? (int)Math.Ceiling(radius*Math.Sqrt(2))+64 : radius;
        FineModelDistance=fineModelDistance;
        FarModelDistance=farModelDistance;
        ProjectionScale=projectionScale;
        CameraHeight=cameraHeight;
        // Native models retain fine shape around the handoff. The voxel pyramid
        // supplies finer-than-tile geometry beyond this bounded model band.
        DetailRadius=Math.Max(native+128,projectionScale>0 ? (Math.Clamp(projectionScale/4,128,512)+63)&-64 : 0);
        SurveyAssistance=surveyAssistance && assistance && (!overview || fullWorldLoad);
        SurveyRendering=!overview || fullWorldLoad;
        this.forwardX=forwardX;
        this.forwardZ=forwardZ;
        double horizontal=pitchCos=Math.Max(0,Math.Cos(pitch));
        pitchSin=Math.Sin(pitch);
        groundDepth=heightAboveGround;
        if (projectionScale>0 && viewportWidth>0 && viewportHeight>0)
        {
            halfFovX=viewportWidth/(2d*projectionScale);
            halfFovY=viewportHeight/(2d*projectionScale);
        }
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
            bool surveyLeaf=!overview && t.Size==WorldSurvey.Size && near>=RefinementRadius && far<=radius+CameraMargin;
            bool projectedSplit=projectionScale>0 ? ProjectedPixels(t.Step,near)>8 : near<t.Size*2.5;
            // A survey parent and a partially ready native-model tile must
            // have different GPU slots for per-column coverage to select both.
            bool sharesSurveySlot=SurveyRendering && t.Size<=WorldSurvey.MeshSize &&
                t.Size==SurveyTile(ColumnPos.At(t.X,t.Z)).Size && Refines(t);
            if (!surveyLeaf && t.Size > HorizonTile.MinSize && (sharesSurveySlot || t.Size>512 || (projectedSplit && (handoff || t.Size>256)) ||
                handoff && t.Size>128 && near<=VolumeRange ||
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
            previous.MapX==mapX && previous.MapZ==mapZ && previous.SurveyAssistance==SurveyAssistance &&
            previous.FullWorldLoad==FullWorldLoad &&
            previous.ProjectionScale==projectionScale)
        {
            Tiles=previous.Tiles; Selected=previous.Selected; Resident=previous.Resident; Bounds=previous.Bounds;
            BuildOrder=previous.SamePriorityOrder(this) ? previous.BuildOrder :
                Tiles.Where(t=>(overview || t.Size!=WorldSurvey.Size) && Refines(t))
                    .OrderBy(TilePriority).ToArray();
            SurveyPages=previous.SamePriorityOrder(this) ? previous.SurveyPages :
                previous.SurveyPages.OrderBy(TilePriority).ToArray();
            // Survey mesh jobs already carry their view-dependent priority in
            // SurfaceStream. A turn only changes the order of pending work.
            SurveyTiles=previous.SurveyTiles;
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
                // Small camera steps must not resize/reupload a multi-megabyte
                // ownership texture. Keep the storage aligned to root regions;
                // actual coverage remains defined by the selected tiles.
                const int root=HorizonTile.MaxSize;
                int x0=Tiles.Min(t=>t.X) & -root, z0=Tiles.Min(t=>t.Z) & -root;
                int x1=(Tiles.Max(t=>t.X+t.Size)+root-1) & -root;
                int z1=(Tiles.Max(t=>t.Z+t.Size)+root-1) & -root;
                Bounds=(x0,z0,(Math.Min(mapX,x1)-x0)/32,(Math.Min(mapZ,z1)-z0)/32);
            }
            Selected = [.. Tiles];
            Resident = [.. Selected];
            foreach (var t in Tiles)
            {
                var p=t;
                while (p.Size<HorizonTile.MaxSize) { p=p.Parent; Resident.Add(p); }
            }
            SurveyPages=overview && !fullWorldLoad ? [] : Resident.Where(t=>t.Size==WorldSurvey.Size).ToArray();
            var surveyTiles=new List<HorizonTile>();
            if (SurveyRendering)
                foreach (var page in SurveyPages)
                {
                    for (int dz=0;dz<WorldSurvey.Size;dz+=WorldSurvey.MeshSize)
                    for (int dx=0;dx<WorldSurvey.Size;dx+=WorldSurvey.MeshSize)
                    {
                        var patch=new HorizonTile(page.X+dx,page.Z+dz,WorldSurvey.MeshSize);
                        if (patch.X>=mapX || patch.Z>=mapZ || patch.DistanceSquared(x,z,CameraMargin)>(double)radius*radius) continue;
                        int size=SurveyTile(ColumnPos.At(patch.X,patch.Z)).Size;
                        for (int pz=patch.Z;pz<Math.Min(mapZ,patch.Z+patch.Size);pz+=size)
                        for (int px=patch.X;px<Math.Min(mapX,patch.X+patch.Size);px+=size)
                        {
                            var part=new HorizonTile(px,pz,size);
                            if (part.DistanceSquared(x,z,CameraMargin)>(double)radius*radius) continue;
                            Resident.Add(part);
                            surveyTiles.Add(part);
                        }
                    }
                }
            SurveyTiles=SurveyRendering ? surveyTiles.ToArray() : SurveyPages;
            SurveyPages=SurveyPages.OrderBy(TilePriority).ToArray();
            BuildOrder=Tiles.Where(t=>(overview || t.Size!=WorldSurvey.Size) && Refines(t))
                .OrderBy(TilePriority).ToArray();
        }
        SurveySelected=previous?.SurveyTiles==SurveyTiles ? previous.SurveySelected : [..SurveyTiles];
        DetailPages=!SurveyAssistance ? [] :
            previous?.SurveyPages==SurveyPages && previous.SamePriorityOrder(this) && previous.ProjectionScale==ProjectionScale
                ? previous.DetailPages : SurveyPages.Where(t=>SurveyResolution(t)<16)
                    .OrderBy(t=>Priority(t.X+t.Size/2,t.Z+t.Size/2)).ToArray();
        // Dedicated voxel reads and the broad, saved-world survey have independent ranges.
        RequestRadius=Math.Min(overview && !fullWorldLoad ? (int)Math.Ceiling(radius*Math.Sqrt(2)) : radius+preloadBlocks,serverLimit);
        if (!assistance) { Requests=[]; Patches=[]; AheadPatches=[]; return; }
        // The large, view-independent survey reads saved surfaces. Reserve
        // expensive voxel and generation requests for the local refinement band.
        if (SurveyAssistance && Altitude>=RefinementRadius) { Requests=[]; Patches=[]; AheadPatches=[]; return; }
        var detail=new List<ColumnPos>();
        int band=Math.Min(RequestRadius,VolumeRange);
        for (int cz=Math.Max(0,(z-band)>>5);cz<=Math.Min((mapZ-1)>>5,(z+band)>>5);cz++)
        for (int cx=Math.Max(0,(x-band)>>5);cx<=Math.Min((mapX-1)>>5,(x+band)>>5);cx++)
            if (CanRequest(new(cx,cz)) && NeedsVolume(new(cx,cz))) detail.Add(new(cx,cz));
        // Cached volume upgrades affect the visible handoff immediately. Keep
        // their queue nearest-first instead of applying the broad-coverage bias.
        Requests=detail.OrderBy(p=>Priority(p.X*32+16,p.Z*32+16)).ToArray();

        int span=PatchWidth*32;
        var patches=new List<ColumnPos>();
        int reach=(overview ? Math.Min(radius,RequestRadius) : RequestRadius)+CameraMargin;
        if (SurveyAssistance) reach=Math.Min(reach,DetailRadius+CameraMargin);
        for (int pz=Math.Max(0,(z-reach)&-span);pz<mapZ && pz<=z+reach;pz+=span)
        for (int px=Math.Max(0,(x-reach)&-span);px<mapX && px<=x+reach;px+=span)
        {
            double nearSquared=new HorizonTile(px,pz,span).DistanceSquared(x,z,CameraMargin);
            if (SurveyAssistance && nearSquared>(double)DetailRadius*DetailRadius) continue;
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
