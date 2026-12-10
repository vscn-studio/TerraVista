using TerraVista;

internal static class MeshRetryChecks
{
    private static void Check(bool value,string message) { if(!value) throw new Exception(message); }
    public static void Run()
    {
        var view=new HorizonView(1040,1040,1024,128,1,0,4096,4096,false,projectionScale:256,cameraHeight:80);
        var tile=new HorizonTile(1024,1024,64);
        TileGeometry Mesh(int revision,byte[] mask)=>new(tile,null,64,80,12,new(32,32),80,
            ColumnCoverage:mask,Revisions:Enumerable.Repeat(revision,4).ToArray(),SampleSteps:[1,1,1,1]);
        using var retry=new MeshRetry();
        var complete=Mesh(7,[2,2,2,2]);
        retry.Keep(complete,view,true,100);
        Check(!retry.TryTake(149,out _) && retry.Holds(complete),"blocked mesh was lost or polled continuously during allocation backoff");
        // A failed large candidate must not occupy the active upload slot:
        // the render loop can consume another queued, smaller first coverage.
        var smaller=Mesh(8,[2,2,2,2]) with {Tile=new(1088,1024,64)};
        retry.Published(view,smaller);
        Check(retry.Holds(complete),"publishing another tile discarded an unrelated completed retry");
        var incomplete=Mesh(8,[1,2,2,2]);
        retry.Keep(incomplete,view,true,125);
        Check(retry.Holds(complete),"a partial new candidate erased complete held geometry");
        var newer=Mesh(9,[2,2,2,2]);
        retry.Keep(newer,view,true,130);
        retry.Published(view,complete);
        Check(retry.Holds(newer),"publishing an older tile revision discarded the queued newer observation");
        retry.Nudge();
        Check(retry.TryTake(131,out var resumed) && ReferenceEquals(resumed,newer) && retry.Mesh==null,
            "newly available GPU space did not resume the same completed mesh");
        retry.Keep(newer,view,true,140);
        retry.Published(view,newer);
        Check(retry.Mesh==null,"successfully published data remained queued for duplicate upload");
        retry.Keep(complete,view,true,150);
        var away=new HorizonView(3500,3500,256,128,1,0,4096,4096,false,projectionScale:256,cameraHeight:80);
        retry.CancelObsolete(away);
        Check(retry.Mesh==null,"an out-of-range deferred mesh retained staging memory");
        var requests=new HashSet<HorizonTile>(Enumerable.Range(0,8).Select(i=>new HorizonTile(1024+i*32,1024,32))
            .Where(view.Resident.Contains));
        Check(requests.Count>4,"allocation sweep fixture did not exceed one frame's retry limit");
        var sweep=new SpaceRetryQueue(); sweep.Reclaimed();
        var retried=new HashSet<HorizonTile>();
        for(int i=0;i<4;i++)
        {
            Check(sweep.TryTake(view,requests,null,null,out var next),"space release did not schedule its first retry batch");
            retried.Add(next);
        }
        // Simulate those attempts failing again. They must not consume the
        // following frame's remaining work without another space release.
        requests.UnionWith(retried);
        int remaining=0;
        while(sweep.TryTake(view,requests,null,null,out var next))
        { Check(!retried.Contains(next),"allocation failure restarted the same retry sweep indefinitely"); remaining++; }
        Check(remaining>0 && requests.SetEquals(retried),"later retry batches starved after a single reclamation event");
        sweep.Reclaimed();
        Check(sweep.TryTake(view,requests,null,null,out var first),"could not start a new sweep after reclamation");
        requests.Add(first);
        for(int i=1;i<retried.Count;i++)
        {
            sweep.Reclaimed();
            Check(sweep.TryTake(view,requests,null,null,out var next) && next!=first,
                "repeated releases restarted sorting and starved the tail of an existing sweep");
        }
        Check(sweep.TryTake(view,requests,null,null,out var again) && again==first &&
            !sweep.TryTake(view,requests,null,null,out _),"overlapping releases were lost or produced duplicate retries");
        Console.WriteLine("Completed mesh retry backoff, unrelated publication, newer revisions and cancellation passed.");
    }
}
