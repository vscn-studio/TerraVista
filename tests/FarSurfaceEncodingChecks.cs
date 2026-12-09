using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using TerraVista;

internal static class FarSurfaceEncodingChecks
{
    private static void Check(bool ok,string message)
    { if (!ok) throw new Exception(message); }

    public static void Run()
    {
        foreach (var (name,column,floor,ceiling,read) in Fixtures())
        {
            var captured=FarSurface.Capture(column,floor,ceiling,read);
            CheckEncoding(name,captured);
            // The same constructor also upgrades legacy primary-only pages.
            var legacy=new SurfaceColumn(SurfaceSource.Saved) {FarVoxels=new(captured.ForVersion(2))};
            CheckEncoding(name+" legacy",FarSurface.From(legacy));
        }
        CheckWireBoundary();
        Console.WriteLine("FarSurface exact-length v4 encoding matches the previous writer byte for byte; full footprint, air gaps, water, signed materials, height limits, legacy upgrades and round trips passed.");
    }

    private static void CheckEncoding(string name,FarSurface source)
    {
        byte[] expected=ReferenceEncoder(source)();
        Check(source.Data.AsSpan().SequenceEqual(expected),$"{name}: cache bytes changed");
        var restored=new FarSurface(source.Data);
        Check(restored.Floor==source.Floor && restored.AllProfilesMeasured==source.AllProfilesMeasured,
            $"{name}: measured floor changed");
        Check(restored.ForVersion(2).AsSpan().SequenceEqual(source.ForVersion(2)),
            $"{name}: primary-only compatibility prefix changed");
        for (int z=0;z<32;z++)
        for (int x=0;x<32;x++)
        {
            var before=FarMesher.ReadRay(source,x,z,1,null);
            var after=FarMesher.ReadRay(restored,x,z,1,null);
            Check(before.Ground==after.Ground && before.Floor==after.Floor && before.Size==after.Size &&
                before.X==after.X && before.Z==after.Z && before.Runs.SequenceEqual(after.Runs),
                $"{name}: round trip changed profile {x},{z}");
        }
    }

    // Independent copy of the previous stream encoder protects the persisted
    // byte contract, including palette order and the legacy primary prefix.
    private static Func<byte[]> ReferenceEncoder(FarSurface source)
    {
        var cells=(FarSurface.Cell[])typeof(FarSurface).GetField("cells",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(source)!;
        var patches=(Array?)typeof(FarSurface).GetField("patches",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(source);
        var values=patches==null ? null : new (int Floor,FarSurface.Cell[] Palette,byte[] Indices)?[patches.Length];
        if (patches!=null)
            for (int i=0;i<patches.Length;i++)
            {
                var patch=patches.GetValue(i);
                if (patch==null) continue;
                var type=patch.GetType();
                values![i]=((int)type.GetField("Floor")!.GetValue(patch)!,
                    (FarSurface.Cell[])type.GetField("Palette")!.GetValue(patch)!,
                    (byte[])type.GetField("Indices")!.GetValue(patch)!);
            }
        return Encode;

        byte[] Encode()
        {
            using var buffer=new MemoryStream();
            using var writer=new BinaryWriter(buffer);
            writer.Write((byte)FarSurface.Version); writer.Write((byte)cells.Length); writer.Write(source.Floor);
            foreach (var cell in cells) WriteCell(cell);
            ushort mask=0;
            for (int i=0;values!=null && i<16;i++) if (values[i]!=null) mask|=(ushort)(1<<i);
            writer.Write(mask);
            if (values!=null)
                foreach (var value in values)
                {
                    if (value is not {} patch) continue;
                    writer.Write(patch.Floor);
                    writer.Write((byte)patch.Palette.Length);
                    foreach (var cell in patch.Palette) WriteCell(cell);
                    writer.Write(patch.Indices);
                }
            return buffer.ToArray();

            void WriteCell(FarSurface.Cell cell)
            {
                var p=cell.Ground;
                writer.Write((ushort)p.Height); writer.Write(p.Rgb); writer.Write(p.Material);
                writer.Write((byte)(cell.X+FarSurface.Unit*cell.Z)); writer.Write((ushort)cell.Count);
                foreach (var run in source.Runs(cell))
                {
                    writer.Write((ushort)run.Bottom); writer.Write((ushort)run.Top); writer.Write(run.Material);
                }
            }
        }
    }

    private static void CheckWireBoundary()
    {
        // A one-cell v4 page is 21+8*n bytes. Exercise the largest run count
        // that fits the wire limit, without adding a new constructor policy.
        int count=(FarSurface.MaxBytes-21)/8;
        var runs=Enumerable.Range(0,count).Select(y=>new FarSurface.Run(y,y+1,1+(y&1))).ToArray();
        var cells=new[]{new FarSurface.Cell(new(count,0xabcdef,1),4,4,0,count)};
        var constructor=typeof(FarSurface).GetConstructors(BindingFlags.Instance|BindingFlags.NonPublic).Single();
        var source=(FarSurface)constructor.Invoke([cells,runs,0,null]);
        Check(source.Data.Length==21+count*8 && source.Data.Length<=FarSurface.MaxBytes,
            "near-limit cache did not use its exact encoded length");
        Check(source.Data.AsSpan().SequenceEqual(ReferenceEncoder(source)()),"near-limit cache bytes changed");
        var restored=new FarSurface(source.Data);
        Check(restored.Runs(restored.CellAt(0,0)).SequenceEqual(runs),"near-limit cache lost intervals");
    }

    private static IEnumerable<(string Name,SurfaceColumn Column,int Floor,int Ceiling,Func<int,int,int,int>? Read)> Fixtures()
    {
        var empty=new SurfaceColumn(SurfaceSource.Observed);
        yield return ("empty",empty,64,96,(_,_,_)=>0);
        var flat=new SurfaceColumn(SurfaceSource.Observed);
        var water=new SurfaceColumn(SurfaceSource.Observed);
        var terrain=new SurfaceColumn(SurfaceSource.Observed);
        var high=new SurfaceColumn(SurfaceSource.Observed);
        var partial=new SurfaceColumn(SurfaceSource.Saved);
        for (int z=0;z<32;z++)
        for (int x=0;x<32;x++)
        {
            int i=z*32+x;
            flat.Set(i,72,0x887766,1);
            water.Set(i,73,0x2244aa,-2);
            terrain.Set(i,68+(x+z)%6,0x777777+((x&7)<<16)+(z&7),1+(x&7)+(z&7)*8);
            high.Set(i,65535,0xffffff,16777215);
            if (x<20) partial.Set(i,72+(x+z)%3,0x336699,x<10?1:-2);
        }
        yield return ("uniform",flat,64,96,(_,y,_)=>y<72?1:0);
        yield return ("water",water,64,96,(_,y,_)=>y<72?1:y==72?2:0);
        yield return ("terraces and bridges",terrain,64,96,(x,y,z)=>
            y<68+(x+z)%6 ? 1+(x&7)+(z&7)*8 : y==84 && x%5==0 ? 100 : 0);
        yield return ("maximum height and material",high,65503,65535,(_,_,_)=>16777215);
        yield return ("partial surface",partial,-1,0,null);
    }

    // Run separately from correctness checks. The production factory shares
    // immutable source arrays, isolating encoding from terrain sampling costs.
    public static void Measure()
    {
        var fixture=Fixtures().First(f=>f.Name=="terraces and bridges");
        var source=FarSurface.Capture(fixture.Column,fixture.Floor,fixture.Ceiling,fixture.Read);
        var parameter=Expression.Parameter(typeof(FarSurface));
        var constructor=typeof(FarSurface).GetConstructors(BindingFlags.Instance|BindingFlags.NonPublic).Single();
        var factory=Expression.Lambda<Func<FarSurface,FarSurface>>(Expression.New(constructor,
            Expression.Field(parameter,"cells"),Expression.Field(parameter,"runs"),
            Expression.Property(parameter,"Floor"),Expression.Field(parameter,"patches")),parameter).Compile();
        var reference=ReferenceEncoder(source);
        for (int i=0;i<16;i++) { GC.KeepAlive(factory(source)); GC.KeepAlive(reference()); }
        const int count=256;
        long start=GC.GetAllocatedBytesForCurrentThread();
        var clock=Stopwatch.StartNew();
        for (int i=0;i<count;i++) GC.KeepAlive(factory(source));
        clock.Stop();
        long directBytes=GC.GetAllocatedBytesForCurrentThread()-start;
        double directMs=clock.Elapsed.TotalMilliseconds;
        start=GC.GetAllocatedBytesForCurrentThread(); clock.Restart();
        for (int i=0;i<count;i++) GC.KeepAlive(reference());
        clock.Stop();
        long referenceBytes=GC.GetAllocatedBytesForCurrentThread()-start;
        Console.WriteLine($"FarSurface encoding fixture={source.Data.Length} bytes; direct={directBytes/count} B/op,{directMs/count:F4} ms/op; previous stream reference={referenceBytes/count} B/op,{clock.Elapsed.TotalMilliseconds/count:F4} ms/op (encoding only; shared immutable inputs, reflection excluded).");
    }
}
