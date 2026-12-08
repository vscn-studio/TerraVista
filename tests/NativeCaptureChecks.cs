using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using TerraVista;
using Vintagestory.API.Common;
using Vintagestory.API.Client;
using Vintagestory.Common;
using Vintagestory.Server;
using Vintagestory.Client.NoObf;
using Vintagestory.API.MathTools;

internal static class NativeCaptureChecks
{
    private static void Check(bool value,string message) { if(!value) throw new Exception(message); }
    private sealed class MonitorState : IShutDownMonitor { public bool ShuttingDown=>false; }
    private sealed class Chunk(ChunkDataPool pool,IMapChunk map) : WorldChunk
    {
        public override IMapChunk MapChunk=>map;
        public override HashSet<int> LightPositions {get;set;}=[];
        public override Dictionary<string,byte[]> ModData {get;set;}=[];
        public Action? OnUnpack;
        public int Unpacks,UnpackThread;
        public void Prepare()
        { datapool=pool; chunkdataVersion=2; blocksCompressed=new byte[4]; fluidsCompressed=new byte[4]; Empty=true; }
        public override bool Unpack_ReadOnly()
        {
            UnpackThread=Environment.CurrentManagedThreadId;
            Interlocked.Increment(ref Unpacks); OnUnpack?.Invoke();
            return base.Unpack_ReadOnly();
        }
    }
    private static object Gate(Chunk chunk)=>typeof(WorldChunk).GetField("packUnpackLock",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(chunk)!;

    public static void Run()
    {
        Check(NativeCaptureAccess.Supported,"target game nonblocking native lock layout is unavailable");
        CheckLocks(); CheckBackgroundUnpack(); CheckCaptureRetry(); CheckWorldLookup(); CheckCachedColor();
        Console.WriteLine("Native capture writer/pack/light contention yields without waiting; bounded background unpack, reader exclusion and invalidation retry passed.");
    }

    private static void CheckLocks()
    {
        var pool=new ChunkDataPool(32,null);
        var map=new ServerMapChunk {RainHeightMap=new ushort[1024]};
        var chunk=new Chunk(pool,map); chunk.Prepare(); chunk.Unpack();
        chunk.Data[0]=1; chunk.Data.SetFluid(1,2); chunk.Lighting.SetSunlight(0,23);
        var data=(ChunkData)chunk.Data;
        foreach(var layer in new[]{data.blocksLayer,data.fluidsLayer,data.lightLayer}) layer.readWriteLock.monitor=new MonitorState();
        using var access=new NativeCaptureAccess();
        try
        {
            // First JIT the adapter outside the measured writer contention.
            Check(access.TryAcquire(chunk,out var initial,true),"uncontended native read failed"); initial.Dispose();
            Span<byte> sky=stackalloc byte[1];
            foreach(var writer in new[]{data.blocksLayer,data.fluidsLayer,data.lightLayer})
            {
                using var entered=new ManualResetEventSlim(); using var release=new ManualResetEventSlim();
                var task=Task.Run(()=>
                {
                    writer.readWriteLock.AcquireWriteLock();
                    try { entered.Set(); release.Wait(3000); }
                    finally { writer.readWriteLock.ReleaseWriteLock(); }
                });
                try
                {
                    Check(entered.Wait(2000),"native writer fixture did not acquire its lock");
                    long start=Stopwatch.GetTimestamp();
                    bool acquired=access.TryAcquire(chunk,out var blocked,true);
                    if(acquired) blocked.Dispose();
                    double ms=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    Check(!acquired && ms<100,"native capture waited behind a writer or entered its protected layer");
                }
                finally { release.Set(); task.GetAwaiter().GetResult(); }
                Check(access.TryAcquire(chunk,out var recovered,true),"failed layered acquisition leaked a read lock");
                Check(recovered.Block(0)==1 && recovered.Block(1)==2,"nonblocking read changed solid/fluid precedence");
                recovered.CopyLight(sky,0);
                Check(sky[0]==23,"nonblocking sunlight read changed the native value");
                recovered.Dispose();
                // A native writer must still acquire after every rollback/release.
                var writerAfter=Task.Run(()=>{ data.blocksLayer.readWriteLock.AcquireWriteLock(); data.blocksLayer.readWriteLock.ReleaseWriteLock(); });
                Check(writerAfter.Wait(2000),"capture leaked a native solid read lock after failure");
            }
            data.blocksLayer.readWriteLock.AcquireReadLock();
            try { Check(access.TryAcquire(chunk,out var shared),"capture rejected a concurrent native reader"); shared.Dispose(); }
            finally { data.blocksLayer.readWriteLock.ReleaseReadLock(); }

            Check(access.TryAcquire(chunk,out var held),"native read exclusion fixture could not acquire");
            using var writing=new ManualResetEventSlim();
            var nextWriter=Task.Run(()=>
            { data.blocksLayer.readWriteLock.AcquireWriteLock(); try { writing.Set(); } finally { data.blocksLayer.readWriteLock.ReleaseWriteLock(); } });
            Check(!writing.Wait(20),"native writer entered during a captured read lease");
            held.Dispose(); Check(nextWriter.Wait(2000),"native writer remained blocked after capture release");

            using var packEntered=new ManualResetEventSlim(); using var packRelease=new ManualResetEventSlim();
            var packing=Task.Run(()=>{ lock(Gate(chunk)) { packEntered.Set(); packRelease.Wait(3000); } });
            try
            {
                Check(packEntered.Wait(2000),"native pack-lock fixture did not begin");
                long start=Stopwatch.GetTimestamp();
                Check(!access.TryAcquire(chunk,out _) && Stopwatch.GetElapsedTime(start).TotalMilliseconds<100,
                    "client capture waited for the native pack monitor");
            }
            finally { packRelease.Set(); packing.GetAwaiter().GetResult(); }
        }
        finally { chunk.Dispose(); pool.FreeAll(); }
    }

    private static void CheckBackgroundUnpack()
    {
        var pool=new ChunkDataPool(32,null);
        var map=new ServerMapChunk {RainHeightMap=new ushort[1024]};
        var first=new Chunk(pool,map); first.Prepare();
        var second=new Chunk(pool,map); second.Prepare();
        var access=new NativeCaptureAccess();
        using var entered=new ManualResetEventSlim(); using var release=new ManualResetEventSlim();
        int main=Environment.CurrentManagedThreadId;
        first.OnUnpack=()=>{ entered.Set(); release.Wait(3000); };
        try
        {
            Check(!access.TryAcquire(first,out _) && entered.Wait(2000),"packed chunk did not schedule its bounded worker");
            Check(first.UnpackThread!=main,"packed section was decompressed on the calling thread");
            for(int n=0;n<16;n++) Check(!access.TryAcquire(second,out _),"second packed read unexpectedly completed");
            Check(access.PendingUnpacks==1 && second.Unpacks==0,"packed capture queued unbounded concurrent unpack work");
            long start=Stopwatch.GetTimestamp();
            access.Dispose();
            Check(Stopwatch.GetElapsedTime(start).TotalMilliseconds<100,"world close joined a blocked native unpack worker");
            release.Set();
            Check(SpinWait.SpinUntil(()=>access.PendingUnpacks==0,2000),"native unpack worker did not finish after release");
            Check(!access.TryAcquire(second,out _) && second.Unpacks==0,"closed capture scheduled another native unpack");
        }
        finally
        {
            release.Set(); SpinWait.SpinUntil(()=>access.PendingUnpacks==0,3000);
            access.Dispose(); first.Dispose(); second.Dispose(); pool.FreeAll();
        }
    }

    private static void CheckCaptureRetry()
    {
        var pool=new ChunkDataPool(32,null);
        var map=new ServerMapChunk {RainHeightMap=Enumerable.Repeat((ushort)42,1024).ToArray(),YMax=42};
        var chunks=Enumerable.Range(0,3).Select(_=>new Chunk(pool,map)).ToArray();
        foreach(var chunk in chunks) { chunk.Prepare(); chunk.Unpack(); }
        Block[] blocks=[new(),new(){BlockMaterial=EnumBlockMaterial.Soil,DrawType=EnumDrawType.Cube},
            new(){BlockMaterial=EnumBlockMaterial.Plant,DrawType=EnumDrawType.Cross}];
        for(int i=0;i<1024;i++) chunks[1].Data[10*1024+i]=1;
        chunks[2].Data[0]=2; chunks[2].Lighting.SetSunlight(0,19);
        using var access=new NativeCaptureAccess();
        var requests=new CaptureRequests(1); var key=new ColumnPos(0,0);
        requests.Enqueue(key); Check(requests.TryBegin(out _),"capture retry fixture did not begin");
        var writer=((ChunkData)chunks[2].Data).blocksLayer;
        using var entered=new ManualResetEventSlim(); using var release=new ManualResetEventSlim();
        var holding=Task.Run(()=>
        { writer.readWriteLock.AcquireWriteLock(); try { entered.Set(); release.Wait(3000); } finally { writer.readWriteLock.ReleaseWriteLock(); } });
        try
        {
            Check(entered.Wait(2000),"capture retry writer did not enter");
            using(var iterator=SurfaceCapture.ReadSteps(96,blocks,key,map,y=>chunks[y],SurfaceSource.Observed,null,access:access).GetEnumerator())
            {
                long start=Stopwatch.GetTimestamp();
                Check(iterator.MoveNext() && iterator.Current==null && Stopwatch.GetElapsedTime(start).TotalMilliseconds<100,
                    "highest-section scan blocked on native writer instead of yielding");
                requests.Enqueue(new(1,0)); requests.Enqueue(key);
                Check(requests.Invalidated,"blocked capture lost active invalidation at full queue capacity");
            }
            requests.Complete();
            Check(requests.TryBegin(out var next) && next==key,"blocked invalidated observation was dropped");
            release.Set(); holding.GetAwaiter().GetResult();
            chunks[1].Data[10*1024]=2;
            SurfaceColumn? result=null;
            foreach(var step in SurfaceCapture.ReadSteps(96,blocks,key,map,y=>chunks[y],SurfaceSource.Observed,null,access:access))
                if(step!=null) result=step;
            var expected=SurfaceCapture.Read(96,blocks,key,map,y=>chunks[y],SurfaceSource.Observed);
            Check(result!=null && expected!=null && result.SameAs(expected) && result.Volume!.Get(0,42,0)==2 && result.Volume.SkyAt(0,64,0)==19,
                "resumed native capture lost a later edit, skyline model or sunlight");
            requests.Complete();
        }
        finally { release.Set(); holding.GetAwaiter().GetResult(); foreach(var chunk in chunks) chunk.Dispose(); pool.FreeAll(); }
    }

    private static void CheckWorldLookup()
    {
        var world=(ClientWorldMap)RuntimeHelpers.GetUninitializedObject(typeof(ClientWorldMap));
        var gate=new object();
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.NonPublic;
        typeof(ClientWorldMap).GetField("chunksLock",flags)!.SetValue(world,gate);
        typeof(ClientWorldMap).GetField("chunks",flags)!.SetValue(world,new Dictionary<long,ClientChunk>());
        Check(ReferenceEquals(NativeCaptureAccess.WorldGate(world),gate),"native global chunk lookup lock was not bound");
        using var access=new NativeCaptureAccess(worldGate:NativeCaptureAccess.WorldGate(world));
        int lookups=0;
        IEnumerable<SurfaceColumn?> Read()
        {
            for(int n=0;n<3;n++)
            {
                Check(Monitor.IsEntered(gate),"capture lookup lacked its native world-map lease");
                Check(world.GetChunk(0,0,0)==null,"empty real ClientWorldMap returned a chunk");
                lookups++;
                yield return null;
            }
            yield return new(SurfaceSource.Observed);
        }
        using var iterator=Read().GetEnumerator();
        using var entered=new ManualResetEventSlim(); using var release=new ManualResetEventSlim();
        var owner=Task.Run(()=>{ lock(gate) { entered.Set(); release.Wait(3000); } });
        try
        {
            Check(entered.Wait(2000),"native global chunk lock fixture did not enter");
            access.BeginTick(); long start=Stopwatch.GetTimestamp();
            Check(!access.TryAdvance(iterator,out _) && lookups==0 && Stopwatch.GetElapsedTime(start).TotalMilliseconds<100,
                "capture entered blocking ClientWorldMap.GetChunk while the global lookup lock was busy");
            release.Set(); owner.GetAwaiter().GetResult();
            for(int n=0;n<4;n++)
            {
                Check(access.TryAdvance(iterator,out bool advanced) && advanced,"capture lost its pending iterator after global lock contention");
                Check(!Monitor.IsEntered(gate),"native world-map lease escaped across a capture yield");
            }
            Check(lookups==3 && iterator.Current!=null,"native world lock retry lost or duplicated capture steps");
        }
        finally { release.Set(); owner.GetAwaiter().GetResult(); }
    }

    private sealed class ColorBlock : Block
    {
        public override int GetColor(ICoreClientAPI api,BlockPos pos)=>throw new Exception("capture invoked a live chunk-dependent block color hook");
    }
    private static void CheckCachedColor()
    {
        var block=new ColorBlock {TextureSubIdForBlockColor=0,BlockMaterial=EnumBlockMaterial.Snow};
        var position=new TextureAtlasPosition {AvgColor=unchecked((int)0xff123456)};
        Check(SurfaceCapture.CachedColor(block,[position])==ColorUtil.ReverseColorBytes(position.AvgColor),
            "capture did not use the already baked native atlas color");
        block.TextureSubIdForBlockColor=-1;
        Check(SurfaceCapture.CachedColor(block,[position])==SurfaceCapture.MaterialColor(block),
            "missing atlas entry did not retain a stable material fallback");
    }
}
