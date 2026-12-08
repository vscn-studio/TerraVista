using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using Vintagestory.API.Datastructures;

namespace TerraVista;

// CurrentGeneratingChunkCount excludes requests waiting for the supply thread.
// Inspect those queues without enumerating or changing native work. A busy lock
// or an unknown engine layout defers optional LOD generation instead of blocking
// the server tick or assuming the native queue is idle.
internal sealed class NativeGenerationPressure
{
    private readonly object world;
    private readonly Func<object,object>? readGate;
    private readonly Func<object,int>? readCount;
    private readonly Func<object,bool>? readFastEmpty;
    public bool Supported=>readGate!=null && readCount!=null && readFastEmpty!=null;

    public NativeGenerationPressure(object world)
    {
        this.world=world;
        const BindingFlags flags=BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
        var type=world.GetType();
        var gate=type.GetField("requestedChunkColumnsLock",flags);
        var pending=type.GetField("requestedChunkColumns",flags);
        var fast=type.GetField("fastChunkQueue",flags);
        if(gate?.FieldType!=typeof(object) || pending?.FieldType!=typeof(UniqueQueue<long>) ||
            fast==null || !fast.FieldType.IsGenericType ||
            fast.FieldType.GetGenericTypeDefinition()!=typeof(ConcurrentQueue<>)) return;
        try
        {
            var parameter=Expression.Parameter(typeof(object),"world");
            var instance=Expression.Convert(parameter,type);
            readGate=Expression.Lambda<Func<object,object>>(Expression.Field(instance,gate),parameter).Compile();
            readCount=Expression.Lambda<Func<object,int>>(
                Expression.Property(Expression.Field(instance,pending),"Count"),parameter).Compile();
            readFastEmpty=Expression.Lambda<Func<object,bool>>(
                Expression.Property(Expression.Field(instance,fast),"IsEmpty"),parameter).Compile();
        }
        catch(ArgumentException) { }
        catch(MemberAccessException) { }
    }

    public bool Pending
    {
        get
        {
            if(!Supported) return true;
            bool entered=false;
            object? gate=null;
            try
            {
                gate=readGate!(world);
                if(gate==null || !Monitor.TryEnter(gate)) return true;
                entered=true;
                if(readCount!(world)>0) return true;
            }
            catch(NullReferenceException) { return true; }
            finally { if(entered) Monitor.Exit(gate!); }
            // ConcurrentQueue.IsEmpty is safe while the supply thread dequeues.
            try { return !readFastEmpty!(world); }
            catch(NullReferenceException) { return true; }
        }
    }
}
