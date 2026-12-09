using OpenTK.Graphics.OpenGL;

namespace TerraVista.Tests;

// Deferred readback of a small, fixed screen patch while the camera is still.
// The full-resolution horizon depth excludes sky and requires the same surface
// to be present in both frames. In TAAU mode, the current low-resolution
// reactive marker separates cutout foliage from dark opaque shadow candidates.
internal sealed class TemporalFrames : IDisposable
{
    private const int W=256,H=128,N=W*H,ColorBytes=N*4*sizeof(float),DepthBytes=N*sizeof(float);
    private static readonly string[] Categories=["reactive-cutout","dark-opaque-proxy","other-opaque"];
    private readonly int fbo=GL.GenFramebuffer();
    private readonly Stack<int> free=[];
    private readonly List<int> buffers=[];
    private readonly Queue<Job> pending=[];
    private readonly StreamWriter csv,summary;
    private readonly float[] colors=new float[N*4],depths=new float[N],previousColors=new float[N*4],previousDepth=new float[N];
    private readonly float[][] deltas=Enumerable.Range(0,Categories.Length).Select(_=>new float[N]).ToArray();
    private readonly int[] samples=new int[Categories.Length],changed=new int[Categories.Length],maxima=new int[Categories.Length];
    private readonly long[] sums=new long[Categories.Length];
    private int bufferBytes;
    private float[] lowColors=[],lowNormals=[],lowPositions=[];
    private int pairs,eligibleTotal,matchedTotal,unmatchedTotal,dropped,taaSamples,stableDepthFrames,warmupFrames;
    private bool hasPrevious,disposed;
    private Job previous;
    private double lastFlush;

    private readonly record struct Job(int Buffer,IntPtr Fence,int Frame,int Width,int Height,int RoiX,int RoiY,
        double X,double Y,double Z,float Pitch,float Yaw,int Fov,float Projection,string Stage,
        int LowX,int LowY,int LowWidth,int LowHeight,int LowFullWidth,int LowFullHeight,
        float JitterX,float JitterY,bool TaaU);

    public TemporalFrames(string output)
    {
        csv=File.CreateText(Path.Combine(output,"temporal-frames.csv"));
        csv.WriteLine("frame,previous_frame,stage,fov,projection_y,category,stable_depth_pixels,mean_max_channel_delta_255,p95_max_channel_delta_255,changed_over_8_fraction,max_channel_delta_255,unmatched_lowres_pixels");
        summary=File.CreateText(Path.Combine(output,"temporal-audit-summary.txt"));
        summary.AutoFlush=true;
        summary.WriteLine("Reactive pixels are identified by TerraVista's current TAAU cutout marker. Dark opaque is a luminance proxy, not a confirmed shadow label.");
        summary.WriteLine("Measurement starts after eight consecutive stationary samples with at least 512 horizon pixels and at least 90% unchanged depth coverage; each measured pixel must also preserve depth between the pair.");
    }

    public void Capture(int frame,int primaryFramebuffer,int width,int height,int exactDepth,
        int resolvedHistory,int currentColorTexture,int currentNormalTexture,int currentPositionTexture,
        int taaWidth,int taaHeight,float jitterX,float jitterY,double x,double y,double z,float pitch,float yaw,
        int fov,float projection,string stage)
    {
        if(width<W || height<H) return;
        bool taaU=resolvedHistory>0 && currentColorTexture>0 && currentNormalTexture>0 &&
            currentPositionTexture>0 && taaWidth>0 && taaHeight>0;
        int roiX=(width-W)/2,roiY=(height-H)/2;
        int lx=0,ly=0,lw=0,lh=0;
        if(taaU)
        {
            lx=Math.Clamp((int)Math.Floor(roiX*(double)taaWidth/width)-1,0,taaWidth-1);
            ly=Math.Clamp((int)Math.Floor(roiY*(double)taaHeight/height)-1,0,taaHeight-1);
            int right=Math.Clamp((int)Math.Ceiling((roiX+W)*(double)taaWidth/width)+1,lx+1,taaWidth);
            int top=Math.Clamp((int)Math.Ceiling((roiY+H)*(double)taaHeight/height)+1,ly+1,taaHeight);
            lw=right-lx; lh=top-ly;
            int lowPixels=lw*lh;
            if(lowColors.Length<lowPixels*4)
            {
                lowColors=new float[lowPixels*4]; lowNormals=new float[lowPixels*4];
                lowPositions=new float[lowPixels*2];
            }
        }
        int lowPixelCount=lw*lh;
        int required=ColorBytes+DepthBytes+(taaU?lowPixelCount*10*sizeof(float):0);
        EnsureBuffers(required);
        Poll();
        if(!free.TryPop(out int buffer)) { dropped++; return; }

        int oldPack=GL.GetInteger(GetPName.PixelPackBufferBinding);
        int oldRead=GL.GetInteger(GetPName.ReadFramebufferBinding);
        int oldReadBuffer=GL.GetInteger(GetPName.ReadBuffer);
        try
        {
            GL.BindBuffer(BufferTarget.PixelPackBuffer,buffer);
            if(taaU) ReadTexture(resolvedHistory,roiX,roiY,W,H,PixelFormat.Rgba,IntPtr.Zero);
            else ReadFramebuffer(primaryFramebuffer,roiX,roiY,W,H,PixelFormat.Rgba,IntPtr.Zero);
            ReadTexture(exactDepth,roiX,roiY,W,H,PixelFormat.Red,(IntPtr)ColorBytes);
            if(taaU)
            {
                int lowColorOffset=ColorBytes+DepthBytes;
                int lowNormalOffset=lowColorOffset+lowPixelCount*4*sizeof(float);
                int lowPositionOffset=lowNormalOffset+lowPixelCount*4*sizeof(float);
                ReadTexture(currentColorTexture,lx,ly,lw,lh,PixelFormat.Rgba,(IntPtr)lowColorOffset);
                ReadTexture(currentNormalTexture,lx,ly,lw,lh,PixelFormat.Rgba,(IntPtr)lowNormalOffset);
                ReadTexture(currentPositionTexture,lx,ly,lw,lh,PixelFormat.Rg,(IntPtr)lowPositionOffset);
            }
            var fence=GL.FenceSync(SyncCondition.SyncGpuCommandsComplete,WaitSyncFlags.None);
            pending.Enqueue(new(buffer,fence,frame,width,height,roiX,roiY,x,y,z,pitch,yaw,fov,projection,stage,
                lx,ly,lw,lh,taaWidth,taaHeight,jitterX,jitterY,taaU));
        }
        catch
        {
            free.Push(buffer);
            throw;
        }
        finally
        {
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,oldRead);
            GL.ReadBuffer((ReadBufferMode)oldReadBuffer);
            GL.BindBuffer(BufferTarget.PixelPackBuffer,oldPack);
        }
    }

    private void ReadFramebuffer(int framebuffer,int x,int y,int w,int h,PixelFormat format,IntPtr offset)
    {
        GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,framebuffer);
        GL.ReadBuffer(ReadBufferMode.ColorAttachment0);
        GL.ReadPixels(x,y,w,h,format,PixelType.Float,offset);
    }

    private void ReadTexture(int texture,int x,int y,int w,int h,PixelFormat format,IntPtr offset)
    {
        GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,fbo);
        GL.FramebufferTexture2D(FramebufferTarget.ReadFramebuffer,FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D,texture,0);
        GL.ReadBuffer(ReadBufferMode.ColorAttachment0);
        GL.ReadPixels(x,y,w,h,format,PixelType.Float,offset);
    }

    private void EnsureBuffers(int size)
    {
        if(size<=bufferBytes) return;
        int oldPack=GL.GetInteger(GetPName.PixelPackBufferBinding);
        GL.Finish();
        foreach(var job in pending) GL.DeleteSync(job.Fence);
        pending.Clear(); free.Clear();
        foreach(int old in buffers) GL.DeleteBuffer(old);
        buffers.Clear(); bufferBytes=size;
        try
        {
            for(int i=0;i<4;i++)
            {
                int buffer=GL.GenBuffer();
                GL.BindBuffer(BufferTarget.PixelPackBuffer,buffer);
                GL.BufferData(BufferTarget.PixelPackBuffer,bufferBytes,IntPtr.Zero,BufferUsageHint.StreamRead);
                buffers.Add(buffer); free.Push(buffer);
            }
        }
        finally { GL.BindBuffer(BufferTarget.PixelPackBuffer,oldPack); }
    }

    private void Poll(bool wait=false)
    {
        int oldPack=GL.GetInteger(GetPName.PixelPackBufferBinding);
        try
        {
            while(pending.TryPeek(out var job))
            {
                WaitSyncStatus status;
                do
                {
                    status=GL.ClientWaitSync(job.Fence,ClientWaitSyncFlags.None,wait?1_000_000:0);
                    if(!wait || status!=WaitSyncStatus.TimeoutExpired) break;
                } while(true);
                if(status==WaitSyncStatus.TimeoutExpired) break;
                if(status==WaitSyncStatus.WaitFailed) throw new InvalidOperationException("Temporal audit readback fence failed.");
                pending.Dequeue(); GL.DeleteSync(job.Fence);
                GL.BindBuffer(BufferTarget.PixelPackBuffer,job.Buffer);
                GL.GetBufferSubData(BufferTarget.PixelPackBuffer,IntPtr.Zero,ColorBytes,colors);
                GL.GetBufferSubData(BufferTarget.PixelPackBuffer,(IntPtr)ColorBytes,DepthBytes,depths);
                int lowPixels=job.LowWidth*job.LowHeight;
                if(job.TaaU)
                {
                    int colorOffset=ColorBytes+DepthBytes;
                    int normalOffset=colorOffset+lowPixels*4*sizeof(float);
                    int positionOffset=normalOffset+lowPixels*4*sizeof(float);
                    GL.GetBufferSubData(BufferTarget.PixelPackBuffer,(IntPtr)colorOffset,lowPixels*4*sizeof(float),lowColors);
                    GL.GetBufferSubData(BufferTarget.PixelPackBuffer,(IntPtr)normalOffset,lowPixels*4*sizeof(float),lowNormals);
                    GL.GetBufferSubData(BufferTarget.PixelPackBuffer,(IntPtr)positionOffset,lowPixels*2*sizeof(float),lowPositions);
                }
                Analyze(job);
                free.Push(job.Buffer);
            }
        }
        finally { GL.BindBuffer(BufferTarget.PixelPackBuffer,oldPack); }
        double now=Environment.TickCount64/1000d;
        if(now-lastFlush>1) { csv.Flush(); summary.Flush(); lastFlush=now; }
    }

    private void Analyze(Job job)
    {
        Array.Clear(samples); Array.Clear(changed); Array.Clear(sums); Array.Clear(maxima);
        int eligible=0,matched=0,unmatchedNow=0,unchangedDepth=0;
        bool comparable=hasPrevious && job.Frame>previous.Frame &&
            Math.Abs(job.X-previous.X)+Math.Abs(job.Y-previous.Y)+Math.Abs(job.Z-previous.Z)<.001 &&
            Math.Abs(job.Pitch-previous.Pitch)+Math.Abs(job.Yaw-previous.Yaw)<.00001 &&
            job.Fov==previous.Fov && Math.Abs(job.Projection-previous.Projection)<.0001f &&
            job.Stage==previous.Stage && job.Width==previous.Width && job.Height==previous.Height &&
            job.TaaU==previous.TaaU;

        for(int py=0;py<H;py++) for(int px=0;px<W;px++)
        {
            int p=py*W+px,at=p*4;
            float depth=depths[p];
            if(!float.IsFinite(depth) || depth<=0 || depth>=1e20f) continue;
            eligible++;
            bool sameDepth=comparable && previousDepth[p]>0 && Math.Abs(previousDepth[p]-depth)<=.01f;
            if(sameDepth) unchangedDepth++;
            byte category=2;
            float luminance=0;
            if(job.TaaU)
            {
                double screenX=job.RoiX+px+.5,screenY=job.RoiY+py+.5;
                double lowPx=screenX*job.LowFullWidth/job.Width+job.JitterX*.5*job.LowFullWidth-.5-job.LowX;
                double lowPy=screenY*job.LowFullHeight/job.Height+job.JitterY*.5*job.LowFullHeight-.5-job.LowY;
                int firstX=(int)Math.Floor(lowPx),firstY=(int)Math.Floor(lowPy);
                float tolerance=Math.Max(.25f,2*depth/(Math.Max(1,job.LowFullHeight)*job.Projection));
                float best=float.PositiveInfinity;
                int bestAt=-1;
                for(int oy=0;oy<2;oy++) for(int ox=0;ox<2;ox++)
                {
                    int sx=firstX+ox,sy=firstY+oy;
                    if((uint)sx>=job.LowWidth || (uint)sy>=job.LowHeight) continue;
                    int q=sy*job.LowWidth+sx,qa=q*4,qp=q*2;
                    float currentDepth=lowPositions[qp];
                    if(!float.IsFinite(currentDepth) || currentDepth<=0 || Math.Abs(currentDepth-depth)>tolerance || lowColors[qa+3]<.5f) continue;
                    float delta=Math.Abs(currentDepth-depth);
                    if(delta<best) { best=delta; bestAt=q; }
                }
                if(bestAt<0) { unmatchedNow++; continue; }
                matched++;
                int selected=bestAt*4;
                if(lowNormals[selected+3]>.5f) category=0;
                luminance=.2126f*Tone(lowColors[selected])+.7152f*Tone(lowColors[selected+1])+.0722f*Tone(lowColors[selected+2]);
                if(category!=0 && luminance<.23f) category=1;
            }
            if(job.TaaU) taaSamples++;
            if(sameDepth && (!job.TaaU || colors[at+3]>0 && previousColors[at+3]>0))
            {
                int delta=Delta(colors[at],colors[at+1],colors[at+2],previousColors[at],previousColors[at+1],previousColors[at+2]);
                samples[category]++; sums[category]+=delta; deltas[category][samples[category]-1]=delta;
                if(delta>8) changed[category]++;
                maxima[category]=Math.Max(maxima[category],delta);
            }
        }

        eligibleTotal+=eligible; matchedTotal+=matched; unmatchedTotal+=unmatchedNow;
        stableDepthFrames=comparable && eligible>=512 && unchangedDepth>=.9*eligible ? stableDepthFrames+1 : 0;
        if(comparable && stableDepthFrames>=8)
        {
            pairs++;
            for(int c=0;c<Categories.Length;c++)
            {
                int n=samples[c];
                if(n==0) continue;
                Array.Sort(deltas[c],0,n);
                float p95=deltas[c][(int)Math.Ceiling(.95*n)-1];
                csv.WriteLine(FormattableString.Invariant($"{job.Frame},{previous.Frame},{job.Stage},{job.Fov},{job.Projection:F6},{Categories[c]},{n},{sums[c]/(double)n:F4},{p95:F4},{changed[c]/(double)n:F6},{maxima[c]},{unmatchedNow}"));
            }
        }
        else warmupFrames++;
        colors.CopyTo(previousColors,0); depths.CopyTo(previousDepth,0);
        previous=job; hasPrevious=true;
        summary.WriteLine(FormattableString.Invariant($"frame={job.Frame} stage={job.Stage} taaU={job.TaaU} fov={job.Fov} framebuffer={job.Width}x{job.Height} eligible_depth={eligible} unchanged_depth={unchangedDepth} stable_depth_frames={stableDepthFrames} matched_lowres={matched} unmatched_lowres={unmatchedNow}"));
    }

    private static float Tone(float x)=>Math.Max(0,x)/(1+Math.Max(0,x));
    private static int Delta(float r,float g,float b,float pr,float pg,float pb)
    {
        static int Channel(float x,float y)=>(int)MathF.Round(Math.Abs(Tone(x)-Tone(y))*255);
        return Math.Max(Channel(r,pr),Math.Max(Channel(g,pg),Channel(b,pb)));
    }

    public void Dispose()
    {
        if(disposed) return;
        GL.Finish(); Poll(wait:true);
        summary.WriteLine($"comparable_frame_pairs={pairs} warmup_frames={warmupFrames}");
        summary.WriteLine($"eligible_depth_observations={eligibleTotal} matched_lowres_observations={matchedTotal} unmatched_lowres_observations={unmatchedTotal} dropped_readbacks={dropped} taa_samples={taaSamples}");
        summary.WriteLine("A/B runs should use the same save snapshot, route, flight start, camera path and game settings; the script records the mod package separately in its run folder.");
        summary.Flush(); csv.Flush(); summary.Dispose(); csv.Dispose();
        foreach(int buffer in buffers) GL.DeleteBuffer(buffer);
        buffers.Clear(); free.Clear(); GL.DeleteFramebuffer(fbo); disposed=true;
    }
}
