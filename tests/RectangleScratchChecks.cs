using System.Reflection;
using TerraVista;
using Vintagestory.API.Client;

internal static class RectangleScratchChecks
{
    private static readonly FieldInfo Idle=typeof(GpuGeometry.Rectangles).GetField("availableScratch",BindingFlags.Static|BindingFlags.NonPublic)!;
    private static readonly VoxelModels Models=new([new(true,false,false,false,false,0),
        new(false,false,true,false,false,0xffffff),new(false,false,true,false,false,0x112233)],[]);
    private static readonly HorizonTile Tile=new(0,0,256);
    private static readonly TileGeometry Empty=new(Tile,new MeshData(4,6,withUv:true,withRgba:true,withFlags:true),70,74,0,new(0,0),72);
    private static void Check(bool condition,string message) { if(!condition) throw new Exception(message); }

    public static void Run()
    {
        CheckNested();
        CheckPoisonedStaging();
        CheckBoundedRetention();
        MeasureAllocations();
        Idle.SetValue(null,null);
        Console.WriteLine("Rectangle scratch nesting, stale attributes, material isolation and retention checks passed.");
    }

    private static void Add(GpuGeometry.Rectangles builder,int first,int count,int material,int color)
    {
        for(int i=first;i<first+count;i++)
            builder.Add(i%256,72,i/256,i%256+1,72,i/256+1,material,0,unchecked(color+i));
    }

    private static GpuGeometry Build(int count,int material=1,int color=0x100000)
    {
        using var builder=new GpuGeometry.Rectangles(Tile,Models);
        Add(builder,0,count,material,color);
        return builder.Finish(Empty);
    }

    private static void Validate(GpuGeometry data,int count,int material,int color)
    {
        Check(data.Materials.Length==1 && data.Materials[0]==material,"rectangle palette retained another builder's material");
        int seen=0;
        var sources=new bool[count];
        foreach(var cluster in data.Clusters)
        {
            Check(cluster.FirstRecord>=0,"rectangle fixture unexpectedly emitted model geometry");
            for(int q=0;q<cluster.Count/6;q++)
            {
                int at=cluster.FirstRecord+q;
                var face=data.Geometry[at];
                int attribute=at+face.D-data.Geometry.Length;
                Check((uint)attribute<data.Attributes.Length,"rectangle attribute address escaped its published table");
                var value=data.Attributes[attribute];
                int source=unchecked(value.C-color);
                Check(source>=0 && source<count && value==new GeometryTexel(BitConverter.SingleToInt32Bits(material),0,
                    unchecked(color+source),Models.FaceFlags(material,0)) &&
                    (face with {D=0})==GeometryTexel.Rectangle(source%256,72,source/256,source%256+1,72,source/256+1,0),
                    "rectangle geometry, material or colour was corrupted by scratch reuse");
                Check(!sources[source],"scratch reuse duplicated a rectangle face");
                sources[source]=true;
                seen++;
            }
        }
        Check(seen==count,"scratch reuse lost or added rectangle faces");
    }

    private static void CheckNested()
    {
        Idle.SetValue(null,null);
        using var outer=new GpuGeometry.Rectangles(Tile,Models);
        Add(outer,0,120,1,0x200000);
        GpuGeometry inside;
        using(var inner=new GpuGeometry.Rectangles(Tile,Models))
        {
            Add(inner,0,321,2,0x400000);
            inside=inner.Finish(Empty);
        }
        using(inside)
        {
            // Reuse the returned inner scratch while the first builder and
            // its published inner mesh remain live.
            using var third=Build(1024,1,0x600000);
            Add(outer,120,400,1,0x200000);
            using var outside=outer.Finish(Empty);
            Validate(inside,321,2,0x400000);
            Validate(third,1024,1,0x600000);
            Validate(outside,520,1,0x200000);
        }
        outer.Dispose(); outer.Dispose();
        using var following=Build(777,2,0x800000);
        Validate(following,777,2,0x800000);
    }

    private static void CheckPoisonedStaging()
    {
        var previous=Build(8192,1,0x123000);
        var oldGeometry=previous.Geometry;
        var oldAttributes=previous.Attributes;
        previous.Dispose();
        var poison=new GeometryTexel(int.MinValue,int.MinValue,int.MinValue,int.MinValue);
        Array.Fill(oldGeometry,poison); Array.Fill(oldAttributes,poison);
        using var replacement=Build(8192,2,0x789000);
        Check(ReferenceEquals(replacement.Geometry,oldGeometry) || ReferenceEquals(replacement.Geometry,oldAttributes) ||
            ReferenceEquals(replacement.Attributes,oldGeometry) || ReferenceEquals(replacement.Attributes,oldAttributes),
            "poison fixture did not reuse a previously published staging allocation");
        Validate(replacement,8192,2,0x789000);
    }

    private static void CheckBoundedRetention()
    {
        Idle.SetValue(null,null);
        using(var large=Build(65537)) Validate(large,65537,1,0x100000);
        Check(Idle.GetValue(null)==null,"high-entropy tile retained an oversized rectangle palette");
        using(var builder=new GpuGeometry.Rectangles(Tile,Models))
        {
            for(int i=0;i<4097;i++) builder.Add(i%256,72,i/256,i%256+1,72,i/256+1,i+1,0,0xffffff);
            using var data=builder.Finish(Empty);
            Check(data.Materials.Length==4097,"material retention fixture lost a distinct material");
        }
        Check(Idle.GetValue(null)==null,"tile with many materials retained oversized scratch");
        using(var normal=Build(20000)) Validate(normal,20000,1,0x100000);
        var idle=Idle.GetValue(null)!;
        var palette=(Dictionary<GeometryTexel,int>)idle.GetType().GetField("Palette")!.GetValue(idle)!;
        var materials=(HashSet<int>)idle.GetType().GetField("Materials")!.GetValue(idle)!;
        // Dictionary entries are 28 bytes plus a 4-byte bucket; HashSet<int>
        // entries are 12 bytes plus a 4-byte bucket. Exclude small headers.
        long bytes=32L*palette.EnsureCapacity(0)+16L*materials.EnsureCapacity(0);
        Check(palette.Count==0 && materials.Count==0 && bytes<3L*1024*1024,
            "idle rectangle scratch exceeded its retained backing-array budget or retained old entries");
        Console.WriteLine($"Rectangle scratch retained backing arrays: {bytes:N0} bytes.");
    }

    private static void MeasureAllocations()
    {
        const int count=8192,iterations=16;
        using(var warmup=Build(count)) Validate(warmup,count,1,0x100000);
        long Measure(bool reuse)
        {
            long allocated=0;
            for(int i=0;i<iterations;i++)
            {
                // Disable only scratch reuse for the before comparison. GPU
                // staging and chunk-array pools stay warm in both passes.
                if(!reuse) Idle.SetValue(null,null);
                long start=GC.GetAllocatedBytesForCurrentThread();
                using(var geometry=Build(count)) { }
                allocated+=GC.GetAllocatedBytesForCurrentThread()-start;
            }
            return allocated;
        }
        long before=Measure(false),after=Measure(true);
        Check(after<before/3,"rectangle scratch reuse did not substantially reduce allocations for identical coloured geometry");
        Console.WriteLine($"Rectangle geometry allocation, {iterations} x {count:N0} coloured quads: cold scratch {before:N0} bytes; reused scratch {after:N0} bytes ({100.0*(before-after)/before:F1}% less).");
    }
}
