using OpenTK.Graphics.OpenGL;

namespace TerraVista.Tests;

// Small deferred readbacks during the stationary zoom phase. Only compare
// pixels whose measured surface depth and camera are unchanged; moving
// foliage/lighting and streaming can still contribute to colour differences.
internal sealed class TemporalFrames : IDisposable
{
    private const int W=256,H=128,N=W*H,ColorBytes=N*4;
    private readonly int fbo=GL.GenFramebuffer();
    private readonly Stack<int> free=[];
    private readonly Queue<(int Buffer,IntPtr Fence,int Frame,double X,double Y,double Z,float Pitch,float Yaw)> pending=[];
    private readonly byte[] pixels=new byte[ColorBytes];
    private readonly float[] depths=new float[N],previousDepth=new float[N];
    private readonly byte[] previous=new byte[ColorBytes];
    private readonly StreamWriter csv;
    private (int Frame,double X,double Y,double Z,float Pitch,float Yaw)? last;
    public TemporalFrames(string output)
    {
        csv=File.CreateText(Path.Combine(output,"temporal-frames.csv"));
        csv.WriteLine("frame,previous_frame,stable_pixels,mean_max_channel_delta_255,changed_over_8_fraction,max_rgb_delta_255");
        int old=GL.GetInteger(GetPName.PixelPackBufferBinding);
        for(int i=0;i<4;i++)
        {
            int b=GL.GenBuffer(); GL.BindBuffer(BufferTarget.PixelPackBuffer,b);
            GL.BufferData(BufferTarget.PixelPackBuffer,ColorBytes+N*sizeof(float),IntPtr.Zero,BufferUsageHint.StreamRead); free.Push(b);
        }
        GL.BindBuffer(BufferTarget.PixelPackBuffer,old);
    }
    public void Capture(int frame,int framebuffer,int width,int height,int depth,double x,double y,double z,float pitch,float yaw)
    {
        int pack=GL.GetInteger(GetPName.PixelPackBufferBinding),read=GL.GetInteger(GetPName.ReadFramebufferBinding);
        int readBuffer=GL.GetInteger(GetPName.ReadBuffer);
        try
        {
            while(pending.TryPeek(out var job))
            {
                var status=GL.ClientWaitSync(job.Fence,ClientWaitSyncFlags.None,0);
                if(status==WaitSyncStatus.TimeoutExpired) break;
                if(status==WaitSyncStatus.WaitFailed) throw new Exception("Temporal readback fence failed");
                pending.Dequeue(); GL.DeleteSync(job.Fence); GL.BindBuffer(BufferTarget.PixelPackBuffer,job.Buffer);
                GL.GetBufferSubData(BufferTarget.PixelPackBuffer,IntPtr.Zero,ColorBytes,pixels);
                GL.GetBufferSubData(BufferTarget.PixelPackBuffer,(IntPtr)ColorBytes,N*sizeof(float),depths);
                if(last is {} a && job.Frame==a.Frame+1 && Math.Abs(a.X-job.X)+Math.Abs(a.Y-job.Y)+Math.Abs(a.Z-job.Z)<0.001 &&
                    Math.Abs(a.Pitch-job.Pitch)+Math.Abs(a.Yaw-job.Yaw)<0.00001)
                {
                    int stable=0,changed=0,max=0; long sum=0;
                    for(int p=0;p<N;p++)
                    {
                        if(depths[p]<=0 || depths[p]>1e20 || Math.Abs(depths[p]-previousDepth[p])>0.01f) continue;
                        int d=0;
                        for(int c=0;c<3;c++) d=Math.Max(d,Math.Abs(pixels[p*4+c]-previous[p*4+c]));
                        stable++; sum+=d; max=Math.Max(max,d); if(d>8) changed++;
                    }
                    if(stable>0) csv.WriteLine(FormattableString.Invariant($"{job.Frame},{a.Frame},{stable},{sum/(double)stable:F4},{changed/(double)stable:F6},{max}"));
                }
                pixels.CopyTo(previous,0); depths.CopyTo(previousDepth,0);
                last=(job.Frame,job.X,job.Y,job.Z,job.Pitch,job.Yaw); free.Push(job.Buffer);
            }
            if(!free.TryPop(out int buffer)) return;
            GL.BindBuffer(BufferTarget.PixelPackBuffer,buffer);
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,framebuffer);
            GL.ReadBuffer(ReadBufferMode.ColorAttachment0);
            GL.ReadPixels((width-W)/2,(height-H)/2,W,H,PixelFormat.Rgba,PixelType.UnsignedByte,IntPtr.Zero);
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,fbo);
            GL.FramebufferTexture2D(FramebufferTarget.ReadFramebuffer,FramebufferAttachment.ColorAttachment0,TextureTarget.Texture2D,depth,0);
            GL.ReadBuffer(ReadBufferMode.ColorAttachment0);
            GL.ReadPixels((width-W)/2,(height-H)/2,W,H,PixelFormat.Red,PixelType.Float,(IntPtr)ColorBytes);
            pending.Enqueue((buffer,GL.FenceSync(SyncCondition.SyncGpuCommandsComplete,WaitSyncFlags.None),frame,x,y,z,pitch,yaw));
        }
        finally
        {
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,read); GL.ReadBuffer((ReadBufferMode)readBuffer);
            GL.BindBuffer(BufferTarget.PixelPackBuffer,pack);
        }
    }
    public void Dispose()
    {
        csv.Dispose(); foreach(int b in free) GL.DeleteBuffer(b);
        while(pending.TryDequeue(out var p)) { GL.DeleteSync(p.Fence); GL.DeleteBuffer(p.Buffer); }
        GL.DeleteFramebuffer(fbo);
    }
}
