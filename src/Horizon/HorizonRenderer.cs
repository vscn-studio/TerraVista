using System.Diagnostics;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;

namespace TerraVista;

internal sealed class HorizonRenderer : IRenderer
{
    private enum GpuPass { Opaque, Transparent, Shadow }

    private sealed class GpuTimerQueries : IDisposable
    {
        private const int PassCount=3, RingSize=4;
        private readonly int[] starts=new int[PassCount*RingSize];
        private readonly int[] ends=new int[PassCount*RingSize];
        private readonly int[] activeSlots=new int[PassCount];
        private readonly bool[] pending=new bool[PassCount*RingSize];
        private readonly bool[] hasSample=new bool[PassCount];
        private readonly double[] lastMilliseconds=new double[PassCount];
        private readonly int[] nextSlot=new int[PassCount];
        private readonly long[] sampleSequence=new long[PassCount*RingSize];
        private readonly long[] lastCompletedSequence=new long[PassCount];
        private long nextSequence;
        private bool supported;
        public long SkippedSamples { get; private set; }
        public bool Supported=>supported;

        public GpuTimerQueries()
        {
            Array.Fill(activeSlots,-1);
            try
            {
                for(int i=0;i<starts.Length;i++)
                {
                    starts[i]=OpenTK.Graphics.OpenGL.GL.GenQuery();
                    ends[i]=OpenTK.Graphics.OpenGL.GL.GenQuery();
                    if(starts[i]==0 || ends[i]==0) throw new InvalidOperationException("OpenGL timestamp queries are unavailable.");
                }
                supported=true;
            }
            catch
            {
                ReleaseQueries();
            }
        }

        public bool Begin(GpuPass pass)
        {
            if(!supported) return false;
            Poll();
            int stage=(int)pass;
            if(activeSlots[stage]>=0) { SkippedSamples++; return false; }
            for(int offset=0;offset<RingSize;offset++)
            {
                int slot=(nextSlot[stage]+offset)%RingSize,index=stage*RingSize+slot;
                if(pending[index]) continue;
                try
                {
                    OpenTK.Graphics.OpenGL.GL.QueryCounter(starts[index],OpenTK.Graphics.OpenGL.QueryCounterTarget.Timestamp);
                    activeSlots[stage]=index;
                    nextSlot[stage]=(slot+1)%RingSize;
                    sampleSequence[index]=++nextSequence;
                    return true;
                }
                catch
                {
                    Disable();
                    return false;
                }
            }
            SkippedSamples++;
            return false;
        }

        public void End(GpuPass pass,bool sampled)
        {
            if(!sampled || !supported) return;
            int stage=(int)pass,index=activeSlots[stage];
            if(index<0) return;
            try
            {
                OpenTK.Graphics.OpenGL.GL.QueryCounter(ends[index],OpenTK.Graphics.OpenGL.QueryCounterTarget.Timestamp);
                pending[index]=true;
                activeSlots[stage]=-1;
            }
            catch { Disable(); }
        }

        private void Poll()
        {
            for(int index=0;index<pending.Length;index++)
            {
                if(!pending[index]) continue;
                try
                {
                    OpenTK.Graphics.OpenGL.GL.GetQueryObject(ends[index],OpenTK.Graphics.OpenGL.GetQueryObjectParam.QueryResultAvailable,out int endAvailable);
                    if(endAvailable==0) continue;
                    OpenTK.Graphics.OpenGL.GL.GetQueryObject(starts[index],OpenTK.Graphics.OpenGL.GetQueryObjectParam.QueryResultAvailable,out int startAvailable);
                    if(startAvailable==0) continue;
                    OpenTK.Graphics.OpenGL.GL.GetQueryObject(starts[index],OpenTK.Graphics.OpenGL.GetQueryObjectParam.QueryResult,out long start);
                    OpenTK.Graphics.OpenGL.GL.GetQueryObject(ends[index],OpenTK.Graphics.OpenGL.GetQueryObjectParam.QueryResult,out long end);
                    int stage=index/RingSize;
                    if(sampleSequence[index]>lastCompletedSequence[stage])
                    {
                        lastMilliseconds[stage]=Math.Max(0,end-start)/1_000_000.0;
                        lastCompletedSequence[stage]=sampleSequence[index];
                        hasSample[stage]=true;
                    }
                    pending[index]=false;
                }
                catch
                {
                    Disable();
                    return;
                }
            }
        }

        public string LastMilliseconds(GpuPass pass)
        {
            int stage=(int)pass;
            return hasSample[stage] ? lastMilliseconds[stage].ToString("F2") : "n/a";
        }

        private void Disable()
        {
            supported=false;
            ReleaseQueries();
            Array.Clear(pending);
            Array.Fill(activeSlots,-1);
        }

        private void ReleaseQueries()
        {
            for(int i=0;i<starts.Length;i++)
            {
                try { if(starts[i]!=0) OpenTK.Graphics.OpenGL.GL.DeleteQuery(starts[i]); } catch { }
                try { if(ends[i]!=0) OpenTK.Graphics.OpenGL.GL.DeleteQuery(ends[i]); } catch { }
                starts[i]=ends[i]=0;
            }
        }

        public void Dispose() => Disable();
    }

    private sealed record GpuTile(MeshRef? Ref, HorizonBatch.Slot? Slot, int MinY, int MaxY, ColumnPos Witness, int Y, bool Volume,int Bytes,bool Lightweight,bool Water,bool Transparent,int OpaqueIndices,int TransparentIndices,byte[]? SampleSteps);
    private sealed record MeshUpload(TileGeometry Mesh,HorizonBatch.Slot Slot,int Written,bool Retried=false);
    private MeshUpload? pendingUpload;
    private readonly MeshRetry uploadRetry=new();
    private readonly ICoreClientAPI api;
    private readonly SurfaceStream stream;
    private readonly Dictionary<HorizonTile, GpuTile> uploaded = [];
    // A null mask is a fully sampled tile, including intentional air.
    private readonly Dictionary<HorizonTile, byte[]?> ready = [];
    private readonly Dictionary<HorizonTile,int[]> versions = [];
    private readonly Dictionary<HorizonTile,byte[]> samples = [];
    private readonly float[] viewProjection = new float[16], horizonProjection=new float[16];
    private readonly Vec3f origin = new();
    private readonly Vec3f eyeOffset=new();
    // The platform's multi-draw API reads one pointer-sized byte offset.
    private readonly int[] indexOffset=new int[IntPtr.Size/sizeof(int)],indexCount=new int[1];
    private readonly float[] frameTimes=new float[120];
    private int frameTimeCount,frameTimeCursor;
    private float lastPrepareMilliseconds,lastRenderMilliseconds;
    private long selectionRebuilds,selectionReuses;
    private IShaderProgram? shader;
    private IShaderProgram? depthShader,transparentShader,shadowShader;
    private IShaderProgram? modelDepthShader,modelColorShader;
    private readonly Dictionary<int,(int Camera,int Geometry)> shaderLocations=[];
    private readonly HorizonBatch? batch;
    private readonly long geometryBudget;
    private readonly HorizonMaterials materials;
    private GpuTimerQueries? gpuTimers;
    internal bool MeasureGpu { get; set; }
    private readonly IRenderer projectionPass;
    private bool distantCloudsWeather;
    private int submissions;
    private bool rendered;
    private bool compiled, disposed;
    private HorizonView? previousView;
    private bool coverageChanged;
    private bool hasTransparent;
    private readonly HashSet<ColumnPos> changedRegions=[];
    private readonly HashSet<HorizonTile> waitingForSpace=[];
    private readonly SpaceRetryQueue spaceRetries=new();
    private bool spaceFreed;
    private long tileBytes;
    private long ReservedBytes=>batch?.ReservedBytes??tileBytes;
    internal static float CloudNear, CloudFar, CloudReach;
    internal static int CloudGridRadius { get; private set; }
    private readonly VoxelModels models;
    private HashSet<HorizonTile>? instanceResidents;
    private readonly HorizonCoverage coverage;
    private readonly HorizonDepth depth=new();
    private readonly HorizonOwnership ownership = new();
    private readonly NativeSections nativeSections;
    private readonly List<HorizonTile> drawList = [];
    public int Distance, Native;
    public void SetTextureSettings(TextureOptimizationSettings settings) => materials.SetTextureSettings(settings);
    public int ProjectionScale { get; private set; }
    internal static float NativeFadeDistance { get; private set; }
    internal static float WaterRadius { get; private set; }
    private int drawn, beyond, farthest;
    private int directCandidates,directDrawn,directRadiusCulls,directFrustumCulls,directNativeCulls;
    private ColumnPos? witness;
    private int witnessY;

    public HorizonRenderer(ICoreClientAPI api, SurfaceStream stream, int distance,VoxelModels models,TextureOptimizationSettings textures,bool distantCloudsWeather)
    {
        this.api = api; this.stream = stream; Distance = distance; this.models=models;
        this.distantCloudsWeather=distantCloudsWeather;
        coverage=new();
        geometryBudget=HorizonBatch.GeometryBudget();
        batch = HorizonBatch.TryCreate(api,geometryBudget);
        api.Event.ReloadShader += LoadShader;
        LoadShader();
        materials = new HorizonMaterials(api,textures);
        models.UseSprite=materials.UseSprite;
        nativeSections=new((ClientMain)api.World,models.RefreshInstances);
        stream.PackGpuMeshes=batch!=null;
        projectionPass = new DummyRenderer { RenderOrder = 0.98, RenderRange = RenderRange, action = _ => PrepareProjection() };
        api.Event.RegisterRenderer(projectionPass, EnumRenderStage.Before, "terravista-projection");
        api.Logger.Notification("TerraVista horizon renderer: {0}, geometry budget {1} MiB.",
            batch != null ? "GPU culling and multi-draw indirect" : "OpenGL tile draws",geometryBudget>>20);
        api.Event.RegisterRenderer(this, EnumRenderStage.Opaque, "terravista-horizon");
        api.Event.RegisterRenderer(this, EnumRenderStage.OIT, "terravista-transparent");
        api.Event.RegisterRenderer(this, EnumRenderStage.ShadowFar, "terravista-shadow-far");
        api.Event.RegisterRenderer(this, EnumRenderStage.ShadowNear, "terravista-shadow-near");
    }
    public double RenderOrder => 0.38;
    public int RenderRange => 100000;

    private bool LoadShader()
    {
        rendered=false;
        shader?.Dispose();
        depthShader?.Dispose(); transparentShader?.Dispose(); shadowShader?.Dispose(); shaderLocations.Clear();
        modelDepthShader?.Dispose(); modelColorShader?.Dispose();
        shader = api.Shader.NewShaderProgram();
        shader.AssetDomain = "terravista";
        shader.VertexShader = api.Shader.NewShader(EnumShaderType.VertexShader);
        shader.FragmentShader = api.Shader.NewShader(EnumShaderType.FragmentShader);
        api.Shader.RegisterFileShaderProgram("terravistahorizon", shader);
        compiled = shader.Compile();
        if (compiled)
        {
            // Specialize the same source per pass. The depth shader should not
            // carry the colour/water shader's register and instruction footprint.
            var source=shader;
            shadowShader=Variant(1,shadowCaster:true);
            transparentShader=Variant(3);
            modelDepthShader=Variant(1,true);
            modelColorShader=Variant(2,true);
            // Indirect draw ranges already distinguish rectangles from models.
            // Direct tile draws can mix both, so they retain the general shader.
            depthShader=Variant(1,batch!=null && modelDepthShader!=null ? false : null);
            shader=Variant(2,batch!=null && modelColorShader!=null ? false : null);
            source.Dispose();
            compiled=depthShader!=null && shadowShader!=null && transparentShader!=null && shader!=null;
        }
        return compiled;

        IShaderProgram? Variant(int pass,bool? model=null,bool shadowCaster=false)
        {
            var program=api.Shader.NewShaderProgram();
            program.AssetDomain="terravista";
            program.VertexShader=api.Shader.NewShader(EnumShaderType.VertexShader);
            program.FragmentShader=api.Shader.NewShader(EnumShaderType.FragmentShader);
            string defines=$"uniform int depthPass;\n#define depthPass {pass}";
            if (model.HasValue) defines+="\n#define TV_MODEL(test) "+(model.Value ? "true" : "false");
            string shadowDefine="uniform int shadowRender;\n#define shadowRender "+(shadowCaster ? "1" : "0");
            program.VertexShader.Code=shader!.VertexShader.Code.Replace("uniform int depthPass;",defines).Replace("uniform int shadowRender;",shadowDefine);
            program.FragmentShader.Code=shader.FragmentShader.Code.Replace("uniform int depthPass;",defines).Replace("uniform int shadowRender;",shadowDefine);
            program.VertexShader.PrefixCode=shader.VertexShader.PrefixCode;
            program.FragmentShader.PrefixCode=shader.FragmentShader.PrefixCode;
            api.Shader.RegisterMemoryShaderProgram("terravista-pass-"+pass+(model==true?"-models":"")+(shadowCaster?"-shadow":""),program);
            // Expanded source alone loses the include metadata used by Use()
            // to upload native climate, season, wind and shadow uniforms.
            if (shadowCaster) ((ShaderProgramBase)program).includes.Add("vertexwarp.vsh");
            else ((ShaderProgramBase)program).includes.UnionWith(((ShaderProgramBase)shader).includes);
            if(!program.Compile()) { program.Dispose(); return null; }
            // Use() binds both shadow maps before our other texture bindings.
            // Keep those automatic bindings on the units we save and restore.
            var units=((ShaderProgramBase)program).textureLocations;
            units["shadowMapFar"]=0;
            units["shadowMapNear"]=1;
            units["liquidDepth"]=14;
            shaderLocations[program.ProgramId]=(OpenTK.Graphics.OpenGL.GL.GetUniformLocation(program.ProgramId,"cameraBlock"),
                OpenTK.Graphics.OpenGL.GL.GetUniformLocation(program.ProgramId,"geometryPage"));
            return program;
        }
    }

    private void PrepareProjection()
    {
        HorizonShadows.RenderDistance = 0;
        NativeFadeDistance = 0;
        WaterRadius = 0;
        CloudReach=0;
        CloudGridRadius=0;
        var view=stream.View;
        if (disposed || !compiled || api.World.Player is not {} player ||
            player.Entity is not {} entity || entity.Pos.Dimension != 0 || view == null) return;
        if (distantCloudsWeather)
        {
            CloudGridRadius=view.CullRadius;
            // Native clouds are rendered before TerraVista's opaque pass. Publish
            // the horizon range in the Before stage so their shader sees it in
            // this frame, instead of only after the distant terrain has rendered.
            var projection=api.Render.CurrentProjectionMatrix;
            float nearPlane=projection[14]/(projection[10]-1);
            float nativeFar=projection[14]/(projection[10]+1);
            CloudNear=nearPlane;
            CloudFar=nativeFar;
            CloudReach=Math.Max(nativeFar,view.CullRadius*1.6f+
                Math.Abs((float)entity.CameraPos.Y)+512f);
        }
        if (drawList.Count > 0 && Distance > Native)
        {
            NativeFadeDistance = Native * 2f + 64;
            WaterRadius = NativeFadeDistance;
            HorizonShadows.RenderDistance = Distance;
        }
    }

    public void SetDistantCloudsWeather(bool enabled) => distantCloudsWeather=enabled;

    public void OnRenderFrame(float dt, EnumRenderStage stage)
    {
        if (disposed || !compiled || shader == null || api.World.Player?.Entity is not {} player) return;
        bool transparent=stage==EnumRenderStage.OIT;
        bool shadow=stage is EnumRenderStage.ShadowFar or EnumRenderStage.ShadowNear;
        if (!transparent && !shadow)
        {
            drawn = beyond = farthest = submissions = 0; witness = null; rendered = false;
            directCandidates=directDrawn=directRadiusCulls=directFrustumCulls=directNativeCulls=0;
        }
        else if (transparent && (!rendered || !hasTransparent)) return;
        if (player.Pos.Dimension != 0 || (transparent ? previousView : stream.View) is not {} view) return;
        var camera = player.CameraPos;
        if (!transparent && !shadow)
        {
            frameTimes[frameTimeCursor]=dt*1000;
            frameTimeCursor=(frameTimeCursor+1)%frameTimes.Length;
            frameTimeCount=Math.Min(frameTimes.Length,frameTimeCount+1);
            // The scene projection includes zoom, aspect ratio and supersampling.
            ProjectionScale=Math.Max(1,(int)MathF.Round(api.Render.FrameHeight*Math.Abs(api.Render.CurrentProjectionMatrix[5])/128))*64;
            if (dt>1f/60) stream.SlowFrame();
            long prepareStart=Stopwatch.GetTimestamp();
            PrepareTiles(view,Math.Clamp((1000.0/60-dt*1000)*0.35,0.25,1.5),dt*1000);
            lastPrepareMilliseconds=(float)Stopwatch.GetElapsedTime(prepareStart).TotalMilliseconds;
        }
        if (drawList.Count==0) return;
        long renderStart=Stopwatch.GetTimestamp();
        Render(view,camera,transparent,shadow);
        if (!transparent && !shadow) lastRenderMilliseconds=(float)Stopwatch.GetElapsedTime(renderStart).TotalMilliseconds;
    }

    private void PrepareTiles(HorizonView view,double budgetMs,double frameMilliseconds)
    {
        var r=api.Render;
        long start = Stopwatch.GetTimestamp();
        uploadRetry.CancelObsolete(view);
        if (!ReferenceEquals(instanceResidents,view.Resident))
        {
            instanceResidents=view.Resident;
            models.PruneInstanceUsers(view.Resident);
            waitingForSpace.RemoveWhere(t=>!view.Resident.Contains(t));
        }
        bool retryProgress=false;
        bool resolved=false;
        for (int i=0;i<12 && models.ResolveNext(out bool published);i++)
        {
            resolved|=published;
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds>=budgetMs*0.6) break;
        }
        if (resolved) stream.ModelsChanged();
        int remainingRecords=HorizonUploadBudget.Bytes(frameMilliseconds)/GeometryTexel.Bytes;
        for (int n=0;n<6 && remainingRecords>0;n++)
        {
            var transfer=pendingUpload;
            bool retried=transfer?.Retried??false;
            TileGeometry g;
            if (transfer!=null) g=transfer.Mesh;
            else
            {
                retried=uploadRetry.TryTake(Environment.TickCount64,out g);
                if(!retried && !stream.TryGetMesh(out g)) break;
            }
            try
            {
                var t = g.Tile;
                if (!view.Resident.Contains(t))
                {
                    if (transfer!=null) { batch!.Release(transfer.Slot); pendingUpload=null; spaceFreed=true; }
                    continue;
                }
                uploaded.TryGetValue(t, out var old);
                // Source labels do not describe completion: an exact survey
                // can fill previously missing columns in a former detail slot.
                // Per-column quality/fidelity protects the existing complete
                // model faces while admitting complete cached replacements.
                if (old!=null && !HorizonOwnership.CanPublish(view,g,ready[t],versions.GetValueOrDefault(t),old.SampleSteps))
                {
                    if (transfer!=null)
                    {
                        if (transfer.Slot!=old.Slot) batch!.Release(transfer.Slot);
                        pendingUpload=null;
                        spaceFreed=true;
                    }
                    if(t!=uploadRetry.Mesh?.Tile) waitingForSpace.Remove(t);
                    continue;
                }
                if (g.SurfaceTriangles > 0)
                {
                    var packed=g.Packed;
                    if (batch!=null && packed==null)
                    {
                        packed=GpuGeometry.Pack(g,models);
                        g=g with { Packed=packed,SourceMesh=null };
                    }
                    int bytes=packed!=null ? packed.Records*GeometryTexel.Bytes : g.Mesh.VerticesCount*40;
                    if (transfer==null && HorizonGeometryBudget.ShouldDeferGrowingMesh(
                        geometryBudget,ReservedBytes,bytes,old?.Bytes??0,g.Lightweight))
                    {
                        stream.Reduce(t);
                        continue;
                    }
                    // Keep the visible mesh intact until its replacement is
                    // uploaded. Released GPU slots retire behind a fence.
                    var slot=transfer?.Slot??batch?.Reserve(packed!.Records);
                    if (batch!=null ? slot==null : tileBytes-(old?.Bytes??0)+bytes>geometryBudget)
                    {
                        stream.Reduce(t);
                        if(waitingForSpace.Add(t)) coverageChanged=true;
                        bool fillsGap=old==null;
                        if(!fillsGap && ready[t] is {} oldMask && g.ColumnCoverage is {} nextMask)
                            for(int i=0;i<oldMask.Length;i++) fillsGap|=oldMask[i]==0 && nextMask[i]>0;
                        uploadRetry.Keep(g,view,fillsGap,Environment.TickCount64);
                        continue;
                    }
                    if (packed!=null)
                    {
                        int first=transfer?.Written??0;
                        int count=Math.Min(packed.Records-first,remainingRecords);
                        slot!.Page.Upload(slot,packed,first,count);
                        remainingRecords-=count;
                        if (first+count<packed.Records)
                        {
                            pendingUpload=new(g,slot,first+count,retried);
                            break;
                        }
                        HorizonBatch.Publish(slot,packed);
                        pendingUpload=null;
                    }
                    var draws=g.DrawData;
                    if (packed==null && draws==null) draws=TileDrawData.Prepare(g.Mesh,models);
                    materials.Include(packed?.Materials??draws!.Materials);
                    bool water=packed?.Water??draws!.Water;
                    bool transparent=packed!=null ? packed.Clusters.Any(c=>c.Direction>=8) : draws!.TransparentIndices>0;
                    uploaded[t] = new(batch == null ? r.UploadMesh(g.Mesh) : null, slot,
                        g.MinY, g.MaxY, g.Witness, g.WitnessY,g.Volumetric,bytes,g.Lightweight,water,transparent,
                        draws?.OpaqueIndices??0,draws?.TransparentIndices??0,g.SampleSteps);
                    if (old?.Slot is {} previous && slot!=previous) batch!.Release(previous);
                    if (old!=null && (old.Bytes>bytes || old.Slot!=slot)) spaceFreed=true;
                    tileBytes+=bytes;
                }
                else
                {
                    uploaded.Remove(t);
                    if (old?.Slot != null) batch!.Release(old.Slot);
                    if (old!=null) spaceFreed=true;
                }
                waitingForSpace.Remove(t);
                retryProgress|=retried || uploadRetry.Mesh?.Tile==t;
                uploadRetry.Published(view,g);
                old?.Ref?.Dispose(); tileBytes-=old?.Bytes??0;
                coverageChanged = true;
                changedRegions.Add(HorizonOwnership.Region(t));
                ready[t] = g.ColumnCoverage;
                if(g.SampleSteps!=null) samples[t]=g.SampleSteps; else samples.Remove(t);
                if (g.Revisions!=null) versions[t]=g.Revisions; else versions.Remove(t);
                if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= budgetMs) break;
            }
            finally
            {
                if (!ReferenceEquals(pendingUpload?.Mesh,g) && !uploadRetry.Holds(g)) g.Packed?.Dispose();
            }
        }
        bool climateChanged=false;
        for (int i=0;i<8 && stream.TryClimate(out var climate);i++)
        {
            coverage.SetClimate(climate.Pos,climate.Data);
            climateChanged=true;
        }
        bool layoutChanged=SelectionChanged(view);
        if (layoutChanged || coverageChanged)
        {
            selectionRebuilds++;
            RebuildSelection(view,layoutChanged);
            coverageChanged = false;
        }
        else
        {
            selectionReuses++;
            if (climateChanged) coverage.Upload(ownership,changedRegions);
        }
        previousView = view;
        if ((spaceFreed || retryProgress) && waitingForSpace.Count>0)
        {
            uploadRetry.Nudge();
            spaceRetries.Reclaimed(view,waitingForSpace);
        }
        for(int retries=0;retries<4 && spaceRetries.TryTake(view,waitingForSpace,uploadRetry.Mesh?.Tile,pendingUpload?.Mesh.Tile,out var tile);retries++)
            stream.Retry(tile);
        spaceFreed=false;
        materials.Prepare(budgetMs>0.3 && Stopwatch.GetElapsedTime(start).TotalMilliseconds<budgetMs);
    }


    private void Render(HorizonView view,Vec3d camera,bool transparent,bool shadow=false)
    {
        var r=api.Render;
        var shader=shadow ? shadowShader! : transparent ? transparentShader! : depthShader!;
        var primary = r.FrameBuffers[(int)EnumFrameBuffer.Primary];
        if (primary.Width <= 0 || primary.Height <= 0) return;
        var active = r.CurrentActiveShader;
        materials.SaveBindings();
        active?.Stop();
        shader.Use();
        bool oldDepthWrite=OpenTK.Graphics.OpenGL.GL.GetBoolean(OpenTK.Graphics.OpenGL.GetPName.DepthWritemask);
        bool oldCull=OpenTK.Graphics.OpenGL.GL.IsEnabled(OpenTK.Graphics.OpenGL.EnableCap.CullFace);
        GpuPass gpuPass=shadow ? GpuPass.Shadow : transparent ? GpuPass.Transparent : GpuPass.Opaque;
        bool gpuSampled=false;
        try
        {
            // The HUD refreshes twice a second. Leave timestamps out of ordinary gameplay.
            gpuSampled=MeasureGpu && (frameTimeCursor & 7)==0 && (gpuTimers??=new()).Begin(gpuPass);
            r.GLEnableDepthTest(); r.GLDepthMask(!transparent); r.GlDisableCullFace();
            SetFrameUniforms(view,camera,shader,primary,!transparent&&!shadow,shadow);
            materials.Bind(shader);
            shader.BindTexture2D("coverageMap",coverage.Texture,13);
            if (!shadow)
            {
                shader.BindTexture2D("liquidDepth",r.FrameBuffers[(int)EnumFrameBuffer.LiquidDepth].DepthTextureId,14);
                shader.BindTexture2D("nativeSections",nativeSections.Texture,15);
            }
            if(shadow)
            {
                var previousMode=batch?.DiagnosticCullMode??HorizonBatch.CullMode.Normal;
                batch?.SetDiagnosticCullMode(HorizonBatch.CullMode.Shadow);
                try { Draw(false); }
                finally { batch?.SetDiagnosticCullMode(previousMode); }
            }
            else if (!transparent)
            {
                shader.BindTexture2D("horizonDepth",coverage.Texture,3);
                depth.Begin(primary.Width,primary.Height);
                try { shader.Uniform("depthPass",1); Draw(false); }
                finally { depth.End(); }
                shader.Stop(); shader=this.shader!; shader.Use();
                SetFrameUniforms(view,camera,shader,primary,false);
                materials.Bind(shader);
                shader.BindTexture2D("coverageMap",coverage.Texture,13);
                shader.BindTexture2D("liquidDepth",r.FrameBuffers[(int)EnumFrameBuffer.LiquidDepth].DepthTextureId,14);
                shader.BindTexture2D("nativeSections",nativeSections.Texture,15);
            }
            if(!shadow)
            {
                shader.BindTexture2D("horizonDepth",depth.Texture,3);
                shader.Uniform("depthPass",transparent?3:2);
                Draw(true);
                rendered=true;
            }

            void Draw(bool color)
            {
                if (batch!=null)
                {
                    var modelProgram=color ? modelColorShader : modelDepthShader;
                    bool split=!shadow && !transparent && modelProgram!=null && batch.HasOpaqueModels;
                    batch.Draw(shader.ProgramId,shaderLocations[shader.ProgramId].Camera,viewProjection,camera,view.CullRadius,nativeSections,!color || !transparent,transparent,
                        primary,r.CurrentProjectionMatrix,eyeOffset,color ? depth.Texture : 0,split ? 0 : -1);
                    submissions+=batch.Submissions;
                    if(split)
                    {
                        var terrainProgram=shader;
                        shader.Stop(); shader=modelProgram!; shader.Use();
                        try
                        {
                            SetFrameUniforms(view,camera,shader,primary,false); materials.Bind(shader);
                            shader.BindTexture2D("coverageMap",coverage.Texture,13);
                            shader.BindTexture2D("liquidDepth",r.FrameBuffers[(int)EnumFrameBuffer.LiquidDepth].DepthTextureId,14);
                            shader.BindTexture2D("nativeSections",nativeSections.Texture,15);
                            shader.BindTexture2D("horizonDepth",color ? depth.Texture : coverage.Texture,3);
                            shader.Uniform("depthPass",color?2:1);
                            batch.Draw(shader.ProgramId,shaderLocations[shader.ProgramId].Camera,viewProjection,camera,view.CullRadius,nativeSections,false,false,
                                primary,r.CurrentProjectionMatrix,eyeOffset,color ? depth.Texture : 0,1);
                            submissions+=batch.Submissions;
                        }
                        finally { shader.Stop(); shader=terrainProgram; shader.Use(); }
                    }
                    return;
                }
                foreach (var t in drawList)
                {
                    var g=uploaded[t];
                    int indices=transparent ? g.TransparentIndices : g.OpaqueIndices;
                    if (indices==0) continue;
                    bool measure=color && !transparent;
                    if(measure) directCandidates++;
                    double near=t.Distance(camera.X,camera.Z);
                    if (near>=view.CullRadius) { if(measure) directRadiusCulls++; continue; }
                    origin.Set((float)(t.X-camera.X),(float)-camera.Y,(float)(t.Z-camera.Z));
                    if (!InFrustum(origin.X,origin.Y+g.MinY,origin.Z,t.Size,g.MaxY-g.MinY))
                    { if(measure) directFrustumCulls++; continue; }
                    if (!shadow && !g.Water && nativeSections.Owns(t,g.MinY,g.MaxY))
                    { if(measure) directNativeCulls++; continue; }
                    shader.Uniform("origin",origin); shader.Uniform("tileStep",t.Step);
                    if (g.OpaqueIndices==0 || g.TransparentIndices==0) r.RenderMesh(g.Ref!);
                    else
                    {
                        indexOffset[0]=transparent ? g.OpaqueIndices*sizeof(int) : 0;
                        indexCount[0]=indices;
                        // A compute-program failure can select tile draws even on
                        // SSBO hardware. Draw from this mesh's own index buffer.
                        ScreenManager.Platform.RenderMesh(g.Ref!,indexOffset,indexCount,1);
                    }
                    if(measure) directDrawn++;
                    submissions++;
                    if (color && (!transparent || g.OpaqueIndices==0)) CountTile(g,near);
                }
            }
        }
        finally
        {
            if (gpuSampled) gpuTimers!.End(gpuPass,true);
            shader.Stop(); materials.Unbind(); r.GLDepthMask(oldDepthWrite);
            if (oldCull) r.GlEnableCullFace();
            active?.Use();
        }
    }

    // Each specialized program receives the same native frame inputs. Refresh
    // ownership once, before the first pass, and reuse it for colour and OIT.
    private void SetFrameUniforms(HorizonView view,Vec3d camera,IShaderProgram shader,FrameBufferRef primary,bool updateNative,bool shadow=false)
    {
        var r=api.Render;
        // Preserve the game's near/far planes and depth buffer. Extending the native
        // projection changes water foam and murkiness, whose shaders normalize depth by zFar.
        // In a native shadow stage the projection stack contains the light's
        // orthographic matrix, the modelview stack contains its view, and
        // CurrentShadowProjectionMatrix already contains their product.
        // Snapshot the projection before asking for modelview: the engine
        // returns the same scratch array for both stack getters.
        var projection=r.CurrentProjectionMatrix;
        float depthProjectionA=projection[10], depthProjectionB=projection[14];
        float nearPlane=depthProjectionB/(depthProjectionA-1);
        float nativeFar=depthProjectionB/(depthProjectionA+1);
        float farPlane=shadow ? nativeFar : Math.Max(nativeFar,view.CullRadius*1.6f+Math.Abs((float)camera.Y)+512);
        shader.Uniform("reversedDepth",depth.ReversedDepth?1:0);
        Array.Copy(projection,horizonProjection,16);
        if(!shadow)
        {
            CloudNear=nearPlane; CloudFar=nativeFar; CloudReach=distantCloudsWeather?farPlane:0;
            horizonProjection[10]=-(farPlane+nearPlane)/(farPlane-nearPlane);
            horizonProjection[14]=-2*farPlane*nearPlane/(farPlane-nearPlane);
        }
        var rotation=shadow ? r.CurrentModelviewMatrix : r.CameraMatrixOriginf;
        // CameraPos is the floating origin, not necessarily the optical eye.
        // Undo the rigid view translation for back-face tests and native range.
        eyeOffset.Set(-(rotation[0]*rotation[12]+rotation[1]*rotation[13]+rotation[2]*rotation[14]),
            -(rotation[4]*rotation[12]+rotation[5]*rotation[13]+rotation[6]*rotation[14]),
            -(rotation[8]*rotation[12]+rotation[9]*rotation[13]+rotation[10]*rotation[14]));
        Mat4f.Multiply(viewProjection,horizonProjection,rotation);
        if(updateNative) nativeSections.Update(camera.X+eyeOffset.X,camera.Y+eyeOffset.Y,camera.Z+eyeOffset.Z,Math.Min(Native,Distance),nativeFar);

        shader.UniformMatrix("view", rotation); shader.UniformMatrix("projection", horizonProjection);
        shader.Uniform("radius", (float)Distance);
        shader.Uniform("modelProjectionScale",(float)ProjectionScale);
        shader.Uniform("overview",view.Overview?1:0);
        shader.Uniform("nativeRadius",(float)Native);
        shader.Uniform("worldBounds",-(float)camera.X,-(float)camera.Z,(float)(view.MapX-camera.X),(float)(view.MapZ-camera.Z));
        shader.Uniform("coverageCamera",(float)(camera.X-ownership.X),(float)(camera.Z-ownership.Z));
        shader.Uniform("pooled", batch != null ? 1 : 0);
        OpenTK.Graphics.OpenGL.GL.Uniform1(shaderLocations[shader.ProgramId].Geometry,HorizonBatch.GeometryUnit);
        if (batch!=null)
            shader.Uniform("cameraOffset",(float)(camera.X-Math.Floor(camera.X)),(float)camera.Y,(float)(camera.Z-Math.Floor(camera.Z)));
        if (shadow) return;
        shader.Uniform("eyeOffset",eyeOffset);
        shader.Uniform("nativePlanes",nearPlane,nativeFar);
        shader.Uniform("fogColor", api.Ambient.BlendedFogColor);
        shader.Uniform("fogMin", view.Overview ? 0f : api.Ambient.BlendedFogMin);
        shader.Uniform("fogDensity", view.Overview ? 0f : api.Ambient.BlendedFogDensity);
        // fogandlight.vsh makes Use() supply the game's flat fog, local fog
        // volumes, dynamic lights and night vision. Overview only suppresses fog.
        if (view.Overview)
        {
            shader.Uniform("flatFogDensity",0f);
            shader.Uniform("fogSphereQuantity",0);
        }
        shader.Uniform("ambientLight",api.Ambient.BlendedAmbientColor[0],api.Ambient.BlendedAmbientColor[1],api.Ambient.BlendedAmbientColor[2]);
        shader.Uniform("outdoorLight",models.Sunlight(Math.Clamp(api.World.SunBrightness,0,31))/255f);
        int localClimate=((ClientMain)api.World).WorldMap.GetClimate((int)camera.X,(int)camera.Z);
        shader.Uniform("fallbackClimate",(float)((localClimate>>16)&255),(float)((localClimate>>8)&255));
        shader.Uniform("waterPhase",r.ShaderUniforms.WaterStillCounter,r.ShaderUniforms.WaterFlowCounter,r.ShaderUniforms.WaterWaveCounter);
        shader.Uniform("rainIntensity",distantCloudsWeather?TerraVistaSystem.RainIntensity:0f);
        shader.Uniform("waterWind",r.ShaderUniforms.WindWaveCounter,
            api.Settings.Bool["wavingStuff"] ? r.ShaderUniforms.WaterWaveIntensity : 0f);
        shader.Uniform("sunPosition",r.ShaderUniforms.SunPosition3D);
        shader.Uniform("reflectColor",api.World.Calendar.ReflectColor);
        shader.Uniform("sunSpecular",r.ShaderUniforms.SunSpecularIntensity);
        shader.Uniform("windSpeed",r.ShaderUniforms.WindSpeed);
        shader.Uniform("foamOrigin",r.ShaderUniforms.PlayerPosForFoam);
        shader.Uniform("nativeCamera",(float)(camera.X-nativeSections.X*32),(float)(camera.Z-nativeSections.Z*32));
        shader.Uniform("depthProjection",depthProjectionA,depthProjectionB);
        shader.Uniform("frameSize",(float)primary.Width,(float)primary.Height);
    }

    private void CountTile(GpuTile tile, double near)
    {
        drawn++;
        if (near <= Native) return;
        beyond++;
        if (near >= farthest)
        {
            farthest = (int)near; witness = tile.Witness; witnessY = tile.Y;
        }
    }

    private bool SelectionChanged(HorizonView view)
    {
        var previous=previousView;
        // Plans are immutable. Mesh arrivals and evictions independently set coverageChanged.
        if (ReferenceEquals(previous,view)) return false;
        if(previous==null || previous.Overview!=view.Overview || previous.Bounds!=view.Bounds ||
            !previous.HasSameSelectedTiles(view)) return true;
        foreach(var tile in ready.Keys)
        {
            if(previous.Refines(tile)!=view.Refines(tile)) return true;
            var position=ColumnPos.At(tile.X,tile.Z);
            var oldParent=previous.SurveyTile(position);
            var newParent=view.SurveyTile(position);
            if(oldParent!=newParent || previous.Refines(oldParent)!=view.Refines(newParent)) return true;
        }
        return false;
    }

    private void RebuildSelection(HorizonView view,bool layoutChanged)
    {
        var changed=ownership.SelectRenderable(view,ready,versions,samples,uploaded.ContainsKey,changedRegions,
            layoutChanged,waitingForSpace.Count>0,Release);
        drawList.Clear();
        foreach (var tile in ownership.Owners)
            if (uploaded.ContainsKey(tile)) drawList.Add(tile);
        // Preserve front-to-back order inside each GPU page as well as the
        // fallback path, allowing early depth testing to suppress overdraw.
        drawList.Sort((a,b)=>a.DistanceSquared(view.CenterX,view.CenterZ).CompareTo(b.DistanceSquared(view.CenterX,view.CenterZ)));
        hasTransparent=drawList.Any(t=>uploaded[t].Transparent);
        void Release(HorizonTile t)
        {
            ready.Remove(t);
            versions.Remove(t);
            samples.Remove(t);
            if (!uploaded.Remove(t,out var g)) return;
            stream.Evicted(t);
            spaceFreed=true;
            tileBytes-=g.Bytes;
            g.Ref?.Dispose();
            if (g.Slot!=null) batch!.Release(g.Slot);
        }
        coverage.Upload(ownership,changed);
        changedRegions.Clear();
        if (batch != null) batch.SetSelection(drawList.Select(t =>
        {
            var g = uploaded[t];
            return new HorizonBatch.Item(t,g.Slot!);
        }));
    }

    private bool InFrustum(float x, float y, float z, float size, float height)
    {
        var m = viewProjection;
        for (int axis = 0; axis < 3; axis++)
        for (int sign = -1; sign <= 1; sign += 2)
        {
            float a = m[3] + sign*m[axis], b = m[7] + sign*m[axis+4], c = m[11] + sign*m[axis+8];
            if (a*(a > 0 ? x+size : x) + b*(b > 0 ? y+height : y) + c*(c > 0 ? z+size : z)
                + m[15] + sign*m[12+axis] < 0) return false;
        }
        return true;
    }

    // Report the widest sampled footprint in the published column. Pure volume
    // meshes operate on individual blocks even after coplanar faces are merged.
    internal (int TileStep,int ProfileStep) RenderedDetail(int cx,int cz)
    {
        int x=cx-(ownership.X>>5), z=cz-(ownership.Z>>5);
        if ((uint)x>=ownership.Width || (uint)z>=ownership.Height) return default;
        int step=ownership.Steps[z*ownership.Width+x],size=step*32;
        if (step==0 || !uploaded.TryGetValue(new(cx*32 & -size,cz*32 & -size,size),out var mesh)) return default;
        return (step,mesh.SampleSteps?[(cz & (step-1))*step+(cx & (step-1))] ?? (mesh.Volume ? 1 : 0));
    }

    public string Statistics()
    {
        HorizonBatch.VisibilityStats gpuVisibility=default;
        bool hasGpuVisibility=false;
        if (batch != null && rendered && api.World.Player?.Entity is {} player)
        {
            drawn = beyond = farthest = 0; witness = null;
            var cam = player.CameraPos;
            gpuVisibility=batch.Inspect(t => CountTile(uploaded[t], t.Distance(cam.X, cam.Z)));
            hasGpuVisibility=true;
        }
        string evidence = "none";
        if (witness is {} p)
        {
            var chunk = api.World.BlockAccessor.GetChunk(p.X, Math.Max(0, witnessY-1) >> 5, p.Z);
            evidence = $"{p.X},{p.Z} {(chunk == null ? "unloaded" : "loaded")}";
        }
        long rectangles=0,modelFaces=0;
        foreach (var tile in uploaded.Values)
            if (tile.Slot is {} slot)
                foreach (var cluster in slot.Clusters)
                    if (cluster.FirstRecord<0) modelFaces+=cluster.Count/6; else rectangles+=cluster.Count/6;
        string visibility=hasGpuVisibility
            ? $"GPU clusters={gpuVisibility.Clusters}, draw={gpuVisibility.Drawn}, culled back/radius/frustum/depth/native={gpuVisibility.Backface}/{gpuVisibility.Radius}/{gpuVisibility.Frustum}/{gpuVisibility.Depth}/{gpuVisibility.Native}, mode={batch!.DiagnosticCullMode}"
            : $"direct tiles={directCandidates}, draw={directDrawn}, culled radius/frustum/native={directRadiusCulls}/{directFrustumCulls}/{directNativeCulls}";
        return $"native={Native}, horizon={Distance} blocks | stages cache={stream.Restored}, requests={stream.PendingRequests}, pending columns={stream.PendingColumns}, pending meshes={stream.PendingMeshes}, built={stream.MeshBuilds} ({stream.MeshBuildMicroseconds/1000} ms cumulative), uploaded tiles={uploaded.Count}, owned columns={ownership.OwnedColumns}, owners={drawList.Count}, {visibility} | drawn={drawn}, wholly beyond={beyond}, " +
            $"farthest near edge={farthest} blocks, surface chunk={evidence}, texture cache={materials.Cache.Statistics}, sampled sprites={materials.SampledSprites}, palette={materials.PaletteKiB} KiB, " +
            $"selection calls={batch?.SelectionCalls ?? 0}, uploads={batch?.SelectionUploads ?? 0}, unchanged={batch?.SelectionUnchanged ?? 0}, upload bytes={batch?.SelectionUploadBytes ?? 0} (cumulative since renderer creation), " +
            $"mode={(batch != null ? "GPU indirect" : "tile draws")}, submissions={submissions}, textured materials={materials.Count}, voxel tiles={drawList.Count(t=>uploaded[t].Volume)}, baked models={models.Count}, substituted faces={models.MissingFaces}, mixed LOD={drawList.Count(t=>uploaded[t].Volume && t.Step>1)}, native sections={nativeSections.Count}, climate patches={coverage.ClimateCount}, owned columns={ownership.OwnedColumns}, GPU quads={batch?.UsedBytes>>20}/{ReservedBytes>>20} MiB used/reserved (budget {geometryBudget>>20} MiB), resident mesh={tileBytes>>20} MiB, cube quads={rectangles}, model quads={modelFaces}, decoded={stream.CacheBytes>>20} MiB, pending GPU={waitingForSpace.Count}, overview={previousView?.Overview}";
    }

    internal string DebugStatistics()
    {
        Span<float> recent=stackalloc float[120];
        frameTimes.AsSpan(0,frameTimeCount).CopyTo(recent);
        recent[..frameTimeCount].Sort();
        float p95=frameTimeCount==0 ? 0 : recent[Math.Clamp((int)Math.Ceiling(frameTimeCount*0.95)-1,0,frameTimeCount-1)];
        int step1=0,step2=0,step4=0,step8=0,step16=0;
        foreach(var tile in uploaded.Values)
        {
            if(tile.SampleSteps==null) continue;
            foreach(byte sample in tile.SampleSteps) switch(sample)
            {
                case 1: step1++; break;
                case 2: step2++; break;
                case 4: step4++; break;
                case 8: step8++; break;
                case 16: step16++; break;
            }
        }
        string gpuTiming=gpuTimers==null ? "GPU timings pending" : gpuTimers.Supported
            ? $"GPU ms opaque/OIT/shadow={gpuTimers.LastMilliseconds(GpuPass.Opaque)}/{gpuTimers.LastMilliseconds(GpuPass.Transparent)}/{gpuTimers.LastMilliseconds(GpuPass.Shadow)} | skipped samples={gpuTimers.SkippedSamples}"
            : "GPU timer queries unavailable";
        return $"Frame p95/max={p95:F1}/{(frameTimeCount==0?0:recent[frameTimeCount-1]):F1} ms | prepare/draw CPU={lastPrepareMilliseconds:F1}/{lastRenderMilliseconds:F1} ms | {gpuTiming}\n"+
            $"GPU geometry={batch?.UsedBytes>>20}/{ReservedBytes>>20}/{geometryBudget>>20} MiB used/reserved/budget | reserve failures={batch?.FailedReservations??0} | resident CPU mesh={tileBytes>>20} MiB\n"+
            $"Tiles={uploaded.Count} | visible owners={drawList.Count} | covered columns={ownership.OwnedColumns} | selection rebuild/reuse={selectionRebuilds}/{selectionReuses} | sampled profile cells 1/2/4/8/16={step1}/{step2}/{step4}/{step8}/{step16}\n"+
            $"Queues mesh/request/column/GPU-wait={stream.PendingMeshes}/{stream.PendingRequests}/{stream.PendingColumns}/{waitingForSpace.Count} | decoded={stream.CacheBytes>>20} MiB | mesh builds={stream.MeshBuilds}, total={stream.MeshBuildMicroseconds/1000} ms";
    }

    internal bool SetCullDiagnosticMode(string mode)
    {
        if(batch==null) return false;
        var selected=mode switch
        {
            "normal"=>HorizonBatch.CullMode.Normal,
            "no-depth"=>HorizonBatch.CullMode.NoDepth,
            "no-native"=>HorizonBatch.CullMode.NoNative,
            "no-occlusion"=>HorizonBatch.CullMode.NoOcclusion,
            "force-visible"=>HorizonBatch.CullMode.ForceVisible,
            _=>(HorizonBatch.CullMode?)null
        };
        if(selected==null) return false;
        batch.SetDiagnosticCullMode(selected.Value);
        rendered=false;
        return true;
    }

    public void Dispose()
    {
        if (disposed) return;
        HorizonShadows.RenderDistance=0;
        disposed = true; api.Event.ReloadShader -= LoadShader; CloudReach=0; CloudGridRadius=0;
        NativeFadeDistance = 0;
        WaterRadius = 0;
        api.Event.UnregisterRenderer(projectionPass, EnumRenderStage.Before);
        api.Event.UnregisterRenderer(this, EnumRenderStage.Opaque);
        api.Event.UnregisterRenderer(this, EnumRenderStage.OIT);
        api.Event.UnregisterRenderer(this, EnumRenderStage.ShadowFar);
        api.Event.UnregisterRenderer(this, EnumRenderStage.ShadowNear);
        foreach (var mesh in uploaded.Values) mesh.Ref?.Dispose();
        pendingUpload?.Mesh.Packed?.Dispose();
        pendingUpload=null;
        uploadRetry.Dispose();
        uploaded.Clear(); gpuTimers?.Dispose(); batch?.Dispose(); nativeSections.Dispose(); coverage.Dispose(); depth.Dispose(); models.UseSprite=null; materials.Dispose(); shader?.Dispose();
        depthShader?.Dispose(); transparentShader?.Dispose(); shadowShader?.Dispose();
        modelDepthShader?.Dispose(); modelColorShader?.Dispose();
    }
}
