using System.Diagnostics;
using TerraVista;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;

internal static class HorizonSelectionChecks
{
    private static void Check(bool ok,string message)
    {
        if (!ok) throw new Exception(message);
    }

    public static void Run()
    {
        CheckSnapshotGrowthShrinkAndClear();
        const int pageCount=4, entriesPerPage=250, clustersPerEntry=120;
        using var materialFixture=BuildMaterialFixture();
        var directions=materialFixture.Clusters.Select(c=>c.Direction).Distinct().Order().ToArray();
        Check(directions.SequenceEqual(Enumerable.Range(0,10)),
            $"material fixture did not cover opaque, one-sided, model and transparent passes: {string.Join(',',directions)}");
        var pages=new HorizonSelection.PageInput[pageCount];
        var entries=new HorizonSelection.Entry[pageCount][];
        var slots=new object[pageCount,entriesPerPage];
        for(int p=0;p<pageCount;p++)
        {
            entries[p]=new HorizonSelection.Entry[entriesPerPage];
            for(int e=0;e<entriesPerPage;e++)
            {
                var clusters=new GpuCluster[clustersPerEntry];
                for(int c=0;c<clusters.Length;c++)
                {
                    var source=materialFixture.Clusters[(c*7+e*3+p)%materialFixture.Clusters.Length];
                    clusters[c]=source with {X=p*2048+e*32,Z=p*1024+c,FirstRecord=c*4};
                }
                var tile=new HorizonTile(p*8192+e*32,p*4096,32);
                slots[p,e]=new object();
                entries[p][e]=new(tile,slots[p,e],clusters);
            }
            pages[p]=new(new object(),entries[p]);
        }

        var selection=new HorizonSelection();
        Check(selection.Rebuild(pages),"first selection was treated as unchanged");
        Check(selection.HasOpaqueModels,"opaque model pass was skipped in a mixed selection");
        var expected=LegacyOrder(pages);
        Check(selection.Count==expected.Count,"single classification changed selected cluster count");
        for(int i=0;i<expected.Count;i++)
        {
            Check(selection.Bounds[i]==expected[i].Cluster && selection.Tiles[i]==expected[i].Tile,
                $"cluster/baseInstance ordering changed at index {i}");
        }
        var expectedRanges=LegacyRanges(pages);
        Check(selection.Ranges.SequenceEqual(expectedRanges),"page/pass ranges changed");
        Check(!selection.Rebuild(pages),"identical page, tile, slot and cluster references rebuilt selection");

        var replacementClusters=(GpuCluster[])entries[1][3].Clusters.Clone();
        replacementClusters[0]=replacementClusters[0] with {Direction=9};
        var replacementSlot=new object();
        var changedEntries=(HorizonSelection.Entry[])entries[1].Clone();
        changedEntries[3]=changedEntries[3] with {Slot=replacementSlot,Clusters=replacementClusters};
        var replacementPages=(HorizonSelection.PageInput[])pages.Clone();
        replacementPages[1]=pages[1] with {Entries=changedEntries};
        Check(selection.Rebuild(replacementPages),"slot or cluster identity change failed to invalidate selection");
        var replacementExpected=LegacyOrder(replacementPages);
        Check(selection.Count==replacementExpected.Count,"replacement changed cluster count unexpectedly");
        for(int i=0;i<replacementExpected.Count;i++)
            Check(selection.Bounds[i]==replacementExpected[i].Cluster && selection.Tiles[i]==replacementExpected[i].Tile,
                $"replacement changed cluster/baseInstance order at {i}");

        var reordered=(HorizonSelection.Entry[])entries[0].Clone();
        (reordered[10],reordered[11])=(reordered[11],reordered[10]);
        var reorderedPages=(HorizonSelection.PageInput[])pages.Clone();
        reorderedPages[0]=pages[0] with {Entries=reordered};
        Check(selection.Rebuild(reorderedPages),"tile order change failed to invalidate selection");
        var terrainOnly=materialFixture.Clusters.Where(c=>c.Direction!=7).ToArray();
        Check(selection.Rebuild([new(new object(),[new(default,new object(),terrainOnly)])]) && !selection.HasOpaqueModels,
            "terrain and transparent models scheduled an opaque model pass");
        Check(selection.Rebuild(Array.Empty<HorizonSelection.PageInput>()) && selection.Count==0 && selection.Ranges.Count==0 && !selection.HasOpaqueModels,
            "empty selection retained stale draws");

        Measure(pages,selection);
        Console.WriteLine("Horizon indirect selection ordering for real opaque, one-sided, transparent and baked-model material groups, baseInstance ranges, identity reuse and invalidation checks passed.");
    }

    private static void CheckSnapshotGrowthShrinkAndClear()
    {
        int[] snapshot=[];
        int snapshotCount=0;
        var input=new List<int>();
        HorizonSelectionSnapshot.Save(input,ref snapshot,ref snapshotCount);
        Check(snapshotCount==0,"empty initial selection snapshot was not accepted");

        input.AddRange([7,11,13]);
        HorizonSelectionSnapshot.Save(input,ref snapshot,ref snapshotCount);
        Check(snapshotCount==3 && snapshot.AsSpan(0,3).SequenceEqual(input.ToArray()),
            "first nonempty selection snapshot did not grow from zero");

        for(int i=0;i<80;i++) input.Add(i+100);
        HorizonSelectionSnapshot.Save(input,ref snapshot,ref snapshotCount);
        Check(snapshotCount==83 && snapshot.AsSpan(0,83).SequenceEqual(input.ToArray()),
            "larger selection snapshot did not grow and copy");

        input.RemoveRange(2,input.Count-2);
        HorizonSelectionSnapshot.Save(input,ref snapshot,ref snapshotCount);
        Check(snapshotCount==2 && snapshot.AsSpan(0,2).SequenceEqual(input.ToArray()) &&
            snapshot.AsSpan(2,81).IndexOfAnyExcept(0)<0,
            "shorter selection snapshot retained references beyond its new count");

        input.Clear();
        HorizonSelectionSnapshot.Save(input,ref snapshot,ref snapshotCount);
        Check(snapshotCount==0 && snapshot.AsSpan(0,2).IndexOfAnyExcept(0)<0,
            "cleared selection snapshot retained stale entries");
    }

    private static GpuGeometry BuildMaterialFixture()
    {
        VoxelModels.ModelVertex V(float x,float y,float z)=>new(new(x,y,z),new(x,z));
        var face=new VoxelModels.Face([V(0,0,0),V(0,1,0),V(1,1,1),V(1,0,1)],
            VoxelModels.ModelFlag|VoxelModels.PackNormal(System.Numerics.Vector3.UnitY),-1);
        var models=new VoxelModels([
            new(true,false,false,false,false,0),
            new(false,false,true,false,false,0x777777),
            new(false,false,false,false,false,0x3399ff,Water:true),
            new(false,true,false,false,false,0x557733),
            new(false,true,false,false,false,0xaabbff,Transparent:true),
            new(false,false,false,false,false,0x888888)
        ],new(){[3]=[face],[4]=[face with {Flags=face.Flags|VoxelModels.TransparentFlag}]});
        var mesh=new MeshData(4096,6144,withUv:true,withRgba:true,withFlags:true);
        void Quad(int material,int side,int flags)
        {
            int first=mesh.VerticesCount;
            (float X,float Y,float Z)[] corners=[(0,0,0),(0,1,0),(1,1,1),(1,0,1)];
            foreach(var p in corners)
                mesh.AddVertexWithFlags(p.X,p.Y,p.Z,material,side,unchecked((int)0xffabcdef),flags);
            mesh.AddQuadIndices(first);
        }
        for(int side=0;side<6;side++) Quad(1,side,0);
        Quad(2,0,0); // transparent water cube
        Quad(5,0,0); // two-sided opaque cube
        Quad(3,0,VoxelModels.ModelFlag); // baked opaque model
        Quad(4,0,VoxelModels.ModelFlag|VoxelModels.TransparentFlag); // baked transparent model
        var tile=new HorizonTile(0,0,2048);
        return GpuGeometry.Pack(new(tile,mesh,0,1,mesh.IndicesCount/3,new(0,0),0),models);
    }

    private static List<(HorizonTile Tile,GpuCluster Cluster)> LegacyOrder(IReadOnlyList<HorizonSelection.PageInput> pages)
    {
        var result=new List<(HorizonTile,GpuCluster)>();
        foreach(var page in pages)
        for(int pass=0;pass<4;pass++)
        for(int e=0;e<page.Entries.Count;e++)
        {
            var item=page.Entries[e];
            foreach(var cluster in item.Clusters)
                if((cluster.Direction>=8)==(pass>=2) && (cluster.Direction is 7 or 9)==((pass&1)!=0))
                    result.Add((item.Tile,cluster));
        }
        return result;
    }

    private static List<HorizonSelection.DrawRange> LegacyRanges(IReadOnlyList<HorizonSelection.PageInput> pages)
    {
        var ranges=new List<HorizonSelection.DrawRange>();
        int cursor=0;
        for(int p=0;p<pages.Count;p++)
        for(int pass=0;pass<4;pass++)
        {
            int amount=0;
            for(int e=0;e<pages[p].Entries.Count;e++)
            {
                var item=pages[p].Entries[e];
                foreach(var cluster in item.Clusters)
                    if((cluster.Direction>=8)==(pass>=2) && (cluster.Direction is 7 or 9)==((pass&1)!=0)) amount++;
            }
            if(amount!=0) ranges.Add(new(pages[p].Page,cursor,amount,pass));
            cursor+=amount;
        }
        return ranges;
    }

    private static void Measure(IReadOnlyList<HorizonSelection.PageInput> pages,HorizonSelection selection)
    {
        // Compare warmed CPU selection rebuild work on the same material mixture.
        // This measures CPU traversal only, not GPU upload latency or frame time.
        var total=pages.Sum(p=>p.Entries.Sum(e=>e.Clusters.Length));
        var legacyBounds=new GpuCluster[total];
        var legacyTiles=new HorizonTile[total];
        LegacyOrder(pages);
        selection.Rebuild(Array.Empty<HorizonSelection.PageInput>());
        long oldTicks=0,newTicks=0,reuseTicks=0;
        const int iterations=8;
        for(int i=0;i<iterations;i++)
        {
            long start=Stopwatch.GetTimestamp(); LegacyBuild(pages,legacyBounds,legacyTiles); oldTicks+=Stopwatch.GetTimestamp()-start;
            selection.Rebuild(Array.Empty<HorizonSelection.PageInput>());
            start=Stopwatch.GetTimestamp(); selection.Rebuild(pages); newTicks+=Stopwatch.GetTimestamp()-start;
            start=Stopwatch.GetTimestamp(); selection.Rebuild(pages); reuseTicks+=Stopwatch.GetTimestamp()-start;
        }
        double Ms(long elapsedTicks)=>elapsedTicks*1000.0/Stopwatch.Frequency/iterations;
        Console.WriteLine(FormattableString.Invariant(
            $"Selection CPU fixture: {total} clusters; old four-pass traversal {Ms(oldTicks):F3} ms, two-scan rebuild {Ms(newTicks):F3} ms, unchanged identity check {Ms(reuseTicks):F3} ms; CPU-only, no GL/FPS claim."));
    }

    private static int LegacyBuild(IReadOnlyList<HorizonSelection.PageInput> pages,GpuCluster[] bounds,HorizonTile[] tiles)
    {
        int count=0;
        for(int p=0;p<pages.Count;p++)
        for(int pass=0;pass<4;pass++)
        for(int e=0;e<pages[p].Entries.Count;e++)
        {
            var item=pages[p].Entries[e];
            foreach(var cluster in item.Clusters)
                if((cluster.Direction>=8)==(pass>=2) && (cluster.Direction is 7 or 9)==((pass&1)!=0))
                {
                    bounds[count]=cluster;
                    tiles[count++]=item.Tile;
                }
        }
        return count;
    }
}
