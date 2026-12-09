using OpenTK.Graphics.OpenGL;

namespace TerraVista.Tests;

// Deferred readback of a small, fixed screen patch while the camera is still.
// The full-resolution horizon depth excludes sky and requires the same surface
// to be present in both frames.
internal sealed class TemporalFrames : IDisposable
{
    private const int W=256,H=128,N=W*H,ColorBytes=N*4*sizeof(float),DepthBytes=N*sizeof(float);
    private static readonly string[] Categories=["dark-opaque-proxy","other-opaque"];
    private readonly int fbo=GL.GenFramebuffer();
    private readonly Stack<int> free=[];
    private readonly List<int> buffers=[];
    private readonly Queue<Job> pending=[];
    private readonly StreamWriter csv,summary;
    private readonly float[] colors=new float[N*4],depths=new float[N],previousColors=new float[N*4],previousDepth=new float[N];
    private readonly float[][] deltas=Enumerable.Range(0,Categories.Length).Select(_=>new float[N]).ToArray();
    private readonly int[] samples=new int[Categories.Length],changed=new int[Categories.Length],maxima=new int[Categories.Length];
    private readonly long[] sums=new long[Categories.Length];
    private int bufferBytes,pairs,eligibleTotal,dropped,stableDepthFrames,warmupFrames;
    private bool hasPrevious,disposed;
    private Job previous;
    private double lastFlush;

    private readonly record struct Job(int Buffer,IntPtr Fence,int Frame,int Width,int Height,int RoiX,int RoiY,
        double X,double Y,double Z,float Pitch,float Yaw,int Fov,float Projection,string Stage);

    public TemporalFrames(string output)
    {
        csv=File.CreateText(Path.Combine(output,"temporal-frames.csv"));
        csv.WriteLine("frame,previous_frame,stage,fov,projection_y,category,stable_depth_pixels,mean_max_channel_delta_255,p95_max_channel_delta_255,changed_over_8_fraction,max_channel_delta_255");
        summary=File.CreateText(Path.Combine(output,"temporal-audit-summary.txt"));
        summary.AutoFlush=true;
        summary.WriteLine("Dark opaque is a luminance proxy, not a confirmed shadow label.");
        summary.WriteLine("Measurement starts after eight consecutive stationary samples with at least 512 horizon pixels and at least 90% unchanged depth coverage; each measured pixel must also preserve depth between the pair.");
    }

    public void Capture(int frame,int primaryFramebuffer,int width,int height,int exactDepth,
        double x,double y,double z,float pitch,float yaw,int fov,float projection,string stage)
    {
        if(width<W || height<H) return;
        int roiX=(width-W)/2,roiY=(height-H)/2;
        EnsureBuffers(ColorBytes+DepthBytes);
        Poll();
        if(!free.TryPop(out int buffer)) { dropped++; return; }

        int oldPack=GL.GetInteger(GetPName.PixelPackBufferBinding);
        int oldRead=GL.GetInteger(GetPName.ReadFramebufferBinding);
        int oldReadBuffer=GL.GetInteger(GetPName.ReadBuffer);
        try
        {
            GL.BindBuffer(BufferTarget.PixelPackBuffer,buffer);
            ReadFramebuffer(primaryFramebuffer,roiX,roiY,W,H,PixelFormat.Rgba,IntPtr.Zero);
            ReadTexture(exactDepth,roiX,roiY,W,H,PixelFormat.Red,(IntPtr)ColorBytes);
            var fence=GL.FenceSync(SyncCondition.SyncGpuCommandsComplete,WaitSyncFlags.None);
            pending.Enqueue(new(buffer,fence,frame,width,height,roiX,roiY,x,y,z,pitch,yaw,fov,projection,stage));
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
        int eligible=0,unchangedDepth=0;
        bool comparable=hasPrevious && job.Frame>previous.Frame &&
            Math.Abs(job.X-previous.X)+Math.Abs(job.Y-previous.Y)+Math.Abs(job.Z-previous.Z)<.001 &&
            Math.Abs(job.Pitch-previous.Pitch)+Math.Abs(job.Yaw-previous.Yaw)<.00001 &&
            job.Fov==previous.Fov && Math.Abs(job.Projection-previous.Projection)<.0001f &&
            job.Stage==previous.Stage && job.Width==previous.Width && job.Height==previous.Height;

        for(int p=0;p<N;p++)
        {
            int at=p*4;
            float depth=depths[p];
            if(!float.IsFinite(depth) || depth<=0 || depth>=1e20f) continue;
            eligible++;
            bool sameDepth=comparable && previousDepth[p]>0 && Math.Abs(previousDepth[p]-depth)<=.01f;
            if(sameDepth) unchangedDepth++;
            float luminance=.2126f*Tone(colors[at])+.7152f*Tone(colors[at+1])+.0722f*Tone(colors[at+2]);
            int category=luminance<.23f ? 0 : 1;
            if(sameDepth && colors[at+3]>0 && previousColors[at+3]>0)
            {
                int delta=Delta(colors[at],colors[at+1],colors[at+2],previousColors[at],previousColors[at+1],previousColors[at+2]);
                samples[category]++; sums[category]+=delta; deltas[category][samples[category]-1]=delta;
                if(delta>8) changed[category]++;
                maxima[category]=Math.Max(maxima[category],delta);
            }
        }

        eligibleTotal+=eligible;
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
                csv.WriteLine(FormattableString.Invariant($"{job.Frame},{previous.Frame},{job.Stage},{job.Fov},{job.Projection:F6},{Categories[c]},{n},{sums[c]/(double)n:F4},{p95:F4},{changed[c]/(double)n:F6},{maxima[c]}"));
            }
        }
        else warmupFrames++;
        colors.CopyTo(previousColors,0); depths.CopyTo(previousDepth,0);
        previous=job; hasPrevious=true;
        summary.WriteLine(FormattableString.Invariant($"frame={job.Frame} stage={job.Stage} fov={job.Fov} framebuffer={job.Width}x{job.Height} eligible_depth={eligible} unchanged_depth={unchangedDepth} stable_depth_frames={stableDepthFrames}"));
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
        summary.WriteLine($"eligible_depth_observations={eligibleTotal} dropped_readbacks={dropped}");
        summary.WriteLine("A/B runs should use the same save snapshot, route, flight start, camera path and game settings; the script records the mod package separately in its run folder.");
        summary.Flush(); csv.Flush(); summary.Dispose(); csv.Dispose();
        foreach(int buffer in buffers) GL.DeleteBuffer(buffer);
        buffers.Clear(); free.Clear(); GL.DeleteFramebuffer(fbo); disposed=true;
    }
}
