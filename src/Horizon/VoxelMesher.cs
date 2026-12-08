using Vintagestory.API.Client;

namespace TerraVista;

internal static class VoxelMesher
{
    [ThreadStatic] private static Face[]? faceScratch;
    // Side ordering is shared with the surface shader.
    private static readonly (int X,int Y,int Z)[] Offsets = [(0,1,0),(-1,0,0),(1,0,0),(0,0,-1),(0,0,1),(0,-1,0)];
    private static int Color(int rgb) => unchecked((int)0xff000000) | ((rgb & 255)<<16) | (rgb & 0xff00) | (rgb>>16);

    private readonly record struct Face(int Material,int Color,float Inset);

    public static TileGeometry? TryBuild(SurfaceStore store,HorizonTile tile,VoxelModels models,int mapX,int mapZ,
        HorizonView? view,bool[] volumetric,MeshData? buffer=null)
    {
        int cols=tile.Size/32;
        if (tile.Step>8) return null;
        bool fineModels=view?.NeedsFineModels(tile)??true;
        bool farModels=view?.UsesFarModels(tile)??false;
        var mesh=buffer?.Clear()??new MeshData(256,384,withUv:true,withRgba:true,withFlags:true);
        var faces=faceScratch??=new Face[6*1024];
        // Also clear after a previous build aborted at its geometry budget.
        Array.Clear(faces);
        int min=int.MaxValue,max=0,witness=0,count=0;
        byte[]? quality=null;
        var heights=new ushort[cols*cols];
        var sampleSteps=new byte[cols*cols];
        var witnessColumn=ColumnPos.At(tile.X,tile.Z);
        for (int z=0;z<cols;z++)
        for (int x=0;x<cols;x++)
        {
            var key=new ColumnPos((tile.X>>5)+x,(tile.Z>>5)+z);
            if (!key.InWorld(mapX,mapZ) || store.Get(key) is not { Volume:{} vol } col) continue;
            volumetric[z*cols+x]=true;
            sampleSteps[z*cols+x]=1;
            heights[z*cols+x]=(ushort)col.Sample(16,16).Height;
            count++;
            int before=mesh.VerticesCount;
            Append(col,vol,x*32,z*32);
            if (quality?[z*cols+x]==1 && mesh.VerticesCount==before)
                quality[z*cols+x]=0; // Pending models cannot own a drawable fallback.
            if (before==0 && mesh.VerticesCount>0) witnessColumn=key;
        }
        return count==0 ? null : new(tile,mesh,min==int.MaxValue?0:min,max,mesh.IndicesCount/3,witnessColumn,witness,count==cols*cols,true,quality,
            SampleSteps:sampleSteps,ColumnHeights:heights);

        void Append(SurfaceColumn col,VoxelVolume vol,int ox,int oz)
        {
            var columnPos=ColumnPos.At(tile.X+ox,tile.Z+oz);
            var air=view is {CameraHeight: not int.MinValue} && new HorizonTile(columnPos.X*32,columnPos.Z*32,32).Distance(view.CenterX,view.CenterZ)>view.Native+64 &&
                store.Survey.ReadMeasured(columnPos) is {} source ? store.Survey.Exterior(source,models) : null;
            var neighbours=new SurfaceColumn?[4];
            var borders=new FarSurface?[4];
            var spacings=new int[4];
            for (int i=0;i<4;i++)
            {
                var off=Offsets[i+1];
                int wx=tile.X+ox+16+off.X*32,wz=tile.Z+oz+16+off.Z*32;
                int nominal=view?.StepAt(wx,wz,tile.Step)??tile.Step;
                if ((uint)wx>=mapX || (uint)wz>=mapZ) continue;
                var pos=ColumnPos.At(wx,wz);
                bool fine=view==null || view.DetailedAt(wx,wz,nominal);
                if (fine) neighbours[i]=store.Get(pos);
                if (neighbours[i]?.Volume==null)
                {
                    borders[i]=store.GetFar(pos);
                    spacings[i]=fine?FarSurface.Unit:FarMesher.Spacing(nominal);
                }
            }
            var samples=new SurfacePoint[1024];
            var leaves=new SurfacePoint[1024];
            for (int i=0;i<1024;i++)
            {
                samples[i]=col.Sample(i&31,i>>5);
                leaves[i]=col.CoverAt(i&31,i>>5);
            }
            int At(int x,int y,int z,int side)
            {
                if ((uint)x<32 && (uint)z<32) return vol.Get(x,y,z);
                int wx=tile.X+ox+x,wz=tile.Z+oz+z;
                if ((uint)wx>=mapX || (uint)wz>=mapZ) return 0;
                if (borders[side-1] is {} summary)
                    return FarMesher.Occupant(FarMesher.ReadRay(summary,wx,wz,spacings[side-1],models),y,models);
                var neighbour=neighbours[side-1];
                if (neighbour==null) return -1;
                if (neighbour.Volume is {} nv && y>=nv.Bottom && y<nv.Top) return nv.Get(x,y,z);
                var point=neighbour.Sample(wx,wz);
                if (y>=point.Height) return 0;
                return point.Material<0 ? -point.Material : -1;
            }
            void Model(int x,int y,int z,int id,int occ,int tint,ReadOnlySpan<int> neighboursByFace)
            {
                var info=models.Info(id);
                // LOD tile size is a batching choice, not a reason to replace
                // visible block models with their coarse fallback. Use the
                // projected size of one block so camera zoom/FOV can request
                // the native model detail immediately, even in a larger tile.
                bool modelVisible=view is {ProjectionScale:>0}
                    ? view.ProjectedPixels(1,view.SurfaceDistance(tile.X+ox+x,tile.Z+oz+z,1,y,y+1))>=2
                    : fineModels;
                bool detailed=info.Collapse==default && (fineModels || modelVisible);
                bool enclosed=farModels && info.HideEnclosedFoliage;
                int blockers=0;
                for (int side=0;side<6;side++)
                {
                    int adjacent=neighboursByFace[side];
                    var next=models.Info(adjacent);
                    if (enclosed && side<5 && (adjacent<=0 || !VoxelModels.CoversFoliage(info,next,side))) enclosed=false;
                    if (adjacent>0 && (next.Occludes || next.Cutout)) blockers|=1<<side;
                    if (side<5 && adjacent!=-1 && !next.Occludes && info.Collapse!=next.Collapse && modelVisible) detailed=true;
                }
                if (enclosed) return;
                int shade=info.Cutout ? VoxelModels.CanopyLight((int)leaves[z*32+x].Height-y-1,blockers) : 255;
                Span<byte> light=stackalloc byte[7];
                int own=vol.SkyAt(x,y,z);
                if (own>=0)
                {
                    light[6]=models.Sunlight(own);
                    for (int side=0;side<6;side++)
                    {
                        var off=Offsets[side];
                        int ax=x+off.X,az=z+off.Z,h=y+off.Y;
                        var next=(uint)ax<32 && (uint)az<32 ? vol : neighbours[side-1]?.Volume;
                        int neighbouring=next?.SkyAt(ax,h,az)??-1;
                        if (neighbouring<0 && side==0 && h>=leaves[z*32+x].Height && h>=samples[z*32+x].Height)
                            neighbouring=models.OpenSkyLevel;
                        light[side]=models.Sunlight(Math.Max(own,neighbouring));
                    }
                }
                int before=mesh.VerticesCount;
                if (!models.Append(mesh,tile,id,ox+x,y,oz+z,occ,detailed,shade,tint,own>=0?light:default,info.Cutout?blockers:0))
                {
                    quality??=Enumerable.Repeat((byte)2,cols*cols).ToArray();
                    quality[(oz>>5)*cols+(ox>>5)]=1;
                }
                if (before==mesh.VerticesCount) return;
                min=Math.Min(min,y-1); max=Math.Max(max,y+2); witness=Math.Max(witness,y+1);
            }
            Span<int> neighboursByFace=stackalloc int[6];
            for (int sec=0;sec<vol.Sections.Length;sec++)
            {
                var section=vol.Sections[sec];
                if (section.Palette is [0]) continue;
                bool uniformOpaque=section.Bits==0 && models.Info(section.Palette[0]) is
                    { Occludes:true, CullMode:not EnumFaceCullMode.NeverCull };
                for (int ly=0;ly<32;ly++)
                {
                    int y=vol.Bottom+sec*32+ly,occupiedSides=0;
                    bool solidLayer=uniformOpaque && ly>0 && ly<31;
                    for (int z=0;z<32;z++)
                    for (int x=0;x<32;x++)
                    {
                        // A uniform opaque section can expose faces only along its shell.
                        if (solidLayer && x is >0 and <31 && z is >0 and <31) continue;
                        int cell=z*32+x,id=section.Get((ly<<10)+cell);
                        if (id==0) continue;
                        var info=models.Info(id);
                        if (info.Hidden) continue;
                        int occ=0;
                        int above=At(x,y+1,z,0);
                        neighboursByFace[0]=above;
                        if (models.CullsFace(above,id,0,!info.Model)) occ=1;
                        for (int side=1;side<6;side++)
                        {
                            var off=Offsets[side];
                            int adjacent=At(x+off.X,y+off.Y,z+off.Z,side);
                            neighboursByFace[side]=adjacent;
                            if (models.CullsFace(adjacent,id,side,!info.Model) || side==5 && y==vol.Bottom) occ|=1<<side;
                        }
                        if(air!=null)
                        {
                            if(info.Model && !air.Visible(x,z,y,y+1)) continue;
                            for(int side=0;side<6;side++)
                            {
                                var off=Offsets[side];
                                if(!air.Visible(x+off.X,z+off.Z,y+off.Y,y+off.Y+1)) occ|=1<<side;
                            }
                        }
                        if (occ==63) continue;
                        int rgb=Math.Abs(samples[cell].Material)==id ? samples[cell].Rgb :
                            leaves[cell].Material==id ? leaves[cell].Rgb : info.Color;
                        int tint=Color(rgb);
                        min=Math.Min(min,y-1); max=Math.Max(max,y+2); witness=Math.Max(witness,y+1);
                        if (info.Model) { Model(x,y,z,id,occ,tint,neighboursByFace); continue; }
                        bool buried=info.TopSoil && ((occ&1)!=0 || y+1>=vol.Top && samples[cell].Height>y+1);
                        for (int side=0;side<6;side++)
                        {
                            if ((occ&(1<<side))!=0) continue;
                            int index=side is 1 or 2 ? x*32+z : cell;
                            int material=buried && side is >=1 and <=4 ? -id:id;
                            faces[side*1024+index]=new(material,tint,side==0 || above==0 ? info.LiquidInset:0);
                            occupiedSides|=1<<side;
                        }
                    }
                    for (int side=0;side<6;side++)
                    {
                        if ((occupiedSides&(1<<side))==0) continue;
                        var layer=faces.AsSpan(side*1024,1024);
                        for (int row=0;row<32;row++)
                        for (int u=0;u<32;u++)
                        {
                            var face=layer[row*32+u];
                            if (face.Material==0) continue;
                            int width=1,depth=1;
                            while (u+width<32 && layer[row*32+u+width]==face) width++;
                            if (side is 0 or 5)
                                while (row+depth<32 && layer.Slice((row+depth)*32+u,width).IndexOfAnyExcept(face)<0) depth++;
                            for (int dz=0;dz<depth;dz++) layer.Slice((row+dz)*32+u,width).Clear();
                            SurfaceMesher.CheckBudget(mesh);
                            int id=Math.Abs(face.Material);
                            float top=y+1-face.Inset;
                            if (side is 0 or 5)
                            {
                                int start=mesh.VerticesCount;
                                void V(int px,int pz)=>mesh.AddVertexWithFlags(ox+px,side==0?top:y,oz+pz,side==0?id:-id,side,face.Color,0);
                                V(u,row);
                                if (side==0) { V(u,row+depth); V(u+width,row+depth); V(u+width,row); }
                                else { V(u+width,row); V(u+width,row+depth); V(u,row+depth); }
                                mesh.AddQuadIndices(start);
                            }
                            else
                            {
                                int plane=row+(side<=2?ox:oz)+(side is 2 or 4?1:0);
                                int from=u+(side<=2?oz:ox);
                                SurfaceMesher.AddWall(mesh,side,plane,from,from+width,y,top,
                                    face.Material<0?float.PositiveInfinity:top,id,face.Color,models.Info(id).TopSoil);
                            }
                            u+=width-1;
                        }
                    }
                }
            }
        }
    }
}
