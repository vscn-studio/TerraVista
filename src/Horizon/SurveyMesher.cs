using Vintagestory.API.Client;
using static TerraVista.FarSurface;
using static TerraVista.WorldSurvey;

namespace TerraVista;

internal static class SurveyMesher
{
    private readonly record struct Profile(SurveyVoxels Column, int Index,int Step)
    {
        public ReadOnlySpan<Run> Runs => Column.Ray(Index);
    }
    private readonly record struct Face(int Axis, int Plane, int Material, int Color, int SurfaceTop, int U0, int U1, int V0, int V1,float BottomInset=0);
    [ThreadStatic] private static List<Face>? work;

    public static TileGeometry Build(SurveyCache survey, HorizonTile tile, int mapX, int mapZ,
        VoxelModels models, bool pack, int stride = 16, int sampleStep = 16, HorizonView? view = null, MeshData? buffer = null,
        bool replacingExact=false)
    {
        var faces = work ??= new List<Face>();
        var flatWater=new List<Face>();
        var columns = new Dictionary<ColumnPos, SurveyVoxels?>();
        var air=new Dictionary<ColumnPos,ExteriorAir?>();
        var pages = new Dictionary<(HorizonTile, int), byte[]?>();
        int span=tile.Size/32;
        var mask = new byte[span*span];
        var sampleSteps = new byte[mask.Length];
        int width = Math.Clamp(mapX - tile.X, 0, tile.Size), depth = Math.Clamp(mapZ - tile.Z, 0, tile.Size);
        int low = int.MaxValue, high = 0, witnessY = 0;
        var witness = ColumnPos.At(tile.X, tile.Z);

        SurveyVoxels? Column(int wx, int wz)
        {
            if ((uint)wx >= mapX || (uint)wz >= mapZ) return null;
            var p = ColumnPos.At(wx, wz);
            if (columns.TryGetValue(p, out var found)) return found;
            var page = Tile(p);
            int index = Index(p);
            // Use the finest profile that can still affect a screen pixel.
            // The exact cached column remains intact for close-range refinement.
            SurveyVoxels? source=survey.ReadVoxel(p,sampleStep) ?? survey.ReadFinest(p);
            if (replacingExact && sampleStep>1 && source is not {ExactShape:true} &&
                survey.ReadVoxel(p,1) is {ExactShape:true} exact) source=exact;
            if (source is {Step:>1} && view is {ProjectionScale:>0})
            {
                double distance=view.SurfaceDistance(p.X*32,p.Z*32,32,source.MinY,source.MaxY);
                if (view.ProjectedPixels(1,distance)>=2)
                {
                    bool hasModel=false;
                    for (int ray=0;!hasModel && ray<source.RayCount;ray++)
                        foreach (var run in source.Ray(ray))
                            if (models.Info(run.Material).Model) { hasModel=true; break; }
                    if (hasModel) source=survey.ReadMeasured(p) ?? source;
                }
            }
            if (view is {ProjectionScale:>0} && source is {} finest && finest.Step<sampleStep)
            {
                source=survey.Coarsen(finest,sampleStep);
                if (replacingExact && finest.ExactShape)
                {
                    source.VerifyReduction(finest,models);
                    if (source.VerifiedReductionWidth==0) source=finest;
                }
            }
            // Older servers and caches supply measured flat caps until a
            // voxel page arrives. Their unknown interiors remain air.
            if (source == null)
            {
                for (int s = sampleStep; s <= 16; s *= 2)
                {
                    if (!pages.TryGetValue((page,s),out var tops)) pages[(page,s)]=tops=survey.Read(page,s);
                    if (tops == null) continue;
                    var profiles=new SurveyVoxels.ProfileBuilder(s,-1,Rays(s));
                    Span<Run> profile=stackalloc Run[1];
                    bool any = false;
                    int rayCount=Rays(s);
                    for (int r = 0; r < rayCount; r++)
                    {
                        var top = Read(tops, index * rayCount + r);
                        bool visible = top.Height > 0 && top.Block > 0 && !models.Info(top.Block).Hidden;
                        if (visible)
                        {
                            profile[0]=new(Math.Max(0,top.Height-1),top.Height,top.Block);
                            profiles.Add(profile);
                        }
                        else profiles.Add(ReadOnlySpan<Run>.Empty);
                        any |= visible;
                    }
                    if (any) source=profiles.Finish(measuredHeights:false);
                    break;
                }
            }
            bool needsFinerShape=source==null || view is {ProjectionScale:>0} &&
                (source.Step>1 || !source.MeasuredHeights) &&
                view.ProjectedPixels(source.Step,view.SurfaceDistance(p.X*32,p.Z*32,32,source.MinY,source.MaxY))>VoxelPixels;
            if (needsFinerShape && view is { ProjectionScale: > 0 })
            {
                // Prefer local, complete block profiles. A coarse volume sample
                // or an unmeasured surface cap must not become a large visible
                // voxel while the finer server reply is pending.
                source=survey.ReadMeasured(p) ??
                    (source is {MeasuredHeights:false} or {Step:>1} ? null : source);
            }
            columns.Add(p, source);
            return source;
        }

        Profile? At(int x, int z)
        {
            if (Column(tile.X + x, tile.Z + z) is not { } column) return null;
            int step = column.Step, n = 32 / step;
            return new(column, ((z & 31) / step) * n + (x & 31) / step,column.Footprint(x,z));
        }
        bool Culls(int other, int material)
        {
            if (other <= 0) return false;
            var a = models.Info(other);
            var b = models.Info(material);
            return a.Occludes || other == material || a.Leaves && b.Leaves || a.Water && b.Water || a.Ice && b.Ice;
        }
        bool VisibleAir(int x,int z,int bottom,int top)
        {
            if(view==null || view.CameraHeight==int.MinValue) return true;
            int wx=tile.X+x,wz=tile.Z+z;
            var p=ColumnPos.At(wx,wz);
            if(!air.TryGetValue(p,out var visible))
            {
                visible=new HorizonTile(p.X*32,p.Z*32,32).Distance(view.CenterX,view.CenterZ)<=view.Native+64 ? null :
                    Column(wx,wz) is {} source ? survey.Exterior(source,models) : null;
                air.Add(p,visible);
            }
            return visible?.Visible(wx&31,wz&31,bottom,top)??true;
        }
        void Add(int axis, int plane, int material, int u0, int u1, int v0, int v1, int surfaceTop = int.MaxValue,float bottomInset=0)
        {
            float topInset=axis is >=1 and <=4 && v1==surfaceTop ? models.Info(material).LiquidInset : 0;
            if (u0 >= u1 || v0-bottomInset >= v1-topInset) return;
            if(axis is 0 or 5)
            {
                if(!VisibleAir(u0,v0,axis==0?plane:plane-1,axis==0?plane+1:plane)) return;
            }
            else if(bottomInset==0 && !VisibleAir(axis<=2 ? plane-(axis==1?1:0) : u0,
                axis<=2 ? u0 : plane-(axis==3?1:0),v0,v1)) return;
            int rgb = models.Info(material).Color;
            int color = unchecked((int)0xff000000) | (rgb & 255) << 16 | (rgb & 0xff00) | rgb >> 16;
            faces.Add(new(axis, plane, material, color, surfaceTop, u0, u1, v0, v1,bottomInset));
        }

        var mesh = buffer?.Clear() ?? new MeshData(128,192,withUv:true,withRgba:true,withFlags:true);
        using var rectangles = pack ? new GpuGeometry.Rectangles(tile, models) : null;
        for (int cz = 0; cz < depth; cz += 32)
        for (int cx = 0; cx < width; cx += 32)
        {
            // Bound the sort to one column. Equal faces merge without
            // expanding occupied voxels or erasing measured air gaps.
            faces.Clear();
            if (Column(tile.X + cx, tile.Z + cz) is not { } column) continue;
            int beforeFaces=mesh.IndicesCount+(rectangles?.Count??0)+flatWater.Count;
            bool hasFaces = false, unresolvedModels = false;
            // A leaf-level tile can still carry coarse voxel profiles. Those
            // profiles are suitable for distant silhouette, but using box
            // faces for visible model blocks creates conspicuous cubes.
            bool readableModels=column.Step==1;
            bool modelDetail=view==null || view.ProjectedPixels(1,
                view.SurfaceDistance(tile.X+cx,tile.Z+cz,32,column.MinY,column.MaxY))>=2;
            for (int z = cz; z < Math.Min(depth, cz + 32); z += column.Step)
            for (int x = cx; x < Math.Min(width, cx + 32); x += column.Step)
            {
                var profile = At(x, z)!.Value;
                if((x&(profile.Step-1))!=0 || (z&(profile.Step-1))!=0) continue;
                int ex = Math.Min(width, x + profile.Step), ez = Math.Min(depth, z + profile.Step);
                var runs = profile.Runs;
                for (int i = 0; i < runs.Length; i++)
                {
                    var run = runs[i];
                    if (models.Info(run.Material) is {Hidden:true} || !readableModels && models.Info(run.Material).Dynamic) continue;
                    hasFaces = true;
                    low = Math.Min(low, run.Bottom);
                    high = Math.Max(high, run.Top);
                    if (witnessY == 0) { witness = ColumnPos.At(tile.X + x, tile.Z + z); witnessY = run.Top; }
                    if (readableModels && models.Info(run.Material).Model)
                    {
                        // Equal solid profiles can share face rectangles. Native
                        // authored models still keep every original block origin.
                        for(int mz=z;mz<ez;mz++)
                        for(int mx=x;mx<ex;mx++)
                            if(!AddModels(mx,mz,run,modelDetail)) unresolvedModels=true;
                        continue;
                    }
                    int upper = i + 1 < runs.Length && runs[i + 1].Bottom == run.Top ? runs[i + 1].Material : 0;
                    int lower = i > 0 && runs[i - 1].Top == run.Bottom ? runs[i - 1].Material : 0;
                    bool exposed = !Culls(upper, run.Material);
                    if (exposed) Add(0, run.Top, run.Material, x, ex, z, ez);
                    if (run.Bottom > Math.Max(0, column.Floor) && !Culls(lower, run.Material))
                        Add(5, run.Bottom, run.Material, x, ex, z, ez);
                }
                // Both profiles are ordered from bottom to top. Walk their
                // intersections once, including narrower neighbours at LOD seams.
                for (int side = 1; side <= 4; side++)
                {
                    bool alongZ = side <= 2;
                    int plane = side switch { 1 => x, 2 => ex, 3 => z, _ => ez };
                    int normal = side is 1 or 3 ? plane - 1 : plane;
                    int end = alongZ ? ez : ex;
                    for (int u = alongZ ? z : x; u < end;)
                    {
                        int ox=alongZ ? normal : u, oz=alongZ ? u : normal;
                        var other = At(ox,oz);
                        // Sampled coarse footprints must not invent deep cliffs.
                        // Exact block intervals already bound their real sides,
                        // which remain visible while a neighbour is pending.
                        bool unknown=other==null && (uint)(tile.X+ox)<mapX && (uint)(tile.Z+oz)<mapZ;
                        int next = other is { } adjacent ? Math.Min(end, (u & -adjacent.Step) + adjacent.Step) : end;
                        ReadOnlySpan<Run> opposing = other is {} neighbor ? neighbor.Runs : [];
                        int first = 0;
                        for (int i=0;i<runs.Length;i++)
                        {
                            var run = runs[i];
                            var info = models.Info(run.Material);
                            if (info.Hidden || info.Dynamic || readableModels && info.Model) continue;
                            if (unknown && !(column.Step==1 && column.MeasuredHeights && column.Floor>=0) &&
                                run.Bottom<=Math.Max(0,column.Floor)) continue;
                            int upper = i+1<runs.Length && runs[i+1].Bottom==run.Top ? runs[i+1].Material : 0;
                            int surfaceTop = (info.TopSoil || info.LiquidInset>0) && !Culls(upper,run.Material) ? run.Top : int.MaxValue;
                            int bottom = run.Bottom;
                            float bottomInset=0;
                            while (first<opposing.Length && opposing[first].Top<=bottom) first++;
                            for (int j=first;j<opposing.Length && opposing[j].Bottom<run.Top;j++)
                            {
                                var occupied=opposing[j];
                                if (!Culls(occupied.Material,run.Material)) continue;
                                if (occupied.Bottom>bottom) Add(side,plane,run.Material,u,next,bottom,occupied.Bottom,surfaceTop,bottomInset);
                                if (occupied.Top>bottom) bottomInset=models.Info(occupied.Material).LiquidInset;
                                bottom=Math.Max(bottom,occupied.Top);
                                if (bottom>=run.Top) break;
                            }
                            if (bottom-bottomInset < run.Top-(surfaceTop==run.Top ? info.LiquidInset : 0))
                                Add(side, plane, run.Material, u, next, bottom, run.Top, surfaceTop,bottomInset);
                        }
                        u = next;
                    }
                }
            }
            Emit(faces,true);
            // A column containing only unresolved/hidden models is not a
            // drawable replacement for its previous mesh. Data presence alone
            // must not claim ownership and punch a hole in the fallback.
            if (hasFaces && mesh.IndicesCount+(rectangles?.Count??0)+flatWater.Count>beforeFaces)
            {
                int index=(cz/32)*span+cx/32;
                // An exact cached column is a complete replacement only when
                // every visible authored model has also finished baking.
                mask[index]=(column.ExactShape || column.VerifiedReductionWidth>0) && !unresolvedModels ? (byte)2 : (byte)1;
                sampleSteps[index]=column.ExactShape ? (byte)1 : column.Step==1 ? byte.MaxValue : (byte)column.Step;
            }
        }
        Emit(flatWater,false);

        var result = new TileGeometry(tile, mesh, low == int.MaxValue ? 0 : low, high,
            mesh.IndicesCount / 3 + 2 * (rectangles?.Count ?? 0), witness, witnessY, false,
            ColumnCoverage: mask, Lightweight: true, Survey: true, SampleSteps: sampleSteps);
        return rectangles == null ? result : result with
        {
            Packed = result.SurfaceTriangles > 0 ? rectangles.Finish(result) : null,
            SourceMesh = null
        };

        bool AddModels(int x,int z,Run run,bool detail)
        {
            if(!VisibleAir(x,z,run.Bottom,run.Top)) return true;
            var info=models.Info(run.Material);
            int rgb=info.Color;
            int color=unchecked((int)0xff000000)|(rgb&255)<<16|(rgb&0xff00)|rgb>>16;
            for (int y=run.Bottom;y<run.Top;y++)
            {
                int occupied=0;
                bool enclosed=info.HideEnclosedFoliage;
                for (int side=0;side<6;side++)
                {
                    int oy=side==0 ? y+1 : side==5 ? y-1 : y;
                    var ray=At(x+(side==2 ? 1 : side==1 ? -1 : 0),z+(side==4 ? 1 : side==3 ? -1 : 0));
                    int other=0;
                    if (ray is {} r)
                        foreach (var neighbor in r.Runs)
                        {
                            if (neighbor.Bottom>oy) break;
                            if (neighbor.Top>oy) { other=neighbor.Material; break; }
                        }
                    if (models.CullsFace(other,run.Material,side,false)) occupied|=1<<side;
                    var adjacent=models.Info(other);
                    if (side<5 && (other==0 || !VoxelModels.CoversFoliage(info,adjacent,side))) enclosed=false;
                }
                if (enclosed || occupied==63) continue;
                if (!models.Append(mesh,tile,run.Material,x,y,z,occupied,detail,255,color,
                    bounded:false)) return false;
                low=Math.Min(low,y-1); high=Math.Max(high,y+2);
            }
            return true;
        }

        void Emit(List<Face> group,bool collectWater)
        {
            if (group.Count==0) return;
            Merge(group, false);
            Merge(group, true);
            foreach (var face in group)
            {
                // Only complete coplanar water caps can join across columns.
                // Coastlines, material boundaries and gaps retain their own edges.
                if (collectWater && face.Axis is (0 or 5) && face.U1-face.U0==32 && face.V1-face.V0==32 &&
                    models.Info(face.Material).Water)
                {
                    flatWater.Add(face);
                    continue;
                }
                if (face.Axis is >= 1 and <= 4)
                {
                    var info = models.Info(face.Material);
                    float top = face.V1 - (face.V1 == face.SurfaceTop ? info.LiquidInset : 0);
                    SurfaceMesher.AddWall(mesh, face.Axis, face.Plane, face.U0, face.U1, face.V0-face.BottomInset, top,
                        face.SurfaceTop, face.Material, face.Color, info.TopSoil, rectangles);
                    continue;
                }
                float y = face.Plane - (face.Axis == 0 ? models.Info(face.Material).LiquidInset : 0);
                int id = face.Axis == 5 ? -face.Material : face.Material;
                int color=face.Color, flags=0;
                if (rectangles != null) rectangles.Add(face.U0, y, face.V0, face.U1, y, face.V1, id, face.Axis, color,flags);
                else
                {
                    int first = mesh.VerticesCount;
                    void Vertex(int x, int z) => mesh.AddVertexWithFlags(x, y, z, id, face.Axis, color, flags);
                    Vertex(face.U0, face.V0);
                    if (face.Axis == 0) { Vertex(face.U0, face.V1); Vertex(face.U1, face.V1); Vertex(face.U1, face.V0); }
                    else { Vertex(face.U1, face.V0); Vertex(face.U1, face.V1); Vertex(face.U0, face.V1); }
                    mesh.AddQuadIndices(first);
                }
            }
        }
    }

    // Only equal coplanar faces merge. Material and direction remain in the key.
    private static void Merge(List<Face> faces, bool vertical)
    {
        faces.Sort((a, b) =>
        {
            int key = a.Axis.CompareTo(b.Axis);
            if (key == 0) key = a.Plane.CompareTo(b.Plane);
            if (key == 0) key = a.Material.CompareTo(b.Material);
            if (key == 0) key = a.SurfaceTop.CompareTo(b.SurfaceTop);
            if (key == 0) key = a.BottomInset.CompareTo(b.BottomInset);
            if (key == 0) key = (vertical ? a.U0 : a.V0).CompareTo(vertical ? b.U0 : b.V0);
            if (key == 0) key = (vertical ? a.U1 : a.V1).CompareTo(vertical ? b.U1 : b.V1);
            if (key == 0) key = (vertical ? a.V0 : a.U0).CompareTo(vertical ? b.V0 : b.U0);
            return key;
        });
        int written = 0;
        for (int i = 0; i < faces.Count; i++)
        {
            var next = faces[i];
            if (written > 0)
            {
                var previous = faces[written - 1];
                bool same = previous.Axis == next.Axis && previous.Plane == next.Plane && previous.Material == next.Material &&
                    previous.SurfaceTop == next.SurfaceTop && previous.BottomInset == next.BottomInset;
                if (same && (vertical ? previous.U0 == next.U0 && previous.U1 == next.U1 && previous.V1 == next.V0 :
                    previous.V0 == next.V0 && previous.V1 == next.V1 && previous.U1 == next.U0))
                {
                    faces[written - 1] = vertical ? previous with { V1 = next.V1 } : previous with { U1 = next.U1 };
                    continue;
                }
            }
            faces[written++] = next;
        }
        faces.RemoveRange(written, faces.Count - written);
    }
}
