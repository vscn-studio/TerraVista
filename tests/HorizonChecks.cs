using System.Numerics;
using System.IO.Compression;
using TerraVista;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.Common;
using Vintagestory.Server;

internal static class HorizonChecks
{
    private class BehaviorMeshFixture
    {
        protected MeshData mesh=new(4);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
    private static SurfaceColumn Flat(SurfaceSource source, int height,int material=0)
    {
        var c = new SurfaceColumn(source);
        for (int i = 0; i < SurfaceColumn.Width * SurfaceColumn.Width; i++) c.Set(i, height, 0x478559,material);
        return c;
    }

    private static void CheckPreloadArea()
    {
        foreach (int w in new[]{1,2,7,16,25})
        foreach (int h in new[]{1,4,9,24})
        foreach (int r in new[]{0,1,5,32})
        {
            var area=new PreloadArea {Width=w,Length=h,Radius=r};
            var expected=new HashSet<ColumnPos>();
            for (int z=0;z<h;z++) for (int x=0;x<w;x++)
                if (r==0 || Math.Max(Math.Abs(x-w/2),Math.Abs(z-h/2))<=r) expected.Add(new(x,z));
            Require(area.Total==expected.Count,"preload footprint count");
            int ring=0;
            for (long index=0;index<area.Total;index++)
            {
                var p=area.Column(index);
                int next=Math.Max(Math.Abs(p.X-w/2),Math.Abs(p.Z-h/2));
                Require(next>=ring && expected.Remove(p),"preload duplicated, skipped or reordered a column");
                ring=next;
            }
        }
        var full=TerraVista.Tests.OverviewArea.Create(25600,25600,0,false);
        Require(full.Width==800 && full.Depth==800 && full.Scope=="full","even full-map benchmark footprint");
        var rect=TerraVista.Tests.OverviewArea.Create(1024,512,0,false);
        Require(rect.Width==32 && rect.Depth==16 && rect.CameraX==512 && rect.CameraZ==256,"rectangular overview");
    }

    public static void Run()
    {
        CheckUploadBudget();
        CheckPreloadArea();
        CheckDynamicShapeExclusion();
        CheckCoverageBufferBounds();
        CheckSparseCoverage();
        CheckRetreatMeshRetention();
        CheckCacheMigration();
        CheckProgressiveWaterMesh();
        CheckVisibleTops();
        CheckCaptureAboveRain();
        CheckTallCapture();
        CheckHandoffOwnership();
        BoundaryChecks.Run();
        CheckLiquidTop();
        CheckSurfaceCaps();
        CheckGrassFaces();
        CheckGroundUnderSnowCover();
        CheckDistantSurfaces();
        CheckWorldSurvey();
        CheckSurveySurface();
        CheckProjectedTerrain();
        CheckProjectedProfiles();
        ShapeFidelityChecks.Run();
        CheckDistantBlockFaces();
        CheckOffGridDetail();
        CheckExactVolumeFaces();
        CheckDenseNativeModels();
        CheckEnclosedFoliage();
        CheckNativeIndices();
        CheckPackedFaces();
        CheckSharedModels();
        CheckExteriorAir();
        CheckSpatialClusters();
        CheckMap();
        CheckIncompleteColumns();
        CheckCameraStreaming();
        CheckEarlyWater();
        CheckSavedTerrain();
        CheckSpatialClimate();
        CheckSkylight();
        const int x = 400016, z = 400016, native = 128, radius = 1536;
        var view = new HorizonView(x,z,radius,native,0,-1,1000000,1000000,true);
        Require(view.Tiles.Any(t => t.Distance(x,z) > native * 8), "no truly distant tiles");
        Require(view.Tiles.Select(t => t.Step).Distinct().Count() >= 4, "inadequate LOD ladder");
        var longView = new HorizonView(x,z,4096,native,0,-1,1000000,1000000,true);
        Require(longView.Tiles.Any(t => t.Distance(x,z) > 3500), "horizon capped at the vanilla graphics slider");
        var pages=longView.Patches.ToHashSet();
        for (int dz=-3900;dz<=3900;dz+=127)
        for (int dx=-3900;dx<=3900;dx+=149)
        {
            if ((long)dx*dx+(long)dz*dz>4096L*4096) continue;
            var col=ColumnPos.At(x+dx,z+dz);
            Require(pages.Contains(new(col.X & -8,col.Z & -8)), "no saved-data request covers this distant column");
        }
        foreach (int setting in new[]{128,512,1024,1536})
        {
            var band=new HorizonView(x,z,4096,setting,1,0,1000000,1000000,true);
            var p=ColumnPos.At(x+setting,z);
            Require(band.NeedsVolume(p) && band.Requests.Contains(p) && band.StepAt(p.X*32,p.Z*32,0)==1,
                "native handoff has no full-resolution volume request at "+setting);
            if (setting>=512) Require(band.StepAt(x,z,0)>1 && !band.NeedsVolume(ColumnPos.At(x,z)),"full-resolution native interior");
        }
        for (int dx = -radius; dx <= radius; dx += 57)
        for (int dz = -radius; dz <= radius; dz += 67)
        {
            if ((long)dx*dx + (long)dz*dz > radius*radius) continue;
            Require(view.Tiles.Count(t => x+dx >= t.X && x+dx < t.X+t.Size && z+dz >= t.Z && z+dz < t.Z+t.Size) == 1,
                "quadtree has a hole or overlapping levels");
        }
        Require(new HorizonView(16,16,256,128,0,1,1024,1024,true).Requests.All(p =>
            p.X >= 0 && p.Z >= 0 && p.X < 32 && p.Z < 32), "requests outside world");

        var root = Directory.CreateTempSubdirectory("terravista-geometry-");
        try
        {
            var path = SurfaceStore.DatabasePath(root.FullName, "world-A");
            using (var db = new SurfaceStore(path))
            {
                CheckVolumes(db);
                CheckVolumeBorders();
                var historic = Flat(SurfaceSource.Observed, 80);
                historic.Set(0,80,0x304060,-7);
                db.Put(new(125,128),historic);
                Require(SurfaceMesher.Sample(db, 128, 128) == null, "fabricated terrain without data");
                var p = new ColumnPos(0,0);
                Require(!db.Put(p,Flat(SurfaceSource.PartialSave,90),archive:true) && !db.Put(p,Flat(SurfaceSource.Preview,100)) &&
                    !db.HasSurface(p) && db.Get(p)==null,"unconfirmed generation entered the drawable cache");
                Require(db.Put(p, Flat(SurfaceSource.Saved, 100)), "missing saved column");
                Require(SurfaceMesher.Sample(db, 128, 128) == null, "single column extended over unknown region");
                db.Put(new(8,0), Flat(SurfaceSource.Saved, 110));
                Require(SurfaceMesher.Sample(db,128,0)==null,"two columns covered an unknown edge");
                db.Put(new(0,8), Flat(SurfaceSource.Saved, 150));
                db.Put(new(8,8), Flat(SurfaceSource.Saved, 160));
                Require(SurfaceMesher.Sample(db,128,128)==null,"four columns covered an unknown bay");
                var finer=SurfaceMesher.Build(db,new(64,0,64),1024,1024);
                var coarser=SurfaceMesher.Build(db,new(128,0,128),1024,1024);
                Require(finer.SurfaceTriangles==0 && coarser.SurfaceTriangles==0,"unsampled tile emitted geometry");
                CheckShoreline();
                Require(db.Put(p, Flat(SurfaceSource.Saved, 208)), "live data did not update saved terrain");
                Require(db.Put(p, Flat(SurfaceSource.Observed, 218)), "client exploration did not supersede save");
                Require(!db.Put(p, Flat(SurfaceSource.Preview, 88)), "preview overwrote observed edit");
                Require(db.Put(p, Flat(SurfaceSource.Observed, 219)), "new player edit ignored");
                Require(!db.Put(p, Flat(SurfaceSource.Observed, 219)), "unchanged data rewritten");
                for (int cz = 16; cz <= 18; cz++)
                for (int cx = 16; cx <= 18; cx++) db.Put(new(cx,cz), Flat(SurfaceSource.Saved, 110));
                var flat = SurfaceMesher.Build(db, new(512,512,64), 1024,1024);
                Require(flat.SurfaceTriangles == 2, "uniform water tile was not compressed");
                var spike=Flat(SurfaceSource.Observed,110);
                spike.Set(15*32+13,119,0x556633,42);
                spike.Set(16*32+13,110,0x556633,43);
                db.Put(new(16,16),spike);
                var detail=SurfaceMesher.Build(db,new(512,512,32),1024,1024);
                AxisFaces(detail);
                Require(detail.Mesh.Uv.Take(detail.Mesh.VerticesCount*2).Count(v=>v==42)==4 &&
                    detail.Mesh.Uv.Take(detail.Mesh.VerticesCount*2).Count(v=>v==-42)==16, "one-block pillar lost its four vertical walls");
                Require(detail.Mesh.Uv.Take(detail.Mesh.VerticesCount*2).Contains(43), "material boundary merged away");
                var copy=SurfaceColumn.Decode(SurfaceSource.Observed,spike.Encode());
                Require(copy.SameAs(spike) && copy.Sample(13,15).Material==42, "material ID or full resolution lost on disk");
                spike.SetCover(18*32+20,126,123,0x354c28,196);
                spike.SetCover(18*32+20,123,110,0x66503a,197,CoverLayer.Wood);
                db.Put(new(16,16),spike);
                var crown=SurfaceMesher.Build(db,new(512,512,32),1024,1024);
                AxisFaces(crown);
                for (int i=0;i<crown.Mesh.VerticesCount;i++)
                    if (Math.Abs(crown.Mesh.Uv[2*i])==196)
                        Require(crown.Mesh.xyz[3*i+1] is 123 or 126,"canopy filled the air below the leaves");
                Require(crown.Mesh.Uv.Take(crown.Mesh.VerticesCount*2).Count(v=>v==-196)==16,"canopy lost its exposed vertical sides");
                var crownCopy=SurfaceColumn.Decode(SurfaceSource.Observed,spike.Encode());
                Require(crownCopy.CoverAt(20,18) is { Height:126, Base:123, Material:196 } && crownCopy.Sample(20,18).Height==110,
                    "ground and suspended crown failed to survive compression");
                Require(crownCopy.CoverAt(20,18,CoverLayer.Wood) is { Height:123, Base:110, Material:197 } && crownCopy.SameAs(spike),
                    "trunk and leaf spans lost their distinct materials");
                var raw=new byte[1024];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(raw.AsSpan(34),123);
                using var oldBytes=new MemoryStream();
                using (var writer=new System.IO.Compression.BrotliStream(oldBytes,System.IO.Compression.CompressionLevel.Fastest,true))
                    writer.Write(raw);
                var legacy=SurfaceColumn.Decode(SurfaceSource.Observed,oldBytes.ToArray());
                Require(legacy.Legacy && legacy.Sample(2,2).Height==123 && legacy.Sample(3,3).Height==123,
                    "0.2 cache migration lost a surface");
                var mixed=new HorizonView(510,510,500,128,1,0,1024,1024,false);
                var tile=mixed.Tiles.First(t=>t.Step==1 && mixed.StepAt(t.X+t.Size,t.Z+t.Size/2,1)>1);
                int edgeX=tile.X>>5, edgeZ=tile.Z>>5;
                db.Put(new(edgeX,edgeZ),Flat(SurfaceSource.Observed,130));
                db.Put(new(edgeX+1,edgeZ),Flat(SurfaceSource.Observed,100));
                var edge=SurfaceMesher.Build(db,tile,1024,1024,mixed).Mesh;
                int closed=0;
                for (int v=0;v<edge.VerticesCount;v+=4)
                    if (Enumerable.Range(v,4).All(i=>edge.xyz[3*i]==32) &&
                        Enumerable.Range(v,4).Min(i=>edge.xyz[3*i+1])==100 &&
                        Enumerable.Range(v,4).Max(i=>edge.xyz[3*i+1])==130)
                        closed+=(int)(Enumerable.Range(v,4).Max(i=>edge.xyz[3*i+2])-Enumerable.Range(v,4).Min(i=>edge.xyz[3*i+2]));
                Require(closed==32,"mixed-resolution boundary is open or duplicated");
            }
            // Insert real old-format rows independently of the new writer.
            using (var sql=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
            {
                sql.Open();
                using var cmd=sql.CreateCommand();
                cmd.CommandText="INSERT INTO surface VALUES (0,0,$x,6,$src,$data)";
                var xParam=cmd.Parameters.Add("$x",Microsoft.Data.Sqlite.SqliteType.Integer);
                var source=cmd.Parameters.Add("$src",Microsoft.Data.Sqlite.SqliteType.Integer);
                cmd.Parameters.AddWithValue("$data",Flat(SurfaceSource.Saved,123).Encode());
                foreach (int priorSource in new[]{0,1})
                {
                    xParam.Value=6+priorSource; source.Value=priorSource;
                    cmd.ExecuteNonQuery();
                }
            }
            using (var db = new SurfaceStore(path))
            {
                foreach (var p in new[]{new ColumnPos(6,6),new ColumnPos(7,6)})
                {
                    Require(db.Get(p)==null && !db.HasSurface(p),"old prediction came back after restart");
                    Require(db.Put(p,Flat(SurfaceSource.Saved,181)) && db.Get(p)!.Sample(0,0).Height==181,
                        "untrusted cache row prevented confirmed replacement");
                }
                var drained = Flat(SurfaceSource.Saved, 76);
                _=db.GetFar(new(125,128));
                Require(db.Put(new(125,128),drained,archive:true) &&
                    db.Get(new(125,128))!.Sample(0,0).Height==76 && db.GetFar(new(125,128))!.At(16,16).Height==76,
                    "previous-session water overrode a newly saved dry column");
                Require(db.Get(new(0,0)) is { Source: SurfaceSource.Observed } col && col.Sample(0,0).Height == 219,
                    "edited surface did not survive restart");
                var volumePos=ColumnPos.At(704,704);
                var mapSurface=db.Get(volumePos,surfaceOnly:true);
                Require(mapSurface!=null && mapSurface.Volume==null && db.Get(volumePos,true)==mapSurface,
                    "cold map read decoded a volume or discarded its cached surface");
                var volume=db.Get(volumePos)?.Volume;
                Require(volume!=null && volume.Get(8,69,8)==0 && volume.Get(4,69,8)==1 &&
                    volume.Get(8,72,8)==1,"voxel material or overhang lost after restart");
            }
            using (var sql=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
            {
                sql.Open();
                using var cmd=sql.CreateCommand();
                cmd.CommandText="INSERT OR REPLACE INTO farregion VALUES(7,8,125,128,X'01')";
                cmd.ExecuteNonQuery();
            }
            using (var db=new SurfaceStore(path))
                Require(db.GetFar(new(125,128))!.At(8,8).Height==76 && db.CachedBytes==0,
                    "invalid summary hid a saved column or restored the full voxel volume");
            using (var db = new SurfaceStore(SurfaceStore.DatabasePath(root.FullName, "world-B")))
                Require(db.Get(new(0,0)) == null, "surface leaked between worlds");
        }
        finally { root.Delete(true); }
        Console.WriteLine("Horizon coverage, voxel models, grass faces, map updates, mixed-resolution seams and persistent cache checks passed.");
    }

    private static void CheckUploadBudget()
    {
        Require(HorizonUploadBudget.Bytes(16.67)==2<<20 &&
            HorizonUploadBudget.Bytes(30)==1<<20 &&
            HorizonUploadBudget.Bytes(45)==512<<10,
            "terrain upload throughput must remain useful under frame pressure while staying bounded");
        Require(HorizonGeometryBudget.ForAvailableVideoMemory(0)==64L<<20 &&
            HorizonGeometryBudget.ForAvailableVideoMemory(4L<<30)==512L<<20 &&
            HorizonGeometryBudget.ForAvailableVideoMemory(8L<<30)==512L<<20 &&
            HorizonGeometryBudget.ForAvailableVideoMemory(2L<<20)==1L<<20,
            "GPU geometry budget must scale with free VRAM and remain capped");
        Require(HorizonGeometryBudget.TransitionHeadroom(1L<<20)==128L<<10 &&
            HorizonGeometryBudget.TransitionHeadroom(64L<<20)==8L<<20 &&
            HorizonGeometryBudget.TransitionHeadroom(512L<<20)==64L<<20 &&
            !HorizonGeometryBudget.UsesTransitionSpace(1L<<20,128L<<10,64L<<10,0,false) &&
            !HorizonGeometryBudget.UsesTransitionSpace(64L<<20,2L<<20,128L<<10,0,false) &&
            HorizonGeometryBudget.UsesTransitionSpace(64L<<20,60L<<20,128L<<10,0,false) &&
            !HorizonGeometryBudget.UsesTransitionSpace(64L<<20,60L<<20,128L<<10,0,true),
            "low-memory GPUs must retain transition headroom without blocking new terrain while space remains");
        Require(HorizonGeometryBudget.UsesTransitionSpace(64L<<20,54L<<20,4L<<20,0,false) &&
            !HorizonGeometryBudget.UsesTransitionSpace(64L<<20,54L<<20,4L<<20,3L<<20,false),
            "the soft limit must account for the incoming allocation and credit the old published mesh");
    }

    private static void CheckRetreatMeshRetention()
    {
        var near=new HorizonView(2048,2048,512,128,0,1,8192,8192,false);
        var tile=near.Tiles.First(t=>t.Distance(near.CenterX,near.CenterZ)<200);
        var ready=new Dictionary<HorizonTile,byte[]?> { [tile]=null };
        var released=new List<HorizonTile>();
        var owners=new HorizonOwnership();
        void Release(HorizonTile t) { released.Add(t); ready.Remove(t); }
        owners.SelectRenderable(near,ready,[],[],_=>true,[],true,false,Release);

        var retreated=new HorizonView(4096,2048,512,128,0,1,8192,8192,false);
        Require(!retreated.Resident.Contains(tile),"retreat fixture did not leave the old resident region");
        owners.SelectRenderable(retreated,ready,[],[],_=>true,[],true,false,Release);
        Require(ready.ContainsKey(tile) && released.Count==0,
            "moving away evicted an uploaded mesh before GPU budget pressure");

        owners.SelectRenderable(near,ready,[],[],_=>true,[],true,false,Release);
        Require(owners.Owners.Contains(tile) && released.Count==0,
            "returning to a cached region did not restore its uploaded mesh as the owner");

        owners.SelectRenderable(retreated,ready,[],[],_=>true,[],true,true,Release);
        Require(!ready.ContainsKey(tile) && released.Contains(tile),
            "GPU pressure failed to evict an unused retained mesh");
    }

    private static void CheckCoverageBufferBounds()
    {
        Require(HorizonOwnership.TryCoverageBufferLength(781,781,out int bytes) && bytes==781*781*4,
            "valid full-map coverage dimensions were rejected");
        Require(!HorizonOwnership.TryCoverageBufferLength(int.MaxValue,int.MaxValue,out _) &&
            !HorizonOwnership.TryCoverageBufferLength(0,32,out _),"overflowing coverage texture dimensions were accepted");
    }

    private static void CheckCacheMigration()
    {
        var root=Directory.CreateTempSubdirectory("terravista-cache-migration-");
        try
        {
            const string world="cache migration";
            string oldPath=SurfaceStore.DatabasePath(Path.Combine(root.FullName,"Cache","TerraVista"),world);
            string target=SurfaceStore.DatabasePath(Path.Combine(root.FullName,".TerraVista"),world);
            var pos=new ColumnPos(11,13);
            var column=Flat(SurfaceSource.Saved,91);
            var ids=new int[32768];
            for (int z=2;z<6;z++) for (int x=2;x<6;x++) ids[z*32+x]=1;
            column.Volume=new(2,[VoxelVolume.Section.Pack(ids)]);
            using (var saved=new SurfaceStore(oldPath)) Require(saved.Put(pos,column),"legacy cache fixture was not stored");
            string migrated=SurfaceStore.DatabasePathWithMigration(Path.Combine(root.FullName,".TerraVista"),
                Path.Combine(root.FullName,"Cache","TerraVista"),world);
            Require(migrated==target && File.Exists(target) && File.Exists(oldPath),"legacy cache was not copied into .TerraVista");
            using var restored=new SurfaceStore(migrated);
            Require(restored.Get(pos)?.Volume is { } volume && volume.Get(3,64,3)==1,
                "migrated cache lost the highest-resolution voxel data");
        }
        finally { root.Delete(true); }
    }

    private static void CheckProgressiveWaterMesh()
    {
        var root=Directory.CreateTempSubdirectory("terravista-progressive-mesh-");
        try
        {
            string path=SurfaceStore.DatabasePath(root.FullName,"progressive water");
            var models=new VoxelModels([
                new(true,false,false,false,false,0),
                new(false,false,false,false,false,0x4488cc,LiquidInset:0.125f,Water:true),
                new(false,false,true,false,false,0x666666)
            ],[]);
            var volumetric=Flat(SurfaceSource.Saved,65,-1);
            var ids=new int[32768];
            for (int z=0;z<32;z++) for (int x=0;x<32;x++) ids[z*32+x]=1;
            volumetric.Volume=new(2,[VoxelVolume.Section.Pack(ids)]);
            var surfaceOnly=Flat(SurfaceSource.Saved,65,-1);
            using (var saved=new SurfaceStore(path))
            {
                Require(saved.Put(new(0,0),volumetric) && saved.Put(new(1,0),surfaceOnly),
                    "progressive water fixtures were not cached");
            }
            using var restored=new SurfaceStore(path);
            var view=new HorizonView(32,16,256,128,0,1,64,32,false);
            var geometry=SurfaceMesher.Build(restored,new(0,0,64),64,32,view,models);
            float waterTopArea=0;
            for (int v=0;v<geometry.Mesh.VerticesCount;v+=4)
            {
                if (geometry.Mesh.Uv[2*v]!=1 || geometry.Mesh.Uv[2*v+1]!=0) continue;
                var corners=Enumerable.Range(v,4);
                Require(corners.All(i=>geometry.Mesh.xyz[3*i+1]==64.875f),
                    "cached voxel water and surface fallback used different top heights");
                waterTopArea+=Math.Abs((geometry.Mesh.xyz[3*(v+2)]-geometry.Mesh.xyz[3*v])*
                    (geometry.Mesh.xyz[3*(v+2)+2]-geometry.Mesh.xyz[3*v+2]));
            }
            Require(geometry.Volumetric && geometry.SurfaceTriangles>0 && waterTopArea==2048,
                "a missing neighboring volume suppressed cached detail or left a water-surface gap");

            string shorePath=SurfaceStore.DatabasePath(root.FullName,"progressive shoreline");
            var shoreWater=Flat(SurfaceSource.Saved,65,-1);
            shoreWater.Volume=new(2,[VoxelVolume.Section.Pack(ids)]);
            var shoreLand=Flat(SurfaceSource.Saved,64,2);
            using (var saved=new SurfaceStore(shorePath))
            {
                Require(saved.Put(new(0,0),shoreWater) && saved.Put(new(1,0),shoreLand),
                    "progressive shoreline fixtures were not cached");
            }
            using var shoreStore=new SurfaceStore(shorePath);
            var shoreline=SurfaceMesher.Build(shoreStore,new(0,0,64),64,32,view,models).Mesh;
            float waterArea=0,landArea=0,bankArea=0;
            for (int v=0;v<shoreline.VerticesCount;v+=4)
            {
                var corners=Enumerable.Range(v,4);
                int material=(int)Math.Abs(shoreline.Uv[2*v]);
                int side=(int)shoreline.Uv[2*v+1];
                float y0=corners.Min(i=>shoreline.xyz[3*i+1]),y1=corners.Max(i=>shoreline.xyz[3*i+1]);
                if (material==1 && side==0)
                {
                    Require(y0==64.875f && y1==64.875f,"water cap did not meet its liquid inset");
                    waterArea+=Math.Abs((shoreline.xyz[3*(v+2)]-shoreline.xyz[3*v])*
                        (shoreline.xyz[3*(v+2)+2]-shoreline.xyz[3*v+2]));
                }
                if (material==2 && side==0)
                {
                    Require(y0==64 && y1==64,"shore terrain cap changed height");
                    landArea+=Math.Abs((shoreline.xyz[3*(v+2)]-shoreline.xyz[3*v])*
                        (shoreline.xyz[3*(v+2)+2]-shoreline.xyz[3*v+2]));
                }
                if (material==1 && side==2 && corners.All(i=>shoreline.xyz[3*i]==32))
                    bankArea+=(y1-y0)*Math.Abs(shoreline.xyz[3*(v+2)+2]-shoreline.xyz[3*v+2]);
            }
            Require(waterArea==1024 && landArea==1024 && bankArea==28,
                "mixed cached water and terrain left a shoreline geometry gap");
        }
        finally { root.Delete(true); }
    }

    private static void CheckVisibleTops()
    {
        var gravel=new Block { DrawType=EnumDrawType.JSON,BlockMaterial=EnumBlockMaterial.Gravel,
            Shape=new() { Base=new("game:block/basic/cube"),Alternates=[new(){Base=new("game:block/basic/cube"),rotateY=90}] } };
        Require(SurfaceCapture.UsesCubeFaces(gravel),"native gravel cube lost its terrain faces");
        gravel.Shape.Alternates[0].offsetY=0.25f;
        Require(!SurfaceCapture.UsesCubeFaces(gravel),"offset gravel variant treated as a full cube");
        gravel.Shape=new(){Base=new("game:block/basic/submersiblelayers/8voxel")};
        Require(!SurfaceCapture.UsesCubeFaces(gravel),"half-height gravel layer replaced with full cube");
        var ice=new Block {DrawType=EnumDrawType.JSON,BlockMaterial=EnumBlockMaterial.Ice,
            Shape=new(){Base=new("game:block/basic/cube-nozfight")}};
        Require(SurfaceCapture.UsesFarIceFaces(ice) && !SurfaceCapture.UsesCubeFaces(ice),"inset ice lost its native close model");
        ice.Shape.offsetY=0.5f;
        Require(!SurfaceCapture.UsesFarIceFaces(ice),"a displaced ice model was treated as a full cube");
        int[] tops = Enumerable.Repeat(-1,1024).ToArray();
        var upper = new int[32768];
        var lower = new int[32768];
        upper[18*1024+9] = 7;    // Water above the rain-permeable surface.
        upper[12*1024+9] = 3;    // Seabed in the same section.
        upper[26*1024+10] = 12;  // A small shape high above its support.
        lower[9] = lower[10] = lower[11] = 3;
        Require(SurfaceCapture.FindTops(tops,4,31,i=>upper[i])==2 &&
            SurfaceCapture.FindTops(tops,3,31,i=>lower[i])==1 &&
            tops[9]==146 && tops[10]==154 && tops[11]==96 && tops[12]==-1,
            "top scan replaced a liquid or shape with the floor, or filled unknown air");
        var expectedTops=Enumerable.Repeat(-1,1024).ToArray();
        int expectedCount=SurfaceCapture.FindTops(expectedTops,4,31,i=>upper[i]);
        var batchedTops=Enumerable.Repeat(-1,1024).ToArray();
        var upperSection=VoxelVolume.Section.Pack(upper);
        int batchedCount=0;
        for(int start=0;start<1024;start+=128)
            batchedCount+=SurfaceCapture.FindTopsBatch(batchedTops,4,31,upperSection,start,128);
        Require(expectedCount==batchedCount && expectedTops.SequenceEqual(batchedTops),
            "time-sliced top scan changed the highest occupied block or skipped unmeasured columns");
        var materials=Flat(SurfaceSource.Saved,64);
        materials.Set(5*32+3,64,0xffffff,97);
        materials.Set(5*32+2,71,0xffffff,98);
        Require(materials.SplitSurface(2,4,2,4) && materials.SplitSurface(0,4,4,4) &&
            !materials.SplitSurface(16,16,4,4),"land detail vanished inside a homogeneous shore class");
    }

    private static void CheckLiquidTop()
    {
        var water = new VoxelModels([new(true,false,false,false,false,0),
            new(false,false,false,false,false,0x406080,LiquidInset:0.125f)],[]);
        var column = new SurfaceColumn(SurfaceSource.Saved);
        for (int i=0;i<1024;i++) column.Set(i,96,0x406080,-1);
        using var store = new SurfaceStore(null);
        foreach (bool detailed in new[]{false,true})
        {
            if (detailed) column = column.WithVolume(new(2,[new VoxelVolume.Section([1],[],0)]));
            store.Put(new(1,1),column);
            var mesh=SurfaceMesher.Build(store,new(32,32,32),2048,2048,null,water).Mesh;
            var tops=Enumerable.Range(0,mesh.VerticesCount).Where(i=>mesh.Uv[i*2+1]==0).ToArray();
            Require(tops.Length>0 && tops.All(i=>mesh.xyz[i*3+1]==95.875f),
                "heightfield and volume disagree with the native water level");
        }
    }

    private sealed class TestSection : WorldChunk
    {
        public override IMapChunk MapChunk { get; }
        public override HashSet<int> LightPositions { get; set; }=[];
        public override Dictionary<string,byte[]> ModData { get; set; }=[];
        internal TestSection(ChunkDataPool pool,IMapChunk map)
        {
            MapChunk=map;
            datapool=pool; chunkdataVersion=2;
            blocksCompressed=new byte[4]; fluidsCompressed=new byte[4]; Empty=true;
        }
    }

    private static void CheckCaptureAboveRain()
    {
        var pool=new ChunkDataPool(32,null);
        var map=new ServerMapChunk {RainHeightMap=Enumerable.Repeat((ushort)115,1024).ToArray(),YMax=115};
        var chunks=Enumerable.Range(0,8).Select(_=>new TestSection(pool,map)).ToArray();
        Block[] blocks=[new(),new(){BlockMaterial=EnumBlockMaterial.Soil,DrawType=EnumDrawType.Cube},
            new(){BlockMaterial=EnumBlockMaterial.Plant,DrawType=EnumDrawType.Cross}, new(){BlockMaterial=EnumBlockMaterial.Water,DrawType=EnumDrawType.Liquid}];
        try
        {
            chunks[3].Unpack();
            for (int i=0;i<1024;i++) chunks[3].Data[(19<<10)+i]=1;
            chunks[3].Data[(20<<10)+652]=2;
            chunks[5].Unpack();
            chunks[5].Data[3]=2;
            chunks[5].Data.SetFluid(3,3);
            chunks[5].Data.SetFluid(1031,3);
            for (int i=0;i<32768;i++) chunks[5].Lighting.SetSunlight(i,i&31);
            foreach (bool detail in new[]{false,true})
            {
                var col=SurfaceCapture.Read(256,blocks,new(379,374),map,y=>chunks[y],SurfaceSource.Saved,includeVolume:detail);
                Require(col!=null && col.CoverAt(12,20) is {Height:117,Material:2} && col.Sample(12,20).Height==116 &&
                    col.CoverAt(3,0) is {Height:161,Material:2} && col.Sample(7,0) is {Height:162,Material:-3} &&
                    (!detail || col.Volume?.Get(3,160,0)==2),"visible solid/fluid above native height hints was lost");
                var steps=SurfaceCapture.ReadSteps(256,blocks,new(379,374),map,y=>chunks[y],SurfaceSource.Saved,null,detail).ToArray();
                Require(steps.Length>2 && steps.Take(steps.Length-1).All(s=>s==null) && col!.SameAs(steps[^1]!),
                    "sliced capture changed the column or published an incomplete result");
                if (detail)
                    for (int i=0;i<32768;i++)
                        Require(col!.Volume!.SkyAt(i&31,160+(i>>10),(i>>5)&31)==chunks[5].Lighting.GetSunlight(i),
                            "batch skylight diverged from the native light accessor");
            }
            Require(SurfaceCapture.Read(256,blocks,new(379,374),map,y=>y==6?null:chunks[y],SurfaceSource.Saved)==null,
                "missing upper section treated as confirmed air");
        }
        finally { foreach (var c in chunks) c.Dispose(); pool.FreeAll(); }
    }

    private static void CheckTallCapture()
    {
        const int height=555;
        var pool=new ChunkDataPool(32,null);
        var map=new ServerMapChunk {RainHeightMap=Enumerable.Repeat((ushort)2,1024).ToArray(),YMax=554};
        var chunks=Enumerable.Range(0,(height+31)/32).Select(_=>new TestSection(pool,map)).ToArray();
        Block[] blocks=[new(),new(){BlockMaterial=EnumBlockMaterial.Stone,DrawType=EnumDrawType.Cube},
            new(){BlockMaterial=EnumBlockMaterial.Water,DrawType=EnumDrawType.Liquid}];
        try
        {
            chunks[0].Unpack();
            for (int i=0;i<1024;i++) chunks[0].Data[2048+i]=1;
            chunks[2].Unpack();
            chunks[2].Data[44]=1;
            chunks[^1].Unpack();
            chunks[^1].Data.SetFluid(((height-1)&31)*1024+44,2);
            chunks[^1].Data[31*1024+44]=1;
            var column=SurfaceCapture.ReadSteps(height,blocks,new(0,0),map,y=>chunks[y],SurfaceSource.Observed,null).Last()!;
            Require(column.Volume?.Get(12,64,1)==1 && column.Volume.Get(12,65,1)==0,"tall snapshot lost an overhang");
            column.CompactTallVolume();
            var reference=SurfaceCapture.Read(height,blocks,new(0,0),map,y=>chunks[y],SurfaceSource.Observed,privateChunks:true)!;
            Require(column.Volume==null && column.FarVoxels is {Measured:true} && column.SameAs(reference) &&
                column.SameAs(SurfaceColumn.Decode(SurfaceSource.Observed,column.Encode())),
                "background compaction changed a tall column or its saved representation");
        }
        finally { foreach (var chunk in chunks) chunk.Dispose(); pool.FreeAll(); }
    }

    private static void CheckSurfaceCaps()
    {
        var ids=Enumerable.Repeat(1,32768).ToArray();
        Array.Fill(ids,2,31*1024,1024);
        var surface=new SurfaceColumn(SurfaceSource.Saved);
        for (int i=0;i<1024;i++) surface.Set(i,96,0x507730,2);
        surface.Volume=new(2,[VoxelVolume.Section.Pack(ids)]);
        var models=new VoxelModels([new(true,false,false,false,false,0),
            new(false,false,true,false,false,0x888880),new(false,false,true,false,false,0x507730)],[]);
        using var store=new SurfaceStore(null);
        store.Put(new(0,0),surface);
        foreach (int size in new[]{32,64,128})
        {
            var mesh=SurfaceMesher.Build(store,new(0,0,size),2048,2048,null,models).Mesh;
            float area=0;
            for (int i=0;i<mesh.VerticesCount;i+=4)
            {
                if (mesh.Uv[i*2+1]!=0) continue;
                Require(mesh.Uv[i*2]==2 && mesh.xyz[i*3+1]==96,"buried rock replaced a thin top material at LOD "+size);
                area+=(mesh.xyz[(i+2)*3]-mesh.xyz[i*3])*(mesh.xyz[(i+2)*3+2]-mesh.xyz[i*3+2]);
            }
            Require(area==1024,"missing thin surface faces");
        }
        ids[31*1024+35]=0; surface.Set(35,95,0x888880,1);
        surface.Volume=new(2,[VoxelVolume.Section.Pack(ids)]);
        store.Put(new(0,0),surface);
        var cap=SurfaceMesher.Build(store,new(0,0,128),2048,2048,null,models).Mesh;
        Require(Enumerable.Range(0,cap.VerticesCount/4).Select(q=>q*4).Any(i=>cap.Uv[i*2+1]==0 &&
            cap.xyz[i*3]==3 && cap.xyz[i*3+1]==95 && cap.xyz[i*3+2]==1 && cap.Uv[i*2]==1),
            "one-block depression buried by mip reduction");
    }

    private static void CheckGrassFaces()
    {
        var models=new VoxelModels([new(true,false,false,false,false,0),
            new(false,false,true,false,true,0x849150),
            new(false,true,false,false,false,0x806848,OpaqueFaces:1),
            new(false,false,true,false,false,0x806848)],[]);
        using var store=new SurfaceStore(null);
        var surface=Flat(SurfaceSource.Saved,68,3);
        surface.Set(8*32+12,74,0x849150,1);
        store.Put(new(0,0),surface);
        var cliff=SurfaceMesher.Build(store,new(0,0,32),1024,1024,null,models).Mesh;
        var seen=new HashSet<int>();
        for (int i=0;i<cliff.VerticesCount;i+=4)
        {
            int axis=(int)cliff.Uv[2*i+1];
            if (axis==0 || cliff.Uv[2*i]!=-1) continue;
            var ys=Enumerable.Range(i,4).Select(k=>cliff.xyz[3*k+1]).ToArray();
            bool baseSoil=axis>=SurfaceMesher.BaseSoilAxis;
            Require(ys.Min()==(baseSoil?68:73) && ys.Max()==(baseSoil?73:74),"grass repeated down a heightfield wall");
            seen.Add(axis);
        }
        Require(seen.SetEquals(new[]{1,2,3,4,7,8,9,10}),"missing grass lip or bare subsoil on a cliff face");

        var ids=new int[32768];
        int At(int x,int y,int z)=>(y*32+z)*32+x;
        ids[At(8,7,8)]=1; ids[At(8,6,8)]=2;  // Upper face of the support seals the grass bottom.
        ids[At(12,7,8)]=1;                      // Genuine suspended block.
        var overhang=new SurfaceColumn(SurfaceSource.Observed) {Volume=new(2,[VoxelVolume.Section.Pack(ids)])};
        overhang.Set(8*32+8,72,0x849150,1); overhang.Set(8*32+12,72,0x849150,1);
        store.Put(new(0,0),overhang);
        var mesh=SurfaceMesher.Build(store,new(0,0,32),1024,1024,null,models).Mesh;
        var bottoms=Enumerable.Range(0,mesh.VerticesCount/4).Select(q=>q*4).Where(i=>mesh.Uv[2*i]==-1 && mesh.Uv[2*i+1]==5).ToArray();
        Require(bottoms.Length==1 && mesh.xyz[3*bottoms[0]]==12 && mesh.xyz[3*bottoms[0]+1]==71 &&
            !models.CullsFace(2,1,0,true),"grass bottom hidden over air or visible through its support");

        Array.Clear(ids);
        for (int z=0;z<32;z++)
        for (int x=0;x<16;x++)
        for (int y=0;y<12;y++) ids[At(x,y,z)]=1;
        var stack=Flat(SurfaceSource.Observed,64,3);
        for (int z=0;z<32;z++)
        for (int x=0;x<16;x++) stack.Set(z*32+x,76,0x849150,1);
        stack.Volume=new(2,[VoxelVolume.Section.Pack(ids)]);
        store.Put(new(0,0),stack);
        foreach (int span in new[]{32,64,128})
        {
            var m=SurfaceMesher.Build(store,new(0,0,span),1024,1024,null,models).Mesh;
            float grassArea=0,bareArea=0;
            for (int i=0;i<m.VerticesCount;i+=4)
            {
                int side=(int)m.Uv[2*i+1];
                if (m.Uv[2*i]!=-1 || side is not (2 or 8) || m.xyz[i*3]!=16) continue;
                float minY=m.xyz[i*3+1],maxY=minY,minZ=m.xyz[i*3+2],maxZ=minZ;
                for (int j=i+1;j<i+4;j++)
                {
                    minY=Math.Min(minY,m.xyz[j*3+1]); maxY=Math.Max(maxY,m.xyz[j*3+1]);
                    minZ=Math.Min(minZ,m.xyz[j*3+2]); maxZ=Math.Max(maxZ,m.xyz[j*3+2]);
                }
                float area=(maxZ-minZ)*(maxY-minY);
                if (side==2) { Require(minY==75 && maxY==76,"buried voxel acquired a grass side"); grassArea+=area; }
                else { Require(maxY<=75,"soil overlay stripped from an exposed course"); bareArea+=area; }
            }
            Require(grassArea==32 && bareArea==11*32,"stacked topsoil courses at LOD "+span);
        }
    }

    private static void CheckWorldSurvey()
    {
        var view=new HorizonView(16,16,36864,128,0,1,25000,25000,true,36864,surveyAssistance:true);
        var turn=new HorizonView(16,16,36864,128,1,0,25000,25000,true,36864,previous:view,surveyAssistance:true);
        var projected=new HorizonView(1000,1000,48000,128,0,1,50000,50000,true,48000,projectionScale:960);
        var sameSelection=new HorizonView(16,16,36864,128,0,1,25000,25000,true,36864,surveyAssistance:true);
        Require(!ReferenceEquals(view.Selected,sameSelection.Selected) && view.HasSameSelectedTiles(sameSelection),
            "equal selected tile sets were treated as a layout change because they were separately allocated");
        var subpixel=new HorizonView(16,16,32768,128,0,1,50000,50000,false,projectionScale:800);
        var zoomed=new HorizonView(16,16,32768,128,0,1,50000,50000,false,projectionScale:1600);
        Require(subpixel.FarSampleStep(new(16000,0,32))==16 && zoomed.FarSampleStep(new(16000,0,32))==8,
            "far terrain sampling did not hold one-pixel error as projection/FOV changed");
        Require(projected.FarSampleStep(new(1024,1024,2048))==FarSurface.Unit &&
            projected.FarSampleStep(new(45056,45056,2048))==32,
            "far terrain sampling did not reduce according to projected pixel footprint");
        Require(view.SurveyPages!=turn.SurveyPages && view.SurveyPages.ToHashSet().SetEquals(turn.SurveyPages) &&
            !view.SurveyPages.SequenceEqual(turn.SurveyPages) && view.SurveyTiles==turn.SurveyTiles &&
            view.SurveySelected==turn.SurveySelected &&
            view.Selected==turn.Selected && view.BuildOrder!=turn.BuildOrder &&
            view.SurveyPages.Length==625 && view.SurveyPages.Contains(WorldSurvey.Tile(new(780,780))) &&
            view.BuildOrder.All(view.Refines) && turn.BuildOrder.All(turn.Refines),
            "rotation dropped an edge page or failed to reprioritize visible survey and refinement work");
        Require(new HorizonView(16,16,256,128,0,1,25000,25000,true,256,surveyAssistance:true).SurveyPages.Length==1 &&
            !WorldSurvey.InRange(20,0,16,16,256),"explicit range did not bound the survey");

        var fullWorldConfig=new TerraVistaConfig { HorizonDistanceBlocks=256,FullWorldLoad=true };
        int edgeRadius=fullWorldConfig.RenderRadius(16,16,25000,25000);
        int centerRadius=fullWorldConfig.RenderRadius(12500,12500,25000,25000);
        var fullWorld=new HorizonView(16,16,edgeRadius,128,0,1,25000,25000,true,36864,surveyAssistance:true,fullWorldLoad:true);
        var overview=new HorizonView(16,16,edgeRadius,128,0,1,25000,25000,true,36864,overview:true,
            surveyAssistance:true,fullWorldLoad:true);
        Require(edgeRadius>centerRadius && fullWorld.SurveyPages.Length==625 &&
            fullWorld.Resident.Contains(WorldSurvey.Tile(new(779,779))) && overview.SurveyAssistance &&
            overview.SurveyPages.Length==625 && fullWorld.RequestRadius>=edgeRadius,
            "full-world survey did not cover map corners in normal and overview views");
        Require(fullWorldConfig.RenderRadius(16,16,1_000_000,1_000_000)==TerraVistaConfig.MaxRadius,
            "full-world radius exceeded the supported coverage texture range on an oversized map");
        Require(new TerraVistaConfig { HorizonDistanceBlocks=256 }.RenderRadius(16,16,25000,25000)==256,
            "full-world radius changed while the option was disabled");

        var models=new VoxelModels([new(true,false,false,false,false,0),new(false,false,true,false,false,0x775533),
            new(false,false,false,false,false,0x416e88,LiquidInset:0.125f,Water:true)],[]);
        using var store=new SurfaceStore(null);
        var t=new HorizonTile(0,0,WorldSurvey.Size);
        Require(!store.Survey.KnownEmpty(t) && !store.Survey.HasPage(t) && store.Survey.KnownEmpty(t),
            "untested survey pages must be eligible, previously probed empty pages must skip redundant mesh work");
        var bytes=new byte[WorldSurvey.Bytes]; var mask=new byte[WorldSurvey.Count/8];
        for (int i=0;i<4;i++) WorldSurvey.Write(bytes,i,80,2);
        for (int i=4;i<8;i++) WorldSurvey.Write(bytes,i,95,1);
        WorldSurvey.Mark(mask,0); WorldSurvey.Mark(mask,1);
        var reply=new SurveyReply{Samples=bytes,Checked=mask};
        Require(store.Survey.Merge(reply) && !store.Survey.Merge(reply),"unchanged survey rebuilt a page");
        Require(!store.Survey.KnownEmpty(t),"a server reply to an empty page did not make it eligible for meshing");
        var g=SurveyMesher.Build(store.Survey,t,64,32,models,false);
        Require(g.Survey && g.ColumnCoverage!.Count(v=>v==1)==2 && g.SurfaceTriangles>=4 &&
            Enumerable.Range(0,g.Mesh.VerticesCount).Any(i=>g.Mesh.Uv[i*2]==2 && g.Mesh.xyz[i*3+1]==79.875f),
            "sparse terrain, bank, or water level lost");
        var packed=SurveyMesher.Build(store.Survey,t,64,32,models,true);
        Require(packed.SurfaceTriangles==g.SurfaceTriangles && packed.Packed!.Water,"packed survey lost liquid geometry");
        Array.Clear(mask); WorldSurvey.Mark(mask,0); reply.Samples=null;
        store.Survey.Merge(reply);
        g=SurveyMesher.Build(store.Survey,t,64,32,models,false);
        Require(g.ColumnCoverage![0]==0 && g.ColumnCoverage[1]==1 && g.SurfaceTriangles>=2,
            "absent survey did not retract the column or removed an unchecked neighbour");
        store.Put(new(0,0),Flat(SurfaceSource.Observed,68,1));
        Require(!store.Survey.Merge(reply) && WorldSurvey.Read(store.Survey.Read(t)!,0).Height==68,
            "remote page erased a newer live edit");
        var crown=Flat(SurfaceSource.Observed,68,1);
        crown.SetCover(8*32+8,69,68,0x557733,3);
        var observed=new byte[WorldSurvey.ColumnBytes];
        WorldSurvey.SampleColumn(crown,observed,[false,true,true,false]);
        Require(WorldSurvey.Read(observed,0)==new WorldSurvey.Sample(68,1),"a crossed grass sprite replaced the terrain surface");
        var child=new HorizonTile(32,32,32); var parentMask=new byte[WorldSurvey.Count];
        Require(!HorizonOwnership.CanHandOff(child,null,null,parentMask,null),"missing coarse column evicted detail");
        parentMask[WorldSurvey.Columns+1]=1;
        Require(!HorizonOwnership.CanHandOff(child,null,null,parentMask,null),"incomplete parent evicted completed detail");
        parentMask[WorldSurvey.Columns+1]=2;
        Require(HorizonOwnership.CanHandOff(child,null,null,parentMask,null) &&
            !HorizonOwnership.CanHandOff(child,null,[5],parentMask,null),"hand-off discarded a newer edit");
        Require(view.SurveyStride(new(0,0,1024))==8 && view.SurveyStride(new(24576,24576,1024))==128 &&
            view.SurveyResolution(new(0,0,1024))==1 && view.SurveyResolution(new(2048,0,1024))==2 &&
            view.SurveyResolution(new(4096,0,1024))==4 && view.SurveyResolution(new(8192,0,1024))==8 &&
            view.SurveyResolution(new(16384,0,1024))==16,
            "ultra-distant terrain did not use a coarser screen-space footprint");
        var attempted=new byte[WorldSurvey.Count/8];
        int requested=0;
        while (view.SurveyColumns(t,1,attempted) is {} batch)
        {
            int count=0;
            for (int i=0;i<WorldSurvey.Count;i++)
            {
                if (!WorldSurvey.Has(batch,i)) continue;
                Require(!WorldSurvey.Has(attempted,i) && view.SurveyResolution(new(i%32*32,i/32*32,32))==1,
                    "fine survey repeated a column or requested the wrong projected resolution");
                WorldSurvey.Mark(attempted,i); count++;
            }
            Require(count is >0 and <=16,"fine survey exceeded its bounded batch");
            requested+=count;
        }
        Require(requested>64 && requested<WorldSurvey.Count && view.SurveyColumns(t,2,attempted)!=null,
            "fine survey missed nearby columns or prevented a different LOD band");
        var absent=new byte[WorldSurvey.Count/8];
        Array.Fill(absent,(byte)255);
        Require(view.SurveyColumns(t,1,null,unavailable:absent)==null,
            "fine survey resubmitted columns absent from the saved world");
    }

    internal static void CheckDynamicShapeExclusion()
    {
        Require(!VoxelModels.HiddenFromLod(17,EnumDrawType.JSON,"BlockChisel","Chisel") &&
            !VoxelModels.HiddenFromLod(18,EnumDrawType.JSON,"BlockMicroBlock","MicroBlock") &&
            !VoxelModels.HiddenFromLod(19,EnumDrawType.JSON,"BlockEntity","Chest") &&
            !VoxelModels.HiddenFromLod(20,EnumDrawType.JSON,"BlockStone",null) &&
            !WorldSurvey.IncludeInSurvey(17,false,EnumDrawType.JSON,EnumBlockMaterial.Stone,true,"BlockChisel","Chisel") &&
            WorldSurvey.HasDynamicShape("BlockClutter",null) &&
            WorldSurvey.HasDynamicShape("BlockBarrel","Barrel") &&
            !WorldSurvey.IncludeInSurvey(21,false,EnumDrawType.JSON,EnumBlockMaterial.Wood,true,"BlockClutter",null) &&
            WorldSurvey.IncludeInSurvey(20,false,EnumDrawType.Cube,EnumBlockMaterial.Stone,true,"BlockStone",null),
            "block-entity-authored chisel and clutter geometry must use their per-instance meshes instead of placeholder LOD cubes");
        Require(WorldSurvey.VisibleBlocks([null!]) is [false],"an unassigned block-registry slot crashed survey material filtering");
        Require(VoxelModels.FindMeshField(typeof(BehaviorMeshFixture))?.Name=="mesh",
            "protected block-entity behavior meshes were not discoverable for dynamic clutter capture");
        var nativeFace=new VoxelModels.Face([
            new(new(0,0.25f,0),new(0.15f,0.15f)),new(new(0,0.25f,1),new(0.15f,0.25f)),
            new(new(0.5f,0.25f,1),new(0.25f,0.25f)),new(new(0.5f,0.25f,0),new(0.25f,0.15f))],
            VoxelModels.ModelFlag|VoxelModels.PackNormal(Vector3.UnitY),-1);
        var models=new VoxelModels([new(true,false,false,false,false,0),
            new(false,true,false,false,false,0,Rotate:true,SizeAdjust:0.75f,DrawOffset:2,OpaqueFaces:63,Dynamic:true),
            new(false,false,true,false,false,0,OpaqueFaces:63)],new(){[1]=[nativeFace]});
        var tile=new HorizonTile(32,32,32);
        var first=new VoxelModels.InstanceKey(1,40,70,40);
        var second=new VoxelModels.InstanceKey(1,41,70,40);
        Require(models.Shape(1,tile,40,70,40)==null,"dynamic shape reused its block-definition placeholder");
        for(int side=0;side<6;side++)
            Require(!models.CullsFace(1,1,side,true) && !models.CullsFace(1,2,side,true) && !models.CullsFace(2,1,side,true),
                "cube metadata culled a face against an unknown per-instance sculpture volume");
        var other=nativeFace with
        {
            A=nativeFace.A with { Position=nativeFace.A.Position+new Vector3(0,0.5f,0), Uv=nativeFace.A.Uv+new Vector2(0.3f,0) },
            B=nativeFace.B with { Position=nativeFace.B.Position+new Vector3(0,0.5f,0), Uv=nativeFace.B.Uv+new Vector2(0.3f,0) },
            C=nativeFace.C with { Position=nativeFace.C.Position+new Vector3(0,0.5f,0), Uv=nativeFace.C.Uv+new Vector2(0.3f,0) },
            D=nativeFace.D with { Position=nativeFace.D.Position+new Vector3(0,0.5f,0), Uv=nativeFace.D.Uv+new Vector2(0.3f,0) }
        };
        models.PublishInstance(first,[nativeFace]); models.PublishInstance(second,[other]);
        models.RefreshInstances(new(1,1));
        Require(models.Shape(1,tile,40,70,40)![0]==nativeFace && models.Shape(1,tile,41,70,40)![0]==other,
            "instance cache lost per-position geometry/materials or removed the previous mesh before replacement");
        var mesh=new MeshData(8,12,withUv:true,withRgba:true,withFlags:true);
        Require(models.Append(mesh,tile,1,8,70,8,0,true,255,0xffffff,footprint:2) &&
            models.Append(mesh,tile,1,9,70,8,0,true,255,0xffffff) && mesh.VerticesCount==8 &&
            mesh.xyz[1]==70.25f && mesh.xyz[13]==70.75f && Math.Abs(mesh.Uv[0]-0.15f)<0.0001 && Math.Abs(mesh.Uv[8]-0.45f)<0.0001,
            "dynamic instance baking changed native shape positions or atlas coordinates");
        Require(mesh.xyz[0]==8 && mesh.xyz[6]==8.5f,
            "instance shape was randomly transformed again or stretched into a coarse-cell cube");
        var delayed=new VoxelModels([new(true,false,false,false,false,0),new(false,true,false,false,false,0,Dynamic:true)],[]);
        Require(delayed.Shape(1,tile,40,70,40)==null && delayed.TryInstanceRequest(0,out var request) && request==first,
            "missing native instance geometry did not request capture");
        delayed.RetryInstance(first,100);
        Require(!delayed.TryInstanceRequest(599,out _),"missing instance was retried on every frame");
        delayed.RefreshInstances(new(1,1));
        Require(delayed.TryInstanceRequest(599,out request) && request==first,
            "native upload did not immediately promote a deferred instance");
        delayed.RetryInstance(first,600);
        Require(!delayed.TryInstanceRequest(1099,out _) && delayed.TryInstanceRequest(1100,out request) && request==first,
            "instance waiting for the native mesh never became eligible for capture again");
        delayed.RefreshInstances(new(1,1));
        delayed.PublishInstance(first,[nativeFace]);
        Require(delayed.TryInstanceRequest(1100,out request) && request==first,
            "an edit during progressive instance capture was lost");
        delayed.PublishInstance(first,[other]);
        delayed.PruneInstanceUsers(new HashSet<HorizonTile>());
        Require(!delayed.PublishInstance(first,[other]) && !delayed.TryInstanceRequest(2000,out _),
            "a retired instance retained stale tile dependencies or capture requests");
        Require(delayed.Shape(1,tile,40,70,40)![0]==other && delayed.TryInstanceRequest(2000,out request) && request==first,
            "returning to a cached instance did not retain its shape while checking for native edits");
        using var store=new SurfaceStore(null);
        var oldColumn=new SurfaceColumn(SurfaceSource.Saved);
        for(int i=0;i<1024;i++) oldColumn.Set(i,71,0xffffff,1);
        store.Put(new(1,1),oldColumn);
        Require(SurfaceMesher.Build(store,tile,128,128,models:models).Mesh.IndicesCount==0,
            "legacy height-only cache resurrected a dynamic block's plain placeholder faces");
        Console.WriteLine("Dynamic block instance shape/UV isolation, progressive replacement and legacy placeholder rejection passed.");
    }

    private static void CheckSurveySurface()
    {
        var models=new VoxelModels([new(true,false,false,false,false,0),new(false,false,true,false,false,0x775533),
            new(false,false,false,false,false,0x416e88,LiquidInset:0.125f,Water:true),
            new(false,false,false,true,false,0x557733,Leaves:true),new(false,false,false,false,false,0xaaccdd,Ice:true),
            new(false,false,true,false,true,0x667744,Maps:7)],[]);
        var priority=models.VoxelPriorities;
        SurveyVoxels Column(int step,System.Func<int,int,int,int> sample)
        {
            var builder=new SurveyVoxels.Builder(step);
            var heights=new ushort[1024];
            for (int i=0;i<heights.Length;i++)
            for (int y=159;y>=0;y--)
            {
                if (sample(i&31,y,i>>5)==0) continue;
                heights[i]=(ushort)y; break;
            }
            builder.SelectProfiles(heights);
            for (int cy=4;cy>=0;cy--)
                builder.Sample(cy,(xz,y)=>sample(xz&31,cy*32+y,xz>>5),priority);
            return builder.Finish();
        }
        var bridge=Column(4,(x,y,z)=>y<32?1:y>=64 && y<68 && z>=8 && z<24?1:0);
        Require(bridge.Ray(3*8+3).Length==2 && bridge.Ray(3*8+3)[0].Top==32 &&
            bridge.Ray(3*8+3)[1].Bottom==64,"bridge opening was filled by a height column");
        var coarseBridge=bridge.Coarsen(8);
        Require(coarseBridge.Ray(1*4+1).Length==2 && coarseBridge.Ray(1*4+1)[1].Bottom==64,
            "voxel pyramid filled a visible air interval");

        var narrowRidge=Column(1,(x,y,z)=>y<32 || y==32 && x==8 && z==8 ? 1 : 0);
        using (var ridgeStore=new SurfaceStore(null,voxelPriorities:priority))
        {
            var ridgeColumns=new SurveyVoxels?[WorldSurvey.Count]; ridgeColumns[0]=narrowRidge;
            ridgeStore.Survey.Merge(Reply(ridgeColumns,1));
            var coarseRidge=SurveyMesher.Build(ridgeStore.Survey,new(0,0,32),32,32,models,false,128,16);
            Require(coarseRidge.MaxY==33,
                "a one-block ridge lost its native height at the 16-block survey level");
        }
        var branch=Column(2,(x,y,z)=>y<32?1:y>=64 && y<66 && x>=8 && x<10 && z>=8 && z<24?3:0);
        Require(branch.Ray(4*16+4).Length==2 && branch.Ray(4*16+4)[^1] is {Bottom:64,Top:66} &&
            branch.Ray(4*16+5).Length==1,"two-block foliage expanded over its adjacent air gap");
        var fineColumns=new SurveyVoxels?[WorldSurvey.Count]; fineColumns[0]=branch;
        Require(branch.SameAs(SurveyVoxels.Decode(SurveyVoxels.Encode(fineColumns,2),2)[0]),
            "two-block voxel detail was lost in transit");
        Require(branch.SameAs(SurveyVoxels.DecodeColumn(SurveyVoxels.EncodeColumn(branch),2)),
            "column cache changed voxel detail");
        var plane=Column(1,(x,y,z)=>y<64 ? 1 : 0);
        Require(plane.ResidentBytes<16384,
            "equal captured profiles retained repeated intervals");
        var decodedPlane=SurveyVoxels.DecodeColumn(SurveyVoxels.EncodeColumn(plane),1);
        Require(plane.SameAs(decodedPlane) && decodedPlane.ResidentBytes<16384,
            "equal decoded profiles allocated repeated intervals");
        Require(SurveyVoxels.EncodeColumn(plane).Length<512,
            "repeated flat profiles were written as separate Brotli blocks");
        var persistedPlane=SurveyVoxels.EncodeColumn(plane);
        Require(SurveyVoxels.MatchesColumn(persistedPlane,plane),"flat cached voxel column failed comparison");
        long beforeRepeatedMatch=GC.GetAllocatedBytesForCurrentThread();
        Require(SurveyVoxels.MatchesColumn(persistedPlane,plane) &&
            GC.GetAllocatedBytesForCurrentThread()-beforeRepeatedMatch<4096,
            "comparing a cached voxel column allocated another read buffer");
        var clippedBuilder=new SurveyVoxels.Builder(16);
        clippedBuilder.Add(1,Enumerable.Repeat(1,8).ToArray());
        var clipped=clippedBuilder.Finish(33,47);
        Require(Enumerable.Range(0,clipped.RayCount).All(i=>clipped.Ray(i) is [{Bottom:33,Top:47}]),
            "partial-height voxel capture exceeded the world or captured floor");
        var clippedCoarse=clipped.Coarsen(32);
        Require(Enumerable.Range(0,clippedCoarse.RayCount).All(i=>clippedCoarse.Ray(i).Length>0),
            "coarsening discarded a partially occupied top voxel");
        var captured=clippedBuilder.Finish();
        Require(captured.SameAs(clippedBuilder.Finish()) && Enumerable.Range(0,captured.RayCount)
            .All(i=>captured.Ray(i) is [{Bottom:32,Top:64}]),
            "finishing a clipped capture mutated the builder's original intervals");
        clippedBuilder.Reset();
        var reset=clippedBuilder.Finish();
        Require(Enumerable.Range(0,reset.RayCount).All(i=>reset.Ray(i).Length==0),
            "reset retained the previous column's intervals");
        clippedBuilder.Add(0,Enumerable.Repeat(2,8).ToArray());
        var reused=clippedBuilder.Finish();
        Require(reused.Floor==0 && Enumerable.Range(0,reused.RayCount).All(i=>reused.Ray(i) is [{Bottom:0,Top:32,Material:2}]) &&
            Enumerable.Range(0,captured.RayCount).All(i=>captured.Ray(i) is [{Bottom:32,Top:64,Material:1}]),
            "reusing a capture builder changed a completed column or kept its floor");
        var columns=new SurveyVoxels?[WorldSurvey.Count]; columns[0]=bridge;
        var tile=new HorizonTile(0,0,1024);
        SurveyReply Reply(SurveyVoxels?[] value,int step=4)
        {
            var top=new byte[WorldSurvey.PageSize(step)];
            var mask=new byte[128];
            for (int i=0;i<value.Length;i++)
            {
                if (value[i] is not {} column) continue;
                WorldSurvey.Mark(mask,i);
                for (int r=0;r<column.RayCount;r++)
                    if (column.Ray(r).Length>0) WorldSurvey.Write(top,i*column.RayCount+r,
                        column.Ray(r)[^1].Top,column.Ray(r)[^1].Material);
            }
            return new(){Samples=top,Checked=mask,Step=step,Voxels=SurveyVoxels.Encode(value,step)};
        }
        using (var exactStore=new SurfaceStore(null,voxelPriorities:priority))
        {
            var exact=new SurveyVoxels?[WorldSurvey.Count];
            exact[7]=Column(1,(x,y,z)=>y<32?1:y==65 && x==8 && z>=8 && z<24?3:0);
            exact[8]=Column(1,(x,y,z)=>y<32?1:0);
            Require(exact[7]!.SameAs(SurveyVoxels.Decode(SurveyVoxels.Encode(exact,1),1)[7]),
                "single-block foliage changed during transport");
            exactStore.Survey.Merge(Reply(exact,1));
            var reduced=exactStore.Survey.Coarsen(exact[7]!,4);
            Require(ReferenceEquals(reduced,exactStore.Survey.Coarsen(exact[7]!,4)) && reduced.SameAs(exact[7]!.Coarsen(4)),
                "repeated LOD reduction was rebuilt or changed measured profiles");
            Require(!ReferenceEquals(reduced,exactStore.Survey.Coarsen(exact[8]!,4)) &&
                ReferenceEquals(exact[7],exactStore.Survey.Coarsen(exact[7]!,1)),
                "reduction cache reused another column or changed the finest source");
            var patch=SurveyMesher.Build(exactStore.Survey,new(0,0,256),2048,2048,models,false,1,1);
            var detail=patch.Mesh;
            Require(patch.ColumnCoverage!.Length==64 && patch.ColumnCoverage[7]==2,
                "render patch used the network page footprint");
            Require(Enumerable.Range(0,detail.VerticesCount/4).Any(q=>detail.Uv[q*8]==3 && detail.Uv[q*8+1]==0 &&
                detail.xyz[q*12+1]==66 && detail.xyz[(q*4+2)*3]-detail.xyz[q*12]==1),
                "single-block foliage expanded into a large cube");
            Require(Enumerable.Range(0,detail.VerticesCount/4).Any(q=>detail.Uv[q*8]==-3 && detail.Uv[q*8+1]==5 &&
                detail.xyz[q*12+1]==65),"single-block foliage lost its air gap or underside");
            Require(!Enumerable.Range(0,detail.VerticesCount/4).Any(q=>detail.Uv[q*8+1]==2 &&
                detail.xyz[q*12]==256 && detail.xyz[q*12+1]<32),"adjacent render patches retained internal faces");
            var scratch=new MeshData(128,192,withUv:true,withRgba:true,withFlags:true);
            var packedPatch=SurveyMesher.Build(exactStore.Survey,new(0,0,256),2048,2048,models,true,1,1,buffer:scratch);
            var records=packedPatch.Packed!.Geometry.ToArray();
            CheckPacking(patch,packedPatch.Packed);
            var emptyPatch=SurveyMesher.Build(exactStore.Survey,new(1024,1024,256),2048,2048,models,true,1,1,buffer:scratch);
            Require(packedPatch.SourceMesh==null && emptyPatch.SourceMesh==null && emptyPatch.SurfaceTriangles==0 &&
                records.AsSpan().SequenceEqual(packedPatch.Packed.Geometry),
                "reusing a survey buffer retained mutable mesh data or changed completed GPU records");
            var patchMask=new byte[64]; patchMask[63]=2;
            Require(HorizonOwnership.CanHandOff(new(224,224,32),null,null,patchMask,null) &&
                !HorizonOwnership.CanHandOff(new(192,224,32),null,null,patchMask,null),
                "render patch handoff indexed the network page mask");
        }
        var encoded=SurveyVoxels.Encode(columns,4);
        Require(bridge.SameAs(SurveyVoxels.Decode(encoded,4)[0]),"voxel cache round-trip changed occupancy");
        var unmeasured=SurveyVoxels.FromProfiles(4,0,Enumerable.Range(0,WorldSurvey.Rays(4))
            .Select(_=>new FarSurface.Run[]{new(0,32,1)}).ToArray(),measuredHeights:false);
        var mixedQuality=new SurveyVoxels?[WorldSurvey.Count];
        mixedQuality[0]=bridge; mixedQuality[1]=unmeasured;
        var restoredQuality=SurveyVoxels.Decode(SurveyVoxels.Encode(mixedQuality,4),4);
        Require(restoredQuality[0]!.MeasuredHeights && !restoredQuality[1]!.MeasuredHeights &&
            !SurveyVoxels.DecodeColumn(SurveyVoxels.EncodeColumn(unmeasured),4).MeasuredHeights,
            "mixed exact and sampled columns lost their shape accuracy in the cache");
        using (var legacyBytes=new MemoryStream())
        {
            using (var compressed=new BrotliStream(legacyBytes,CompressionLevel.Fastest,true))
            using (var writer=new BinaryWriter(compressed))
            {
                writer.Write((byte)2); writer.Write((byte)1); writer.Write((ushort)1); writer.Write((ushort)0);
                writer.Write((ushort)0);
                for (int i=0;i<WorldSurvey.Rays(1);i++)
                {
                    writer.Write((ushort)1); writer.Write((ushort)0); writer.Write((ushort)1); writer.Write(1);
                }
            }
            var legacy=SurveyVoxels.Decode(legacyBytes.ToArray(),1);
            Require(legacy[0] is {MeasuredHeights:false},
                "legacy single-resolution caps were trusted as exact near-field geometry");
        }
        bool malformed=false;
        try { SurveyVoxels.Decode(encoded,8); } catch (InvalidDataException) { malformed=true; }
        Require(malformed,"mismatched voxel resolution was accepted");
        using var store=new SurfaceStore(null,voxelPriorities:priority);
        store.Survey.Merge(Reply(fineColumns,2));
        var nearby=new HorizonView(16,16,32768,128,0,1,2048,2048,true,projectionScale:1536,
            surveyAssistance:true,cameraHeight:64);
        Require(!nearby.BuildOrder.Intersect(nearby.SurveyTiles).Any(),
            "a partial native mesh can overwrite the survey covering its missing columns");
        var wide=new HorizonView(512,512,16384,128,0,1,25600,25600,true,
            projectionScale:768,surveyAssistance:true,cameraHeight:128);
        var farColumn=new ColumnPos(300,300);
        var farPage=WorldSurvey.Tile(farColumn);
        Require(wide.SurveyTile(farColumn).Size==WorldSurvey.MeshSize && wide.SurveyTiles.Count(t=>t.Intersects(farPage.X+1,
            farPage.Z+1,farPage.X+farPage.Size-1,farPage.Z+farPage.Size-1))==16,"distant survey meshes did not retain bounded disjoint build footprints");
        var onlyBroad=new SurveyVoxels?[WorldSurvey.Count];
        onlyBroad[1]=bridge.Coarsen(16);
        using (var cold=new SurfaceStore(null,voxelPriorities:priority))
        {
            cold.Survey.Merge(Reply(onlyBroad,16));
            var provisional=SurveyMesher.Build(cold.Survey,new(0,0,64),2048,2048,models,false,1,1,nearby);
            Require(provisional.ColumnCoverage![1]==0 && provisional.SurfaceTriangles==0,
                "coarse survey voxels were rendered as large near-field blocks while finer shapes were pending");
        }
        using (var topsOnly=new SurfaceStore(null,voxelPriorities:priority))
        {
            var tops=new byte[WorldSurvey.PageSize(1)];
            var checkedColumns=new byte[WorldSurvey.Count/8];
            WorldSurvey.Write(tops,WorldSurvey.Index(new(1,0))*WorldSurvey.Rays(1),68,1);
            WorldSurvey.Mark(checkedColumns,WorldSurvey.Index(new(1,0)));
            topsOnly.Survey.Merge(new SurveyReply {X=0,Z=0,Step=1,Samples=tops,Checked=checkedColumns});
            var capped=SurveyMesher.Build(topsOnly.Survey,new(0,0,64),2048,2048,models,false,1,1,nearby);
            Require(capped.ColumnCoverage![1]==0 && capped.SurfaceTriangles==0,
                "a one-block top cap at native resolution was mistaken for a measured near-field shape");
        }
        var fineGeometry=SurveyMesher.Build(store.Survey,tile,2048,2048,models,false,4,2);
        Require(Enumerable.Range(0,fineGeometry.Mesh.VerticesCount/4).Any(q=>
            fineGeometry.Mesh.Uv[q*8]==3 && fineGeometry.Mesh.Uv[q*8+1]==0 &&
            fineGeometry.Mesh.xyz[q*12+1]==66 && fineGeometry.Mesh.xyz[(q*4+2)*3]-fineGeometry.Mesh.xyz[q*12]==2),
            "fine survey branch was widened or raised to a coarse cube");
        var emptyFine=Reply(fineColumns,2); emptyFine.Voxels=SurveyVoxels.Encode(new SurveyVoxels?[WorldSurvey.Count],2);
        emptyFine.Samples=null; store.Survey.Merge(emptyFine);
        var reply=Reply(columns);
        Require(store.Survey.Merge(reply) && !store.Survey.Merge(reply),"identical voxel pages rebuilt terrain");
        TileGeometry Build(bool pack=false,HorizonView? view=null)=>
            SurveyMesher.Build(store.Survey,tile,2048,2048,models,pack,8,4,view);
        var geometry=Build();
        var mesh=geometry.Mesh;
        var axes=Enumerable.Range(0,mesh.VerticesCount/4).Select(q=>(int)mesh.Uv[q*8+1]%6).ToHashSet();
        Require(axes.SetEquals(new[]{0,1,2,3,4,5}),"voxel mesher omitted a side or bridge underside");
        Require(Enumerable.Range(0,mesh.VerticesCount/4).Any(q=>mesh.Uv[q*8+1]==5 && mesh.xyz[q*12+1]==64),
            "bridge opening lost its measured underside");
        for (int q=0;q<mesh.VerticesCount;q+=4)
        {
            var first=new Vector3(mesh.xyz[q*3],mesh.xyz[q*3+1],mesh.xyz[q*3+2]);
            var second=new Vector3(mesh.xyz[(q+1)*3],mesh.xyz[(q+1)*3+1],mesh.xyz[(q+1)*3+2]);
            var third=new Vector3(mesh.xyz[(q+2)*3],mesh.xyz[(q+2)*3+1],mesh.xyz[(q+2)*3+2]);
            var normal=Vector3.Normalize(Vector3.Cross(second-first,third-first));
            int axis=(int)mesh.Uv[q*2+1]%6;
            Vector3 expected=axis switch {0=>Vector3.UnitY,1=>-Vector3.UnitX,2=>Vector3.UnitX,
                3=>-Vector3.UnitZ,4=>Vector3.UnitZ,_=>-Vector3.UnitY};
            Require(Vector3.Dot(normal,expected)>0.99f,"voxel face winding hid an exposed side");
            Require(axis is not (0 or 5) || Enumerable.Range(q,4).All(v=>mesh.xyz[v*3+1]==first.Y),
                "voxel terrain acquired an averaged sloping surface");
        }
        CheckPacking(geometry,Build(true).Packed!);
        columns[1]=Column(4,(x,y,z)=>y<32?1:0);
        store.Survey.Merge(Reply(columns));
        var joined=Build().Mesh;
        Require(!Enumerable.Range(0,joined.VerticesCount/4).Any(q=>joined.Uv[q*8+1]%6 is 1 or 2 &&
            joined.xyz[q*12]==32 && joined.xyz[q*12+1]<=32),"adjacent occupied columns kept internal faces");

        // Water, ice and foliage retain distinct measured material categories.
        columns[0]=Column(4,(x,y,z)=>y<32?1:y>=64 && y<68?x<8?2:x<16?4:3:0);
        store.Survey.Merge(Reply(columns));
        var special=Build();
        foreach (int id in new[]{2,3,4})
            Require(special.Mesh.Uv.Take(special.Mesh.VerticesCount*2).Where((_,i)=>(i&1)==0).Any(v=>Math.Abs(v)==id),
                "a translucent or foliage material disappeared");
        Require(Enumerable.Range(0,special.Mesh.VerticesCount).Any(v=>special.Mesh.Uv[v*2]==2 &&
            special.Mesh.Uv[v*2+1]==0 && special.Mesh.xyz[v*3+1]==67.875f),"water lost its native liquid inset");
        CheckPacking(special,Build(true).Packed!);

        // A real four-block ridge and canopy have fewer projected voxels at
        // distance. Zoom and vertical proximity refine the same saved data.
        for (int c=0;c<columns.Length;c++)
        {
            int cx=c%32*32,cz=c/32*32;
            var rays=new FarSurface.Run[64][];
            for (int r=0;r<64;r++)
            {
                int x=cx+r%8*4,z=cz+r/8*4;
                int height=64+((x/4+z/4)%5)*4;
                rays[r]=[new(0,height,1)];
            }
            columns[c]=SurveyVoxels.FromProfiles(4,0,rays);
        }
        store.Survey.Merge(Reply(columns));
        HorizonView Camera(int x,int z,int projection,int height=160)=>
            new(x,z,32768,128,0,1,25000,25000,false,projectionScale:projection,cameraHeight:height);
        var near=Build(view:Camera(512,512,1536));
        var distant=Build(view:Camera(14000,14000,1536));
        var zoomed=Build(view:Camera(14000,14000,6144));
        Require(near.SurfaceTriangles==0 && distant.SurfaceTriangles>0 && zoomed.SurfaceTriangles==0,
            $"readable coarse-only data became oversized pillars ({near.SurfaceTriangles}, {distant.SurfaceTriangles}, {zoomed.SurfaceTriangles})");
        Require(Build(view:Camera(512,512,1536,20000)).SurfaceTriangles>0,
            "subpixel coarse data was rejected at high altitude");
        CheckPacking(distant,Build(true,Camera(14000,14000,1536)).Packed!);

        string path=Path.Combine(Path.GetTempPath(),"terravista-voxels-"+Guid.NewGuid()+".sqlite");
        try
        {
            using (var saved=new SurfaceStore(path,voxelPriorities:priority))
            {
                var volumeOnly=Reply(columns); volumeOnly.Samples=null;
                Require(saved.Survey.Merge(volumeOnly) && saved.Survey.Read(tile,4)==null && saved.Survey.HasPage(tile),
                    "volume-only survey allocated unused top samples or lost page coverage");
            }
            using var restored=new SurfaceStore(path,voxelPriorities:priority);
            Require(columns[0]!.SameAs(restored.Survey.ReadVoxels(tile,4)![0]),"persistent voxel cache lost intervals");
            var live=Flat(SurfaceSource.Observed,32,1);
            live.Volume=new(0,[VoxelVolume.Section.Pack(Enumerable.Repeat(1,32768).ToArray())]);
            restored.Put(new(0,0),live);
            restored.Survey.Merge(Reply(columns));
            Require(restored.Survey.ReadVoxels(tile,4)![0]!.MaxY==32,"saved voxel reply overwrote a live edit");
        }
        finally { File.Delete(path); }

        // Retain exact cached contours on retreat; a previously stored coarse
        // profile cannot overwrite the measured one-block shape.
        try
        {
            var native=Column(1,(x,y,z)=>y<32 && (y&1)==0 ? ((x+z)&1)==0 ? 1 : 3 : 0);
            var persisted=SurveyVoxels.EncodeColumn(native);
            Require(SurveyVoxels.MatchesColumn(persisted,native),"stored voxel stream differed from the matching reply");
            long beforeMatch=GC.GetAllocatedBytesForCurrentThread();
            Require(SurveyVoxels.MatchesColumn(persisted,native) &&
                GC.GetAllocatedBytesForCurrentThread()-beforeMatch<native.ResidentBytes/2,
                "unchanged voxel reply allocated a second decoded column");
            Require(!SurveyVoxels.MatchesColumn(persisted,native.Coarsen(16)) &&
                !SurveyVoxels.MatchesColumn(persisted[..(persisted.Length/2)],native),
                "stored voxel comparison accepted a different level or truncated data");
            using (var saved=new SurfaceStore(path,voxelPriorities:priority))
            {
                foreach (int step in new[]{1,16})
                {
                    var values=new SurveyVoxels?[WorldSurvey.Count];
                    values[0]=native.Coarsen(step);
                    var cached=Reply(values,step); cached.Samples=null;
                    saved.Survey.Merge(cached);
                }
                saved.Survey.Trim(16*1024);
                Require(saved.Survey.ResidentBytes<=16*1024 && native.SameAs(saved.Survey.ReadVoxel(new(0,0),1)),
                    "trimming a growing voxel page exceeded its limit or lost a pending column override");
            }
            using (var matching=new SurfaceStore(path,voxelPriorities:priority))
            {
                var values=new SurveyVoxels?[WorldSurvey.Count]; values[0]=native;
                var identical=Reply(values,1); identical.Samples=null;
                var edits=new HashSet<ColumnPos>();
                long beforeMerge=GC.GetAllocatedBytesForCurrentThread();
                bool changed=matching.Survey.Merge(identical,edits);
                long allocated=GC.GetAllocatedBytesForCurrentThread()-beforeMerge;
                Require(!changed && edits.Count==0 && native.SameAs(matching.Survey.ReadVoxel(new(0,0),1)),
                    "identical persisted reply lost voxels or triggered a mesh rebuild");
                Require(allocated<native.ResidentBytes*2,
                    "merging a persisted reply decoded both the old and incoming column");
            }
            using var restored=new SurfaceStore(path,voxelPriorities:priority);
            var farView=Camera(28000,28000,1536);
            int farStep=farView.SurveyResolution(new(0,0,32));
            var far=SurveyMesher.Build(restored.Survey,new(0,0,32),32,32,models,false,
                sampleStep:farStep,view:farView);
            Require(far.SurfaceTriangles>0 && far.SampleSteps is [16] && farStep==16 &&
                native.SameAs(restored.Survey.ReadVoxel(new(0,0),1)),
                "distant meshing ignored the screen-space profile level or changed the exact cache");
            var close=SurveyMesher.Build(restored.Survey,new(0,0,32),32,32,models,false,
                sampleStep:1,view:Camera(16,16,1536,16));
            Require(close.SurfaceTriangles>far.SurfaceTriangles && close.SampleSteps is [1] &&
                native.SameAs(restored.Survey.ReadVoxel(new(0,0),1)),
                "close refinement failed to restore exact geometry from the unchanged cache");
        }
        finally { File.Delete(path); }

        using (var measured=new SurfaceStore(null,voxelPriorities:priority))
        {
            SurfaceColumn Measured(int height)
            {
                var col=Flat(SurfaceSource.Observed,height,1);
                col.Volume=new(0,[VoxelVolume.Section.Pack(Enumerable.Repeat(1,32768).ToArray())]);
                return col;
            }
            measured.Put(new(0,0),Measured(32));
            var original=measured.Survey.ReadMeasured(new(0,0));
            Require(original!=null && ReferenceEquals(original,measured.Survey.ReadMeasured(new(0,0))),
                "unchanged measured terrain repeated its voxel conversion");
            var changed=Measured(16);
            var empty=new int[32768]; Array.Fill(empty,1,0,16*1024);
            changed.Volume=new(0,[VoxelVolume.Section.Pack(empty)]);
            measured.Put(new(0,0),changed);
            var updated=measured.Survey.ReadMeasured(new(0,0));
            Require(updated is {MaxY:16} && !ReferenceEquals(original,updated) && original!.MaxY==32,
                "measured voxel cache kept a stale column after a live edit");
        }

        // A column override, including an explicit empty value, supersedes a
        // legacy page while the remaining columns migrate in the same flush.
        try
        {
            using (var schema=new SurfaceStore(path)) { }
            using (var sql=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
            {
                sql.Open();
                using var command=sql.CreateCommand();
                command.CommandText="INSERT INTO surveyvolume VALUES(0,0,4,$data)";
                command.Parameters.AddWithValue("$data",SurveyVoxels.Encode(columns,4));
                command.ExecuteNonQuery();
                command.CommandText="INSERT INTO surveycolumn VALUES(0,0,4,0,$data)";
                command.Parameters["$data"].Value=Array.Empty<byte>();
                command.ExecuteNonQuery();
            }
            using (var migrated=new SurfaceStore(path,voxelPriorities:priority))
            {
                Require(migrated.Survey.ReadVoxel(new(0,0),4)==null &&
                    columns[1]!.SameAs(migrated.Survey.ReadVoxel(new(1,0),4)),
                    "legacy voxel page overwrote a column override");
                migrated.Survey.Flush();
            }
            using var restored=new SurfaceStore(path,voxelPriorities:priority);
            Require(restored.Survey.ReadVoxel(new(0,0),4)==null &&
                columns[1]!.SameAs(restored.Survey.ReadVoxel(new(1,0),4)),
                "migration resurrected an empty column or lost an unchecked neighbour");
        }
        finally { File.Delete(path); }

        // Several bounded replies can accumulate past the network page limit.
        // Only the changed columns are encoded again during each disk flush.
        try
        {
            var dense=new SurveyVoxels?[WorldSurvey.Count];
            var randomCache=new Random(1837);
            for (int c=0;c<128;c++)
            {
                var rays=new FarSurface.Run[256][];
                for (int r=0;r<rays.Length;r++)
                    rays[r]=Enumerable.Range(0,96).Select(y=>new FarSurface.Run(y*2,y*2+2,randomCache.Next(1,8388608))).ToArray();
                dense[c]=SurveyVoxels.FromProfiles(2,0,rays);
            }
            using (var saved=new SurfaceStore(path))
            {
                for (int start=0;start<128;start+=16)
                {
                    var batch=new SurveyVoxels?[WorldSurvey.Count];
                    var mask=new byte[128];
                    for (int i=start;i<start+16;i++) { batch[i]=dense[i]; WorldSurvey.Mark(mask,i); }
                    saved.Survey.Merge(new(){Step=2,Checked=mask,Voxels=SurveyVoxels.Encode(batch,2)});
                    saved.Survey.Flush();
                }
            }
            using var restored=new SurfaceStore(path);
            var decoded=restored.Survey.ReadVoxels(tile,2)!;
            Require(Enumerable.Range(0,128).All(i=>dense[i]!.SameAs(decoded[i])),
                "dense incremental cache lost columns beyond the network transfer limit");
            using var sql=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False");
            sql.Open();
            using var command=sql.CreateCommand();
            command.CommandText="SELECT SUM(length(samples)) FROM surveycolumn";
            Require(Convert.ToInt64(command.ExecuteScalar())>SurveyVoxels.MaxPayload,
                "dense cache fixture did not exercise the page transfer limit");
        }
        finally { File.Delete(path); }

        void CheckPacking(TileGeometry original,GpuGeometry packed)
        {
            string Key(int id,int axis,IEnumerable<Vector3> corners)=>id+"/"+axis+"/"+
                string.Join("/",corners.Select(p=>FormattableString.Invariant($"{p.X:R},{p.Y:R},{p.Z:R}")));
            var faces=new HashSet<string>();
            var source=original.Mesh;
            for (int i=0;i<source.VerticesCount;i+=4)
                faces.Add(Key((int)source.Uv[i*2],(int)source.Uv[i*2+1],Enumerable.Range(i,4).Select(v=>
                    new Vector3(source.xyz[v*3],source.xyz[v*3+1],source.xyz[v*3+2]))));
            foreach (var cluster in packed.Clusters)
            for (int at=cluster.FirstRecord;at<cluster.FirstRecord+cluster.Count/6;at++)
            {
                var a=packed.Geometry[at];var b=packed.Attributes[at+a.D-packed.GeometryCount];
                int axis=(int)BitConverter.Int32BitsToSingle(b.B),side=axis%6;
                int x0=a.A&4095,z0=(a.A>>12)&4095,x1=a.B&4095,z1=(a.B>>12)&4095;
                float y0=((a.C&65535)|((a.A>>24)<<16))/8f,y1=((int)((uint)a.C>>16)|((a.B>>24)<<16))/8f;
                var positions=new Vector3[4];
                for (int c=0;c<4;c++)
                {
                    bool middle=c is 1 or 2,latter=c>=2,reversed=side is 1 or 4,end=reversed?latter:middle;
                    bool low=side is not (0 or 5) && (reversed?middle:latter);
                    positions[c]=side is 0 or 5?new(latter?x1:x0,y0,middle?z1:z0):
                        side<=2?new(x0,low?y1:y0,end?z1:z0):new(end?x1:x0,low?y1:y0,z0);
                    if (side==5) positions[c]=new(middle?x1:x0,y0,latter?z1:z0);
                }
                Require(faces.Remove(Key((int)BitConverter.Int32BitsToSingle(b.A),axis,positions)),
                    "GPU voxel packing changed a face, direction or material");
            }
            Require(faces.Count==0,"GPU voxel packing dropped a face");
        }
    }

    private static void CheckProjectedTerrain()
    {
        HorizonView View(int projection,int native=128,HorizonView? previous=null,double heading=1)=>
            new(4096,4096,32768,native,heading,0,25000,25000,true,36864,
                previous:previous,projectionScale:projection,surveyAssistance:true,cameraHeight:160);
        var broad=View(640);
        var zoom=View(1920,previous:broad);
        var turn=View(1920,previous:zoom,heading:-1);
        var tile=new HorizonTile(4576,4096,32);
        Require(!broad.Refines(tile) && zoom.Refines(tile) && zoom.NeedsVolume(ColumnPos.At(tile.X,tile.Z)),
            "projected block size failed to extend detailed models beyond the native view boundary");
        Require(broad.Selected!=zoom.Selected && broad.SurveyPages!=zoom.SurveyPages &&
            zoom.Selected==turn.Selected && zoom.BuildOrder!=turn.BuildOrder,
            "zoom reused an obsolete LOD selection or rotation failed to reprioritize terrain");
        int nearbyStep=zoom.StepAt(4608,4096,64),farStep=zoom.StepAt(8192,4096,64);
        Require(nearbyStep<farStep && nearbyStep<=broad.StepAt(4608,4096,64),
            "terrain tiles failed to follow screen-space cell size");
        var page=new HorizonTile(8192,4096,WorldSurvey.Size);
        Require(zoom.SurveyResolution(page)<broad.SurveyResolution(page) &&
            zoom.SurveyStride(page)<broad.SurveyStride(page),
            "zoom did not request finer real samples and smaller surface patches");
        double near=zoom.SurfaceDistance(4608,4096,32,150,180);
        double high=zoom.SurfaceDistance(4608,4096,32,5000,5100);
        Require(high>near && zoom.ProjectedPixels(16,high)<zoom.ProjectedPixels(16,near),
            "screen-space quality ignored vertical distance to the object");
        var foliage=new HorizonTile(4320,4096,32);
        Require(broad.UsesFarModels(foliage) && !zoom.UsesFarModels(foliage),
            "model LOD ignored projected block size when the native far-model range was unbounded");
    }

    private static void CheckDistantSurfaces()
    {
        var overview=new HorizonView(12496,12496,16384,128,0,1,25000,25000,true,32768,altitude:20000,overview:true);
        var grid=new HorizonOwnership();
        grid.Select(overview,overview.Tiles.ToDictionary(t=>t,t=>(byte[]?)null),[]);
        Require(overview.Tiles.All(t=>t.Size==512) && overview.Requests.Length==0 &&
            grid.OwnedColumns==781*781 && grid.Covers(new(780,780)) && !grid.Covers(new(781,780)),
            "high-altitude camera lost a corner, retained fine voxel requests or overshot the map");
        Require(overview.CanRequest(new(780,780)) && !overview.CanRequest(new(781,0)) && !overview.CanRequest(new(0,781)) &&
            overview.Patches.Contains(new(776,776)) &&
            !new HorizonView(12496,12496,16384,128,0,1,25000,25000,true,16384,overview:true).CanRequest(new(780,780)),
            "overview requested beyond server range or failed to survey allowed corners");
        var large=new HorizonView(50000,50000,32768,128,0,1,100000,100000,true,32768);
        Require(large.Tiles.Any(t=>t.Distance(50000,50000)>31000) && large.CanRequest(ColumnPos.At(82700,50000)) &&
            !large.CanRequest(ColumnPos.At(83100,50000)),"32768 radius or server range");
        var tile=new HorizonTile(0,0,2048);
        var layout=new HorizonView(16,16,16384,128,0,1,77,49,false,altitude:20000);
        var models=new VoxelModels([new(true,false,false,false,false,0),new(false,false,true,false,true,0),
            new(false,false,false,false,false,0,LiquidInset:0.125f,Water:true)],[]);
        using var store=new SurfaceStore(null,columnLimit:4,byteLimit:20000);
        for (int z=0;z<2;z++)
        for (int x=0;x<3;x++) if (x!=2 || z==0) store.UseOcean(new(x,z),60,2);
        var shore=Flat(SurfaceSource.Saved,60,-2);
        for (int z=8;z<16;z++)
        for (int x=0;x<8;x++) shore.Set(z*32+x,75,0x305030,1);
        store.Put(new(1,0),shore);
        var distant=FarMesher.Build(store,tile,77,49,layout,models);
        Require(distant.ColumnCoverage?[1*64+2]==0 && !distant.Complete,"unknown partial edge was claimed");
        float waterArea=0,landArea=0;
        var mesh=distant.Mesh;
        for (int i=0;i<mesh.VerticesCount;i+=4)
        {
            if (mesh.Uv[2*i+1]!=0) continue;
            float x=mesh.xyz[(i+2)*3],z=mesh.xyz[(i+2)*3+2];
            Require(x<=77 && z<=49,"far quad spills past exact world boundary");
            float area=(x-mesh.xyz[i*3])*(z-mesh.xyz[i*3+2]);
            if (mesh.Uv[2*i]==2) { Require(mesh.xyz[i*3+1]==59.875f,"wrong distant liquid level"); waterArea+=area; }
            else landArea+=area;
        }
        Require(landArea==64 && waterArea==77*49-13*17-64,"distant water, shore or missing footprint area");
        shore.Set(8*32,0,0);
        var partial=FarSurface.From(shore);
        Require(partial.At(0,8).Height==0 && partial.At(16,8).Material==-2,"unconfirmed shoreline spread across mixed column");
        store.Put(new(2,0),Flat(SurfaceSource.Saved,100,1));
        Require(store.CachedBytes<=20000 && store.GetFar(new(2,0))?.At(16,16).Height==100,"decoded byte cap or stale distant sea");
    }

    private static void CheckDistantBlockFaces()
    {
        const int width=128,depth=64;
        var view=new HorizonView(64,32,16384,128,0,1,width,depth,false,altitude:20500);
        var models=new VoxelModels([new(true,false,false,false,false,0),
            new(false,false,true,false,false,0x888888),new(false,false,true,false,false,0x665544),
            new(false,true,false,false,false,0x776633)], new(){[3]=[new([
                new(new(0,0.5f,0),new(0,0)),new(new(0,0.5f,1),new(0,1)),
                new(new(1,0.5f,1),new(1,1)),new(new(1,0.5f,0),new(1,0))],
                VoxelModels.ModelFlag|VoxelModels.PackNormal(System.Numerics.Vector3.UnitY),-1)]});
        using var store=new SurfaceStore(null);
        var ids=new int[32768];
        for (int cz=0;cz<depth/32;cz++)
        for (int cx=0;cx<width/32;cx++)
        {
            var col=new SurfaceColumn(SurfaceSource.Saved);
            Array.Clear(ids);
            for (int i=0;i<1024;i++)
            {
                int height=86+cx;
                col.Set(i,height,0x665544,2);
                // An air tunnel under a shelf of a different material from its floor.
                for (int y=64;y<69;y++) ids[((y-64)<<10)+i]=1;
                for (int y=height-2;y<height;y++) ids[((y-64)<<10)+i]=2;
                if ((i&7)==4 && ((i>>5)&7)==4)
                {
                    col.SetCover(i,91,90,0x776633,3);
                    ids[(26<<10)+i]=3;
                }
            }
            col.Volume=new(2,[VoxelVolume.Section.Pack(ids)]);
            // Both the live volume and a server reply carrying only measured runs must draw it.
            if ((cx&1)==0)
            {
                col.FarVoxels=FarSurface.From(col);
                col.Volume=null;
                col=SurfaceColumn.Decode(col.Source,col.Encode());
                Require(col.FarVoxels is {Measured:true} && col.Volume==null,"distant ray payload lost");
            }
            store.Put(new(cx,cz),col);
        }
        foreach (int tileSize in new[]{256,512,1024,2048})
        foreach (bool reduced in new[]{false,true})
        {
            var tile=new HorizonTile(0,0,tileSize);
            var geometry=reduced ? FarMesher.Build(store,tile,width,depth,view,models,true) :
                SurfaceMesher.Build(store,tile,width,depth,view,models);
            var mesh=geometry.Mesh;
            Require(geometry.Volumetric && mesh.VerticesCount>0,"distant voxel runs not drawn");
            int tops=0,bottoms=0,floors=0,slabs=0;
            for (int i=0;i<mesh.VerticesCount;i+=4)
            {
                float x=mesh.xyz[i*3], y=mesh.xyz[i*3+1], z=mesh.xyz[i*3+2];
                if ((mesh.Flags[i]&VoxelModels.ModelFlag)!=0)
                {
                    Require(y==90.5f && (int)x%8==4 && (int)z%8==4 && mesh.xyz[(i+2)*3]-x==1 &&
                        mesh.Uv.AsSpan(2*i,8).SequenceEqual(new float[]{0,0,0,1,1,1,1,0}),
                        "distant native slab was moved, expanded or had its UVs replaced");
                    slabs++;
                    continue;
                }
                int side=(int)mesh.Uv[2*i+1],id=(int)Math.Abs(mesh.Uv[2*i]);
                if (side!=0 && side!=5) continue;
                Require(Enumerable.Range(i,4).All(v=>mesh.xyz[v*3+1]==y),"sloped terrain quad");
                int area=(int)((mesh.xyz[(i+2)*3]-x)*(mesh.xyz[(i+2)*3+2]-z));
                if (id==1 && y==69 && side==0) floors+=area;
                else if (id==2 && side==5 && y==84+(int)x/32) bottoms+=area;
                else if (id==2 && side==0 && y==86+(int)x/32) tops+=area;
                else throw new Exception("Face at an unoccupied height, a false bottom or an incorrect material");
            }
            Require(tops==width*depth && bottoms==tops && floors==tops && slabs>0,"lost floor, shelf or slab at distant LOD");
        }
        // Independent coarse tiles with the same floor must emit exactly the
        // exposed top and underside strips of the shelf on their shared plane.
        var split=new HorizonTile(64,0,64);
        var fallback=FarMesher.Build(store,split,width,depth,view,models,true);
        AxisFaces(fallback);
    }

    private static void CheckProjectedProfiles()
    {
        var tile=new HorizonTile(12288,0,512);
        HorizonView View(int scale,bool overview=false)=>new(16,16,32768,128,1,0,65536,65536,false,
            overview:overview,projectionScale:scale);
        Require(View(960).ProfileStride(tile)==8 && View(4096).ProfileStride(tile)==2 &&
            View(8192).ProfileStride(tile)==0 && View(960,true).ProfileStride(tile)==0,
            "projected terrain detail did not follow zoom or overview mode");
        var solid=new VoxelModels.BlockInfo(false,false,true,false,false,0);
        var models=new VoxelModels([default,solid,solid,solid with {Water=true},solid with {Ice=true},
            solid with {Model=true,Leaves=true,Cutout=true},solid with {Model=true}],new(){[6]=[new([
                new(new(0,0.5f,0),new(0,0)),new(new(0,0.5f,1),new(0,1)),
                new(new(1,0.5f,1),new(1,1)),new(new(1,0.5f,0),new(1,0))],VoxelModels.ModelFlag,-1)]});
        var column=Flat(SurfaceSource.Saved,80,1);
        for (int z=0;z<8;z++)
        for (int x=0;x<24;x++)
        {
            int material=x<8 ? 1+(x&1) : x<12 ? -3 : x<16 ? 4 : 1;
            column.Set(z*32+x,80,0x909090,material);
        }
        for (int z=24;z<32;z++)
        for (int x=0;x<16;x++)
        {
            // A cliff forces a split. Smaller steps on its west side are
            // below one pixel at stride eight and visible at stride four.
            int height=x<4 ? 80+7*(x&1) : x<8 ? 96 : 80+(x%4==0 ? 1 : 0);
            column.Set(z*32+x,height,0x909090,x<8 ? 1 : -3);
        }
        var surface=FarSurface.Capture(column,64,98,(x,y,z)=>
        {
            if (y>=column.Sample(x,z).Height)
            {
                if (x==1 && z==12 && y>=90) return 5;
                return x>=16 && z>=16 && y==85 ? 6 : 0;
            }
            if (x>=20 && x<24 && z<8 && y is >=66 and <77) return 0;
            return Math.Abs(column.Sample(x,z).Material);
        });
        var sampled=FarMesher.ReadRay(surface,0,0,8,models,8);
        Require(sampled.Size==1 && sampled.Ground.Material==column.Sample(sampled.X,sampled.Z).Material &&
            FarMesher.ReadRay(surface,0,0,8,models).Size==1,"representative ray lost its world coordinate or full-resolution data");
        for (int x=8;x<16;x++)
        {
            var coast=FarMesher.ReadRay(surface,x,0,8,models,8);
            Require(coast.Size<=4 && coast.Ground.Material==(x<12?-3:4),"a subpixel footprint merged water and ice");
        }
        var cave=FarMesher.ReadRay(surface,20,0,8,models,8);
        Require(cave.Size<=4 && cave.Runs.Length==2 &&
            FarMesher.ReadRay(surface,19,0,8,models,8).Runs.Length==1,"projected terrain filled a visible cave mouth");
        var crown=FarMesher.ReadRay(surface,1,12,8,models,8);
        Require(crown is {Size:1,X:1,Z:12} && crown.Runs[^1].Material==5 && crown.Runs[^1].Top==98,
            "an isolated tall canopy was lost or spread over open ground");
        var roof=FarMesher.ReadRay(surface,19,20,8,models,8);
        Require(roof.Size==1 && roof.Runs[^1].Material==6,"a homogeneous roof lost its authored model origin");
        Require(FarMesher.ReadRay(surface,1,24,8,models,8).Size==1 &&
            FarMesher.ReadRay(surface,1,24,8,models,4).Size==1,
            "distant sampling stretched a measured terrace over its adjacent air");
        for (int x=8;x<16;x++)
            Require(FarMesher.ReadRay(surface,x,24,8,models,8).Ground.Height==column.Sample(x,24).Height,
                "projected sampling merged water levels across a drop");

        using var store=new SurfaceStore(null);
        column.FarVoxels=surface;
        store.Put(ColumnPos.At(tile.X,0),column);
        var buffer=new MeshData(128,192,withUv:true,withRgba:true,withFlags:true);
        var first=SurfaceMesher.Build(store,tile,tile.X+32,32,View(960),models,buffer);
        float roofArea=0;
        for (int i=0;i<first.Mesh.VerticesCount;i+=4)
        {
            if ((first.Mesh.Flags[i]&VoxelModels.ModelFlag)==0) continue;
            var xyz=first.Mesh.xyz;
            Require(xyz[i*3+1]==85.5f && xyz[(i+2)*3+1]==85.5f,"a merged model changed the height of a roof");
            roofArea+=(xyz[(i+2)*3]-xyz[i*3])*(xyz[(i+2)*3+2]-xyz[i*3+2]);
        }
        Require(roofArea==16*16,"a repeated roof left gaps or crossed its measured boundary");
        var packed=GpuGeometry.Pack(first,models);
        var direct=SurfaceMesher.Build(store,tile,tile.X+32,32,View(960),models,buffer,packFar:true);
        var actual=direct.Packed!;
        Require(actual.Clusters.Any(c=>c.FirstRecord>=0) && actual.Clusters.Any(c=>c.FirstRecord<0),
            "mixed packing fixture did not exercise both rectangle and native-model records");
        var expectedFaces=Unpack(packed);
        var actualFaces=Unpack(actual);
        Require(direct.SourceMesh==null && direct.SurfaceTriangles==first.SurfaceTriangles &&
            actual.Water==packed.Water && actual.Materials.ToHashSet().SetEquals(packed.Materials) &&
            actualFaces.Count==expectedFaces.Count && expectedFaces.All(e=>actualFaces.GetValueOrDefault(e.Key)==e.Value),
            "direct GPU meshing changed a face, material, light value or model vertex");
        var empty=FarMesher.Build(store,tile with { X=tile.X+512 },65536,65536,View(960),models,buffer:buffer);
        Require(ReferenceEquals(first.Mesh,empty.Mesh) && empty.Mesh.IndicesCount==0 && packed.Records>0 &&
            packed.Clusters.Sum(c=>c.Count)==3*first.SurfaceTriangles,"reusing a build buffer changed already packed geometry or carried faces forward");

        using var distantStore=new SurfaceStore(null);
        var distantColumn=Flat(SurfaceSource.Saved,80,1);
        distantColumn.FarVoxels=FarSurface.From(distantColumn);
        var distantTile=new HorizonTile(45056,45056,256);
        distantStore.Put(ColumnPos.At(distantTile.X,distantTile.Z),distantColumn);
        var distantView=new HorizonView(1000,1000,64000,128,0,1,50000,50000,false,projectionScale:960);
        var coarseFar=FarMesher.Build(distantStore,distantTile,50000,50000,distantView,models);
        Require(distantView.FarSampleStep(distantTile)==32 && coarseFar.SurfaceTriangles>0,
            "subpixel far-surface sampling failed to build drawable outer-contour geometry");

        static Dictionary<(int,GeometryTexel,GeometryTexel),int> Unpack(GpuGeometry data)
        {
            var records=new Dictionary<(int,GeometryTexel,GeometryTexel),int>();
            foreach (var c in data.Clusters)
            {
                bool model=c.FirstRecord<0;
                bool shared=model && ((~c.FirstRecord)&GpuGeometry.TemplateFlag)!=0;
                int start=model ? GpuGeometry.ModelStart(c.FirstRecord) : c.FirstRecord;
                if(shared)
                {
                    for(int q=0;q<c.Count/6;q++)
                    {
                        int at=start+q*2;
                        var instance=data.Geometry[at]; var attributes=data.Geometry[at+1];
                        for(int corner=0;corner<4;corner++)
                        {
                            int encoded=corner switch {0=>attributes.A,1=>attributes.B,2=>attributes.C,_=>attributes.D};
                            var vertex=data.Geometry[at+instance.D+corner];
                            int Add(int a,int b)=>BitConverter.SingleToInt32Bits(BitConverter.Int32BitsToSingle(a)+BitConverter.Int32BitsToSingle(b));
                            var face=new GeometryTexel(Add(vertex.A,instance.A),Add(vertex.B,instance.B),Add(vertex.C,instance.C),encoded&31);
                            var attribute=data.Attributes[at+1+(encoded>>5)-data.GeometryCount];
                            var key=(c.Direction,face,attribute);
                            records[key]=records.GetValueOrDefault(key)+1;
                        }
                    }
                    continue;
                }
                int count=c.Count/6*(model?4:1);
                for (int i=start;i<start+count;i++)
                {
                    var face=data.Geometry[i];
                    var attribute=data.Attributes[i+(model?face.D>>5:face.D)-data.GeometryCount];
                    var key=(c.Direction,face with { D=model?face.D&31:0 },attribute);
                    records[key]=records.GetValueOrDefault(key)+1;
                }
            }
            return records;
        }
    }
    private static void CheckOffGridDetail()
    {
        const int origin=2048;
        var view=new HorizonView(1024,1024,4096,128,1,0,4096,4096,false,altitude:20500);
        var stone=new VoxelModels.BlockInfo(false,false,true,false,false,0x666666);
        var model=new VoxelModels.BlockInfo(false,true,false,false,false,0x887755);
        var models=new VoxelModels([new(true,false,false,false,false,0),stone,model],new(){[2]=[new([
            new(new(0,0.5f,0),new(0,0)),new(new(0,0.5f,1),new(0,1)),
            new(new(1,0.5f,1),new(1,1)),new(new(1,0.5f,0),new(1,0))],VoxelModels.ModelFlag,-1)]});
        var column=Flat(SurfaceSource.Saved,80,1);
        var ids=new int[32768];
        for (int i=0;i<16*1024;i++) ids[i]=1;
        column.Set(2*32+1,81,0x478559,1);
        ids[16*1024+2*32+1]=1;
        column.Set(3*32+2,79,0x478559,1);
        ids[15*1024+3*32+2]=0;
        // A horizontal opening crosses two 8-block footprints under a flat roof.
        for (int x=5;x<10;x++) ids[10*1024+6*32+x]=0;
        column.SetCover(5*32+3,83,82,0x887755,2);
        ids[18*1024+5*32+3]=2;
        column.Volume=new(2,[VoxelVolume.Section.Pack(ids)]);
        column.FarVoxels=FarSurface.From(column);
        column.Volume=null;
        column=SurfaceColumn.Decode(column.Source,column.Encode());
        var previous=SurfaceColumn.Decode(column.Source,column.Encode(false,2));
        Require(previous.FarVoxels?.Data[0]==2 &&
            previous.FarVoxels.ForVersion(2).AsSpan().SequenceEqual(column.FarVoxels!.ForVersion(2)),"older peer received an incompatible ray packet");
        var upgraded=FarSurface.From(previous);
        var sampled=previous.FarVoxels!.CellAt(0,0);
        Require(upgraded.TryDetail(1,2,out var raised,out int floorLimit,out _) && raised.Ground.Height==81 && floorLimit<0 &&
            upgraded.TryDetail(sampled.X,sampled.Z,out _,out int verifiedFloor,out _) && verifiedFloor==64,"old cache lost a measured ray or fabricated cave occupancy");
        for (int z=0;z<8;z++)
        for (int x=0;x<8;x++)
        {
            var ray=FarMesher.ReadRay(upgraded,x,z,8,models,8);
            Require((ray.Floor>=0)==(x==sampled.X && z==sampled.Z),"screen-space reduction extended a legacy survey beyond its measured coordinate");
        }
        using var db=new SurfaceStore(null);
        db.Put(ColumnPos.At(origin,origin),column);
        foreach (int size in new[]{256,512,1024,2048})
        foreach (bool reduced in new[]{false,true})
        {
            var tile=new HorizonTile(origin,origin,size);
            var g=FarMesher.Build(db,tile,origin+32,origin+32,view,models,reduced);
            var mesh=g.Mesh;
            var tops=new int[1024];
            var floor=new HashSet<(int,int)>();
            var ceiling=new HashSet<(int,int)>();
            int modelCount=0;
            for (int i=0;i<mesh.VerticesCount;i+=4)
            {
                int x=(int)mesh.xyz[3*i],z=(int)mesh.xyz[3*i+2];
                float y=mesh.xyz[3*i+1];
                if ((mesh.Flags[i]&VoxelModels.ModelFlag)!=0)
                {
                    Require(x==3 && z==5 && y==82.5f,"off-grid half block changed position or shape");
                    modelCount++;
                    continue;
                }
                int side=(int)mesh.Uv[2*i+1];
                if (side is not (0 or 5)) continue;
                Require(Enumerable.Range(i,4).All(v=>mesh.xyz[v*3+1]==y),"sloping patch face");
                for (int dz=z;dz<(int)mesh.xyz[3*(i+2)+2];dz++)
                for (int dx=x;dx<(int)mesh.xyz[3*(i+2)];dx++)
                {
                    if (y==74 && side==0) Require(floor.Add((dx,dz)),"duplicate floor");
                    else if (y==75 && side==5) Require(ceiling.Add((dx,dz)),"duplicate ceiling");
                    else { Require(side==0 && tops[dz*32+dx]==0,"unexpected or duplicate distant face"); tops[dz*32+dx]=(int)y; }
                }
            }
            var opening=Enumerable.Range(5,5).Select(x=>(x,6)).ToHashSet();
            Require(floor.SetEquals(opening) && ceiling.SetEquals(opening) && modelCount==1,"off-grid opening or model lost");
            for (int i=0;i<1024;i++) Require(tops[i]==column.Sample(i&31,i>>5).Height,"off-grid footprint enlarged or omitted");
        }
    }

    private static void CheckExactVolumeFaces()
    {
        const int ox=1280,oz=1024;
        var view=new HorizonView(1024,1024,4096,128,1,0,4096,4096,false);
        var stone=new VoxelModels.BlockInfo(false,false,true,false,false,0x666666);
        var models=new VoxelModels([new(true,false,false,false,false,0),stone,stone,
            new(false,true,false,false,false,0x774433)],new(){[3]=[new([
            new(new(0,0.5f,0),new(0,0)),new(new(0,0.5f,1),new(0,1)),
            new(new(1,0.5f,1),new(1,1)),new(new(1,0.5f,0),new(1,0))],VoxelModels.ModelFlag,-1)]});
        var ids=new int[32768];
        int At(int x,int y,int z)=>ids[(y<<10)+(z<<5)+x];
        var col=new SurfaceColumn(SurfaceSource.Saved);
        for (int z=0;z<32;z++)
        for (int x=0;x<32;x++)
        {
            // A busy footprint has no majority ray. Every terrace and the
            // tunnel under it must survive even in a small, distant outcrop.
            int top=x<8 && z<8 ? 16+(x+2*z)%5 : x==21 && z==5?17:16;
            for (int y=0;y<top;y++)
            {
                if (y==7 && z==9 && x<28 || x<8 && z==3 && y is 11 or 12 ||
                    x==12 && z==22 && y is >=4 and <=13) continue;
                ids[(y<<10)+(z<<5)+x]=y>=15?2:1;
            }
            col.Set(z*32+x,64+top,0x666666,2);
        }
        ids[(17<<10)+(19<<5)+7]=3;
        col.SetCover(19*32+7,82,81,0x774433,3);
        col.Volume=new(2,[VoxelVolume.Section.Pack(ids)]);
        var expected=new HashSet<(int X,int Y,int Z,int Side,int Material)>();
        for (int y=0;y<32;y++)
        for (int z=0;z<32;z++)
        for (int x=0;x<32;x++)
        {
            int id=At(x,y,z);
            if (id is not (1 or 2)) continue;
            for (int side=0;side<6;side++)
            {
                int dx=x+(side==2?1:side==1?-1:0),dz=z+(side==4?1:side==3?-1:0),dy=y+(side==0?1:side==5?-1:0);
                if (dy<0) continue; // The capture floor remains unknown below the measured band.
                if ((uint)dx>=32 || (uint)dz>=32 || dy>=32 || At(dx,dy,dz) is 0 or 3)
                    expected.Add((x,y+64,z,side,id));
            }
        }
        foreach (bool summaryOnly in new[]{false,true})
        {
        using var db=new SurfaceStore(null);
        if (summaryOnly) { col.FarVoxels=FarSurface.From(col); col.Volume=null; }
        db.Put(ColumnPos.At(ox,oz),SurfaceColumn.Decode(col.Source,col.Encode()));
        var airborne=new HorizonView(0,0,16384,128,1,0,4096,4096,false,altitude:20500,overview:true);
        foreach (var layout in new[]{view,airborne})
        foreach (int size in new[]{32,64,128,256,512,1024,2048})
        foreach (bool reduced in new[]{false,true})
        {
            var tile=new HorizonTile(ox,oz,size);
            var geometry=reduced?FarMesher.Build(db,tile,4096,4096,layout,models,true):
                SurfaceMesher.Build(db,tile,4096,4096,layout,models);
            var mesh=geometry.Mesh;
            var faces=new HashSet<(int,int,int,int,int)>();
            int modelsSeen=0;
            for (int i=0;i<mesh.VerticesCount;i+=4)
            {
                if ((mesh.Flags[i]&VoxelModels.ModelFlag)!=0)
                {
                    Require(mesh.xyz[3*i]==7 && mesh.xyz[3*i+1]==81.5f && mesh.xyz[3*i+2]==19 &&
                        mesh.Uv.AsSpan(2*i,8).SequenceEqual(new float[]{0,0,0,1,1,1,1,0}),"relocated native model or atlas UVs");
                    modelsSeen++;
                    continue;
                }
                int side=(int)mesh.Uv[2*i+1],id=(int)Math.Abs(mesh.Uv[2*i]);
                var p=Enumerable.Range(i,4).ToArray();
                int Lo(int axis)=>(int)p.Min(j=>mesh.xyz[3*j+axis]);
                int Hi(int axis)=>(int)p.Max(j=>mesh.xyz[3*j+axis]);
                int axis=side is 0 or 5?1:side is 1 or 2?0:2;
                Require(Hi(axis)==Lo(axis),"sloping cube face");
                int sx=Lo(0)-(side==2?1:0),sy=Lo(1)-(side==0?1:0),sz=Lo(2)-(side==4?1:0);
                for (int y=sy;y<sy+Math.Max(1,Hi(1)-Lo(1));y++)
                for (int z=sz;z<sz+Math.Max(1,Hi(2)-Lo(2));z++)
                for (int x=sx;x<sx+Math.Max(1,Hi(0)-Lo(0));x++)
                    Require(faces.Add((x,y,z,side,id)),"duplicate voxel face");
            }
            Require(modelsSeen==1 && faces.SetEquals(expected),$"native faces differ at size {size} reduced={reduced} summary={summaryOnly}, missing={expected.Except(faces).Count()}, extra={faces.Except(expected).Count()}");
        }
        }
    }
    private static void CheckGroundUnderSnowCover()
    {
        // Snowy grass declares an opaque underside in the game. Its visible
        // layer and the crossed plant mesh do not cover every ground pixel.
        var models=new VoxelModels([default,new(false,false,true,false,true,0),
            new(false,true,false,true,false,0,CullMode:EnumFaceCullMode.MergeSnowLayer,OpaqueFaces:1<<5),
            new(false,true,false,false,false,0,CullMode:EnumFaceCullMode.MergeSnowLayer,OpaqueFaces:1<<5)],
            new() { [2]=[], [3]=[] });
        var ids=new int[32768];
        Array.Fill(ids,1,0,1024);
        ids[1024+13]=2;
        ids[1024+14]=3;
        var column=Flat(SurfaceSource.Saved,65,1);
        column.Volume=new(2,[VoxelVolume.Section.Pack(ids)]);
        using var store=new SurfaceStore(null);
        store.Put(new(0,0),column);
        var overview=new HorizonView(512,512,2048,128,0,1,2048,2048,false,altitude:2048);
        foreach (var geometry in new[] {
            SurfaceMesher.Build(store,new(0,0,32),2048,2048,null,models),
            FarMesher.Build(store,new(0,0,512),2048,2048,overview,models,true) })
        {
            var mesh=geometry.Mesh;
            float area=0;
            for (int i=0;i<mesh.VerticesCount;i+=4)
                if (mesh.Uv[2*i]==1 && mesh.Uv[2*i+1]==0 && mesh.xyz[3*i+1]==65)
                    area+=(mesh.xyz[3*i+6]-mesh.xyz[3*i])*(mesh.xyz[3*i+8]-mesh.xyz[3*i+2]);
            Require(area==1024,$"Missing ground beneath snow cover at tile size {geometry.Tile.Size} ({area}/1024)");
        }
    }

    private static void CheckNativeIndices()
    {
        var mesh=new MeshData(8,18);
        for (int i=0;i<7;i++) mesh.AddVertex(i,0,0,0,0,-1);
        // A rotated diagonal, two triangles sharing a vertex across faces,
        // and a triangle-only tail must retain exactly their original order.
        int[] source=[1,2,3,1,3,0,0,2,4,4,5,0,5,6,1];
        mesh.AddIndices(source);
        var faces=VoxelModels.IndexedFaces(mesh).ToArray();
        var triangles=faces.SelectMany(f=>f.D==f.C?new[]{f.A,f.B,f.C}:new[]{f.A,f.B,f.C,f.A,f.C,f.D});
        Require(triangles.SequenceEqual(source) && faces.Select(f=>f.Face).SequenceEqual([0,1,1,2]),
            "native model indices, face metadata or diagonal changed");
        mesh.IndicesPerFace=3;
        Require(VoxelModels.IndexedFaces(mesh).Select(f=>f.Face).SequenceEqual([0,1,2,3,4]),
            "triangle model used quad face metadata");
    }

    private static void CheckPackedFaces()
    {
        var models=new VoxelModels([new(true,false,false,false,false,0),new(false,false,true,false,true,0),
            new(false,false,false,false,false,0,Water:true)],[]);
        var mesh=new MeshData(32,48,withUv:true,withRgba:true,withFlags:true);
        const int tint=unchecked((int)0xffab7815);
        void Cap(float y,int id,bool bottom)
        {
            int first=mesh.VerticesCount;
            (int X,int Z)[] corners=bottom?[(13,29),(2048,29),(2048,96),(13,96)]:[(13,29),(13,96),(2048,96),(2048,29)];
            foreach (var p in corners) mesh.AddVertexWithFlags(p.X,y,p.Z,bottom?-id:id,bottom?5:0,tint,0);
            mesh.AddQuadIndices(first);
        }
        Cap(8192.875f,2,false); Cap(84,1,false); Cap(-3,1,true);
        const int relief=VoxelModels.ReliefFlag|(9<<24);
        Array.Fill(mesh.Flags,relief,4,4);
        for (int side=1;side<=4;side++)
            SurfaceMesher.AddWall(mesh,side,2048,13,96,83,86,86,1,tint,true);
        int modelStart=mesh.VerticesCount;
        int modelFlags=VoxelModels.ModelFlag|unchecked((int)0xec000000)|2341;
        foreach (int pass in new[]{0,VoxelModels.TransparentFlag})
        {
            int first=mesh.VerticesCount;
            for (int i=0;i<4;i++)
                mesh.AddVertexWithFlags(2.345f+i,170.125f-i,99.9f+i,0.0625f*i,0.11f*i,tint-i,(modelFlags+i)|pass);
            mesh.AddQuadIndices(first);
        }
        var packed=GpuGeometry.Pack(new(new(0,0,2048),mesh,-3,8193,mesh.IndicesCount/3,new(0,0),84),models);
        var source=Enumerable.Range(0,mesh.VerticesCount/4).Select(q=>q*4).ToLookup(i=>
        {
            if (i>=modelStart) return i==modelStart ? 7 : 9;
            int side=(int)mesh.Uv[2*i+1],id=(int)Math.Abs(mesh.Uv[2*i]);
            if (id==2) return 8;
            return (models.FaceFlags(id,side)&(1<<18))!=0?side%6:6;
        });
        int faces=0;
        foreach (var cluster in packed.Clusters)
        {
            int at=cluster.FirstRecord<0 ? ~cluster.FirstRecord:cluster.FirstRecord;
            Require(source[cluster.Direction].Count()*6==cluster.Count,"wrong GPU face group");
            foreach (int first in source[cluster.Direction])
            {
                faces++;
                for (int corner=0;corner<4;corner++)
                {
                    int v=first+corner;
                    bool model=cluster.FirstRecord<0;
                    var record=packed.Geometry[at];
                    var attrs=packed.Attributes[at+(model?record.D>>5:record.D)-packed.GeometryCount];
                    float x,y,z;
                    int flags=attrs.D;
                    if (model)
                    {
                        x=BitConverter.Int32BitsToSingle(record.A); y=BitConverter.Int32BitsToSingle(record.B);
                        z=BitConverter.Int32BitsToSingle(record.C);
                        flags|=((record.D&3)<<26)|((record.D&28)<<27);
                        at++;
                    }
                    else
                    {
                        int side=(int)BitConverter.Int32BitsToSingle(attrs.B)%6;
                        bool mid=corner is 1 or 2,last=corner>=2,reverse=side is 1 or 4;
                        bool end=reverse?last:mid,low=side is >=1 and <=4 && (reverse?mid:last);
                        x=((side==0?last:side==5?mid:end)?record.B:record.A)&4095;
                        z=(((side==0?mid:side==5?last:end)?record.B:record.A)>>12)&4095;
                        y=(((low?record.B:record.A)>>24)*65536+(low?record.C>>>16:record.C&65535))/8f;
                    }
                    Require(x==mesh.xyz[v*3] && y==mesh.xyz[v*3+1] && z==mesh.xyz[v*3+2] &&
                        attrs.A==BitConverter.SingleToInt32Bits(mesh.Uv[v*2]) && attrs.B==BitConverter.SingleToInt32Bits(mesh.Uv[v*2+1]) &&
                        attrs.C==BitConverter.ToInt32(mesh.Rgba,4*v) &&
                        (model ? mesh.Flags[v] : models.FaceFlags((int)Math.Abs(mesh.Uv[2*v]),(int)mesh.Uv[2*v+1])|
                            (mesh.Flags[v]&VoxelModels.ReliefMask))==flags,
                        "GPU record changed a corner, block face, UV, colour or owner");
                }
                if (cluster.FirstRecord>=0) at++;
            }
        }
        Require(faces==mesh.IndicesCount/6 && packed.Water && packed.Materials.ToHashSet().SetEquals([1,2]),
            "GPU geometry lost a face or material");
        var original=mesh.Indices.AsSpan(0,mesh.IndicesCount).ToArray();
        var draws=TileDrawData.Prepare(mesh,models);
        Require((mesh.Flags[4]&VoxelModels.ReliefMask)==relief && draws.TransparentIndices==12 && draws.OpaqueIndices+12==mesh.IndicesCount &&
            draws.Water && draws.Materials.ToHashSet().SetEquals([1,2]),"tile draw ranges lost transparent faces");
        int opaque=0,transparent=draws.OpaqueIndices;
        for (int start=0;start<original.Length;start+=6)
        {
            bool glassOrWater=start==0 || start==original.Length-6;
            int offset=glassOrWater ? transparent : opaque;
            Require(mesh.Indices.AsSpan(offset,6).SequenceEqual(original.AsSpan(start,6)) &&
                ((mesh.Flags[original[start]]&VoxelModels.TransparentFlag)!=0)==glassOrWater,
                "tile draw changed index winding or assigned a face to the wrong pass");
            if (glassOrWater) transparent+=6; else opaque+=6;
        }
    }

    private static void CheckSparseCoverage()
    {
        var view=new HorizonView(65536,65536,32768,32,0,1,131072,131072,false);
        var owners=new HorizonOwnership();
        var ready=new Dictionary<HorizonTile,byte[]?>();
        owners.Select(view,ready,[]);
        Require(owners.Steps.Length<=1,"empty horizon reserved the entire distant radius");
        var a=new HorizonTile(65536,65536,32); ready[a]=null;
        owners.Select(view,ready,[],[HorizonOwnership.Region(a)]);
        Require(owners.Steps.Length<=4096 && owners.Covers(ColumnPos.At(a.X,a.Z)),"sparse ownership lost its initial column");
        var b=new HorizonTile(69632,65536,32); ready[b]=null;
        owners.Select(view,ready,[],[HorizonOwnership.Region(b)]);
        Require(owners.Covers(ColumnPos.At(a.X,a.Z)) && owners.Covers(ColumnPos.At(b.X,b.Z)) &&
            !owners.Covers(ColumnPos.At(a.X+32,a.Z)),"coverage growth lost or invented an owner");
        ready.Remove(a);
        owners.Select(view,ready,[],[HorizonOwnership.Region(a)]);
        Require(!owners.Covers(ColumnPos.At(a.X,a.Z)) && owners.Covers(ColumnPos.At(b.X,b.Z)),
            "coverage shrink retained stale owners or lost the remaining tile");
    }

    private static void CheckExteriorAir()
    {
        var models=new VoxelModels([new(true,false,false,false,false,0),
            new(false,false,true,false,false,0x999999),new(false,false,false,false,false,0x4488aa)],[]);
        SurveyVoxels Column(bool tunnel=false,bool glass=false,bool shaft=false)
        {
            var rays=new FarSurface.Run[1024][];
            for(int z=0;z<32;z++) for(int x=0;x<32;x++)
            {
                bool chamber=x>=8 && x<24 && z>=8 && z<24 || tunnel && x<8 && z==16;
                rays[z*32+x]=chamber ? shaft && x==16 && z==16 ? [new(0,8,1)] :
                    [new(0,8,1),new(16,24,glass?2:1)] : [new(0,24,1)];
            }
            return SurveyVoxels.FromProfiles(1,0,rays);
        }
        var solid=Column(); var sealedAir=ExteriorAir.Build(solid,models)!;
        Require(!sealedAir.Visible(12,12,8,16) && sealedAir.Visible(12,12,24,25),
            "sealed cave remained exterior or exterior terrain disappeared");
        foreach(var opened in new[]{Column(tunnel:true),Column(glass:true),Column(shaft:true)})
            Require(ExteriorAir.Build(opened,models)!.Visible(12,12,8,16),
                "cave entrance, transparent roof or vertical shaft was hidden");
        Require(sealedAir.Visible(-1,12,8,16) && sealedAir.Visible(12,12,-1,0) &&
            ExteriorAir.Build(solid.Coarsen(2),models)==null,"unknown/coarse air was treated as sealed");
        using var store=new SurfaceStore(null);
        var page=new SurveyVoxels?[WorldSurvey.Count]; page[0]=solid;
        var checkedMask=new byte[WorldSurvey.Count/8]; WorldSurvey.Mark(checkedMask,0);
        store.Survey.Merge(new SurveyReply { X=0,Z=0,Step=1,Checked=checkedMask,Voxels=SurveyVoxels.Encode(page,1) });
        var view=new HorizonView(512,512,1024,32,0,1,2048,2048,false,projectionScale:2000,cameraHeight:30);
        var original=SurveyMesher.Build(store.Survey,new(0,0,32),2048,2048,models,false,1,1);
        var exterior=SurveyMesher.Build(store.Survey,new(0,0,32),2048,2048,models,false,1,1,view);
        Require(exterior.SurfaceTriangles<original.SurfaceTriangles && exterior.SurfaceTriangles>0,
            "survey mesher did not remove sealed cavity faces");
        Require(Enumerable.Range(0,exterior.Mesh.VerticesCount).All(i=>
            exterior.Mesh.xyz[i*3+1]!=8 && exterior.Mesh.xyz[i*3+1]!=16 ||
            exterior.Mesh.xyz[i*3] is 0 or 32 || exterior.Mesh.xyz[i*3+2] is 0 or 32),
            "survey retained a sealed floor/wall or removed the outside roof");
        Console.WriteLine($"Sealed cave fixture: {original.SurfaceTriangles} -> {exterior.SurfaceTriangles} triangles; open caves retained.");
    }

    private static void CheckSharedModels()
    {
        var mesh=new MeshData(8192,12288,withUv:true,withRgba:true,withFlags:true);
        for(int q=0;q<1024;q++)
        for(int c=0;c<4;c++)
        {
            // Sloped foliage, fractional coordinates, multiple lights/UVs,
            // native section residues and two material passes must survive.
            int owner=((q/128)%4)<<26 | ((q/256)%4)<<29;
            mesh.AddVertexWithFlags(q%32+(c>=2?.875f:.125f),70+q/32+(c>=2?.25f:0),c is 1 or 2 ?.8f:.1f,
                c>=2?.375f:.25f,c is 1 or 2?.625f:.5f,unchecked((int)0x87654321)+(q%3)*256,
                VoxelModels.ModelFlag|owner|((q&1)==0?0:VoxelModels.TransparentFlag)|17);
            if(c==3) mesh.AddQuadIndices(q*4);
        }
        using var packed=GpuGeometry.Pack(new(new(0,0,64),mesh,70,104,2048,new(0,0),70),new VoxelModels([],[]));
        Require(packed.GeometryCount<mesh.VerticesCount*0.8,"repeated models were not shared");
        var source=new Dictionary<(GeometryTexel,GeometryTexel),int>();
        for(int v=0;v<mesh.VerticesCount;v++)
        {
            int flags=mesh.Flags[v],owner=((flags>>26)&3)|((flags>>>29)<<2);
            var key=(new GeometryTexel(BitConverter.SingleToInt32Bits(mesh.xyz[v*3]),BitConverter.SingleToInt32Bits(mesh.xyz[v*3+1]),
                BitConverter.SingleToInt32Bits(mesh.xyz[v*3+2]),owner),new GeometryTexel(BitConverter.SingleToInt32Bits(mesh.Uv[v*2]),
                BitConverter.SingleToInt32Bits(mesh.Uv[v*2+1]),BitConverter.ToInt32(mesh.Rgba,v*4),flags&~unchecked((int)0xec000000)));
            source[key]=source.GetValueOrDefault(key)+1;
        }
        foreach(var cluster in packed.Clusters)
        {
            Require(cluster.FirstRecord<0 && ((~cluster.FirstRecord)&GpuGeometry.TemplateFlag)!=0,"model template flag missing");
            // Exercise relocation into a populated GPU page independently.
            const int relocation=4194304;
            int relocated=GpuGeometry.Relocate(cluster.FirstRecord,relocation);
            int start=((~relocated)&0x3fffffff)-relocation;
            for(int q=0;q<cluster.Count/6;q++)
            {
                int address=start+q*2;
                var instance=packed.Geometry[address];
                var cornerAttributes=packed.Geometry[address+1];
                for(int c=0;c<4;c++)
                {
                    int vertex=address+instance.D+c;
                    int attributes=c switch {0=>cornerAttributes.A,1=>cornerAttributes.B,2=>cornerAttributes.C,_=>cornerAttributes.D};
                    var v=packed.Geometry[vertex];var a=packed.Attributes[address+1+(attributes>>5)-packed.GeometryCount];
                    int Add(int x,int y)=>BitConverter.SingleToInt32Bits(BitConverter.Int32BitsToSingle(x)+BitConverter.Int32BitsToSingle(y));
                    var key=(new GeometryTexel(Add(v.A,instance.A),Add(v.B,instance.B),Add(v.C,instance.C),attributes&31),a);
                    Require(source.TryGetValue(key,out int count) && count>0,"shared model changed geometry, UV, light, wind or ownership");
                    source[key]=count-1;
                }
            }
        }
        Require(source.Values.All(n=>n==0),"shared model lost vertices");
        Console.WriteLine($"Shared model fixture: {mesh.VerticesCount*16} -> {packed.GeometryCount*16} geometry bytes; all vertices exact.");
        // High-entropy shapes must abort sharing and remain renderable.
        // Decode by unique UV, independently of the cluster's spatial ordering.
        for(int v=0;v<mesh.VerticesCount;v++)
        {
            mesh.Uv[v*2]=v/4096f;
            if(v%4==2) mesh.xyz[v*3]+=(v/4)/4096f;
        }
        using var fallback=GpuGeometry.Pack(new(new(0,0,64),mesh,70,104,2048,new(0,0),70),new VoxelModels([],[]));
        var seen=new HashSet<int>();
        foreach(var cluster in fallback.Clusters)
        {
            Require(cluster.FirstRecord<0 && ((~cluster.FirstRecord)&GpuGeometry.TemplateFlag)==0,"unique models retained shared encoding");
            int start=GpuGeometry.ModelStart(cluster.FirstRecord);
            for(int at=start;at<start+cluster.Count/6*4;at++)
            {
                var vertex=fallback.Geometry[at];
                var attribute=fallback.Attributes[at+(vertex.D>>5)-fallback.GeometryCount];
                int v=(int)(BitConverter.Int32BitsToSingle(attribute.A)*4096);
                Require(seen.Add(v) && vertex.A==BitConverter.SingleToInt32Bits(mesh.xyz[v*3]) &&
                    vertex.B==BitConverter.SingleToInt32Bits(mesh.xyz[v*3+1]) && vertex.C==BitConverter.SingleToInt32Bits(mesh.xyz[v*3+2]) &&
                    attribute.B==BitConverter.SingleToInt32Bits(mesh.Uv[v*2+1]) && attribute.C==BitConverter.ToInt32(mesh.Rgba,v*4),
                    "template fallback lost a corner or its attributes");
            }
        }
        Require(seen.Count==mesh.VerticesCount,"template fallback dropped vertices");
    }

    private static void CheckSpatialClusters()
    {
        foreach(int size in new[]{64,128,256,512}) Check(size);
        static void Check(int size)
        {
            var models=new VoxelModels([default,new(false,false,true,false,false,0)],[]);
            const int quads=8*GpuGeometry.ClusterQuads;
            var mesh=new MeshData(4*quads,6*quads,withUv:true,withRgba:true,withFlags:true);
            for (int q=0;q<quads;q++)
            {
                int x=(q%4)*(size/4)+(q/16)%(size/4),z=(q/4%4)*(size/4)+q/(4*size);
                mesh.AddVertex(x,80,z,1,0,-1); mesh.AddVertex(x,80,z+1,1,0,-1);
                mesh.AddVertex(x+1,80,z+1,1,0,-1); mesh.AddVertex(x+1,80,z,1,0,-1);
                mesh.AddQuadIndices(q*4);
            }
            using var data=GpuGeometry.Pack(new(new(0,0,size),mesh,80,80,quads*2,new(0,0),80),models);
            var seen=new HashSet<(int,int)>();
            foreach (var c in data.Clusters)
            {
                Require(c.Count<=256*6 && c.Direction==0 && c.MaxX-c.MinX<=size/4+1 && c.MaxZ-c.MinZ<=size/4+1,
                    "a dense cluster spans more than its local column group");
                for (int i=c.FirstRecord;i<c.FirstRecord+c.Count/6;i++)
                {
                    var r=data.Geometry[i];
                    int x=r.A&4095,z=(r.A>>12)&4095;
                    Require(x>=c.MinX && x+1<=c.MaxX && z>=c.MinZ && z+1<=c.MaxZ && seen.Add((x,z)),
                        "cluster bounds missed or duplicated a packed face");
                }
            }
            Require(seen.Count==quads,"spatial clustering dropped a face");
        }
    }

    private static void CheckEnclosedFoliage()
    {
        using var store=new SurfaceStore(null);
        var tile=new HorizonTile(64,64,32);
        var face=new VoxelModels.Face([new(new(0,0.5f,0),default),new(new(0,0.5f,1),default),
            new(new(1,0.5f,1),default),new(new(1,0.5f,0),default)],VoxelModels.ModelFlag,-1);
        var models=new VoxelModels([new(true,false,false,false,false,0),
            new(false,true,false,true,false,0,Collapse:EnumBlockMaterial.Leaves,HideEnclosedFoliage:true)],new(){[1]=[face]});
        var ids=new int[32768];
        // Two layers reach the unknown column west of the tile. The east side faces known air.
        for (int y=8;y<=9;y++)
        for (int z=4;z<=6;z++)
        for (int x=0;x<=3;x++) ids[(y*32+z)*32+x]=1;
        var column=Flat(SurfaceSource.Saved,0);
        column.Volume=new(2,[VoxelVolume.Section.Pack(ids)]);
        store.Put(ColumnPos.At(tile.X,tile.Z),column);
        foreach (int camera in new[]{80,400})
        {
            var view=new HorizonView(camera,80,512,128,1,0,512,512,false,farModelDistance:64);
            foreach (var mesh in new[]{SurfaceMesher.Build(store,tile,512,512,view,models).Mesh,
                FarMesher.Build(store,tile,512,512,view,models).Mesh})
            {
                bool Has(int x,int y)=>Enumerable.Range(0,mesh.VerticesCount/4).Select(q=>4*q).Any(i=>
                    (mesh.Flags[i]&VoxelModels.ModelFlag)!=0 && mesh.xyz[3*i]==x && mesh.xyz[3*i+1]==y+0.5f && mesh.xyz[3*i+2]==5);
                Require(Has(1,72)==(camera==80) && Has(3,72) && Has(0,72) && Has(1,73),
                    "far canopy lost a known or unknown edge, or retained enclosed foliage");
            }
        }
    }

    private static void CheckDenseNativeModels()
    {
        // More than the old shared 32K-vertex quota, including a second
        // chunk. Keep every slab at its own X/Z, even with uniform occupancy.
        using var db=new SurfaceStore(null);
        var tile=new HorizonTile(0,0,2048);
        var overview=new HorizonView(0,0,16384,128,1,0,64,32,false,altitude:20500);
        var slab=new VoxelModels.Face([new(new(0,0.5f,0),new(0,0)),new(new(0,0.5f,1),new(0,1)),
            new(new(1,0.5f,1),new(1,1)),new(new(1,0.5f,0),new(1,0))],VoxelModels.ModelFlag,-1);
        var models=new VoxelModels([new(true,false,false,false,false,0),new(false,false,true,false,false,0),
            new(false,true,false,false,false,0)],new(){[2]=[slab]});
        var column=Flat(SurfaceSource.Saved,65,1);
        var ids=new int[32768];
        Array.Fill(ids,1,0,1024);
        for (int h=2;h<=20;h+=2) Array.Fill(ids,2,h*1024,1024);
        column.Volume=new(2,[VoxelVolume.Section.Pack(ids)]);
        column.FarVoxels=FarSurface.From(column); column.Volume=null;
        for (int cx=0;cx<2;cx++) db.Put(new(cx,0),column);
        foreach (bool reduced in new[]{false,true})
        {
            var mesh=FarMesher.Build(db,tile,64,32,overview,models,reduced).Mesh;
            var positions=new HashSet<(int,int,int)>();
            for (int i=0;i<mesh.VerticesCount;i+=4)
                if ((mesh.Flags[i]&VoxelModels.ModelFlag)!=0)
                {
                    float y=mesh.xyz[3*i+1];
                    Require(y%2==0.5f && positions.Add(((int)mesh.xyz[3*i],(int)y,(int)mesh.xyz[3*i+2])),
                        "a model was duplicated or lost its half-block height");
                }
            Require(positions.Count==64*32*10,"dense native slabs were dropped or expanded across a footprint");
        }
    }
    private static void CheckMap()
    {
        using var store=new SurfaceStore(null);
        var map=new SurfaceMap(25000,25000);
        var colors=new MapPalette(null,0);
        var style=new MapPalette([0,0x102030,0x506070,0x8090a0],0x112233);
        var page=new MapArea(0,0,1,1);
        int[]? Read()
        {
            Require(map.ProcessNext(store),"visible map page was never queued");
            Require(map.TryTake(out var key,out var pixels) && key==new ColumnPos(0,0),"lost map result");
            return pixels;
        }
        map.SetView(page,colors);
        Require(map.ProcessNext(store) && !map.TryTake(out _,out _),"uncached map terrain fabricated");
        var column=new SurfaceColumn(SurfaceSource.TerrainSnapshot);
        column.Set(0,70,0xff0000,1);
        column.Set(1,70,0x0000ff,-2);
        column.Set(2,70,0x0000ff,-2);
        column.Set(34,70,0xff0000,1);
        column.SetCover(34,73,71,0x00ff00,3);
        store.Put(new(0,0),column,archive:true);
        map.Invalidate(new(0,0));
        var rgba=Read()!;
        Require((uint)rgba[0]==0xff0000ff && (uint)rgba[1]==0xffff0000 && rgba[3]==0 &&
            (rgba[SurfaceMap.Size+2]&0xff00)!=0,"wrong color channels, canopy, or unknown map pixels");
        map.SetView(page,style);
        var parchment=Read()!;
        Require((parchment[0]&0xffffff)==style.Colors![1] && (parchment[1]&0xffffff)==style.WaterEdge &&
            parchment[3]==0,"parchment terrain or shoreline uses the wrong palette");
        store.ForgetTerrain(new(0,0)); map.Invalidate(new(0,0));
        Require(map.ProcessNext(store),"withdrawal was not rasterized");
        map.Invalidate(new(0,0)); // Another edit arrives before the UI consumes the withdrawal.
        Require(Read()==null,"withdrawn terrain stayed on the map");
        store.UseOcean(new(0,0),110,2); map.Invalidate(new(0,0));
        Require(map.ProcessNext(store),"verified ocean was not scheduled");
        map.SetView(new(2,2,3,3),style);
        Require(!map.TryTake(out _,out _),"panning delivered an obsolete map texture");
        map.SetView(default,null);
        Require(!map.ProcessNext(store),"closed map continued rasterizing");
        map.SetView(page,style);
        Require((Read()![0]&0xffffff)==style.Colors[2],"reopened map lost a verified ocean");

        // An older cache may have stored the partial column past a native
        // row. Its coordinates can share an in-memory game key with (0,1).
        store.Put(new(780,0),Flat(SurfaceSource.Saved,76,1));
        store.Put(new(781,0),Flat(SurfaceSource.Saved,139,1));
        map.SetView(new(260,0,261,1),colors);
        Require(map.ProcessNext(store) && map.TryTake(out _,out var edge) && edge!=null &&
            edge[31]!=0 && edge[32]==0,"old out-of-world data leaked onto the edge of the map");
        var boundary=new HorizonTile(24960,0,128);
        var boundedMesh=SurfaceMesher.Build(store,boundary,24992,24992).Mesh;
        Require(boundedMesh.VerticesCount>0 && Enumerable.Range(0,boundedMesh.VerticesCount).All(i=>boundedMesh.xyz[i*3]<=32),
            "old out-of-world data leaked into a detailed terrain mesh");

        var volume=Flat(SurfaceSource.Observed,68,1);
        volume.SetCover(7,74,70,0xabcdef,3);
        volume.Volume=new(2,[new([1],[],0) {Sky=new byte[32768]}]);
        var only=SurfaceColumn.Decode(volume.Source,volume.Encode(),surfaceOnly:true);
        Require(only.Volume==null && only.MatchesSurface(volume) && only.CoverAt(7,0)==volume.CoverAt(7,0),
            "map reads lost the canopy or decoded 3D terrain");
    }

    private static void CheckEarlyWater()
    {
        var rain=Enumerable.Repeat((ushort)109,1024).ToArray();
        var ground=Enumerable.Repeat((ushort)54,1024).ToArray();
        Require(SurfaceCapture.IsDeepSeaLevel(rain,ground,109,110),"deep saved water rejected");
        ground[1023]=108;
        Require(!SurfaceCapture.IsDeepSeaLevel(rain,ground,109,110),"shoal classified as open water");
        ground[1023]=54; rain[1023]=108;
        Require(!SurfaceCapture.IsDeepSeaLevel(rain,ground,109,110),"differing water level ignored");
        const int y=13,id=94,top=y*1024;
        int Solid=0, Above=0, LastFluid=id;
        int At(int i,int layer) => i>=top+1024 ? Above :
            layer==Vintagestory.API.Common.BlockLayersAccess.Solid ? (i==top+1023?Solid:0) : i==top+1023?LastFluid:id;
        Require(SurfaceCapture.UniformWater(y,At)==id,"uniform water was discarded");
        Solid=81;
        Require(SurfaceCapture.UniformWater(y,At)==0,"one rock was turned into ocean");
        Solid=0; LastFluid=0;
        Require(SurfaceCapture.UniformWater(y,At)==0,"dry block was filled");
        LastFluid=id; Above=1;
        Require(SurfaceCapture.UniformWater(y,At)==0,"floating block was hidden");
        using var store=new SurfaceStore(null);
        var p=new ColumnPos(4,7);
        Require(store.UseOcean(p,110,id) && store.Get(p)!.Sample(3,4).Material==-id && !store.HasSurface(p),
            "a water-only record prevented generation");
        Require(store.Put(p,Flat(SurfaceSource.Saved,117),archive:true) && !store.UseOcean(p,110,id) &&
            store.Get(p)!.Sample(3,4).Height==117,"late water replaced a finished shoreline");
        var root=Directory.CreateTempSubdirectory("terravista-water-");
        try
        {
            var path=SurfaceStore.DatabasePath(root.FullName,"water");
            using (var first=new SurfaceStore(path)) first.UseOcean(p,110,id);
            using (var second=new SurfaceStore(path))
            {
                Require(second.Get(p)!.Sample(3,4).Material==-id && !second.HasSurface(p),"offline restart lost verified water");
                Require(second.ForgetOcean(p) && second.Get(p)==null,"withdrawn water survived a fresh survey");
                second.UseOcean(p,110,id);
                second.Put(p,Flat(SurfaceSource.Observed,117));
            }
            using var third=new SurfaceStore(path);
            Require(third.Get(p)!.Sample(3,4).Height==117 && !third.ForgetOcean(p),"archived ocean outlived an observed edit");
        }
        finally { root.Delete(true); }
        var ledge=Flat(SurfaceSource.Saved,110);
        ledge.Set(3*32+2,111,0x478559);
        Require(ledge.SplitSurface(2,2,2,2) && ledge.SplitSurface(0,0,4,4),"height-only handoff flattened a single-block ledge");
    }

    private static void CheckSavedTerrain()
    {
        var p=new ColumnPos(8,12);
        var terrain=Enumerable.Repeat((ushort)113,1024).ToArray();
        var rain=(ushort[])terrain.Clone();
        var column=new SurfaceColumn(SurfaceSource.TerrainSnapshot);
        for (int i=0;i<1024;i++) column.Set(i,114,0x887766,7);
        terrain[1023]=104; rain[1023]=109;
        column.Set(1023,110,0x416e88,-9);
        int cap=-1;
        int Verify() => SurfaceCapture.VerifyTerrain(column,rain,terrain,110,id=>id==9,id=>id==7,i=>i==cap);
        Require(Verify()==1024,"measured rocky coast and water rejected");
        column.Set(1023,105,0x887766,7);
        column.SetCover(1023,108,106,0x667755,8);
        Require(Verify()==1023 && column.HasUnknownTerrain && column.CoverAt(31,31).Height==0 &&
            column.Sample(31,31).Height==0 && column.Sample(30,31).Height==114,"one missing water voxel removed its neighbours or left a floating model");
        column.Set(1023,110,0x416e88,-9);
        terrain[1]=112;
        Require(Verify()==1023,"unverified dry surface accepted");
        terrain[1]=113;
        column.Set(1,114,0x887766,7);
        terrain[2]=rain[2]=109; column.Set(2,109,0x887766,7);
        Require(Verify()==1023,"submerged floor passed without a solid cap");
        cap=2;
        column.Set(2,109,0x887766,7);
        terrain[3]=rain[3]=104; column.Set(3,105,0x887766,7);
        Require(Verify()==1024 && !column.HasUnknownTerrain,"verified shoreline cap and dry depression dropped");

        var root=Directory.CreateTempSubdirectory("terravista-coast-");
        try
        {
            var path=SurfaceStore.DatabasePath(root.FullName,"coast");
            using (var store=new SurfaceStore(path,1))
            {
                store.UseOcean(p,110,9);
                Require(store.Put(p,column,archive:true) && !store.HasSurface(p) && !store.ForgetOcean(p),
                    "verified shore was not retained as an upgradeable snapshot");
            }
            using (var store=new SurfaceStore(path,1))
            {
                Require(store.Get(p)?.Sample(31,31).Material==-9 && store.Get(p)?.Sample(0,0).Material==7,
                    "shoreline changed on offline restart");
                Require(store.ForgetTerrain(p) && store.Get(p)==null,"retracted shoreline was still drawable");
                Require(store.Put(p,column,archive:true),"valid terrain did not return");
                store.Put(p,Flat(SurfaceSource.Observed,116));
                Require(!store.Put(p,column,archive:true) && !store.ForgetTerrain(p) &&
                    store.Get(p)?.Sample(0,0).Height==116,"survey overwrote a visited shore");
            }
        }
        finally { root.Delete(true); }
    }

    private static void CheckSpatialClimate()
    {
        var first=new Vintagestory.API.Datastructures.IntDataMap2D {Size=6,TopLeftPadding=1,BottomRightPadding=1,
            Data=Enumerable.Range(0,36).Select(i=>((i%6)*28<<16)|((i/6)*31<<8)).ToArray()};
        var second=new Vintagestory.API.Datastructures.IntDataMap2D {Size=6,TopLeftPadding=1,BottomRightPadding=1,
            Data=Enumerable.Repeat(0x20dd00,36).ToArray()};
        var origin=new ColumnPos(0,0);
        var bytes=SurfaceClimate.Sample(origin,128,(x,z)=>x==0?first:second)!;
        Array.Resize(ref first.Data,64);
        Require(bytes.SequenceEqual(SurfaceClimate.Sample(origin,128,(x,z)=>x==0?first:second)!),
            "network climate map with spare array capacity was discarded");
        int climate=first.GetColorLerpedCorrectly(1.5f,2.5f);
        int offset=2*(2*8+1);
        Require(bytes.Length==128 && bytes[offset]==((climate>>16)&255) && bytes[offset+1]==((climate>>8)&255) &&
            bytes[8]==32 && bytes[9]==221,"climate lookup crossed a region or interchanged rain and temperature");
        Require(SurfaceClimate.Sample(origin,128,(x,z)=>x==0?first:null)==null,"missing climate became a valid dry region");
        var root=Directory.CreateTempSubdirectory("terravista-climate-");
        try
        {
            string path=SurfaceStore.DatabasePath(root.FullName,"climate");
            using (var store=new SurfaceStore(path)) store.PutClimate(origin,bytes);
            using var restored=new SurfaceStore(path);
            var entry=restored.ReadClimates().Single();
            Require(entry.Pos==origin && entry.Data.SequenceEqual(bytes),"offline climate changed after restarting");
        }
        finally {root.Delete(true);}
    }

    private static void CheckIncompleteColumns()
    {
        var gaps=new IncompleteColumns();
        var center=new ColumnPos(64,64);
        var view=new HorizonView(2064,2064,768,128,0,1,8192,8192,true);
        gaps.SetView(view);
        Require(view.RequestPriority(new(64,69))<view.RequestPriority(center) &&
            view.RequestPriority(new(64,69))<view.RequestPriority(new(64,58)),
            "native interior or distant gaps consumed the first forward generation slots");
        gaps.Register(center,(1UL<<48)|(1UL<<63));
        gaps.Register(center,1UL<<63);
        Require(gaps.TryTake(out var first) && first==new ColumnPos(64,70),"near incomplete column was starved");
        gaps.Complete(first);
        Require(gaps.TryTake(out var far) && far==new ColumnPos(71,71) && !gaps.TryTake(out _),"incomplete mask lost or duplicated a column");
        gaps.Retry(far);
        var away=new HorizonView(5136,5136,768,128,0,1,8192,8192,true);
        gaps.SetView(away);
        Require(!gaps.TryTake(out _),"requested a gap outside the new view");
        gaps.SetView(view);
        Require(gaps.TryTake(out var back) && back==far && !gaps.Contains(first),"return trip lost a gap or revived a completed column");
    }

    private static void CheckCameraStreaming()
    {
        const int center=4112,radius=1024;
        HorizonView Look(int direction,double pitch=0,int height=0,int limit=2048,int preload=512,HorizonView? previous=null) =>
            new(center,center,radius,128,direction,0,8192,8192,true,limit,pitch:pitch,heightAboveGround:height,
                preloadBlocks:preload,previous:previous);
        var east=Look(1);
        var west=Look(-1,previous:east);
        var downEast=Look(1,-Math.PI/4,640);
        var overhead=Look(1,-Math.PI/2,2000);
        var centerCol=ColumnPos.At(center,center);
        var forward=ColumnPos.At(center+640,center);
        var back=ColumnPos.At(center-640,center);
        var ahead=ColumnPos.At(center+1280,center);
        var edge=ColumnPos.At(center-1024,center+128);
        var visibleTile=new HorizonTile(center+256,center-128,256);
        var outsideTile=new HorizonTile(center,center+256,256);
        var noPreload=Look(1,preload:0);
        Require(noPreload.CanRequest(edge) && !noPreload.IsAhead(edge) &&
            noPreload.Patches.Contains(new(edge.X & -8,edge.Z & -8)),
            "a visible part of a boundary column was treated as optional preload");
        Require(east.Selected==west.Selected && east.RequestPriority(forward)<east.RequestPriority(back) &&
            west.RequestPriority(back)<west.RequestPriority(forward),"turning must reorder work without rebuilding resident coverage");
        Require(east.TilePriority(visibleTile)<east.TilePriority(outsideTile) &&
            west.TilePriority(visibleTile)>west.TilePriority(outsideTile),
            "view-facing tile work did not reprioritize with the screen footprint when turning");
        // The last cached column to refine on the flight route was (388,418).
        // Widen the lens at the same position and pitch; the side tile enters
        // the viewport while this nearer tile behind the camera remains out.
        HorizonView Flight(int focal) => new(12816,13136,2048,128,0,1,25600,25600,false,
            pitch:-12*Math.PI/32,heightAboveGround:224,projectionScale:focal,viewportWidth:1920,viewportHeight:1080);
        var narrowFlight=Flight(2436);
        var wideFlight=Flight(495);
        var wing=new HorizonTile(388*32,418*32,64);
        var behind=new HorizonTile(400*32,400*32,64);
        Require(!narrowFlight.SamePriorityOrder(wideFlight) &&
            narrowFlight.TilePriority(wing)>narrowFlight.TilePriority(behind) &&
            wideFlight.TilePriority(wing)<wideFlight.TilePriority(behind),
            "widening the flight viewport left newly visible cached terrain behind offscreen jobs");
        Require(downEast.RequestPriority(forward)<downEast.RequestPriority(centerCol) &&
            overhead.RequestPriority(centerCol)<overhead.RequestPriority(forward) &&
            Math.Abs(overhead.RequestPriority(forward)-overhead.RequestPriority(back))<0.001,"high-altitude gaze and nadir");
        Require(east.CanRequest(ahead) && !west.CanRequest(ahead) && !Look(1,limit:1100).CanRequest(ahead) &&
            !Look(1,preload:0).CanRequest(ahead) && east.StepAt(ahead.X*32,ahead.Z*32,0)==0,"ahead data must be cached outside the drawn radius within the server limit");
        var gaps=new IncompleteColumns();
        var patch=new ColumnPos(ahead.X & -8,ahead.Z & -8);
        gaps.SetView(west);
        gaps.Register(patch,ulong.MaxValue);
        Require(!gaps.TryTake(out _,true),"preload behind the camera");
        gaps.SetView(east);
        var seen=new HashSet<ColumnPos>();
        while (gaps.TryTake(out var p,true))
        {
            Require(east.CanRequest(p) && east.IsAhead(p) && seen.Add(p),"invalid or duplicate preload column");
            gaps.Complete(p);
        }
        Require(seen.Contains(ahead) && seen.Count>32,"a fully absent patch never reached the generation queue");
        Require(HorizonOwnership.InsideNativeFarPlane(32,32,32,512) &&
            !HorizonOwnership.InsideNativeFarPlane(32,1024,32,512),"native sections below the far plane blanked the horizon");
        Require(!HorizonOwnership.CanReplace(null,null,[1],null,false) &&
            !HorizonOwnership.CanReplace(null,[5],[0],[5],false) &&
            HorizonOwnership.CanReplace(null,[5],[0],[-6],false) &&
            HorizonOwnership.CanReplace(null,[5],null,[6],false),"unready remesh, withdrawn survey, or confirmed air was misclassified");
        Require(!HorizonOwnership.CanReplace([2],[7],[2],[7],false),
            "a zero-face partial rebuild was allowed to replace a visible tile before its mesh was ready");
        Require(!HorizonOwnership.CanReplace(null,[4,4],[2,0],[5,4],true) &&
            !HorizonOwnership.CanReplace(null,null,[2,1],null,true) &&
            HorizonOwnership.CanReplace(null,[4,4],[2,0],[5,-5],true) &&
            HorizonOwnership.CanReplace([1,0],null,[2,1],null,true),
            "a partially rebuilt tile erased an unchanged sibling or blocked newly available coverage");
    }

    private static void CheckHandoffOwnership()
    {
        var view=new HorizonView(2048,2048,1536,128,0,1,4096,4096,false);
        var target=view.Tiles.First(t=>t.Size==64);
        var a=new HorizonTile(target.X,target.Z,32);
        var b=new HorizonTile(target.X+32,target.Z,32);
        var ready=new Dictionary<HorizonTile,byte[]?> { [a]=null,[b]=null,[target.Parent]=null };
        var owners=new HorizonOwnership();
        int Step(int x,int z)=>owners.Steps[((target.Z-owners.Z)/32+z)*owners.Width+(target.X-owners.X)/32+x];
        var revisions=new Dictionary<HorizonTile,int[]>();
        owners.Select(view,ready,revisions);
        Require(Step(0,0)==1 && Step(1,0)==1 && Step(1,1)==4,"old children disappeared while coarsening");
        ready[target]=[2,0,0,2];
        owners.Select(view,ready,revisions);
        Require(Step(0,0)==2 && Step(1,0)==1 && Step(0,1)==4 && Step(1,1)==2 &&
            !owners.Owners.Contains(a) && owners.Owners.Contains(b),"partial LOD swallowed a valid child or parent");
        ready[target]=null;
        owners.Select(view,ready,revisions);
        Require(Step(0,0)==2 && Step(1,0)==2 && Step(0,1)==2 && Step(1,1)==2 &&
            !owners.Owners.Contains(b),"completed LOD did not retire old geometry");
        revisions[b]=[7];
        owners.Select(view,ready,revisions);
        Require(Step(1,0)==1 && Step(0,0)==2,"coarse snapshot rolled back a more recent shoreline edit");
        revisions[target]=[0,7,0,0];
        owners.Select(view,ready,revisions);
        Require(Step(1,0)==2 && !owners.Owners.Contains(b),"matching revisions failed to return to requested LOD");
        ready[target]=[2,0,2,2];
        revisions[target]=[0,-8,0,0];
        owners.Select(view,ready,revisions);
        Require(Step(1,0)==0,"stale meshes restored a withdrawn water surface");
        revisions[b]=[9];
        owners.Select(view,ready,revisions);
        Require(Step(1,0)==1,"newer confirmed land failed to replace a withdrawn surface");
        revisions.Clear();
        ready[target]=null;
        owners.Select(view,ready,revisions);
        Require(Step(1,0)==2,"retired revision masked the next unmodified terrain");
        ready[target]=[1,2,2,2];
        owners.Select(view,ready,revisions);
        Require(Step(0,0)==1 && Step(1,0)==2,"an unresolved model punched through an available complete child");
        revisions[target]=[1,0,0,0];
        owners.Select(view,ready,revisions,[HorizonOwnership.Region(target)]);
        Require(Step(0,0)==2,"an old child overrode a more recent partial edit");
        var partialSteps=owners.Steps.ToArray();
        int partialCount=owners.OwnedColumns;
        owners.Select(view,ready,revisions);
        Require(owners.Steps.SequenceEqual(partialSteps) && owners.OwnedColumns==partialCount,
            "regional ownership update disagrees with a full selection");
        var fullWorld=new HorizonView(2048,2048,8192,128,0,1,4096,4096,false);
        var moved=new HorizonView(2080,2048,8192,128,0,1,4096,4096,false);
        ready=fullWorld.Tiles.ToDictionary(t=>t,t=>(byte[]?)null);
        foreach (var tile in moved.Tiles) ready.TryAdd(tile,null);
        owners.Select(fullWorld,ready,[]);
        var changed=owners.Select(moved,ready,[],[]);
        var reference=new HorizonOwnership();
        reference.Select(moved,ready,[]);
        Require(changed is {Count:>0} && owners.Steps.SequenceEqual(reference.Steps) &&
            owners.Owners.SetEquals(reference.Owners) && owners.OwnedColumns==reference.OwnedColumns,
            "crossing a chunk boundary lost coverage or retained an old owner");
    }

    private static void CheckSkylight()
    {
        var source=Flat(SurfaceSource.Saved,73);
        byte[] sky=Enumerable.Range(0,32768).Select(i=>(byte)(i>>10)).ToArray();
        source.Volume=new(2,[new([1],[],0) { Sky=sky },new([0],[],0)]);
        var cached=SurfaceColumn.Decode(source.Source,source.Encode());
        var geometry=SurfaceColumn.Decode(source.Source,source.Encode(false));
        Require(source.SameAs(cached) && cached.Volume!.SkyAt(3,78,4)==14 && cached.Volume.SkyAt(3,97,4)==-1 &&
            geometry.Volume is {HasSky:false},"skylight was lost or attached to the wrong section");
        using var stream=new MemoryStream(source.Volume.EncodeSky()!);
        using var zip=new System.IO.Compression.BrotliStream(stream,System.IO.Compression.CompressionMode.Decompress);
        geometry.Volume!.ReadSky(zip);
        Require(geometry.SameAs(source),"wire skylight differs from persisted sunlight");
        var old=SurfaceColumn.Decode(SurfaceSource.Observed,source.Encode(false));
        Require(SurfaceColumn.AddMatchingVolume(old,source).Volume!.HasSky,"an older observed volume could not acquire its missing sunlight");
    }

    private static void CheckShoreline()
    {
        using var store=new SurfaceStore(null);
        var col=Flat(SurfaceSource.Saved,111);
        for (int i=0;i<1024;i++) col.Set(i,111,0x446688,-85);
        col.Set(3*32+7,113,0xbba988,28);
        col.Set(4*32+7,109,0x446688,-85);
        col.Set(6*32+7,0,0,0);
        col.SetCover(19*32+11,120,118,0x4d7810,97);
        col.SetCover(19*32+11,118,111,0x796039,98,CoverLayer.Wood);
        store.Put(new(0,0),col);
        foreach (int size in new[]{32,64,256,1024,2048})
        {
            var tile=SurfaceMesher.Build(store,new(0,0,size),4096,4096);
            var mesh=tile.Mesh;
            var area=new Dictionary<(int,int),float>();
            var vegetation=new Dictionary<int,float>();
            for (int i=0;i<mesh.VerticesCount;i+=4)
            {
                if (mesh.Uv[2*i+1]!=0) continue;
                var ids=Enumerable.Range(i,4);
                float left=ids.Min(k=>mesh.xyz[3*k]),right=ids.Max(k=>mesh.xyz[3*k]);
                float front=ids.Min(k=>mesh.xyz[3*k+2]),back=ids.Max(k=>mesh.xyz[3*k+2]);
                Require(left>=0 && right<=32 && front>=0 && back<=32,"quad spilled into an unknown column");
                var key=((int)mesh.Uv[2*i],(int)mesh.xyz[3*i+1]);
                if (key.Item1 is 97 or 98)
                {
                    Require(left==11 && right==12 && front==19 && back==20,"distant vegetation expanded into the water");
                    vegetation[key.Item1]=vegetation.GetValueOrDefault(key.Item1)+(right-left)*(back-front);
                    continue;
                }
                area[key]=area.GetValueOrDefault(key)+(right-left)*(back-front);
            }
            Require(area.GetValueOrDefault((85,111))==1021 && area.GetValueOrDefault((85,109))==1 &&
                area.GetValueOrDefault((28,113))==1 && area.Values.Sum()==1023,"water level or shore footprint changed with LOD "+size);
            Require(vegetation.GetValueOrDefault(97)==1 && vegetation.GetValueOrDefault(98)==1,"single-block canopy or stem disappeared");
            if (size>32) Require(tile.ColumnCoverage![0]==2 && tile.ColumnCoverage.Skip(1).All(b=>b==0),"mask spilled into unknown column");
            AxisFaces(tile);
        }
    }

    private static void AxisFaces(TileGeometry geometry)
    {
        var m=geometry.Mesh;
        for (int v=0; v<m.VerticesCount; v+=4)
            Require(Enumerable.Range(0,3).Any(axis=>Enumerable.Range(v,4).All(i=>m.xyz[i*3+axis]==m.xyz[v*3+axis])),
                "voxel face became a diagonal ramp");
        Require(m.IndicesCount==m.VerticesCount/4*6,"incomplete voxel quad");
    }

    private static void CheckVolumes(SurfaceStore db)
    {
        const int origin=704;
        var ids=new int[32768];
        int At(int x,int y,int z)=>(y*32+z)*32+x;
        for (int z=3;z<11;z++)
        for (int x=4;x<12;x++)
        {
            ids[At(x,2,z)]=1;
            ids[At(x,8,z)]=1;
            if (x==4) for (int y=3;y<8;y++) ids[At(x,y,z)]=1;
        }
        ids[At(16,9,16)]=2;
        var col=Flat(SurfaceSource.Observed,73);
        col.Volume=new(2,[VoxelVolume.Section.Pack(ids)]);
        var decoded=SurfaceColumn.Decode(SurfaceSource.Observed,col.Encode());
        Require(decoded.SameAs(col) && decoded.Volume!.Get(8,69,8)==0 && decoded.Volume.Get(4,69,8)==1,
            "cave air or interior wall lost in voxel cache");
        db.Put(ColumnPos.At(origin,origin),decoded);
        VoxelModels.ModelVertex V(float x,float z)=>new(new(x,0.5f,z),new(x,z));
        var shape=new VoxelModels.Face([V(0,0),V(0,1),V(1,1),V(1,0)],
            VoxelModels.ModelFlag | VoxelModels.PackNormal(System.Numerics.Vector3.UnitY),-1);
        var models=new VoxelModels([new(true,false,false,false,false,0),new(false,false,true,false,false,0xa08060),
            new(false,true,false,false,false,0x888888)],new(){[2]=[shape]});
        var exact=SurfaceMesher.Build(db,new(origin,origin,32),1024,1024,null,models);
        Require(exact.Complete && exact.Volumetric,"volumetric mesh was not selected");
        var mesh=exact.Mesh;
        bool floor=false,ceiling=false,wall=false,slab=false;
        for (int i=0;i<mesh.VerticesCount;i+=4)
        {
            float x=mesh.xyz[i*3],y=mesh.xyz[i*3+1],z=mesh.xyz[i*3+2];
            if (mesh.Flags[i]!=0)
            {
                slab|=Math.Abs(y-73.5)<0.0001 && x==16 && z==16 &&
                    mesh.Uv.AsSpan(2*i,8).SequenceEqual(new float[]{0,0,0,1,1,1,1,0});
                continue;
            }
            floor|=y==67 && mesh.Uv[i*2+1]==0;
            ceiling|=y==72 && mesh.Uv[i*2+1]==5;
            wall|=x==5 && y==70 && mesh.Uv[i*2+1]==2;
        }
        Require(floor && ceiling && wall && slab,"model height, overhang, cave floor or interior wall was flattened");
        var detailedShape=shape with { Detail=true,Flags=shape.Flags|VoxelModels.DetailFlag };
        var detailModels=new VoxelModels([models.Info(0),models.Info(1),models.Info(2)],new(){[2]=[shape,detailedShape]});
        foreach (int cameraX in new[]{origin+16,origin+192})
        {
            var detailView=new HorizonView(cameraX,origin+16,256,128,0,1,1024,1024,false,fineModelDistance:48);
            var foliage=SurfaceMesher.Build(db,new(origin,origin,32),1024,1024,detailView,detailModels).Mesh;
            int fine=0,body=0;
            for (int v=0;v<foliage.VerticesCount;v+=4)
            {
                if ((foliage.Flags[v]&VoxelModels.ModelFlag)==0) continue;
                if ((foliage.Flags[v]&VoxelModels.DetailFlag)!=0) fine++; else body++;
            }
            Require(body==1 && fine==(cameraX==origin+16?1:0),"native LOD0 range removed the model body or retained a distant detail layer");
        }
        var sparse=SurfaceMesher.Build(db,new(0,0,32),1024,1024);
        Require(!sparse.Complete,"unknown tile marked complete");
        var older=Flat(SurfaceSource.Observed,82);
        var saved=Flat(SurfaceSource.Saved,40);
        saved.Volume=col.Volume;
        Require(SurfaceColumn.Prefer(older,saved).Volume==null &&
            SurfaceColumn.Prefer(saved,older).Volume==null,"conflicting volume attached to newer top heights");
        var matching=Flat(SurfaceSource.Saved,82);
        matching.Volume=col.Volume;
        Require(SurfaceColumn.Prefer(older,matching).Volume==col.Volume,"matching saved volume failed to upgrade a surface");
        matching.Set(0,82,0x446688,-49);
        Require(SurfaceColumn.Prefer(older,matching).Volume==null,"same-height water and land share a volume");
        var crownA=Flat(SurfaceSource.Observed,82);
        var crownB=Flat(SurfaceSource.Saved,82);
        crownA.SetCover(0,89,87,0x557733,41); crownB.SetCover(0,88,87,0x557733,41);
        crownB.Volume=col.Volume;
        Require(SurfaceColumn.Prefer(crownA,crownB).Volume==null,"volume with another canopy shape accepted");
        var edited=Flat(SurfaceSource.Observed,81);
        db.Put(new(99,99),edited);
        Require(!db.Put(new(99,99),saved,archive:true) && db.Get(new(99,99))!.Sample(0,0).Height==81,
            "late archive replaced an observed edit");
        db.Put(new(98,99),matching);
        Require(!db.Put(new(98,99),saved,archive:true),"late archive replaced a newer live server column");

        var archivePos=new ColumnPos(91,94);
        var observed=Flat(SurfaceSource.Observed,73);
        var archive=Flat(SurfaceSource.Saved,73);
        archive.Volume=col.Volume;
        db.Put(archivePos,observed);
        Require(db.Put(archivePos,archive,archive:true) && db.Get(archivePos) is {Volume:not null,Source:SurfaceSource.Observed},
            "matching detailed save reply did not upgrade observed data");

        foreach (int span in new[]{64,128})
        {
            int aligned=origin & -span;
            var coarse=SurfaceMesher.Build(db,new(aligned,aligned,span),1024,1024,null,models);
            Require(!coarse.Complete && coarse.ColumnCoverage!.Count(c=>c==2)==1 && coarse.Volumetric && Enumerable.Range(0,coarse.Mesh.VerticesCount).Any(i=>
                (coarse.Mesh.Flags[i]&VoxelModels.ModelFlag)!=0 && coarse.Mesh.xyz[3*i+1]==73.5f &&
                coarse.Mesh.xyz[3*i]==origin-aligned+16),"coarse voxel mip enlarged or lost a slab");
        }
        var unresolved=new VoxelModels([new(true,false,false,false,false,0),new(false,false,true,false,false,0xa08060),
            new(false,true,false,false,false,0x888888)],[]);
        var heightOnly=Flat(SurfaceSource.Saved,73);
        heightOnly.SetCover(16*32+16,79,78,0x557733,2);
        heightOnly.SetCover(16*32+16,75,74,0x557733,2,CoverLayer.Foliage);
        var layered=SurfaceColumn.Decode(SurfaceSource.Saved,heightOnly.Encode());
        Require(layered.SameAs(heightOnly) && layered.CoverAt(16,16,CoverLayer.Foliage).Base==74 &&
            layered.CoverAt(16,16).Base==78,"a crown gap was filled during compression");
        db.Put(new(28,28),heightOnly);
        var recordedCrown=SurfaceMesher.Build(db,new(896,896,32),1024,1024,null,models).Mesh;
        Require(Enumerable.Range(0,recordedCrown.VerticesCount).Count(i=>(recordedCrown.Flags[i]&VoxelModels.ModelFlag)!=0 &&
            recordedCrown.xyz[3*i+1]==78.5f)==4,"height-only canopy used a full cube instead of its recorded model");
        var broad=SurfaceMesher.Build(db,new(768,768,256),1024,1024,null,models).Mesh;
        Require(Enumerable.Range(0,broad.VerticesCount).Count(i=>(broad.Flags[i]&VoxelModels.ModelFlag)!=0 &&
            broad.xyz[3*i+1]==74.5f)==4,"the 8-block LOD swallowed an isolated lower foliage model");
        var waiting=SurfaceMesher.Build(db,new(origin,origin,32),1024,1024,null,unresolved).Mesh;
        Require(!Enumerable.Range(0,waiting.VerticesCount).Any(i=>Math.Abs(waiting.Uv[2*i])==2),
            "pending slab rendered as a solid cube");
        Require(ReferenceEquals(SurfaceColumn.Prefer(col,new(SurfaceSource.Preview){Volume=col.Volume}),col),
            "preview replaced an observed volume");
    }

    private static void CheckVolumeBorders()
    {
        var view=new HorizonView(1024,1024,900,128,1,0,2048,2048,false);
        var models=new VoxelModels([new(true,false,false,false,false,0),new(false,false,true,false,false,0x999999)],[]);
        foreach (int step in new[]{2,4})
        {
            var tile=view.Tiles.First(t=>t.Step==step && view.BorderStep(t,0,0)==step/2);
            using var db=new SurfaceStore(null);
            var uniform=Flat(SurfaceSource.Saved,96);
            uniform.Volume=new(2,[new VoxelVolume.Section([1],[],0)]);
            for (int z=0;z<tile.Size/32;z++)
            for (int x=0;x<tile.Size/32;x++)
                db.Put(new((tile.X>>5)+x,(tile.Z>>5)+z),uniform);
            var ids=new int[32768];
            int half=step/2;
            for (int y=8;y<8+half;y++)
            for (int z=8;z<8+half;z++)
            for (int x=32-half;x<32;x++) ids[(y*32+z)*32+x]=1;
            var partial=Flat(SurfaceSource.Saved,96);
            partial.Volume=new(2,[VoxelVolume.Section.Pack(ids)]);
            db.Put(new((tile.X>>5)-1,tile.Z>>5),partial);
            var geometry=SurfaceMesher.Build(db,tile,2048,2048,view,models);
            Require(geometry.Volumetric && geometry.Complete,"coarse tile lost its volume");
            var mesh=geometry.Mesh;
            float area=0;
            for (int i=0;i<mesh.VerticesCount;i+=4)
            {
                if (mesh.xyz[i*3]!=0 || mesh.Uv[2*i+1]!=1) continue;
                var corners=Enumerable.Range(i,4);
                float y0=corners.Min(k=>mesh.xyz[k*3+1]), y1=corners.Max(k=>mesh.xyz[k*3+1]);
                float z0=corners.Min(k=>mesh.xyz[k*3+2]), z1=corners.Max(k=>mesh.xyz[k*3+2]);
                // A greedy rectangle may extend past the measurement window.
                area+=Math.Max(0,Math.Min(y1,72+step)-Math.Max(y0,72))*
                    Math.Max(0,Math.Min(z1,8+step)-Math.Max(z0,8));
            }
            Require(area==step*step-half*half,$"LOD {step} seam covered a hole or emitted duplicate wall area {area}");
        }
        using (var edge=new SurfaceStore(null))
        {
            var solid=Flat(SurfaceSource.Saved,96);
            solid.Volume=new(2,[new VoxelVolume.Section([1],[],0)]);
            edge.Put(new(3,3),solid);
            var lone=SurfaceMesher.Build(edge,new(96,96,32),2048,2048,null,models).Mesh;
            Require(Enumerable.Range(0,lone.VerticesCount).Any(i=>lone.Uv[i*2+1]==2) &&
                Enumerable.Range(0,lone.VerticesCount).All(i=>lone.xyz[3*i+1]>=64),
                "unknown neighbour hid measured block sides or extended them below the capture");
            edge.Put(new(4,3),Flat(SurfaceSource.Saved,0));
            var airEdge=SurfaceMesher.Build(edge,new(96,96,32),2048,2048,null,models).Mesh;
            Require(Enumerable.Range(0,airEdge.VerticesCount).Any(i=>airEdge.Uv[i*2+1]==2),
                "real exposed vertical wall hidden after neighbouring air arrived");
        }
        using var sparse=new SurfaceStore(null);
        sparse.Put(new(0,0),Flat(SurfaceSource.Saved,80));
        var parent=SurfaceMesher.Build(sparse,new(0,0,64),2048,2048);
        Require(!parent.Complete && parent.ColumnCoverage is [2,0,0,0],"partial tile claimed unsampled columns");
        using var cave=new SurfaceStore(null);
        var caveIds=new int[32768];
        for (int z=0;z<32;z++) for (int x=0;x<32;x++)
        {
            caveIds[z*32+x]=1;
            caveIds[(31*32+z)*32+x]=1;
        }
        var overhang=Flat(SurfaceSource.Saved,96);
        overhang.Volume=new(2,[VoxelVolume.Section.Pack(caveIds)]);
        cave.Put(new(3,3),overhang);
        cave.Put(new(4,3),Flat(SurfaceSource.Saved,96,1));
        var wall=SurfaceMesher.Build(cave,new(128,96,32),2048,2048,null,models).Mesh;
        float wallArea=0;
        for (int i=0;i<wall.VerticesCount;i+=4)
            if (wall.Uv[2*i+1]==1 && wall.xyz[3*i]==0)
                wallArea+=Math.Abs((wall.xyz[3*(i+2)+1]-wall.xyz[3*i+1])*(wall.xyz[3*(i+2)+2]-wall.xyz[3*i+2]));
        Require(wallArea==30*32,"a solid heightfield did not close the exposed cave boundary exactly once");
    }
}
