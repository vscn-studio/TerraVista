using TerraVista;

internal static class CaptureRequestChecks
{
    private static void Check(bool value,string message) { if(!value) throw new Exception(message); }
    public static void Run()
    {
        var pending=new CaptureRequests(2);
        var origin=new ColumnPos(0,0);
        var a=new ColumnPos(1,0);
        var b=new ColumnPos(2,0);
        Check(pending.Enqueue(origin) && !pending.Invalidated,"default active coordinate invalidated a capture before startup");
        Check(pending.TryBegin(out var p) && p==origin && !pending.Invalidated,"capture did not begin from the waiting queue");
        Check(pending.Enqueue(a) && pending.Enqueue(b) && !pending.Enqueue(new(3,0)),"waiting capture queue exceeded capacity");
        Check(!pending.Enqueue(origin) && pending.Invalidated,"full waiting queue discarded active snapshot invalidation");
        pending.Complete();
        Check(pending.Count==3 && pending.TryBegin(out p) && p==origin && !pending.Invalidated,
            "invalidated full-queue capture was lost instead of retried");
        // Completion of the read does not end ownership: the same active state
        // must invalidate a finished snapshot blocked by SurfaceStream.Offer.
        Check(!pending.Enqueue(origin) && pending.Invalidated,"worker backpressure allowed a stale snapshot to stay valid");
        pending.Complete();
        Check(pending.Count==3 && pending.TryBegin(out p) && p==origin,"repeated invalidation duplicated or lost the reserved retry");
        pending.Complete();
        Check(pending.TryBegin(out p) && p==a,"retry displaced another queued column");
        Check(pending.Enqueue(a) && pending.Invalidated,"ordinary active invalidation did not queue its replacement");
        pending.Complete();
        Check(pending.Count==2 && pending.TryBegin(out p) && p==b,"ordinary retry broke waiting order or duplicated entries");
        pending.Complete();
        Check(pending.TryBegin(out p) && p==a,"ordinary invalidation replacement disappeared");
        pending.Clear();
        Check(!pending.Invalidated && pending.Count==0 && !pending.TryBegin(out _),"world close retained active or queued captures");
        Check(pending.Enqueue(origin) && pending.TryBegin(out p) && p==origin,"capture queue failed to reopen");
        Console.WriteLine("Bounded capture invalidation, pending publication, reserved retry and reopen checks passed.");
    }
}
