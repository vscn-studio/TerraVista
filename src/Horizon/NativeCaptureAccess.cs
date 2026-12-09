using System.Buffers;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Diagnostics;
using Vintagestory.API.Common;
using Vintagestory.Common;
using Vintagestory.Client.NoObf;

namespace TerraVista;

// Optional observations must never wait behind a native chunk writer on the
// render thread. The game exposes only blocking bulk reads, so bind its lock
// layout once and refuse this path if that layout is unavailable.
internal sealed class NativeCaptureAccess(Action<string>? warn=null,object? worldGate=null) : IDisposable
{
    private static readonly FieldInfo? packLock=typeof(WorldChunk).GetField("packUnpackLock",BindingFlags.Instance|BindingFlags.NonPublic);
    internal static readonly bool Supported=packLock?.FieldType==typeof(object) &&
        typeof(FastRWLock).GetField("currentCount",BindingFlags.Instance|BindingFlags.NonPublic)?.FieldType==typeof(int);
    private readonly CancellationTokenSource stop=new();
    private Task? unpack;
    private bool warned;
    private int disposed;
    private string? stage;
    private long stageStart;
    public string LastSlowStage { get; private set; }="";
    public double LastSlowMilliseconds { get; private set; }
    public bool Waiting { get; private set; }
    internal int PendingUnpacks=>unpack is {IsCompleted:false} ? 1 : 0;

    [UnsafeAccessor(UnsafeAccessorKind.Field,Name="currentCount")]
    private static extern ref int Count(ref FastRWLock value);

    internal static object? WorldGate(ClientWorldMap world)=>typeof(ClientWorldMap)
        .GetField("chunksLock",BindingFlags.Instance|BindingFlags.NonPublic)?.GetValue(world);
    public void BeginTick() { stage=null; LastSlowStage=""; LastSlowMilliseconds=0; }
    public void Stage(string? next)
    {
        long now=Stopwatch.GetTimestamp();
        if(stage!=null)
        {
            double ms=Stopwatch.GetElapsedTime(stageStart,now).TotalMilliseconds;
            if(ms>LastSlowMilliseconds) { LastSlowMilliseconds=ms; LastSlowStage=stage; }
        }
        stage=next; stageStart=now;
    }
    public bool TryEnterWorld(out WorldLease lease)
    {
        lease=default;
        if(worldGate==null) return true;
        if(!Monitor.TryEnter(worldGate)) { Waiting=true; return false; }
        lease=new(worldGate); Waiting=false; return true;
    }
    public readonly struct WorldLease(object? gate) : IDisposable
    { public void Dispose() { if(gate!=null) Monitor.Exit(gate); } }
    public bool TryAdvance(IEnumerator<SurfaceColumn?> capture,out bool advanced)
    {
        advanced=false; Stage("world-lookup-lock");
        if(!TryEnterWorld(out var read)) return false;
        using(read) { Stage("move-next"); advanced=capture.MoveNext(); }
        Stage("capture-completion");
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static bool TryRead(ref FastRWLock value)
    {
        if(!Supported) return false;
        ref int count=ref Count(ref value);
        for(int attempt=0;attempt<4;attempt++)
        {
            int seen=Volatile.Read(ref count);
            if(seen<0 || seen==int.MaxValue) return false;
            if(Interlocked.CompareExchange(ref count,seen+1,seen)==seen) return true;
        }
        return false;
    }

    public bool TryAcquire(IWorldChunk chunk,out Lease lease,bool light=false)
    {
        lease=default; Waiting=true;
        if(stop.IsCancellationRequested || chunk.Disposed) return false;
        if(!Supported || chunk is not WorldChunk native || packLock!.GetValue(native) is not {} gate)
        {
            if(!warned) { warned=true; warn?.Invoke("TerraVista client capture paused: this game build has no supported nonblocking chunk-read adapter."); }
            return false;
        }
        if(!Monitor.TryEnter(gate)) return false;
        ChunkDataLayer? solid=null,fluid=null,lighting=null;
        bool solidRead=false,fluidRead=false,lightRead=false,keep=false;
        try
        {
            if(native.Disposed) return false;
            if(native.Data is not ChunkData data)
            {
                QueueUnpack(native,gate);
                return false;
            }
            native.MarkFresh();
            solid=data.blocksLayer; fluid=data.fluidsLayer; lighting=light ? data.lightLayer : null;
            if(solid!=null && !(solidRead=TryRead(ref solid.readWriteLock))) return false;
            if(fluid!=null && !(fluidRead=TryRead(ref fluid.readWriteLock))) return false;
            if(lighting!=null && !(lightRead=TryRead(ref lighting.readWriteLock))) return false;
            if(!ReferenceEquals(data,native.Data) || !ReferenceEquals(solid,data.blocksLayer) ||
                !ReferenceEquals(fluid,data.fluidsLayer) || light && !ReferenceEquals(lighting,data.lightLayer)) return false;
            lease=new(gate,solid,fluid,lighting);
            keep=true; Waiting=false;
            return true;
        }
        finally
        {
            if(!keep)
            {
                if(lightRead) lighting!.readWriteLock.ReleaseReadLock();
                if(fluidRead) fluid!.readWriteLock.ReleaseReadLock();
                if(solidRead) solid!.readWriteLock.ReleaseReadLock();
                Monitor.Exit(gate);
            }
        }
    }

    private void QueueUnpack(WorldChunk chunk,object gate)
    {
        if(unpack is {IsCompleted:false} || stop.IsCancellationRequested) return;
        if(unpack?.Exception is {} error && !warned)
        { warned=true; warn?.Invoke("TerraVista native capture unpack failed: "+error.GetBaseException().Message); }
        var token=stop.Token;
        // One shared slot survives iterator invalidation. A busy writer cannot
        // create a new Task on every frame or every requeued observation.
        unpack=Task.Run(()=>
        {
            while(!token.IsCancellationRequested)
            {
                if(!Monitor.TryEnter(gate)) { if(token.WaitHandle.WaitOne(10)) return; continue; }
                try
                {
                    if(!token.IsCancellationRequested && !chunk.Disposed) chunk.Unpack_ReadOnly();
                    return;
                }
                finally { Monitor.Exit(gate); }
            }
        });
    }

    public readonly struct Lease(object gate,ChunkDataLayer? solid,ChunkDataLayer? fluid,ChunkDataLayer? light) : IDisposable
    {
        public bool Empty=>(solid?.paletteCount??0)<=1 && (fluid?.paletteCount??0)<=1;
        public bool HasLight=>light?.palette!=null;
        public int Block(int index)
        {
            int id=solid?.GetUnsafe_PaletteCheck(index)??0;
            return id!=0 ? id : fluid?.GetUnsafe_PaletteCheck(index)??0;
        }
        public void Copy(Span<int> target,int offset)
        { for(int i=0;i<target.Length;i++) target[i]=Block(offset+i); }
        public void CopyLight(Span<byte> target,int offset)
        { for(int i=0;i<target.Length;i++) target[i]=(byte)((light?.GetUnsafe_PaletteCheck(offset+i)??0)&31); }
        public void Dispose()
        {
            light?.readWriteLock.ReleaseReadLock();
            fluid?.readWriteLock.ReleaseReadLock();
            solid?.readWriteLock.ReleaseReadLock();
            Monitor.Exit(gate);
        }
    }

    // Terrain hints can miss a deep overhang. Extra reads below the captured
    // band still use bounded copies, not per-block UnpackAndReadBlock calls.
    public sealed class ExtraSections(NativeCaptureAccess access) : IDisposable
    {
        private readonly Dictionary<IWorldChunk,VoxelVolume.Section> saved=[];
        private int[]? ids;
        private IWorldChunk? copying;
        private int copied;
        private VoxelVolume.Section.Packing? packing;
        public bool TryBlock(IWorldChunk chunk,int index,out int id)
        {
            id=0;
            if(saved.TryGetValue(chunk,out var section)) { id=section.Get(index); return true; }
            ids??=ArrayPool<int>.Shared.Rent(32768);
            if(!ReferenceEquals(copying,chunk))
            {
                packing?.Dispose(); packing=null;
                copying=chunk; copied=0;
            }
            if(copied<32768)
            {
                if(!access.TryAcquire(chunk,out var read)) return false;
                using(read)
                {
                    if(read.Empty) { saved[chunk]=new([0],[],0); return true; }
                    access.Stage("copy-extra-blocks");
                    read.Copy(ids.AsSpan(copied,8192),copied);
                }
                copied+=8192;
                return false;
            }
            access.Stage("pack-extra-section");
            packing??=new(ids.AsMemory(0,32768));
            if(!packing.Step()) return false;
            section=packing.Result!;
            packing.Dispose(); packing=null;
            saved[chunk]=section; copying=null; copied=0;
            id=section.Get(index);
            return true;
        }
        public void Dispose()
        {
            packing?.Dispose(); packing=null;
            if(ids!=null) { ArrayPool<int>.Shared.Return(ids); ids=null; }
            copying=null; copied=0;
        }
    }

    public void Dispose()
    {
        if(Interlocked.Exchange(ref disposed,1)!=0) return;
        stop.Cancel();
        // An in-progress native decode finishes on its worker. Retire the
        // token only after that worker stops; never join it on the render thread.
        if(unpack is {IsCompleted:false} task) _=task.ContinueWith(_=>stop.Dispose(),TaskScheduler.Default);
        else stop.Dispose();
    }
}
