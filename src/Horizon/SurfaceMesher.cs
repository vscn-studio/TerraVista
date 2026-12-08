using Vintagestory.API.Client;

namespace TerraVista;

internal sealed record TileGeometry(HorizonTile Tile, MeshData? SourceMesh, int MinY, int MaxY,
    int SurfaceTriangles, ColumnPos Witness, int WitnessY, bool Complete = true, bool Volumetric = false,
    byte[]? ColumnCoverage = null, int[]? Revisions = null,bool Lightweight=false,GpuGeometry? Packed=null,TileDrawData? DrawData=null,bool Survey=false,byte[]? SampleSteps=null,ushort[]? ColumnHeights=null)
{
    public MeshData Mesh=>SourceMesh??throw new InvalidOperationException("Tile already packed for the GPU.");
}

internal static class SurfaceMesher
{
    private sealed class MeshBudgetExceeded : Exception;
    internal static void CheckBudget(MeshData mesh)
    {
        if (mesh.VerticesCount>=131072) throw new MeshBudgetExceeded();
    }
    // One column owns its 32x32 footprint at every LOD. Shoreline cells split down to
    // the recorded block wherever a coarser face would join land, water or intentional air.
    private sealed class Sampler(SurfaceStore store,bool surfaceOnly,int mapX,int mapZ)
    {
        private readonly Dictionary<ColumnPos,SurfaceColumn?> columns=[];
        public bool HasCover { get; private set; }
        public bool HasSupports { get; private set; }
        public bool HasFoliage { get; private set; }
        public SurfaceColumn? At(int x,int z)
        {
            if ((uint)x>=mapX || (uint)z>=mapZ) return null;
            var key=ColumnPos.At(x,z);
            if (!columns.TryGetValue(key,out var col))
            {
                columns[key]=col=store.Get(key,surfaceOnly);
                HasCover |= col?.HasCover==true;
                HasSupports |= col?.HasLayer(CoverLayer.Wood)==true;
                HasFoliage |= col?.HasLayer(CoverLayer.Foliage)==true;
            }
            return col;
        }
        public (SurfacePoint Point,int Size) CoverCell(int x,int z,int stride,CoverLayer layer)
        {
            if (At(x,z) is not {} col) return (default,32);
            while (col.SplitCover(x,z,stride,layer)) stride/=2;
            return (col.CoverAt((x & -stride)+stride/2,(z & -stride)+stride/2,layer),stride);
        }

        public (SurfacePoint Point,int Size) Cell(int x,int z,int step)
        {
            if (At(x,z) is not {} col) return (default,32);
            step=Math.Min(32,step);
            int nominal=step;
            while (col.SplitSurface(x,z,step,nominal)) step/=2;
            return (col.Sample((x & -step)+step/2,(z & -step)+step/2),step);
        }
    }

    internal static SurfacePoint? Sample(SurfaceStore store,int x,int z) => store.Get(ColumnPos.At(x,z))?.Sample(x,z);

    // Axes 7..10 keep the side's normal and base texture, but have no grass
    // overlay. The top block of a height sample owns the only grass fringe.
    internal const int BaseSoilAxis=6;
    internal static int AddWall(MeshData mesh,int side,int plane,int from,int to,float bottom,float top,
        float surfaceTop,int material,int color,bool topsoil,GpuGeometry.Rectangles? rectangles=null)
    {
        int count=0;
        if (topsoil && bottom<surfaceTop-1)
        {
            Quad(bottom,Math.Min(top,surfaceTop-1),side+BaseSoilAxis);
            bottom=surfaceTop-1;
        }
        if (bottom<top) Quad(bottom,top,side);
        return count;

        void Quad(float low,float high,int axis)
        {
            count++;
            if (rectangles!=null)
            {
                if (side<=2) rectangles.Add(plane,high,from,plane,low,to,-material,axis,color);
                else rectangles.Add(from,high,plane,to,low,plane,-material,axis,color);
                return;
            }
            int first=mesh.VerticesCount;
            void V(int u,float y)
            {
                int x=side<=2 ? plane : u, z=side<=2 ? u : plane;
                if (mesh.Flags!=null) mesh.AddVertexWithFlags(x,y,z,-material,axis,color,0);
                else mesh.AddVertex(x,y,z,-material,axis,color);
            }
            if (side is 1 or 4) { V(from,high); V(from,low); V(to,low); V(to,high); }
            else { V(from,high); V(to,high); V(to,low); V(from,low); }
            mesh.AddQuadIndices(first);
        }
    }

    public static TileGeometry Build(SurfaceStore store,HorizonTile tile,int mapX,int mapZ,HorizonView? view=null,
        VoxelModels? models=null,MeshData? buffer=null,bool packFar=false)
    {
        if (view!=null && !view.UsesDetailedMesh(tile)) return FarMesher.Build(store,tile,mapX,mapZ,view,models,buffer:buffer,pack:packFar);
        try { return BuildDetailed(store,tile,mapX,mapZ,view,models,buffer,packFar); }
        catch (MeshBudgetExceeded) when (view!=null) { return FarMesher.Build(store,tile,mapX,mapZ,view,models,buffer:buffer,pack:packFar); }
    }

    private static TileGeometry BuildDetailed(SurfaceStore store,HorizonTile tile,int mapX,int mapZ,HorizonView? view,
        VoxelModels? models,MeshData? buffer,bool packFar)
    {
        int step=Math.Min(tile.Step,32), n=tile.Size/step, cols=tile.Size/32;
        var sampler=new Sampler(store,tile.Step>8,mapX,mapZ);
        var volumetric=new bool[cols*cols];
        var volume=models!=null && tile.Step<=8 ? VoxelMesher.TryBuild(store,tile,models,mapX,mapZ,view,volumetric,buffer) : null;
        if (volume==null && view!=null && models!=null && tile.Step<=8)
            return FarMesher.Build(store,tile,mapX,mapZ,view,models,buffer:buffer,pack:packFar);
        if (volume is {Complete:true}) return volume;
        var mesh=volume?.Mesh ?? buffer?.Clear() ?? new MeshData(128,192,withUv:true,withRgba:true,withFlags:models!=null && step<=8);
        int low=volume?.MinY??int.MaxValue,high=volume?.MaxY??0,faces=0;
        int wx=tile.X,wz=tile.Z,witnessY=volume?.WitnessY??0;
        if (volume!=null) { wx=volume.Witness.X*32; wz=volume.Witness.Z*32; }
        var owned=new byte[cols*cols];
        var sampleSteps=new byte[cols*cols];
        var heights=volume?.ColumnHeights ?? new ushort[cols*cols];
        bool complete=true;
        for (int z=0;z<cols;z++)
        for (int x=0;x<cols;x++)
        {
            int px=tile.X+x*32,pz=tile.Z+z*32;
            if (volumetric[z*cols+x]) sampleSteps[z*cols+x]=1;
            var col=sampler.At(px,pz);
            if (col!=null) heights[z*cols+x]=(ushort)col.Sample(16,16).Height;
            if ((uint)px>=mapX || (uint)pz>=mapZ || col!=null) owned[z*cols+x]=volume?.ColumnCoverage?[z*cols+x]??2;
            else complete=false;
        }
        var cells=new SurfacePoint[n*n];
        var used=new bool[n*n];
        static int Color(int rgb) => unchecked((int)0xff000000) | ((rgb & 255)<<16) | (rgb & 0xff00) | (rgb>>16);
        int axis=0;
        float SurfaceY(SurfacePoint p) => p.Height - (models?.Info(Math.Abs(p.Material)).LiquidInset ?? 0);
        void Vertex(int x,float y,int z,int material,int color)
        {
            CheckBudget(mesh);
            if (mesh.Flags!=null) mesh.AddVertexWithFlags(x,y,z,material,axis,color,0);
            else mesh.AddVertex(x,y,z,material,axis,color);
        }
        void Quad(int start) { mesh.AddQuadIndices(start); faces++; }
        void Top(int x0,int z0,int x1,int z1,SurfacePoint p)
        {
            axis=0;
            float y=SurfaceY(p);
            int color=Color(p.Rgb),start=mesh.VerticesCount,material=Math.Abs(p.Material);
            Vertex(x0,y,z0,material,color); Vertex(x0,y,z1,material,color);
            Vertex(x1,y,z1,material,color); Vertex(x1,y,z0,material,color); Quad(start);
            if (witnessY==0) { wx=tile.X+x0; wz=tile.Z+z0; witnessY=(int)p.Height; }
            low=Math.Min(low,(int)y); high=Math.Max(high,(int)p.Height);
        }
        void Walls(int x,int z,int size,SurfacePoint p)
        {
            float y=SurfaceY(p);
            if (y==0) return;
            for (int side=0;side<4;side++)
            {
                bool alongZ=side<2,positive=(side&1)!=0;
                int plane=(alongZ?x:z)+(positive?size:0);
                int normal=plane+(positive?0:-1);
                int u=alongZ?z:x,end=u+size;
                int ns=normal>=0 && normal<tile.Size ? step : view?.BorderStep(tile,side,u)??step;
                while (u<end)
                {
                    int ax=tile.X+(alongZ?normal:u),az=tile.Z+(alongZ?u:normal);
                    if (view!=null && !view.DetailedAt(ax,az,ns) && (normal<0 || normal>=tile.Size))
                    {
                        int nextFar=Math.Min(end,(u & -FarSurface.Unit)+FarSurface.Unit);
                        var far=store.GetFar(ColumnPos.At(ax,az));
                        if (far!=null)
                        {
                            var ray=FarMesher.ReadRay(far,ax,az,FarMesher.Spacing(ns),models);
                            nextFar=Math.Min(end,(u & -ray.Size)+ray.Size);
                            if (ray.Floor>=0 && models!=null)
                            {
                                float from=ray.Floor;
                                foreach (var run in ray.Runs)
                                {
                                    if (run.Bottom>=y) break;
                                    if (models.Info(run.Material).Model || ray.Ground.Height>0 && run.Bottom>=ray.Ground.Height ||
                                        !models.CullsFace(run.Material,Math.Abs(p.Material),side+1,true)) continue;
                                    if (run.Bottom>from) Wall(nextFar,from,Math.Min(y,run.Bottom));
                                    from=Math.Max(from,run.Top-models.Info(run.Material).LiquidInset);
                                }
                                if (from<y) Wall(nextFar,from,y);
                            }
                            else if (ray.Ground.Height>0 && SurfaceY(ray.Ground)<y) Wall(nextFar,SurfaceY(ray.Ground),y);
                        }
                        u=nextFar;
                        continue;
                    }
                    // Across a heightfield/volume boundary the neighbour's top height
                    // says nothing about the space underneath an overhang.
                    bool columnEdge=(normal>>5)!=((alongZ?x:z)>>5);
                    if (columnEdge && ns<=8 && p.Material>0 && models!=null && (uint)ax<mapX && (uint)az<mapZ && 
                        store.Get(ColumnPos.At(ax,az)) is {Volume:{} adjacent})
                    {
                        int nextVoxel=u+1;
                        int run=-1;
                        for (int h=adjacent.Bottom;h<Math.Min(y,adjacent.Top);h++)
                        {
                            int id=adjacent.Get(ax,h,az);
                            if (!models.CullsFace(id,p.Material,side+1,true))
                            {
                                if (run<0) run=h;
                            }
                            else if (run>=0) { Wall(nextVoxel,run,h); run=-1; }
                        }
                        if (run>=0) Wall(nextVoxel,run,y);
                        else if (y>adjacent.Top) Wall(nextVoxel,adjacent.Top,y);
                        u=nextVoxel;
                        continue;
                    }
                    var other=sampler.Cell(ax,az,ns);
                    int next=Math.Min(end,(u & -other.Size)+other.Size);
                    float bottom=SurfaceY(other.Point);
                    if (bottom>0 && bottom<y) Wall(next,bottom,y);
                    u=next;

                    void Wall(int to,float bottom,float top)
                    {
                        int id=Math.Abs(p.Material);
                        faces+=AddWall(mesh,side+1,plane,u,to,bottom,top,y,id,Color(p.Rgb),models?.Info(id).TopSoil==true);
                        low=Math.Min(low,(int)bottom);
                    }
                }
            }
        }
        void Refine(SurfaceColumn col,int x,int z,int size)
        {
            if (col.SplitSurface(x,z,size,step))
            {
                int h=size/2;
                Refine(col,x,z,h); Refine(col,x+h,z,h); Refine(col,x,z+h,h); Refine(col,x+h,z+h,h);
                return;
            }
            var p=col.Sample(x+size/2,z+size/2);
            if (p.Height<=0) return;
            ref byte sample=ref sampleSteps[(z>>5)*cols+(x>>5)];
            sample=Math.Max(sample,(byte)size);
            Top(x,z,x+size,z+size,p);
            Walls(x,z,size,p);
        }
        for (int z=0;z<n;z++)
        for (int x=0;x<n;x++)
        {
            int px=x*step,pz=z*step;
            if (volumetric[(pz>>5)*cols+(px>>5)] || sampler.At(tile.X+px,tile.Z+pz) is not {} col) continue;
            if (col.SplitSurface(px,pz,step,step)) { Refine(col,px,pz,step); continue; }
            var p=cells[z*n+x]=col.Sample(px+step/2,pz+step/2);
            if (p.Height>0)
            {
                sampleSteps[(pz>>5)*cols+(px>>5)]=(byte)step;
                Walls(px,pz,step,p);
            }
        }
        for (int z=0;z<n;z++)
        for (int x=0;x<n;x++)
        {
            int i=z*n+x;
            var p=cells[i];
            if (p.Height==0 || used[i]) continue;
            int w=1,h=1;
            while (x+w<n && !used[i+w] && cells[i+w]==p) w++;
            while (z+h<n)
            {
                int j=0;
                while (j<w && !used[i+h*n+j] && cells[i+h*n+j]==p) j++;
                if (j<w) break;
                h++;
            }
            for (int dz=0;dz<h;dz++) Array.Fill(used,true,i+dz*n,w);
            Top(x*step,z*step,(x+w)*step,(z+h)*step,p);
        }
        int topTriangles=(volume?.SurfaceTriangles??0)+faces*2;
        bool fineModels=view?.NeedsFineModels(tile)??true;
        if (sampler.HasCover)
        {
            AddCover(CoverLayer.Crown);
            if (sampler.HasSupports) AddCover(CoverLayer.Wood);
            if (sampler.HasFoliage && step<=8) AddCover(CoverLayer.Foliage);
        }
        void AddCover(CoverLayer layer)
        {
            int stride=Math.Max(1,step/2);
            for (int cz=0;cz<cols;cz++)
            for (int cx=0;cx<cols;cx++)
            {
                if (volumetric[cz*cols+cx]) continue;
                int ox=cx*32,oz=cz*32;
                var column=sampler.At(tile.X+ox,tile.Z+oz);
                if (column==null || !column.HasLayer(layer)) continue;
                for (int z=oz;z<oz+32;z+=stride)
                for (int x=ox;x<ox+32;x+=stride) Emit(column,x,z,stride);
            }
            void Emit(SurfaceColumn col,int x0,int z0,int size)
            {
                var c=col.CoverAt(x0+size/2,z0+size/2,layer);
                if (col.SplitCover(x0,z0,size,layer) || size>1 && models?.Info(c.Material).Model==true)
                {
                    int h=size/2;
                    Emit(col,x0,z0,h); Emit(col,x0+h,z0,h); Emit(col,x0,z0+h,h); Emit(col,x0+h,z0+h,h);
                    return;
                }
                if (c.Height==0) return;
                int y=(int)c.Height, baseY=c.Base, mat=c.Material, color=Color(c.Rgb);
                int x1=x0+size,z1=z0+size;
                if (witnessY==0) { wx=tile.X+x0; wz=tile.Z+z0; witnessY=y; }
                low=Math.Min(low,baseY); high=Math.Max(high,y);
                if (models?.Info(mat) is {Model:true} info)
                {
                    int before=mesh.IndicesCount;
                    for (int z=z0;z<z1;z++)
                    for (int x=x0;x<x1;x++)
                    for (int h=baseY;h<y;h++)
                    {
                        int wx=tile.X+x,wz=tile.Z+z,occ=0,blockers=0;
                        bool detail=info.Collapse==default;
                        for (int side=0;side<6;side++)
                        {
                            int ax=wx+(side==1?-1:side==2?1:0),az=wz+(side==3?-1:side==4?1:0);
                            var neighbour=(ax>>5)==(wx>>5) && (az>>5)==(wz>>5) ? col : sampler.At(ax,az);
                            int id=neighbour?.CoverBlockAt(ax,h+(side==0?1:side==5?-1:0),az)??0;
                            if (models.CullsFace(id,mat,side,false)) occ|=1<<side;
                            var next=models.Info(id);
                            if (id==-1 || next.Occludes || next.Cutout) blockers|=1<<side;
                            if (side<5 && id!=-1 && !next.Occludes && next.Collapse!=info.Collapse) detail=true;
                        }
                        if (occ==63) continue;
                        int shade=info.Cutout ? VoxelModels.CanopyLight((int)col.CoverAt(x,z).Height-h-1,blockers) : 255;
                        if (!models.Append(mesh,tile,mat,x,h,z,occ,fineModels && step<=2 && detail,shade,color,blockers:info.Cutout?blockers:0))
                            owned[(z>>5)*cols+(x>>5)]=1;
                    }
                    topTriangles+=(mesh.IndicesCount-before)/3;
                    return;
                }
                int start=mesh.VerticesCount;
                axis=0;
                Vertex(x0,y,z0,mat,color); Vertex(x0,y,z1,mat,color);
                Vertex(x1,y,z1,mat,color); Vertex(x1,y,z0,mat,color); Quad(start); topTriangles+=2;
                if (baseY>sampler.Cell(tile.X+x0,tile.Z+z0,step).Point.Height)
                {
                    axis=5;
                    start=mesh.VerticesCount;
                    Vertex(x0,baseY,z0,mat,color); Vertex(x1,baseY,z0,mat,color);
                    Vertex(x1,baseY,z1,mat,color); Vertex(x0,baseY,z1,mat,color); Quad(start);
                }
                for (int side=0;side<4;side++)
                {
                    axis=side+1;
                    bool alongZ=side<2, positive=(side&1)!=0;
                    int plane=alongZ ? (positive?x1:x0) : (positive?z1:z0);
                    int normal=plane+(positive?0:-1);
                    int u=alongZ?z0:x0, end=u+size;
                    int adjacentStride=normal>=0 && normal<tile.Size ? stride :
                        Math.Max(1,Math.Min(32,view?.BorderStep(tile,side,u)??step)/2);
                    while (u<end)
                    {
                        var (other,extent)=sampler.CoverCell(tile.X+(alongZ?normal:u),tile.Z+(alongZ?u:normal),adjacentStride,layer);
                        int next=Math.Min(end,(u & -extent)+extent);
                        if (other.Height<=baseY || other.Base>=y) Wall(u,next,baseY,y);
                        else { Wall(u,next,baseY,Math.Min(y,other.Base)); Wall(u,next,Math.Max(baseY,(int)other.Height),y); }
                        u=next;
                    }
                    void Wall(int from,int to,int bottom,int top)
                    {
                        if (bottom>=top) return;
                        faces+=AddWall(mesh,side+1,plane,from,to,bottom,top,y,mat,color,false);
                    }
                }
            }
        }
        return new(tile,mesh,low==int.MaxValue?0:low,high,topTriangles,ColumnPos.At(wx,wz),witnessY,complete,volume!=null,
            complete && !owned.AsSpan().Contains((byte)1) ? null : owned,SampleSteps:sampleSteps,ColumnHeights:heights);
    }
}
