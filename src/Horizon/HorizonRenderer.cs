using System.Diagnostics;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;

namespace TerraVista;

internal sealed class HorizonRenderer : IRenderer
{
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
    private IShaderProgram? shader;
    private IShaderProgram? depthShader,transparentShader;
    private IShaderProgram? modelDepthShader,modelColorShader;
    private readonly Dictionary<int,(int Camera,int Geometry)> shaderLocations=[];
    private readonly HorizonBatch? batch;
    private readonly long geometryBudget;
    private readonly HorizonMaterials materials;
    private readonly IRenderer projectionPass;
    private readonly IRenderer skyPass;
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
    private readonly VoxelModels models;
    private readonly HorizonCoverage coverage;
    private readonly HorizonDepth depth=new();
    private HorizonTaau? taau;
    private bool taauEnabled=true,taauFailed;
    public void SetTaau(bool enabled)
    {
        if(taauEnabled==enabled) return;
        taauEnabled=enabled; taau?.Dispose(); taau=null; taauFailed=false;
    }
    private readonly HorizonOwnership ownership = new();
    private readonly NativeSections nativeSections;
    private readonly List<HorizonTile> drawList = [];
    public int Distance, Native;
    public void SetTextureSettings(TextureOptimizationSettings settings) => materials.SetTextureSettings(settings);
    public int ProjectionScale { get; private set; }
    internal static float NativeFadeDistance { get; private set; }
    internal static float WaterRadius { get; private set; }
    private int drawn, beyond, farthest;
    private ColumnPos? witness;
    private int witnessY;

    public HorizonRenderer(ICoreClientAPI api, SurfaceStream stream, int distance,VoxelModels models,TextureOptimizationSettings textures)
    {
        this.api = api; this.stream = stream; Distance = distance; this.models=models;
        coverage=new(api.World.BlockAccessor.MapSizeY);
        api.Event.ReloadShader += LoadShader;
        LoadShader();
        materials = new HorizonMaterials(api,textures);
        models.UseSprite=materials.UseSprite;
        nativeSections=new((ClientMain)api.World);
        geometryBudget=HorizonBatch.GeometryBudget();
        batch = HorizonBatch.TryCreate(api,geometryBudget);
        stream.PackGpuMeshes=batch!=null;
        projectionPass = new DummyRenderer { RenderOrder = 0.98, RenderRange = RenderRange, action = _ => PrepareProjection() };
        api.Event.RegisterRenderer(projectionPass, EnumRenderStage.Before, "terravista-projection");
        skyPass=new DummyRenderer { RenderOrder=0.25, RenderRange=RenderRange, action=_=>
        {
            if (compiled && drawList.Count>0 && stream.View is {Overview:false} && api.World.Player?.Entity?.Pos.Dimension==0)
                materials.SampleSky(api.Render.FrameBuffers[(int)EnumFrameBuffer.Primary]);
        }};
        api.Event.RegisterRenderer(skyPass,EnumRenderStage.Opaque,"terravista-sky");
        api.Logger.Notification("TerraVista horizon renderer: {0}.", batch != null ? "GPU culling and multi-draw indirect" : "OpenGL tile draws");
        api.Event.RegisterRenderer(this, EnumRenderStage.Opaque, "terravista-horizon");
        api.Event.RegisterRenderer(this, EnumRenderStage.OIT, "terravista-transparent");
    }
    public double RenderOrder => 0.38;
    public int RenderRange => 100000;

    private bool LoadShader()
    {
        taau?.Dispose(); taau=null; taauFailed=false;
        rendered=false;
        shader?.Dispose();
        depthShader?.Dispose(); transparentShader?.Dispose(); shaderLocations.Clear();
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
            depthShader=Variant(1);
            transparentShader=Variant(3);
            modelDepthShader=Variant(1,true);
            modelColorShader=Variant(2,true);
            shader=Variant(2);
            source.Dispose();
            compiled=depthShader!=null && transparentShader!=null && shader!=null;
        }
        return compiled;

        IShaderProgram? Variant(int pass,bool model=false)
        {
            var program=api.Shader.NewShaderProgram();
            program.AssetDomain="terravista";
            program.VertexShader=api.Shader.NewShader(EnumShaderType.VertexShader);
            program.FragmentShader=api.Shader.NewShader(EnumShaderType.FragmentShader);
            program.VertexShader.Code=shader!.VertexShader.Code.Replace("uniform int depthPass;",$"uniform int depthPass;\n#define depthPass {pass}");
            program.FragmentShader.Code=shader.FragmentShader.Code.Replace("uniform int depthPass;",$"uniform int depthPass;\n#define depthPass {pass}");
            program.VertexShader.PrefixCode=shader.VertexShader.PrefixCode;
            program.FragmentShader.PrefixCode=shader.FragmentShader.PrefixCode;
            if(model)
            {
                program.VertexShader.Code=program.VertexShader.Code
                    .Replace("bool model=(flags&(1<<28))!=0;","const bool model=true;")
                    .Replace("bool nativeModel=firstRecord<0;","const bool nativeModel=true;");
                program.FragmentShader.Code=program.FragmentShader.Code
                    .Replace("bool model=(modelFlags & (1<<28))!=0;","const bool model=true;");
            }
            api.Shader.RegisterMemoryShaderProgram("terravista-pass-"+pass+(model?"-models":""),program);
            // Expanded source alone loses the include metadata used by Use()
            // to upload native climate, season, wind and shadow uniforms.
            ((ShaderProgramBase)program).includes.UnionWith(((ShaderProgramBase)shader).includes);
            if(!program.Compile()) { program.Dispose(); return null; }
            // Use() binds both shadow maps before our other texture bindings.
            // Keep those automatic bindings on the units we save and restore.
            var units=((ShaderProgramBase)program).textureLocations;
            units["shadowMapFar"]=0;
            units["shadowMapNear"]=1;
            shaderLocations[program.ProgramId]=(OpenTK.Graphics.OpenGL.GL.GetUniformLocation(program.ProgramId,"cameraBlock"),
                OpenTK.Graphics.OpenGL.GL.GetUniformLocation(program.ProgramId,"geometryPage"));
            return program;
        }
    }

    private void PrepareProjection()
    {
        NativeFadeDistance = 0;
        WaterRadius = 0;
        CloudReach=0;
        if (disposed || !compiled || api.World.Player?.Entity?.Pos.Dimension != 0 || stream.View == null) return;
        if (drawList.Count > 0 && Distance > Native) { NativeFadeDistance = Native * 2f + 64; WaterRadius=NativeFadeDistance; }
    }

    public void OnRenderFrame(float dt, EnumRenderStage stage)
    {
        if (disposed || !compiled || shader == null || api.World.Player?.Entity is not {} player) return;
        bool transparent=stage==EnumRenderStage.OIT;
        if (!transparent) { drawn = beyond = farthest = submissions = 0; witness = null; rendered = false; }
        else if (!rendered || !hasTransparent) return;
        if (player.Pos.Dimension != 0 || (transparent ? previousView : stream.View) is not {} view) { taau?.Reset(); return; }
        var camera = player.CameraPos;
        if (!transparent)
        {
            // The scene projection includes zoom, aspect ratio and supersampling.
            ProjectionScale=Math.Max(1,(int)MathF.Round(api.Render.FrameHeight*Math.Abs(api.Render.CurrentProjectionMatrix[5])/128))*64;
            if (dt>1f/60) stream.SlowFrame();
            PrepareTiles(view,Math.Clamp((1000.0/60-dt*1000)*0.35,0.25,1.5));
        }
        if (drawList.Count==0) { taau?.Reset(); return; }
        Render(view,camera,transparent);
    }

    private void PrepareTiles(HorizonView view,double budgetMs)
    {
        var r=api.Render;
        long start = Stopwatch.GetTimestamp();
        uploadRetry.CancelObsolete(view);
        waitingForSpace.RemoveWhere(t=>!view.Resident.Contains(t));
        bool retryProgress=false;
        bool resolved=false;
        for (int i=0;i<12 && models.ResolveNext(out bool published);i++)
        {
            resolved|=published;
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds>=budgetMs*0.6) break;
        }
        if (resolved) stream.ModelsChanged();
        int remainingRecords=(budgetMs<0.6 ? 128 : 512)*1024/GeometryTexel.Bytes;
        for (int n=0;n<3 && remainingRecords>0;n++)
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
                    if (transfer==null && !g.Lightweight && bytes>32768 && ReservedBytes>geometryBudget-(80L<<20) && bytes>(old?.Bytes??0))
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
                coverage.SetHeights(t,g.ColumnHeights);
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
        if (previousView?.Selected != view.Selected || coverageChanged)
        {
            RebuildSelection(view);
            coverageChanged = false;
        }
        else if (climateChanged) coverage.Upload(ownership,changedRegions);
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

    private void Render(HorizonView view,Vec3d camera,bool transparent)
    {
        var r=api.Render;
        var shader=transparent ? transparentShader! : depthShader!;
        var primary = r.FrameBuffers[(int)EnumFrameBuffer.Primary];
        if (primary.Width <= 0 || primary.Height <= 0) return;
        var active = r.CurrentActiveShader;
        materials.SaveBindings();
        active?.Stop();
        shader.Use();
        bool oldDepthWrite=OpenTK.Graphics.OpenGL.GL.GetBoolean(OpenTK.Graphics.OpenGL.GetPName.DepthWritemask);
        bool oldCull=OpenTK.Graphics.OpenGL.GL.IsEnabled(OpenTK.Graphics.OpenGL.EnableCap.CullFace);
        try
        {
            bool temporal=!transparent && taauEnabled && !taauFailed && depth.ReversedDepth;
            if(temporal)
            {
                try
                {
                    taau??=new HorizonTaau(api);
                    taau.Prepare(primary.Width,primary.Height,camera,r.CurrentProjectionMatrix[5]);
                }
                catch(Exception e)
                {
                    taau?.Dispose(); taau=null; taauFailed=true; temporal=false;
                    api.Logger.Warning("TerraVista TAAU disabled for this session: {0}",e.Message);
                }
            }
            r.GLEnableDepthTest(); r.GLDepthMask(!transparent); r.GlDisableCullFace();
            SetFrameUniforms(view,camera,shader,primary,!transparent);
            materials.Bind(shader);
            shader.BindTexture2D("coverageMap",coverage.Texture,13);
            shader.BindTexture2D("liquidDepth",r.FrameBuffers[(int)EnumFrameBuffer.LiquidDepth].DepthTextureId,14);
            shader.BindTexture2D("nativeSections",nativeSections.Texture,15);
            if (!transparent)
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
            shader.BindTexture2D("horizonDepth",depth.Texture,3);
            shader.Uniform("depthPass",transparent?3:2);
            if(temporal)
            {
                shader.Uniform("taauLow",1);
                shader.Uniform("taauJitter",taau!.JitterX,taau.JitterY);
                shader.Uniform("renderSize",(float)taau.Width,(float)taau.Height);
                taau.Begin();
                try { Draw(true); }
                finally { taau.End(); }
                shader.Stop();
                taau.Resolve(depth.Texture,r.CameraMatrixOriginf,r.CurrentProjectionMatrix,viewProjection,camera,Native);
                shader.Use();
            }
            else Draw(true);
            rendered=true;

            void Draw(bool color)
            {
                if (batch!=null)
                {
                    var modelProgram=color ? modelColorShader : modelDepthShader;
                    bool split=!transparent && modelProgram!=null;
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
                            if(color && temporal)
                            {
                                shader.Uniform("taauLow",1); shader.Uniform("taauJitter",taau!.JitterX,taau.JitterY);
                                shader.Uniform("renderSize",(float)taau.Width,(float)taau.Height);
                            }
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
                    double near=t.Distance(camera.X,camera.Z);
                    if (near>=view.CullRadius) continue;
                    origin.Set((float)(t.X-camera.X),(float)-camera.Y,(float)(t.Z-camera.Z));
                    if (!InFrustum(origin.X,origin.Y+g.MinY,origin.Z,t.Size,g.MaxY-g.MinY)) continue;
                    if (!g.Water && nativeSections.Owns(t,g.MinY,g.MaxY)) continue;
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
                    submissions++;
                    if (color && (!transparent || g.OpaqueIndices==0)) CountTile(g,near);
                }
            }
        }
        finally
        {
            shader.Stop(); materials.Unbind(); r.GLDepthMask(oldDepthWrite);
            if (oldCull) r.GlEnableCullFace();
            active?.Use();
        }
    }

    // Each specialized program receives the same native frame inputs. Refresh
    // ownership once, before the first pass, and reuse it for colour and OIT.
    private void SetFrameUniforms(HorizonView view,Vec3d camera,IShaderProgram shader,FrameBufferRef primary,bool updateNative)
    {
        var r=api.Render;
        // Preserve the game's near/far planes and depth buffer. Extending the native
        // projection changes water foam and murkiness, whose shaders normalize depth by zFar.
        var projection=r.CurrentProjectionMatrix;
        float nearPlane=projection[14]/(projection[10]-1);
        float nativeFar=projection[14]/(projection[10]+1);
        float farPlane=Math.Max(nativeFar,view.CullRadius*1.6f+Math.Abs((float)camera.Y)+512);
        shader.Uniform("reversedDepth",depth.ReversedDepth?1:0);
        shader.Uniform("taauLow",0);
        shader.Uniform("taauJitter",0f,0f);
        shader.Uniform("renderSize",(float)primary.Width,(float)primary.Height);
        CloudNear=nearPlane; CloudFar=nativeFar; CloudReach=farPlane;
        Array.Copy(projection,horizonProjection,16);
        horizonProjection[10]=-(farPlane+nearPlane)/(farPlane-nearPlane);
        horizonProjection[14]=-2*farPlane*nearPlane/(farPlane-nearPlane);
        var rotation=r.CameraMatrixOriginf;
        // CameraPos is the floating origin, not necessarily the optical eye.
        // Undo the rigid view translation for back-face tests and native range.
        eyeOffset.Set(-(rotation[0]*rotation[12]+rotation[1]*rotation[13]+rotation[2]*rotation[14]),
            -(rotation[4]*rotation[12]+rotation[5]*rotation[13]+rotation[6]*rotation[14]),
            -(rotation[8]*rotation[12]+rotation[9]*rotation[13]+rotation[10]*rotation[14]));
        Mat4f.Multiply(viewProjection,horizonProjection,rotation);
        if(updateNative) nativeSections.Update(camera.X+eyeOffset.X,camera.Y+eyeOffset.Y,camera.Z+eyeOffset.Z,Math.Min(Native,Distance),nativeFar);

        shader.UniformMatrix("view", rotation); shader.UniformMatrix("projection", horizonProjection);
        shader.Uniform("eyeOffset",eyeOffset);
        shader.Uniform("nativePlanes",nearPlane,nativeFar);
        shader.Uniform("underwater",r.ShaderUniforms.CameraUnderwater);
        shader.Uniform("fogColor", api.Ambient.BlendedFogColor);
        shader.Uniform("skySize",materials.SkyReady ? (float)HorizonMaterials.SkyWidth : 0f,(float)HorizonMaterials.SkyHeight);
        shader.Uniform("fogMin", view.Overview ? 0f : api.Ambient.BlendedFogMin);
        shader.Uniform("fogDensity", view.Overview ? 0f : api.Ambient.BlendedFogDensity);
        shader.Uniform("fogLayer", view.Overview ? 0f : r.ShaderUniforms.FlagFogDensity, r.ShaderUniforms.FlatFogStartYPos - (float)camera.Y);
        shader.Uniform("ambientLight",api.Ambient.BlendedAmbientColor[0],api.Ambient.BlendedAmbientColor[1],api.Ambient.BlendedAmbientColor[2]);
        shader.Uniform("outdoorLight",models.Sunlight(Math.Clamp(api.World.SunBrightness,0,31))/255f);
        shader.Uniform("sun", r.ShaderUniforms.LightPosition3D);
        float shadow=r.ShaderUniforms.DropShadowIntensity;
        shader.Uniform("terrainLight",api.Settings.Int["shadowMapQuality"]>0 ? 0.34f+(1-shadow)/8 : 0.45f,
            1+Math.Max(0,2*shadow-1.66f)/1.5f);
        shader.Uniform("radius", (float)Distance);
        shader.Uniform("modelProjectionScale",(float)ProjectionScale);
        shader.Uniform("overview",view.Overview?1:0);
        shader.Uniform("worldBounds",new Vec4f(-(float)camera.X,-(float)camera.Z,(float)(view.MapX-camera.X),(float)(view.MapZ-camera.Z)));
        int localClimate=((ClientMain)api.World).WorldMap.GetClimate((int)camera.X,(int)camera.Z);
        shader.Uniform("fallbackClimate",(float)((localClimate>>16)&255),(float)((localClimate>>8)&255));
        shader.Uniform("waterPhase",r.ShaderUniforms.WaterStillCounter,r.ShaderUniforms.WaterFlowCounter,r.ShaderUniforms.WaterWaveCounter);
        shader.Uniform("rainIntensity",TerraVistaSystem.RainIntensity);
        shader.Uniform("waterWind",r.ShaderUniforms.WindWaveCounter,
            api.Settings.Bool["wavingStuff"] ? r.ShaderUniforms.WaterWaveIntensity : 0f);
        shader.Uniform("sunPosition",r.ShaderUniforms.SunPosition3D);
        shader.Uniform("reflectColor",api.World.Calendar.ReflectColor);
        shader.Uniform("sunSpecular",r.ShaderUniforms.SunSpecularIntensity);
        var murk=r.ShaderUniforms.WaterMurkColor;
        shader.Uniform("murkColor",murk.X,murk.Y,murk.Z);
        shader.Uniform("windSpeed",r.ShaderUniforms.WindSpeed);
        shader.Uniform("foamOrigin",r.ShaderUniforms.PlayerPosForFoam);
        shader.Uniform("pooled", batch != null ? 1 : 0);
        OpenTK.Graphics.OpenGL.GL.Uniform1(shaderLocations[shader.ProgramId].Geometry,HorizonBatch.GeometryUnit);
        shader.Uniform("nativeCamera",(float)(camera.X-nativeSections.X*32),(float)(camera.Z-nativeSections.Z*32));
        shader.Uniform("depthProjection",projection[10],projection[14]);
        shader.Uniform("frameSize",(float)primary.Width,(float)primary.Height);
        shader.Uniform("nativeRadius",(float)Native);
        shader.Uniform("coverageCamera",(float)(camera.X-ownership.X),(float)(camera.Z-ownership.Z));
        shader.Uniform("terrainHeightScale",(float)coverage.HeightScale);
        if (batch!=null)
            shader.Uniform("cameraOffset",(float)(camera.X-Math.Floor(camera.X)),(float)camera.Y,(float)(camera.Z-Math.Floor(camera.Z)));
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

    private void RebuildSelection(HorizonView view)
    {
        var changed=ownership.SelectRenderable(view,ready,versions,samples,uploaded.ContainsKey,changedRegions,
            previousView?.Selected!=view.Selected,waitingForSpace.Count>0,Release);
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
            coverage.SetHeights(t,null);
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
        if (batch != null && rendered && api.World.Player?.Entity is {} player)
        {
            drawn = beyond = farthest = 0; witness = null;
            var cam = player.CameraPos;
            batch.Inspect(t => CountTile(uploaded[t], t.Distance(cam.X, cam.Z)));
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
        return $"native={Native}, horizon={Distance} blocks | drawn={drawn}, wholly beyond={beyond}, " +
            $"TAAU={(!taauEnabled ? "off" : taauFailed || !depth.ReversedDepth ? "fallback" : taau==null ? "pending" : $"{taau.Width}x{taau.Height}")}, " +
            $"farthest near edge={farthest} blocks, surface chunk={evidence}, texture cache={materials.Cache.Statistics}, sampled sprites={materials.SampledSprites}, palette={materials.PaletteKiB} KiB, " +
            $"selection calls={batch?.SelectionCalls ?? 0}, uploads={batch?.SelectionUploads ?? 0}, unchanged={batch?.SelectionUnchanged ?? 0}, upload bytes={batch?.SelectionUploadBytes ?? 0} (cumulative since renderer creation), " +
            $"mode={(batch != null ? "GPU indirect" : "tile draws")}, submissions={submissions}, textured materials={materials.Count}, voxel tiles={drawList.Count(t=>uploaded[t].Volume)}, baked models={models.Count}, substituted faces={models.MissingFaces}, mixed LOD={drawList.Count(t=>uploaded[t].Volume && t.Step>1)}, native sections={nativeSections.Count}, climate patches={coverage.ClimateCount}, owned columns={ownership.OwnedColumns}, GPU terrain={ReservedBytes>>20} MiB, resident mesh={tileBytes>>20} MiB, cube quads={rectangles}, model quads={modelFaces}, decoded={stream.CacheBytes>>20} MiB, pending GPU={waitingForSpace.Count}, overview={previousView?.Overview}";
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true; api.Event.ReloadShader -= LoadShader; CloudReach=0;
        NativeFadeDistance = 0;
        WaterRadius = 0;
        api.Event.UnregisterRenderer(projectionPass, EnumRenderStage.Before);
        api.Event.UnregisterRenderer(skyPass, EnumRenderStage.Opaque);
        api.Event.UnregisterRenderer(this, EnumRenderStage.Opaque);
        api.Event.UnregisterRenderer(this, EnumRenderStage.OIT);
        foreach (var mesh in uploaded.Values) mesh.Ref?.Dispose();
        pendingUpload?.Mesh.Packed?.Dispose();
        pendingUpload=null;
        uploadRetry.Dispose();
        uploaded.Clear(); batch?.Dispose(); nativeSections.Dispose(); coverage.Dispose(); depth.Dispose(); models.UseSprite=null; materials.Dispose(); shader?.Dispose();
        depthShader?.Dispose(); transparentShader?.Dispose();
        modelDepthShader?.Dispose(); modelColorShader?.Dispose();
        taau?.Dispose();
    }
}
