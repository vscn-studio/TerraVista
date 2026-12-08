using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using TerraVista;
using Vintagestory.API.Datastructures;

internal static class GenerationPressureChecks
{
    private sealed class NativeQueues
    {
        public object requestedChunkColumnsLock=new();
        public UniqueQueue<long> requestedChunkColumns=new();
        public ConcurrentQueue<int> fastChunkQueue=new();
    }

    private static void Check(bool value,string message) { if(!value) throw new Exception(message); }
    public static void Run()
    {
        var budget=new GenerationBudget();
        Check(budget.Available(0,1,0,6,true)==0 && budget.Available(749,1,0,6)==0 &&
            budget.Available(750,1,0,6)==1,"pending native requests did not reserve the online quiet interval");
        Check(budget.Available(800,1,0,6,true)==0 && budget.Available(1200,1,0,6)==0 &&
            budget.Available(1550,1,0,6)==1,"a new pending native burst failed to extend backpressure");
        Check(budget.Available(1600,0,0,6,true)==0 && budget.Available(1601,0,0,6)==6 &&
            budget.Available(1602,0,96,6)==0 && budget.Available(1603,0,0,-1)==0,
            "offline preloading ignored pending native work or failed to recover after it drained");
        // Several deferred columns can become native-ready on the same tick.
        // Freeing one existing slot must admit exactly one such observation.
        for(int limit=1;limit<=6;limit++)
        {
            int active=limit,admitted=0;
            Check(GenerationBudget.CanCapture(active,limit,false) && !GenerationBudget.CanCapture(active,limit,true),
                "a full capture budget blocked an already admitted load or admitted a new deferred capture");
            active--;
            for(int ready=0;ready<Math.Max(8,limit*4);ready++)
                if(GenerationBudget.CanCapture(active,limit,true)) { active++; admitted++; }
            Check(active==limit && admitted==1,"a simultaneous native-ready burst exceeded the configured capture concurrency");
        }

        var native=new NativeQueues();
        var pressure=new NativeGenerationPressure(native);
        Check(pressure.Supported && !pressure.Pending,"supported empty native queues appeared busy");
        lock(native.requestedChunkColumnsLock) native.requestedChunkColumns.Enqueue(42);
        Check(pressure.Pending && native.requestedChunkColumns.Count==1,"native pending queue was missed or consumed");
        lock(native.requestedChunkColumnsLock) native.requestedChunkColumns.Dequeue();
        native.fastChunkQueue.Enqueue(5);
        Check(pressure.Pending && native.fastChunkQueue.Count==1,"native fast request was missed or consumed");
        native.fastChunkQueue.TryDequeue(out _);
        Check(!pressure.Pending,"drained native queues did not recover");

        using var held=new ManualResetEventSlim();
        using var release=new ManualResetEventSlim();
        var holder=Task.Run(()=>
        {
            lock(native.requestedChunkColumnsLock)
            {
                held.Set();
                release.Wait(TimeSpan.FromSeconds(5));
            }
        });
        Check(held.Wait(TimeSpan.FromSeconds(5)),"native queue test lock was not acquired");
        try
        {
            var timer=Stopwatch.StartNew();
            bool pending=pressure.Pending;
            Check(pending && timer.ElapsedMilliseconds<1000,"native queue contention blocked the server tick or admitted work");
        }
        finally { release.Set(); holder.GetAwaiter().GetResult(); }
        Check(!pressure.Pending,"native queue lock was not released after pressure sampling");
        Check(!new NativeGenerationPressure(new object()).Supported && new NativeGenerationPressure(new object()).Pending,
            "unsupported native queue layout was treated as idle");
        native.requestedChunkColumns=null!;
        Check(pressure.Pending,"uninitialized native pending queue was treated as idle");

        // Check the actual referenced engine layout without starting a world.
        var type=typeof(Vintagestory.Server.ServerMain);
        var engine=RuntimeHelpers.GetUninitializedObject(type);
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
        type.GetField("requestedChunkColumnsLock",flags)!.SetValue(engine,new object());
        type.GetField("requestedChunkColumns",flags)!.SetValue(engine,new UniqueQueue<long>());
        var fast=type.GetField("fastChunkQueue",flags)!;
        fast.SetValue(engine,Activator.CreateInstance(fast.FieldType));
        var liveLayout=new NativeGenerationPressure(engine);
        Check(liveLayout.Supported && !liveLayout.Pending,"referenced engine native queue adapter is incompatible");
        Console.WriteLine("Native pending/fast queue backpressure, contention, offline recovery and engine adapter passed.");
    }
}
