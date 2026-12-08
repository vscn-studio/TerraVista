using TerraVista;
using Vintagestory.API.Client;

internal static class BoundaryChecks
{
    private static void Check(bool condition,string message)
    { if (!condition) throw new Exception(message); }

    public static void Run()
    {
        CheckMeasuredEdges();
        CheckPendingModelMeshes();
        CheckPendingOwnership();
        CheckWithdrawalFidelity();
        CheckModelFallbackFidelity();
        CheckExteriorScratch();
        AttributePoolChecks.Run();
        Console.WriteLine("Measured streaming boundaries and explicit withdrawal ownership passed.");
    }

    private static void CheckMeasuredEdges()
    {
        var models=new VoxelModels([new(true,false,false,false,false,0),new(false,false,true,false,false,0x999999)],[]);
        Check(!models.CullsFace(-1,1,2,true),"unknown neighbour was treated as confirmed opaque");
        using var store=new SurfaceStore(null,voxelPriorities:models.VoxelPriorities);
        var pos=new ColumnPos(3,3); var tile=new HorizonTile(96,96,32);
        var col=new SurfaceColumn(SurfaceSource.Observed);
        var ids=new int[32768];
        // One measured edge block well above the capture floor. Its east face
        // must survive until an actual opaque neighbour arrives.
        ids[(8*32+16)*32+31]=1;
        col.Volume=new(2,[VoxelVolume.Section.Pack(ids)]);
        col.Set(16*32+31,73,0x999999,1);
        store.Put(pos,col);
        double EastArea(MeshData mesh)
        {
            double area=0;
            for (int v=0;v<mesh.VerticesCount;v+=4)
            {
                if (mesh.Uv[v*2+1]!=2 || mesh.xyz[v*3]!=32) continue;
                var vertices=Enumerable.Range(v,4).ToArray();
                area+=(vertices.Max(i=>mesh.xyz[i*3+1])-vertices.Min(i=>mesh.xyz[i*3+1]))*
                    (vertices.Max(i=>mesh.xyz[i*3+2])-vertices.Min(i=>mesh.xyz[i*3+2]));
                Check(vertices.Min(i=>mesh.xyz[i*3+1])>=64,"edge wall extended below measured capture");
            }
            return area;
        }
        var view=new HorizonView(112,112,1024,128,1,0,2048,2048,false,projectionScale:768,cameraHeight:80);
        void Expect(double area,string state)
        {
            Check(EastArea(SurfaceMesher.Build(store,tile,2048,2048,null,models).Mesh)==area,$"voxel edge {state}");
            Check(EastArea(FarMesher.Build(store,tile,2048,2048,view,models).Mesh)==area,$"far edge {state}");
            Check(EastArea(SurveyMesher.Build(store.Survey,tile,2048,2048,models,false,2,1,view).Mesh)==area,$"survey edge {state}");
        }
        Expect(1,"disappeared against unknown neighbour");
        var adjacent=new SurfaceColumn(SurfaceSource.Observed);
        var adjacentIds=new int[32768]; adjacentIds[(8*32+16)*32]=1;
        adjacent.Volume=new(2,[VoxelVolume.Section.Pack(adjacentIds)]);
        adjacent.Set(16*32,73,0x999999,1);
        store.Put(new(4,3),adjacent);
        Expect(0,"remained inside confirmed opaque neighbour");
        var air=new SurfaceColumn(SurfaceSource.Observed) {Volume=new(2,[new VoxelVolume.Section([0],[],0)])};
        store.Put(new(4,3),air);
        Expect(1,"stayed hidden after neighbouring air arrived");

        // A sampled, coarse profile still must not invent a bedrock curtain.
        using var coarse=new SurfaceStore(null,voxelPriorities:models.VoxelPriorities);
        var columns=new SurveyVoxels?[WorldSurvey.Count];
        columns[WorldSurvey.Index(pos)]=SurveyVoxels.FromProfiles(16,64,
            Enumerable.Range(0,4).Select(_=>new[]{new FarSurface.Run(64,73,1)}).ToArray());
        var marked=new byte[WorldSurvey.Count/8]; WorldSurvey.Mark(marked,WorldSurvey.Index(pos));
        coarse.Survey.Merge(new SurveyReply {X=0,Z=0,Step=16,Checked=marked,Voxels=SurveyVoxels.Encode(columns,16)});
        Check(EastArea(SurveyMesher.Build(coarse.Survey,tile,2048,2048,models,false,32,16).Mesh)==0,
            "coarse unknown footprint generated a deep side curtain");
    }

    private static void CheckPendingOwnership()
    {
        var view=new HorizonView(2048,2048,1536,128,0,1,4096,4096,false);
        var parent=view.Tiles.First(t=>t.Size==64);
        var child=new HorizonTile(parent.X,parent.Z,32);
        var pos=ColumnPos.At(child.X,child.Z);
        var ready=new Dictionary<HorizonTile,byte[]?> {[child]=null,[parent]=[0,0,0,0]};
        var versions=new Dictionary<HorizonTile,int[]> {[child]=[3],[parent]=[4,0,0,0]};
        var owner=new HorizonOwnership();
        owner.Select(view,ready,versions);
        Check(owner.Covers(pos) && owner.Owners.Contains(child),"pending newer model erased drawable child");
        Check(!HorizonOwnership.CanReplace([2],[3],[0],[4],false),"pending remesh replaced ready GPU tile");
        Check(!HorizonOwnership.CanHandOff(child,null,[3],ready[parent]!,versions[parent]),"pending parent retired child");
        versions[parent]=[-4,0,0,0];
        owner.Select(view,ready,versions);
        Check(!owner.Covers(pos),"explicit source withdrawal failed to hide stale geometry");
        Check(HorizonOwnership.CanReplace([2],[3],[0],[-4],false),"explicit withdrawal could not retire old tile");
        Check(!HorizonOwnership.CanReplace([0],[-4],[2],[3],true),"stale data resurrected withdrawn geometry");
        versions[child]=[5]; owner.Select(view,ready,versions);
        Check(owner.Covers(pos),"fresh observed land did not supersede withdrawal");

        using var store=new SurfaceStore(null);
        var t=new HorizonTile(0,0,32); var p=new ColumnPos(0,0);
        store.UseOcean(p,72,1);
        Check(store.SnapshotRevisions(t)![0]>0,"new source marked as withdrawn");
        store.ForgetOcean(p);
        Check(store.SnapshotRevisions(t)![0]<0,"source removal lacked explicit withdrawal");
        var occupied=new SurfaceColumn(SurfaceSource.Observed);
        occupied.Set(0,74,0x999999,1); store.Put(p,occupied);
        Check(store.SnapshotRevisions(t)![0]>0,"fresh source retained a stale withdrawal");
    }

    private static void CheckPendingModelMeshes()
    {
        var infos=new VoxelModels.BlockInfo[]{new(true,false,false,false,false,0),new(false,true,false,false,false,0x999999),
            new(false,false,true,false,false,0x999999)};
        var pending=new VoxelModels(infos,[]);
        using var store=new SurfaceStore(null,voxelPriorities:pending.VoxelPriorities);
        var tile=new HorizonTile(96,96,32);
        var col=new SurfaceColumn(SurfaceSource.Observed);
        var ids=new int[32768]; ids[(8*32+16)*32+16]=1;
        col.Volume=new(2,[VoxelVolume.Section.Pack(ids)]);
        col.Set(16*32+16,73,0x999999,1);
        store.Put(new(3,3),col);
        var view=new HorizonView(112,112,1024,128,1,0,2048,2048,false,projectionScale:768,cameraHeight:80);
        TileGeometry[] Build(VoxelModels models)=>[
            SurfaceMesher.Build(store,tile,2048,2048,null,models),
            FarMesher.Build(store,tile,2048,2048,view,models),
            SurveyMesher.Build(store.Survey,tile,2048,2048,models,false,2,1,view)];
        foreach (var mesh in Build(pending))
            Check(mesh.SurfaceTriangles==0 && mesh.ColumnCoverage is [0],
                "model-only column claimed ownership before its model was baked");
        VoxelModels.ModelVertex Vertex(float x,float z)=>new(new(x,.5f,z),new(x,z));
        var baked=new VoxelModels(infos,new(){[1]=[new([Vertex(0,0),Vertex(0,1),Vertex(1,1),Vertex(1,0)],VoxelModels.ModelFlag,-1)]});
        foreach (var mesh in Build(baked))
            Check(mesh.SurfaceTriangles>0 && (mesh.ColumnCoverage?[0]??2)>0,
                "completed model did not restore drawable ownership");
        Check(Build(baked)[2].ColumnCoverage is [2],"exact baked survey column did not claim complete coverage");

        // A partially drawable column must retain its old complete fallback
        // until the authored model is ready, even when solid ground is present.
        ids[(7*32+16)*32+16]=2;
        var mixed=new SurfaceColumn(SurfaceSource.Observed) {Volume=new(2,[VoxelVolume.Section.Pack(ids)])};
        mixed.Set(16*32+16,73,0x999999,1);
        Check(store.Put(new(3,3),mixed),"mixed model fixture did not update the observed source");
        var partial=Build(pending)[2];
        Check(partial.SurfaceTriangles>0 && partial.ColumnCoverage is [1],
            "ground beneath a pending model falsely claimed complete survey coverage");
        Check(Build(baked)[2].ColumnCoverage is [2],"model completion failed to promote mixed survey coverage");
        var adjacentIds=new int[32768]; adjacentIds[(7*32+16)*32+16]=2;
        var adjacent=new SurfaceColumn(SurfaceSource.Observed) {Volume=new(2,[VoxelVolume.Section.Pack(adjacentIds)])};
        adjacent.Set(16*32+16,72,0x999999,2);
        store.Put(new(4,3),adjacent);
        Check(SurveyMesher.Build(store.Survey,new(96,96,64),2048,2048,pending,false,2,1,view)
            .ColumnCoverage is [1,2,0,0],"pending model status leaked into a neighbouring complete column");
    }

    private static void CheckWithdrawalFidelity()
    {
        var view=new HorizonView(2048,2048,1536,128,0,1,4096,4096,false);
        var parent=view.Tiles.First(t=>t.Size==64);
        var child=new HorizonTile(parent.X,parent.Z,32);
        var pos=ColumnPos.At(child.X,child.Z);
        var ready=new Dictionary<HorizonTile,byte[]?> {[child]=[2],[parent]=[2,0,0,0]};
        var versions=new Dictionary<HorizonTile,int[]> {[child]=[4],[parent]=[-4,0,0,0]};
        var samples=new Dictionary<HorizonTile,byte[]> {[child]=[1],[parent]=[1,0,0,0]};
        var owner=new HorizonOwnership();
        owner.Select(view,ready,versions,samples:samples);
        Check(!owner.Covers(pos),"exact fallback resurrected a same-revision selected withdrawal");
        versions[parent]=[4,0,0,0]; versions[child]=[-4];
        owner.Select(view,ready,versions,samples:samples);
        Check(!owner.Covers(pos),"fallback withdrawal lost to same-revision selected exact geometry");
        versions[parent]=[-4,0,0,0]; versions[child]=[5];
        owner.Select(view,ready,versions,samples:samples);
        Check(owner.Covers(pos) && owner.Owners.Contains(child),"newer exact fallback did not restore withdrawn terrain");
        versions[parent]=[5,0,0,0]; versions[child]=[-4];
        owner.Select(view,ready,versions,samples:samples);
        Check(owner.Covers(pos) && owner.Owners.Contains(parent),"older fallback withdrawal erased newer selected exact terrain");
    }

    private static void CheckModelFallbackFidelity()
    {
        var infos=new VoxelModels.BlockInfo[]{new(true,false,false,false,false,0),new(false,true,false,false,false,0x999999),
            new(false,false,true,false,false,0x999999)};
        var pending=new VoxelModels(infos,[]);
        VoxelModels.ModelVertex Vertex(float x,float z)=>new(new(x,.5f,z),new(x,z));
        var baked=new VoxelModels(infos,new(){[1]=[new([Vertex(0,0),Vertex(0,1),Vertex(1,1),Vertex(1,0)],VoxelModels.ModelFlag,-1)]});
        var view=new HorizonView(2048,2048,1536,128,0,1,4096,4096,false);
        var parent=view.Tiles.First(t=>t.Size==64);
        var child=new HorizonTile(parent.X,parent.Z,32);
        var pos=ColumnPos.At(child.X,child.Z);
        using var store=new SurfaceStore(null,voxelPriorities:pending.VoxelPriorities);
        var ids=new int[32768]; ids[(7*32+16)*32+16]=2; ids[(8*32+16)*32+16]=1;
        var col=new SurfaceColumn(SurfaceSource.Observed) {Volume=new(2,[VoxelVolume.Section.Pack(ids)])};
        col.Set(16*32+16,73,0x999999,1); store.Put(pos,col);
        var exactChild=SurfaceMesher.Build(store,child,4096,4096,null,baked);
        var exactParent=SurfaceMesher.Build(store,parent,4096,4096,null,baked);
        var pendingChild=SurveyMesher.Build(store.Survey,child,4096,4096,pending,false,2,1);
        var pendingParent=SurveyMesher.Build(store.Survey,parent,4096,4096,pending,false,2,1);
        Check(exactChild.Complete && exactChild.SampleSteps is [1] && exactParent.SampleSteps is [1,0,0,0],
            "complete or partially populated measured voxel mesh lost unit sampling fidelity");
        Check(pendingChild.ColumnCoverage is [1] && pendingParent.ColumnCoverage is [1,0,0,0],
            "model fallback fixture did not retain pending model status");
        var ready=new Dictionary<HorizonTile,byte[]?> {[child]=exactChild.ColumnCoverage,[parent]=pendingParent.ColumnCoverage};
        var versions=new Dictionary<HorizonTile,int[]> {[child]=[7],[parent]=[7,0,0,0]};
        var samples=new Dictionary<HorizonTile,byte[]> {[child]=exactChild.SampleSteps!,[parent]=pendingParent.SampleSteps!};
        var owner=new HorizonOwnership();
        owner.Select(view,ready,versions,samples:samples);
        Check(owner.Covers(pos) && owner.Owners.Contains(child) && !owner.Owners.Contains(parent),
            "selected pending survey hid complete voxel fallback model faces");
        ready[child]=pendingChild.ColumnCoverage; ready[parent]=exactParent.ColumnCoverage;
        samples[child]=pendingChild.SampleSteps!; samples[parent]=exactParent.SampleSteps!;
        owner.Select(view,ready,versions,samples:samples);
        Check(owner.Covers(pos) && owner.Owners.Contains(parent) && !owner.Owners.Contains(child),
            "pending fallback hid complete selected voxel model faces");
        samples[parent]=[16,0,0,0];
        owner.Select(view,ready,versions,samples:samples);
        Check(owner.Owners.Contains(parent) && !owner.Owners.Contains(child),
            "finer sampling bypassed model completion and erased complete fallback geometry");
        var far=new HorizonView(8192,8192,16384,128,0,1,32768,32768,false,projectionScale:256,cameraHeight:80);
        var distantPending=pendingChild with {Revisions=[7]};
        Check(!far.Refines(child) && !HorizonOwnership.CanPublish(far,distantPending,
            exactChild.ColumnCoverage,[7],exactChild.SampleSteps),
            "distant same-slot pending survey erased complete models before ownership selection");
        Check(HorizonOwnership.CanPublish(far,distantPending with {Revisions=[8]},
            exactChild.ColumnCoverage,[7],exactChild.SampleSteps),"newer legitimate distant edit was rejected by same-revision protection");
    }

    private static void CheckExteriorScratch()
    {
        var models=new VoxelModels([new(true,false,false,false,false,0),new(false,false,true,false,false,0x999999)],[]);
        var profiles=Enumerable.Range(0,1024).Select(_=>Enumerable.Range(0,16)
            .Select(y=>new FarSurface.Run(2*y,2*y+1,1)).ToArray()).ToArray();
        var source=SurveyVoxels.FromProfiles(1,0,profiles);
        var first=ExteriorAir.Build(source,models)!;
        // Every open horizontal interval reaches an unknown outer boundary;
        // solid intervals remain blocked. A second source must not mutate the
        // connectivity retained by the first cache entry.
        var solid=SurveyVoxels.FromProfiles(1,0,Enumerable.Range(0,1024)
            .Select(_=>new[]{new FarSurface.Run(0,32,1)}).ToArray());
        ExteriorAir.Build(solid,models);
        long start=GC.GetAllocatedBytesForCurrentThread();
        const int builds=6;
        for(int n=0;n<builds;n++)
        {
            var next=ExteriorAir.Build(source,models)!;
            for(int y=0;y<32;y++)
                Check(first.Visible(16,16,y,y+1)==(y%2==1) &&
                    next.Visible(16,16,y,y+1)==first.Visible(16,16,y,y+1),
                    "reused connectivity scratch changed a cached result");
        }
        long allocated=GC.GetAllocatedBytesForCurrentThread()-start;
        // Allow object headers/runtime variation, but not a second growing gap
        // buffer or a per-build union-find array beside the immutable result.
        Check(allocated<builds*first.Bytes*1.25,"connectivity scratch was allocated again on every build");
        Console.WriteLine($"Exterior connectivity: {allocated/builds:N0} allocated bytes/build for {first.Bytes:N0} retained bytes; scratch reused.");
    }
}
