using System.Collections.Concurrent;
using System.Diagnostics;
using TerraVista;
using Vintagestory.API.Common;

internal static class ObservedRetreatChecks
{
    private sealed class Log : LoggerBase
    {
        public readonly ConcurrentQueue<string> Errors=new();
        protected override void LogImpl(EnumLogType type,string format,params object[] args)
        {
            if(type is EnumLogType.Error or EnumLogType.Warning) Errors.Enqueue(string.Format(format,args));
        }
    }

    // GPU publication is represented by membership, but selection and release
    // run the exact production method used by HorizonRenderer.RebuildSelection.
    private sealed class Display
    {
        public readonly HorizonOwnership Ownership=new();
        public readonly Dictionary<HorizonTile,TileGeometry> Uploaded=[];
        private readonly Dictionary<HorizonTile,byte[]?> ready=[];
        private readonly Dictionary<HorizonTile,int[]> versions=[];
        private readonly Dictionary<HorizonTile,byte[]> samples=[];
        private readonly HashSet<ColumnPos> changed=[];
        private HorizonView? previous;
        public int Released;
        public Action<HorizonTile>? Evicted;
        public void Publish(HorizonView view,TileGeometry mesh)
        {
            var tile=mesh.Tile;
            if(!view.Resident.Contains(tile)) { mesh.Packed?.Dispose(); return; }
            if(Uploaded.TryGetValue(tile,out var old) &&
                !HorizonOwnership.CanPublish(view,mesh,old.ColumnCoverage,old.Revisions,old.SampleSteps))
            { mesh.Packed?.Dispose(); return; }
            if(mesh.SurfaceTriangles>0) Uploaded[tile]=mesh; else Uploaded.Remove(tile);
            ready[tile]=mesh.ColumnCoverage;
            if(mesh.Revisions!=null) versions[tile]=mesh.Revisions; else versions.Remove(tile);
            if(mesh.SampleSteps!=null) samples[tile]=mesh.SampleSteps; else samples.Remove(tile);
            changed.Add(HorizonOwnership.Region(tile));
            Select(view);
        }
        public void Select(HorizonView view,bool memoryPressure=false)
        {
            Ownership.SelectRenderable(view,ready,versions,samples,Uploaded.ContainsKey,changed,
                previous?.Selected!=view.Selected,memoryPressure,tile=>
                {
                    ready.Remove(tile); versions.Remove(tile); samples.Remove(tile);
                    if(Uploaded.Remove(tile,out var released)) { released.Packed?.Dispose(); Released++; Evicted?.Invoke(tile); }
                });
            changed.Clear(); previous=view;
        }
        public bool Draws(ColumnPos p)
        {
            if(!Ownership.Covers(p)) return false;
            int index=(p.Z-(Ownership.Z>>5))*Ownership.Width+p.X-(Ownership.X>>5);
            int size=Ownership.Steps[index]*32;
            return Uploaded.ContainsKey(new(p.X*32 & -size,p.Z*32 & -size,size));
        }
        public int Fidelity(ColumnPos p)
        {
            if(!Draws(p)) return 0;
            int index=(p.Z-(Ownership.Z>>5))*Ownership.Width+p.X-(Ownership.X>>5);
            int size=Ownership.Steps[index]*32;
            var tile=new HorizonTile(p.X*32 & -size,p.Z*32 & -size,size);
            return Uploaded[tile].SampleSteps?[(p.Z-(tile.Z>>5))*(size>>5)+p.X-(tile.X>>5)]??0;
        }
    }

    private static void Check(bool value,string message) { if(!value) throw new Exception(message); }
    public static void Run()
    {
        CheckRequestQueueReprioritization();
        CheckFidelityHandoff();
        CheckProjectedSurveyReplacement();
        CheckReducedApproach();
        CheckPressureReclamation();
        MeshRetryChecks.Run();
        CheckCompleteSurveyPublication();
        CheckStableExactQuality();
        CheckFirstCoverageUnderPressure();
        foreach(bool assistance in new[]{false,true}) CheckObservedRetreat(assistance);
        Console.WriteLine("Live Observed -> worker cache -> distant mesh -> renderer retirement passed with server survey on/off.");
    }

    private static void CheckRequestQueueReprioritization()
    {
        HorizonView View(double forwardX,double forwardZ,int radius=1536)=>new(4096,4096,radius,64,forwardX,forwardZ,
            8192,8192,true,serverLimit:4096,preloadBlocks:512);
        var north=View(0,1);
        var east=View(1,0);
        var wide=View(0,1,2048);
        var northColumn=new ColumnPos(128,164);
        var eastColumn=new ColumnPos(164,128);
        var gapColumn=new ColumnPos(128,140);
        var detailedColumn=new ColumnPos(140,128);
        var aheadColumn=new ColumnPos(128,185);
        var outside=new ColumnPos(128,220);
        var completedColumn=new ColumnPos(127,164);
        var pending=new[]
        {
            new SurfaceStream.ColumnRequest(northColumn,0),
            new SurfaceStream.ColumnRequest(eastColumn,0),
            new SurfaceStream.ColumnRequest(gapColumn,0),
            new SurfaceStream.ColumnRequest(detailedColumn,0),
            new SurfaceStream.ColumnRequest(aheadColumn,0),
            new SurfaceStream.ColumnRequest(outside,0),
            new SurfaceStream.ColumnRequest(completedColumn,0)
        };
        var first=SurfaceStream.PlanRequestsForView(north,pending,p=>p==gapColumn,p=>p!=completedColumn);
        Check(first.Ground.Select(item=>item.Pos).SequenceEqual([northColumn,eastColumn]) &&
            first.Gaps is [{Pos:var gapPos}] && gapPos==gapColumn &&
            first.Detailed is [{Pos:var detailedPos}] && detailedPos==detailedColumn &&
            first.Ahead is [{Pos:var aheadPos}] && aheadPos==aheadColumn &&
            first.Discarded is [var dropped] && dropped==outside,
            "view update canceled valid work, failed to classify queued work, or retained out-of-scope work");
        var turned=SurfaceStream.PlanRequestsForView(east,first.Ground.Concat(first.Detailed).Concat(first.Gaps).Concat(first.Ahead),
            p=>p==gapColumn,_=>true);
        Check(turned.Ground.Select(item=>item.Pos).SequenceEqual([eastColumn,northColumn]) &&
            turned.Gaps is [{Pos:var retainedGap}] && retainedGap==gapColumn &&
            turned.Detailed is [{Pos:var retainedDetail}] && retainedDetail==detailedColumn &&
            turned.Ahead.Length==0 && turned.Discarded is [var noLongerAhead] && noLongerAhead==aheadColumn,
            "camera rotation failed to preserve and reprioritize queued work for the new view");
        var returned=SurfaceStream.PlanRequestsForView(wide,first.Ahead,p=>false,_=>true);
        Check(returned.Ground is [{Pos:var returnedColumn}] && returnedColumn==aheadColumn && returned.Discarded.Length==0,
            "an ahead request did not return to the foreground queue after entering view range");
        Console.WriteLine("Queued terrain requests survive camera rotation, reclassify gaps and follow current view priority.");
    }

    private static VoxelModels Models()=>new([new(true,false,false,false,false,0),
        new(false,false,true,false,false,0x778855)],[]);

    private static SurfaceColumn Observed()
    {
        var column=new SurfaceColumn(SurfaceSource.Observed);
        var ids=new int[32768];
        for(int z=0;z<32;z++) for(int x=0;x<32;x++)
        {
            int height=8+(x/8+z/8)%3;
            for(int y=0;y<height;y++) ids[(y*32+z)*32+x]=1;
            column.Set(z*32+x,64+height,0x778855,1);
        }
        column.Volume=new(2,[VoxelVolume.Section.Pack(ids)]);
        return column;
    }

    private static ViewRequest Request(int x,int z,bool assistance)=>
        new(x,z,4096,128,0,assistance,4096,96,0,false,0,0,0,256,256,assistance,80,false);

    private static void CheckObservedRetreat(bool assistance)
    {
        var directory=Directory.CreateTempSubdirectory("terravista-live-retreat-");
        var log=new Log();
        var positions=new[]{new ColumnPos(32,32),new ColumnPos(33,32),new ColumnPos(32,33),new ColumnPos(33,33)};
        string path=Path.Combine(directory.FullName,"surface.sqlite");
        try
        {
            using(var stream=new SurfaceStream(path,4096,4096,log,Models(),[false,true]) {PackGpuMeshes=false})
            {
                var display=new Display {Evicted=stream.Evicted};
                var near=Request(1040,1040,assistance);
                stream.SetView(near);
                Wait(()=>stream.View?.CenterX==near.X,"initial view was not planned");
                // There was no saved/survey data before these native observations.
                foreach(var p in positions) Check(stream.Offer(p,Observed()),"fresh observation was not accepted");
                PumpUntil(()=>positions.All(display.Draws),"nearby observed terrain did not become drawable");
                Check(positions.All(p=>display.Fidelity(p)==1),"near observed terrain did not use exact profiles");

                var far=Request(3344,3344,assistance);
                stream.SetView(far);
                Wait(()=>stream.View?.CenterX==far.X,"retreat view was not planned");
                var plan=stream.View!;
                display.Select(plan,true);
                Check(positions.All(display.Draws),"retreat released old terrain before a replacement upload");
                var parents=positions.Select(plan.SurveyTile).Distinct().ToArray();
                Check(parents.All(t=>t.Size<=256) && plan.SurveyRendering,"local cached survey lacked bounded render tiles");
                PumpUntil(()=>parents.All(display.Uploaded.ContainsKey),"worker did not generate the observed terrain's distant replacement");
                Check(positions.All(display.Draws) && positions.All(p=>display.Fidelity(p)>0),
                    "uploaded distant parent removed observed coverage or published an invalid sampling level");
                display.Select(plan,true);
                Check(positions.All(display.Draws),"memory-pressure cleanup removed the distant observed owner");

                stream.SetView(near);
                Wait(()=>stream.View?.CenterX==near.X,"return view was not planned");
                display.Select(stream.View!,true);
                Check(positions.All(display.Draws),"return discarded the coarse fallback before refinement");
                PumpUntil(()=>positions.All(p=>display.Fidelity(p)==1),"return did not restore exact geometry");
                Check(log.Errors.IsEmpty,string.Join("; ",log.Errors));

                void PumpUntil(Func<bool> condition,string message)
                {
                    Wait(()=>
                    {
                        var current=stream.View;
                        if(current!=null) while(stream.TryGetMesh(out var mesh)) display.Publish(current,mesh);
                        if(!log.Errors.IsEmpty) throw new Exception(string.Join("; ",log.Errors));
                        return condition();
                    },message+" assistance="+assistance);
                }
            }
            // The same Observed sources must also survive the persistence path.
            using var saved=new SurfaceStore(path,voxelPriorities:Models().VoxelPriorities);
            foreach(var p in positions) Check(saved.Get(p)?.Volume!=null,"observed volume disappeared after worker shutdown");
        }
        finally { directory.Delete(true); }
    }

    private static void Wait(Func<bool> predicate,string message)
    {
        var timer=Stopwatch.StartNew();
        while(!predicate())
        {
            if(timer.ElapsedMilliseconds>10000) throw new Exception(message);
            Thread.Sleep(2);
        }
    }

    private static void CheckFidelityHandoff()
    {
        var near=new HorizonView(1040,1040,4096,128,0,1,4096,4096,true,projectionScale:256,surveyAssistance:true,cameraHeight:80);
        var far=new HorizonView(3344,3344,4096,128,0,1,4096,4096,true,projectionScale:256,surveyAssistance:true,cameraHeight:80);
        var p=new ColumnPos(32,32);
        var child=new HorizonTile(1024,1024,32);
        var parent=far.SurveyTile(p);
        int span=parent.Size/32;
        var coarseMask=new byte[span*span]; coarseMask[0]=2;
        var coarseSamples=new byte[span*span]; coarseSamples[0]=16;
        var display=new Display();
        TileGeometry geometry=new(child,null,64,80,2,p,80,ColumnCoverage:[2],Revisions:[7],SampleSteps:[1]);
        display.Publish(near,geometry);
        display.Select(far,true);
        Check(display.Draws(p),"pending parent upload discarded existing geometry");
        var versions=new int[span*span]; versions[0]=7;
        display.Publish(far,geometry with {Tile=parent,ColumnCoverage=coarseMask,Revisions=versions,SampleSteps=coarseSamples});
        display.Select(far,true);
        Check(display.Uploaded.ContainsKey(child) && display.Draws(p) && display.Fidelity(p)==1,
            "same-revision coarse parent retired or overclaimed the exact child");
        var exactSamples=new byte[span*span]; exactSamples[0]=1;
        display.Publish(far,geometry with {Tile=parent,ColumnCoverage=coarseMask,Revisions=versions,SampleSteps=exactSamples});
        Check(!display.Uploaded.ContainsKey(child) && display.Draws(p) && display.Fidelity(p)==1,
            "published exact parent did not complete the production renderer handoff");
    }

    private static void CheckPressureReclamation()
    {
        var view=new HorizonView(1136,1040,4096,128,0,1,4096,4096,false,projectionScale:256,cameraHeight:80);
        var parent=new HorizonTile(1024,1024,64);
        var positions=new[]{new ColumnPos(32,32),new ColumnPos(33,32),new ColumnPos(32,33),new ColumnPos(33,33)};
        var display=new Display();
        foreach(var p in positions)
            display.Publish(view,new(new(p.X*32,p.Z*32,32),null,64,80,2,p,80,ColumnCoverage:[2],Revisions:[7],SampleSteps:[1]));
        display.Publish(view,new(parent,null,64,80,8,positions[0],80,ColumnCoverage:[2,2,2,2],Revisions:[7,7,7,7],SampleSteps:[1,1,1,1]));
        var partial=new TileGeometry(parent,null,64,80,8,positions[0],80,ColumnCoverage:[2,0,0,0]);
        Check(!display.Ownership.FillsGap(partial) &&
            !display.Ownership.FillsGap(partial with {Tile=parent with {X=0},Revisions=[-1,0,0,0]}) &&
            display.Ownership.FillsGap(partial with {Tile=parent with {X=0}}),
            "allocation headroom must go to drawable uncovered columns, including partial tiles");
        Check(view.SurveyTile(positions[0])==parent && display.Uploaded.ContainsKey(parent) && !display.Ownership.Owners.Contains(parent),
            "GPU pressure fixture did not retain a redundant current survey tile");
        display.Select(view,true);
        Check(!display.Uploaded.ContainsKey(parent) && positions.All(display.Draws) && display.Uploaded.Count==4,
            "memory pressure retained a redundant survey copy or removed a visible owner");

        display=new Display();
        var child=new HorizonTile(1024,1024,32);
        display.Publish(view,new(child,null,64,80,2,positions[0],80,ColumnCoverage:[1],Revisions:[7],SampleSteps:[1]));
        display.Publish(view,new(parent,null,64,80,8,positions[0],80,ColumnCoverage:[2,2,2,2],Revisions:[7,7,7,7],SampleSteps:[1,1,1,1]));
        Check(view.Selected.Contains(child) && !display.Ownership.Owners.Contains(child),
            "GPU pressure fixture did not retain a superseded selected detail tile");
        display.Select(view,true);
        Check(!display.Uploaded.ContainsKey(child) && positions.All(display.Draws) && display.Uploaded.ContainsKey(parent),
            "memory pressure retained an unused selected copy or released its complete owner");
    }

    private static void CheckProjectedSurveyReplacement()
    {
        var models=Models();
        var p=new ColumnPos(32,32);
        var tile=new HorizonTile(1024,1024,64);
        var near=new HorizonView(1104,1040,4096,128,0,1,4096,4096,false,projectionScale:256,cameraHeight:80);
        var far=new HorizonView(1712,1040,4096,128,0,1,4096,4096,false,projectionScale:256,cameraHeight:80);
        var zoom=new HorizonView(1712,1040,4096,128,0,1,4096,4096,false,projectionScale:1024,cameraHeight:80);
        using var store=new SurfaceStore(null,voxelPriorities:models.VoxelPriorities);
        var profiles=Enumerable.Range(0,1024).Select(i=>new[]{new FarSurface.Run(64,72+(i&1),1)}).ToArray();
        var columns=new SurveyVoxels?[WorldSurvey.Count]; var mask=new byte[WorldSurvey.Count/8];
        var page=WorldSurvey.Tile(p); int index=WorldSurvey.Index(p);
        WorldSurvey.Mark(mask,index);
        void Save()
        {
            columns[index]=SurveyVoxels.FromProfiles(1,64,profiles);
            store.Survey.Merge(new SurveyReply {X=page.X,Z=page.Z,Step=1,Checked=mask,Voxels=SurveyVoxels.Encode(columns,1)});
        }
        TileGeometry Build(HorizonView view)=>SurveyMesher.Build(store.Survey,tile,4096,4096,models,false,
            sampleStep:view.SurveyResolution(tile),view:view,replacingExact:true);
        Save();
        var exact=Build(near); var smaller=Build(far); var closer=Build(zoom);
        Check(exact.SampleSteps![0]==1 && smaller.SampleSteps![0]==2 && smaller.ColumnCoverage![0]==2 &&
            smaller.SurfaceTriangles<exact.SurfaceTriangles && closer.SampleSteps![0]==1,
            "projected survey did not replace subpixel relief with a smaller certified mesh and restore it on zoom");
        Check(HorizonOwnership.CanPublish(far,smaller,exact.ColumnCoverage,[0,0,0,0],exact.SampleSteps) &&
            !HorizonOwnership.CanPublish(near,smaller,exact.ColumnCoverage,null,exact.SampleSteps) &&
            !HorizonOwnership.CanPublish(zoom,smaller,exact.ColumnCoverage,null,exact.SampleSteps) &&
            !HorizonOwnership.CanPublish(far,smaller,exact.ColumnCoverage,[1,0,0,0],exact.SampleSteps),
            "certified replacement dropped revision protection or used an obsolete screen-space threshold");
        var overlyCoarse=smaller with {SampleSteps=[16,0,0,0]};
        Check(!HorizonOwnership.CanPublish(far,overlyCoarse,exact.ColumnCoverage,[0,0,0,0],exact.SampleSteps),
            "a mesh coarser than the current one-pixel sampling threshold was accepted");
        profiles[0]=[new(64,72,1),new(80,85,1)];
        Save();
        var opening=Build(far);
        Check(opening.SampleSteps![0]==1 && opening.MaxY==85,"projected survey erased a separated interval");
    }

    private static void CheckReducedApproach()
    {
        var dir=Directory.CreateTempSubdirectory("terravista-reduced-approach-");
        var log=new Log();
        try
        {
            using var stream=new SurfaceStream(Path.Combine(dir.FullName,"surface.sqlite"),4096,4096,log,Models(),[false,true]);
            var tile=new HorizonTile(1024,1024,32);
            var far=Request(1264,1040,false);
            var near=Request(1168,1040,false);
            stream.SetView(far);
            Wait(()=>stream.View?.CenterX==far.X,"far pressure view was not planned");
            Check(stream.View!.Selected.Contains(tile) && stream.View.Refines(tile) && !stream.View.AtNativeHandoff(tile),
                "expected an eligible detail tile outside the native handoff");
            Check(stream.Offer(new(32,32),Observed()),"failed to offer terrain before pressure");
            AwaitDetailed(false);
            stream.Reduce(tile);
            AwaitDetailed(true);
            stream.SetView(near);
            Wait(()=>stream.View?.CenterX==near.X,"near pressure view was not planned");
            Check(stream.View!.Selected.Contains(tile) && stream.View.AtNativeHandoff(tile),
                "approach changed the selected tile or missed the native handoff");
            AwaitDetailed(false);
            Check(log.Errors.IsEmpty,string.Join("; ",log.Errors));

            void AwaitDetailed(bool lightweight)
            {
                Wait(()=>
                {
                    while(stream.TryGetMesh(out var mesh))
                        if(mesh.Tile==tile && !mesh.Survey && mesh.SurfaceTriangles>0 && mesh.Lightweight==lightweight) return true;
                    return false;
                },"missing worker mesh after pressure/approach, lightweight="+lightweight);
            }
        }
        finally { dir.Delete(true); }
    }

    private static void CheckCompleteSurveyPublication()
    {
        var view=new HorizonView(1040,1040,4096,128,0,1,4096,4096,false,projectionScale:256,cameraHeight:80);
        var tile=new HorizonTile(1024,1024,64);
        var positions=new[]{new ColumnPos(32,32),new ColumnPos(33,32),new ColumnPos(32,33),new ColumnPos(33,33)};
        var models=Models();
        using var store=new SurfaceStore(null,voxelPriorities:models.VoxelPriorities);
        store.Put(positions[0],Observed());
        var partial=SurfaceMesher.Build(store,tile,4096,4096,view,models) with {Revisions=store.SnapshotRevisions(tile)};
        Check(!partial.Survey && partial.ColumnCoverage![0]==2 && partial.ColumnCoverage[1]==0 && view.Refines(tile),
            "survey publication fixture did not start with a partial complete-detail slot");
        var display=new Display(); display.Publish(view,partial);
        foreach(var p in positions.Skip(1)) store.Put(p,Observed());
        var completed=SurveyMesher.Build(store.Survey,tile,4096,4096,models,false,2,1,view) with {Revisions=store.SnapshotRevisions(tile)};
        Check(completed.ColumnCoverage!.All(q=>q==2),"exact cached survey did not report completed model/terrain columns");
        var pending=completed with {ColumnCoverage=[1,2,2,2]};
        Check(!HorizonOwnership.CanPublish(view,pending,partial.ColumnCoverage,partial.Revisions,partial.SampleSteps),
            "partially baked survey was allowed to erase complete nearby model faces");
        Check(HorizonOwnership.CanPublish(view,completed,partial.ColumnCoverage,partial.Revisions,partial.SampleSteps),
            "complete cached survey could not fill missing columns in an old detailed GPU slot");
        display.Publish(view,completed);
        Check(positions.All(display.Draws),"same-slot exact survey publication left newly cached columns unowned");
        var child=new HorizonTile(1024,1024,32);
        Check(!HorizonOwnership.CanHandOff(child,[2],[7],[1,2,2,2],[7,0,0,0],[1],[1,1,1,1]) &&
            HorizonOwnership.CanHandOff(child,[2],[7],[2,2,2,2],[7,0,0,0],[1],[1,1,1,1]),
            "same-revision incomplete parent retired complete native-model child geometry");
    }

    private static void CheckFirstCoverageUnderPressure()
    {
        var directory=Directory.CreateTempSubdirectory("terravista-gap-priority-");
        var log=new Log();
        try
        {
            using var stream=new SurfaceStream(Path.Combine(directory.FullName,"surface.sqlite"),2048,2048,log,Models(),[false,true]);
            var request=new ViewRequest(560,560,1024,128,0,false,1024,96,0,false,0,0,0,256,256,false,80,false);
            stream.SetView(request);
            Wait(()=>stream.View!=null,"coverage-pressure view was not planned");
            var first=new ColumnPos(32,17); var arriving=new ColumnPos(33,17);
            var tile=stream.View!.SurveyTile(first);
            Check(tile==stream.View.SurveyTile(arriving),"first-coverage fixture did not share a survey tile");
            Check(stream.Offer(first,Observed()),"partial coverage observation was rejected");
            ConsumeUntil(mesh=>mesh.Survey && mesh.Tile==tile && Covered(mesh,first) && !Covered(mesh,arriving),
                "initial partial survey was not published",false);
            // Force a real detailed build immediately before the new column
            // arrives. It sets the shared 250 ms refinement cooldown.
            var near=new ColumnPos(18,17);
            Check(stream.Offer(near,Observed()),"nearby priming observation was rejected");
            ConsumeUntil(mesh=>!mesh.Survey && Covered(mesh,near),"detail priming mesh was not published",false);
            stream.SlowFrame();
            var timer=Stopwatch.StartNew();
            Check(stream.Offer(arriving,Observed()),"new column observation was rejected under frame pressure");
            ConsumeUntil(mesh=>mesh.Survey && mesh.Tile==tile && Covered(mesh,first) && Covered(mesh,arriving),
                "new coverage waited behind model refinement",true);
            double elapsed=timer.Elapsed.TotalMilliseconds;
            Check(elapsed<200,$"first coverage incorrectly waited for the 250 ms refinement cooldown ({elapsed:F1} ms)");
            Check(log.Errors.IsEmpty,string.Join("; ",log.Errors));
            Console.WriteLine($"Partial survey -> additional exact cached column under frame pressure: {elapsed:F1} ms.");

            void ConsumeUntil(System.Func<TileGeometry,bool> condition,string message,bool pressure)
            {
                Wait(()=>
                {
                    if(pressure) stream.SlowFrame();
                    bool found=false;
                    while(stream.TryGetMesh(out var mesh))
                    {
                        found|=condition(mesh);
                        mesh.Packed?.Dispose();
                    }
                    return found;
                },message);
            }
            static bool Covered(TileGeometry mesh,ColumnPos p)
            {
                int x=p.X-(mesh.Tile.X>>5),z=p.Z-(mesh.Tile.Z>>5),span=mesh.Tile.Size>>5;
                return (uint)x<span && (uint)z<span && (mesh.ColumnCoverage?[z*span+x]??2)>0 && mesh.SurfaceTriangles>0;
            }
        }
        finally { directory.Delete(true); }
    }

    private static void CheckStableExactQuality()
    {
        var tile=new HorizonTile(1024,1024,256);
        HorizonView View(int x)=>new(x,1040,4096,128,0,1,4096,4096,false,projectionScale:256,cameraHeight:80);
        var previous=new SurveyMeshQuality(.5,64,80,true,false);
        Check(!SurfaceStream.NeedsSurveyQualityUpdate(View(3344),tile,previous),
            "retreat scheduled an unchanged exact mesh only because projected scale changed");
        Check(SurfaceStream.NeedsSurveyQualityUpdate(View(1296),tile,previous),
            "readable native-model detail did not trigger exact-mesh refinement");
        Check(SurfaceStream.NeedsSurveyQualityUpdate(View(3344),tile,previous with {Exact=false}),
            "coarse fallback quality stopped tracking projected scale");
        var mixed=SurfaceStream.SurveyQuality(View(1400),tile,64,80,true);
        Check(mixed.MixedModelDetail && SurfaceStream.NeedsSurveyQualityUpdate(View(1432),tile,mixed),
            "a tile spanning the readable-model threshold incorrectly suppressed refinement");
    }

    public static void MeasurePlans()
    {
        const int count=24;
        var frames=new List<double>(); var selections=new List<double>();
        var ownership=new HorizonOwnership();
        var tile=new HorizonTile(12288,12288,256);
        var ready=new Dictionary<HorizonTile,byte[]?> {[tile]=Enumerable.Repeat((byte)2,64).ToArray()};
        var samples=new Dictionary<HorizonTile,byte[]> {[tile]=Enumerable.Repeat((byte)1,64).ToArray()};
        var versions=new Dictionary<HorizonTile,int[]>();
        var changed=new HashSet<ColumnPos>();
        HorizonView? prior=null;
        long allocated=GC.GetAllocatedBytesForCurrentThread();
        int surveyCount=0;
        for(int i=-1;i<count;i++)
        {
            var timer=Stopwatch.StartNew();
            var view=new HorizonView(12816+Math.Max(i,0)*32,12816,32768,128,0,1,25600,25600,true,
                previous:prior,projectionScale:960,surveyAssistance:true,cameraHeight:128,fullWorldLoad:true);
            double planMs=timer.Elapsed.TotalMilliseconds;
            Check(view.SurveyTiles.All(t=>t.Size<=256),"large map scheduled an oversized exact survey mesh job");
            timer.Restart();
            ownership.SelectRenderable(view,ready,versions,samples,_=>true,changed,prior?.Selected!=view.Selected,false,_=>{});
            double selectMs=timer.Elapsed.TotalMilliseconds;
            Check(ownership.Covers(new(384,384)),"sparse full-world selection dropped available terrain");
            if(i>=0) { frames.Add(planMs); selections.Add(selectMs); }
            surveyCount=view.SurveyTiles.Length; changed.Clear(); prior=view;
        }
        allocated=GC.GetAllocatedBytesForCurrentThread()-allocated;
        Console.WriteLine($"25,600-square sparse planning ({count} moving views, {surveyCount} bounded survey tiles): "+
            $"plan mean={frames.Average():F3}ms max={frames.Max():F3}ms, selection mean={selections.Average():F3}ms max={selections.Max():F3}ms, "+
            $"thread allocations={allocated/1048576d:F2}MiB. CPU-only; no GPU/frame-rate claim.");
    }
}
