using Vintagestory.API.Client;
using System.Buffers;
using static TerraVista.FarSurface;

namespace TerraVista;

internal static class FarMesher
{
    internal readonly record struct Ray(FarSurface? Source,Cell Cell,Run[]? Direct,int Floor,int X,int Z,int Size,bool Exact=false)
    {
        public bool Known=>Source!=null || Direct!=null;
        public ReadOnlySpan<Run> Runs=>Source!=null ? Source.Runs(Cell) : Direct;
        public SurfacePoint Ground=>Cell.Ground;
    }
    private readonly record struct Cap(int Material,int Color,float Y,int Relief);
    private sealed class BuildScratch(int rayCapacity) : IDisposable
    {
        public readonly Ray[] Rays=ArrayPool<Ray>.Shared.Rent(rayCapacity);
        public readonly Cap[] Caps=ArrayPool<Cap>.Shared.Rent(rayCapacity);

        public void Dispose()
        {
            ArrayPool<Ray>.Shared.Return(Rays,clearArray:true);
            ArrayPool<Cap>.Shared.Return(Caps,clearArray:true);
        }
    }
    private static int Color(int rgb)=>unchecked((int)0xff000000)|(rgb&255)<<16|(rgb&0xff00)|rgb>>16;
    internal static int Spacing(int tileStep,bool reduced=false)=>Math.Clamp(tileStep*(reduced?2:1)/2,Unit,32);

    internal static Ray ReadRay(FarSurface? column,int x,int z,int step,VoxelModels? models,int profileStride=0)
    {
        if (column==null) return default;
        Cell cell;
        int size,sx,sz;
        int floor;
        if (profileStride>0 && models!=null ? column.TryProfile(x,z,profileStride,models,out cell,out floor,out size) :
            column.TryDetail(x,z,out cell,out floor,out size))
        { sx=(x & -Unit)+cell.X; sz=(z & -Unit)+cell.Z; }
        else
        { cell=column.Select(x,z,step,out size,out sx,out sz); floor=column.Floor; }
        // Equal occupied profiles can share cube faces. Each native model
        // still has its own origin, random transform and neighbouring blocks.
        bool exact=column.AllProfilesMeasured && floor>=0;
        if (size>1 && models!=null && (profileStride==0 || exact))
            foreach (var run in column.Runs(cell))
                if (models.Info(run.Material).Model) { size=1; sx=x; sz=z; break; }
        return new(column,cell,null,floor,sx,sz,size,exact);
    }

    internal static int Occupant(Ray ray,int y,VoxelModels models)
    {
        if (!ray.Known || y<ray.Floor) return -1;
        foreach (var run in ray.Runs)
        {
            if (run.Bottom>y) break;
            if (run.Top>y) return run.Material;
        }
        return ray.Floor<0 && y<ray.Ground.Height ? -1 : 0;
    }

    private static Ray DetailedRay(SurfaceStore store,int x,int z,VoxelModels? models)
    {
        var key=ColumnPos.At(x,z);
        return store.Get(key) is {Volume:{} volume} column ? VolumeRay(column,volume,x,z) :
            ReadRay(store.GetFar(key),x,z,Unit,models);
    }

    private static Ray VolumeRay(SurfaceColumn column,VoxelVolume volume,int x,int z)
    {
        var runs=new List<Run>();
        int first=volume.Bottom,id=0;
        for (int y=first;y<volume.Top;y++)
        {
            int next=volume.Get(x,y,z);
            if (next==id) continue;
            if (id>0) runs.Add(new(first,y,id));
            first=y; id=next;
        }
        if (id>0) runs.Add(new(first,volume.Top,id));
        return new(null,new(column.Sample(x,z),0,0,0,runs.Count),runs.ToArray(),volume.Bottom,x,z,1,true);
    }

    public static TileGeometry Build(SurfaceStore store,HorizonTile tile,int mapX,int mapZ,HorizonView view,VoxelModels? models,
        bool lightweight=false,MeshData? buffer=null,bool pack=false)
    {
        int width=Math.Clamp(mapX-tile.X,0,tile.Size),depth=Math.Clamp(mapZ-tile.Z,0,tile.Size),cols=tile.Size/32;
        var witness=ColumnPos.At(tile.X,tile.Z);
        bool any=false;
        for (int z=0;!any && z<depth;z+=32)
        for (int x=0;!any && x<width;x+=32) any=store.HasCoverage(new(witness.X+x/32,witness.Z+z/32));
        if (!any) return new(tile,buffer?.Clear()??new MeshData(4,6),0,0,0,witness,0,false,false,new byte[cols*cols],Lightweight:lightweight);
        bool fine=view.UsesDetailedMesh(tile);
        bool farModels=view.UsesFarModels(tile);
        int profileStride=view.ProfileStride(tile);
        int unit=fine ? 1 : view.FarSampleStep(tile);
        int spacing=Math.Max(view.FarSampleStep(tile),Spacing(tile.Step,lightweight));
        int nx=(width+unit-1)/unit,nz=(depth+unit-1)/unit;
        using var scratch=new BuildScratch(nx*nz);
        var rays=scratch.Rays;
        var caps=scratch.Caps;
        Array.Clear(rays,0,nx*nz);
        Array.Clear(caps,0,nx*nz);
        var borders=new Dictionary<(int X,int Z),Ray>();
        var air=new Dictionary<ColumnPos,ExteriorAir?>();
        bool VisibleAir(int x,int z,int bottom,int top)
        {
            if(models==null || view.CameraHeight==int.MinValue) return true;
            int wx=tile.X+x,wz=tile.Z+z;
            var p=ColumnPos.At(wx,wz);
            if(!air.TryGetValue(p,out var visible))
            {
                visible=new HorizonTile(p.X*32,p.Z*32,32).Distance(view.CenterX,view.CenterZ)<=view.Native+64 ? null :
                    store.Survey.ReadMeasured(p) is {} source ? store.Survey.Exterior(source,models) : null;
                air.Add(p,visible);
            }
            return visible?.Visible(wx&31,wz&31,bottom,top)??true;
        }
        var mesh=buffer?.Clear()??new MeshData(128,192,withUv:true,withRgba:true,withFlags:true);
        using var rectangles=pack && models!=null ? new GpuGeometry.Rectangles(tile,models) : null;
        byte[]? mask=null;
        var sampleSteps=new byte[cols*cols];
        var drawable=new bool[cols*cols];
        int low=int.MaxValue,high=0,modelVertices=0;
        bool measured=false;
        int witnessY=0;
        void Quality(int x,int z,byte q)
        {
            mask??=Enumerable.Repeat((byte)2,cols*cols).ToArray();
            int i=(z>>5)*cols+(x>>5);
            mask[i]=Math.Min(mask[i],q);
        }
        // Consume a decoded cache page together before advancing across the tile.
        const int page=SurfaceStore.FarPageSize*32;
        for (int pz=0;pz<depth;pz+=page)
        for (int px=0;px<width;px+=page)
        for (int cz=pz;cz<Math.Min(depth,pz+page);cz+=32)
        for (int cx=px;cx<Math.Min(width,px+page);cx+=32)
        {
            var key=ColumnPos.At(tile.X+cx,tile.Z+cz);
            var detail=fine ? store.Get(key) : null;
            var column=detail?.Volume==null ? store.GetFar(key) : null;
            if (detail?.Volume==null && column==null) { Quality(cx,cz,0); continue; }
            for (int z=cz;z<Math.Min(depth,cz+32);z+=unit)
            for (int x=cx;x<Math.Min(width,cx+32);x+=unit)
            {
                int wx=tile.X+x,wz=tile.Z+z;
                if (fine && rays[z*nx+x].Known) continue;
                bool edge=cx==0 || cz==0 || cx+32>=width || cz+32>=depth;
                var ray=detail?.Volume is {} volume ? VolumeRay(detail,volume,wx,wz) :
                    ReadRay(column,wx,wz,fine?Unit:edge?Math.Max(Spacing(tile.Step),view.FarSampleStep(tile)):spacing,models,profileStride);
                if (!ray.Known) { Quality(x,z,0); continue; }
                if (fine)
                {
                    for (int row=z;row<Math.Min(depth,z+ray.Size);row++)
                        Array.Fill(rays,ray,row*nx+x,Math.Min(width-x,ray.Size));
                }
                else rays[(z/unit)*nx+x/unit]=ray;
                measured|=ray.Floor>=0;
                if (ray.Ground.Height!=0 && witnessY==0) { witness=key; witnessY=(int)ray.Ground.Height; }
            }
        }

        Ray At(int x,int z)
        {
            int wx=tile.X+x,wz=tile.Z+z;
            if ((uint)x<width && (uint)z<depth)
            {
                var ray=rays[(z/unit)*nx+x/unit];
                return !fine && ray.Size<unit && ray.Source!=null ? ReadRay(ray.Source,wx,wz,unit,models,profileStride) : ray;
            }
            if ((uint)wx>=mapX || (uint)wz>=mapZ) return default;
            if (borders.TryGetValue((x,z),out var previous)) return previous;
            int nominal=view.StepAt(wx,wz,tile.Step);
            int span=nominal*HorizonTile.Cells;
            // Groups touch tile boundaries at the ordinary level even when
            // memory pressure thins the interior, so independent tiles agree.
            var neighbour=new HorizonTile(wx & -span,wz & -span,span);
            var next=view.DetailedAt(wx,wz,nominal) ? DetailedRay(store,wx,wz,models) :
                ReadRay(store.GetFar(ColumnPos.At(wx,wz)),wx,wz,Math.Max(Spacing(nominal),view.FarSampleStep(neighbour)),models,
                    view.ProfileStride(new(wx & -span,wz & -span,span)));
            borders[(x,z)]=next;
            return next;
        }
        bool fineModels=view.NeedsFineModels(tile);
        int modelBudget=lightweight?8192:32768;
        var patchCaps=new Cap[unit*unit];
        int patchSize=Math.Min(32,tile.Size);
        int patchesPerSide=tile.Size/patchSize,patchCount=patchesPerSide*patchesPerSide;
        int cellsPerSide=patchSize/unit,cellCount=cellsPerSide*cellsPerSide;
        for (int p=0;p<patchCount;p++)
        {
            int patchIndex=(int)((uint)p*0x9e3779b9u & (uint)(patchCount-1));
            int ox=patchIndex%patchesPerSide*patchSize,oz=patchIndex/patchesPerSide*patchSize;
            if (ox>=width || oz>=depth) continue;
            for (int visit=0;visit<cellCount;visit++)
            {
                int cell=(int)((uint)visit*0x9e3779b9u & (uint)(cellCount-1));
                int x=ox+cell%cellsPerSide*unit,z=oz+cell/cellsPerSide*unit;
                if (x>=width || z>=depth) continue;
                var ray=rays[(z/unit)*nx+x/unit];
                if (!fine && ray.Size<unit && ray.Source!=null)
                {
                    for (int pz=z;pz<Math.Min(depth,z+unit);pz++)
                    for (int px=x;px<Math.Min(width,x+unit);)
                    {
                        var sample=At(px,pz);
                        Emit(px,pz,sample);
                        px=(px & -sample.Size)+sample.Size;
                    }
                    MergeCaps(patchCaps,unit,Math.Min(unit,width-x),Math.Min(unit,depth-z),1,x,z);
                }
                else Emit(x,z,ray);
            }
        }
        void Emit(int x,int z,Ray ray)
        {
            if (!ray.Known || (x&(ray.Size-1))!=0 || (z&(ray.Size-1))!=0) return;
            ref byte sample=ref sampleSteps[(z>>5)*cols+(x>>5)];
            sample=Math.Max(sample,ray.Exact ? (byte)1 : ray.Floor<0 || ray.Size==1 ? byte.MaxValue : (byte)ray.Size);
            int ex=Math.Min(width,x+ray.Size),ez=Math.Min(depth,z+ray.Size);
            var runs=ray.Runs;
            for (int i=0;i<runs.Length;i++)
            {
                var run=runs[i];
                var info=models?.Info(run.Material)??default;
                if (info.Hidden) continue;
                if (profileStride>=2 && info.Model && !info.Leaves &&
                    (info.SkipAtLod2 || info.Cutout && run.Bottom>=ray.Ground.Height)) continue;
                int rgb=Math.Abs(ray.Ground.Material)==run.Material ? ray.Ground.Rgb : info.Color;
                int color=Color(rgb);
                if (info.Model && (ray.Exact || !(profileStride>0 && (info.Leaves || info.FarIceCube))))
                {
                    AddInstance(ray,run,color,info);
                    continue;
                }
                int upper=i+1<runs.Length && runs[i+1].Bottom==run.Top ? runs[i+1].Material:0;
                int lower=i>0 && runs[i-1].Top==run.Bottom ? runs[i-1].Material:0;
                bool open=upper==0 || !Culls(upper,run.Material,0);
                float top=run.Top-(open?info.LiquidInset:0);
                if (open && (ray.Size!=1 || VisibleAir(x,z,run.Top,run.Top+1)))
                {
                    int light=0;
                    if (run.Top==ray.Ground.Height)
                    {
                        var cap=new Cap(run.Material,color,top,light);
                        if (ray.Size<unit)
                        {
                            for (int row=z;row<ez;row++) Array.Fill(patchCaps,cap,(row&(unit-1))*unit+(x&(unit-1)),ex-x);
                        }
                        else
                            for (int row=z/unit;row<(ez+unit-1)/unit;row++)
                                Array.Fill(caps,cap,row*nx+x/unit,(ex+unit-1)/unit-x/unit);
                    }
                    else Horizontal(x,z,ex,ez,top,run.Material,color,false,light);
                }
                if (ray.Floor>=0 && run.Bottom>ray.Floor && (lower==0 || !Culls(lower,run.Material,5)) &&
                    (ray.Size!=1 || VisibleAir(x,z,run.Bottom-1,run.Bottom)))
                    Horizontal(x,z,ex,ez,run.Bottom,run.Material,color,true);
                for (int side=1;side<=4;side++)
                {
                    bool alongZ=side<=2;
                    int plane=side switch {1=>x,2=>ex,3=>z,_=>ez};
                    int normal=side is 1 or 3 ? plane-1:plane;
                    int end=alongZ?ez:ex;
                    for (int u=alongZ?z:x;u<end;)
                    {
                        int ax=alongZ?normal:u,az=alongZ?u:normal;
                        var other=At(ax,az);
                        int adjacentSize=other.Known?other.Size:unit;
                        int next=Math.Min(end,(u & -adjacentSize)+adjacentSize);
                        if (other.Known || ray.Exact)
                        {
                            float bottom=run.Bottom;
                            // Exact intervals bound real block faces. A missing
                            // neighbour cannot hide them, and they never extend
                            // below the captured band into an invented curtain.
                            if (other.Known && other.Floor>=0 && !ray.Exact) bottom=Math.Max(bottom,other.Floor);
                            else if (other.Known && other.Floor<0 && other.Ground.Height>0 && !ray.Exact)
                                bottom=Math.Max(bottom,other.Ground.Height-(models?.Info(Math.Abs(other.Ground.Material)).LiquidInset??0));
                            foreach (var adjacent in other.Runs)
                            {
                                if (adjacent.Bottom>=top) break;
                                if (adjacent.Top<=bottom || !Culls(adjacent.Material,run.Material,side)) continue;
                                Wall(bottom,Math.Min(top,adjacent.Bottom));
                                float inset=models?.Info(adjacent.Material).LiquidInset??0;
                                bottom=Math.Max(bottom,adjacent.Top-inset);
                            }
                            Wall(bottom,top);
                        }
                        u=next;
                        void Wall(float bottom,float height)
                        {
                            if (height<=bottom) return;
                            if(ray.Size==1 && next-u==1 && !VisibleAir(ax,az,(int)Math.Floor(bottom),(int)Math.Ceiling(height))) return;
                            SurfaceMesher.AddWall(mesh,side,plane,u,next,bottom,height,open?top:float.PositiveInfinity,
                                run.Material,color,info.TopSoil,rectangles);
                            drawable[(z>>5)*cols+(x>>5)]=true;
                            Bounds(bottom,height);
                        }
                    }
                }
            }
        }
        // Only exactly coincident block faces with the same atlas material and
        // tint share a quad. A height change always ends the rectangle.
        MergeCaps(caps,nx,nx,nz,unit,0,0);
        if (mask!=null)
            for (int i=0;i<mask.Length;i++)
                if (mask[i]==1 && !drawable[i]) mask[i]=0;
        var result=new TileGeometry(tile,mesh,low==int.MaxValue?0:low,high,mesh.IndicesCount/3+2*(rectangles?.Count??0),witness,witnessY,
            mask==null || !mask.AsSpan().Contains((byte)0),measured,mask,Lightweight:lightweight,SampleSteps:sampleSteps);
        return rectangles!=null && result.SurfaceTriangles>0 ? result with { Packed=rectangles.Finish(result),SourceMesh=null } : result;

        void MergeCaps(Cap[] gridCaps,int stride,int countX,int countZ,int scale,int ox,int oz)
        {
            for (int z=0;z<countZ;z++)
            for (int x=0;x<countX;x++)
            {
                var cap=gridCaps[z*stride+x];
                if (cap.Material==0) continue;
                int w=1,h=1;
                while (x+w<countX && gridCaps[z*stride+x+w]==cap) w++;
                while (z+h<countZ && gridCaps.AsSpan((z+h)*stride+x,w).IndexOfAnyExcept(cap)<0) h++;
                for (int dz=0;dz<h;dz++) Array.Clear(gridCaps,(z+dz)*stride+x,w);
                Horizontal(ox+x*scale,oz+z*scale,Math.Min(width,ox+(x+w)*scale),Math.Min(depth,oz+(z+h)*scale),cap.Y,cap.Material,cap.Color,false,cap.Relief);
            }
        }

        bool Culls(int adjacent,int id,int side)
        {
            if (profileStride>=2 && models?.Info(adjacent) is {Model:true,Leaves:false} neighbour &&
                (neighbour.SkipAtLod2 || neighbour.Cutout)) return false;
            return models?.CullsFace(adjacent,id,side,true)??adjacent>0;
        }
        void Bounds(float bottom,float top)
        {
            low=Math.Min(low,(int)Math.Floor(bottom));
            high=Math.Max(high,(int)Math.Ceiling(top));
        }
        void Horizontal(int x,int z,int ex,int ez,float y,int id,int color,bool bottom,int light=0)
        {
            for (int cz=z>>5;cz<=((ez-1)>>5);cz++)
            for (int cx=x>>5;cx<=((ex-1)>>5);cx++) drawable[cz*cols+cx]=true;
            int start=mesh.VerticesCount,side=bottom?5:0,flags=0;
            if (light!=0)
            {
                color=(color & 0xffffff)|(light<<24);
                flags=VoxelModels.ReliefFlag|((light>>8)<<24);
            }
            if (rectangles!=null) rectangles.Add(x,y,z,ex,y,ez,bottom?-id:id,side,color,flags);
            else
            {
                void V(int px,int pz)=>mesh.AddVertexWithFlags(px,y,pz,bottom?-id:id,side,color,flags);
                V(x,z);
                if (bottom) { V(ex,z); V(ex,ez); V(x,ez); }
                else { V(x,ez); V(ex,ez); V(ex,z); }
                mesh.AddQuadIndices(start);
            }
            Bounds(y,y);
        }
        void AddInstance(Ray ray,Run run,int color,VoxelModels.BlockInfo info)
        {
            if(ray.Size==1 && !VisibleAir(ray.X-tile.X,ray.Z-tile.Z,run.Bottom,run.Top)) return;
            int x=ray.X-tile.X,z=ray.Z-tile.Z;
            if ((uint)x>=width || (uint)z>=depth) return;
            for (int y=run.Top-1;y>=run.Bottom;y--)
            {
                if (models!.Shape(run.Material,tile,ray.X,y,ray.Z)==null) { Quality(x,z,1); return; }
                // The bounded far canopy is visited across spatially
                // distributed columns. Buildings and terrain retain all faces.
                if (!ray.Exact && !fine && info.Cutout && modelVertices>=modelBudget) break;
                int occupied=0;
                bool enclosed=farModels && info.HideEnclosedFoliage;
                for (int side=0;side<6;side++)
                {
                    // Neighbours can cover just part of a merged model edge.
                    if (ray.Size>1 && side is >=1 and <=4) continue;
                    int id=side switch
                    {
                        0=>Occupant(ray,y+1,models),5=>Occupant(ray,y-1,models),
                        1=>Occupant(At(x-1,z),y,models),2=>Occupant(At(x+1,z),y,models),
                        3=>Occupant(At(x,z-1),y,models),_=>Occupant(At(x,z+1),y,models)
                    };
                    if (models.CullsFace(id,run.Material,side,false)) occupied|=1<<side;
                    var adjacent=models.Info(id);
                    if (enclosed && side<5 && (id<=0 || !VoxelModels.CoversFoliage(info,adjacent,side))) enclosed=false;
                }
                if (enclosed || occupied==63) continue;
                int before=mesh.VerticesCount;
                models.Append(mesh,tile,run.Material,x,y,z,occupied,fineModels,255,color,
                    bounded:false,footprint:ray.Size);
                if (mesh.VerticesCount>before) drawable[(z>>5)*cols+(x>>5)]=true;
                if (info.Cutout) modelVertices+=mesh.VerticesCount-before;
                Bounds(y-1,y+2);
            }
        }
    }
    internal static int PackRelief(int x,int z,int spacing,System.Func<int,int,int> height)
    {
        int ground=height(x,z);
        return ground==0 ? 0 : Rise(-1,0) | Rise(1,0)<<3 | Rise(0,-1)<<6 | Rise(0,1)<<9;

        int Rise(int dx,int dz)
        {
            int near=height(x+dx*spacing,z+dz*spacing), far=height(x+2*dx*spacing,z+2*dz*spacing);
            float slope=Math.Max(0,Math.Max((near-ground)/(float)spacing,(far-ground)/(2f*spacing)));
            return (int)MathF.Round(7*MathF.Sqrt(Math.Min(1,slope)));
        }
    }
}
