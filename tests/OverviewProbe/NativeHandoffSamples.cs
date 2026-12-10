using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;

namespace TerraVista.Tests;

// Pair primary depth on either side of the opaque LOD pass. An overwrite
// is a candidate: a foreground section may still be waiting for native data.
internal sealed class NativeHandoffSamples(ICoreClientAPI api,string directory) : IDisposable
{
    private const int Width=256, Rows=3, Count=Width*Rows;
    private readonly float[] depths=new float[2*Count];
    private readonly List<string> results=["time_s,phase,near_native_pixels,lod_closer_by_half_block"];
    private int buffer,framebuffer,width,height;
    private IntPtr fence;
    private double next,time;
    private string phase="";
    private float projectionA,projectionB,maxDepth;
    private bool sampled;

    public void Before(double now,string currentPhase)
    {
        if(now<next) return;
        if(fence!=IntPtr.Zero)
        {
            var status=GL.ClientWaitSync(fence,ClientWaitSyncFlags.None,0);
            if(status==WaitSyncStatus.TimeoutExpired) return;
            if(status==WaitSyncStatus.WaitFailed) throw new InvalidOperationException("Native handoff readback failed");
            Collect();
        }
        var primary=api.Render.FrameBuffers[(int)EnumFrameBuffer.Primary];
        if(primary.Width<Width || primary.Height<8) return;
        next=now+1;
        time=now; phase=currentPhase; framebuffer=primary.FboId; width=primary.Width; height=primary.Height;
        var p=api.Render.CurrentProjectionMatrix;
        projectionA=p[10]; projectionB=p[14];
        maxDepth=Math.Min(api.Settings.Int["viewDistance"],.70f*projectionB/(projectionA+1));
        SampleRows(0);
        sampled=true;
    }

    public void After()
    {
        if(!sampled) return;
        SampleRows(Count);
        fence=GL.FenceSync(SyncCondition.SyncGpuCommandsComplete,WaitSyncFlags.None);
        sampled=false;
    }

    private void SampleRows(int offset)
    {
        int oldBuffer=GL.GetInteger(GetPName.PixelPackBufferBinding);
        int oldFramebuffer=GL.GetInteger(GetPName.ReadFramebufferBinding);
        int rowLength=GL.GetInteger(GetPName.PackRowLength);
        int skipRows=GL.GetInteger(GetPName.PackSkipRows),skipPixels=GL.GetInteger(GetPName.PackSkipPixels);
        try
        {
            if(buffer==0)
            {
                buffer=GL.GenBuffer(); GL.BindBuffer(BufferTarget.PixelPackBuffer,buffer);
                GL.BufferData(BufferTarget.PixelPackBuffer,depths.Length*sizeof(float),IntPtr.Zero,BufferUsageHint.StreamRead);
            }
            else GL.BindBuffer(BufferTarget.PixelPackBuffer,buffer);
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,framebuffer);
            GL.PixelStore(PixelStoreParameter.PackRowLength,0); GL.PixelStore(PixelStoreParameter.PackSkipRows,0);
            GL.PixelStore(PixelStoreParameter.PackSkipPixels,0);
            for(int i=0;i<Rows;i++)
                GL.ReadPixels((width-Width)/2,height*(i+1)/8,Width,1,PixelFormat.DepthComponent,PixelType.Float,
                    (IntPtr)((offset+i*Width)*sizeof(float)));
        }
        finally
        {
            GL.PixelStore(PixelStoreParameter.PackRowLength,rowLength); GL.PixelStore(PixelStoreParameter.PackSkipRows,skipRows);
            GL.PixelStore(PixelStoreParameter.PackSkipPixels,skipPixels);
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,oldFramebuffer);
            GL.BindBuffer(BufferTarget.PixelPackBuffer,oldBuffer);
        }
    }

    private void Collect()
    {
        int previous=GL.GetInteger(GetPName.PixelPackBufferBinding);
        GL.BindBuffer(BufferTarget.PixelPackBuffer,buffer);
        try { GL.GetBufferSubData(BufferTarget.PixelPackBuffer,IntPtr.Zero,depths.Length*sizeof(float),depths); }
        finally { GL.BindBuffer(BufferTarget.PixelPackBuffer,previous); }
        GL.DeleteSync(fence); fence=IntPtr.Zero;
        int near=0,overwritten=0;
        for(int i=0;i<Count;i++)
        {
            float before=projectionB/(2*depths[i]-1+projectionA);
            if(!(depths[i]<1 && before>0 && before<maxDepth)) continue;
            near++;
            float after=projectionB/(2*depths[Count+i]-1+projectionA);
            if(after>0 && after<before-.5f) overwritten++;
        }
        results.Add(FormattableString.Invariant($"{time:F3},{phase},{near},{overwritten}"));
    }

    public void Dispose()
    {
        if(fence!=IntPtr.Zero) Collect();
        if(buffer!=0) GL.DeleteBuffer(buffer);
        File.WriteAllLines(Path.Combine(directory,"native-handoff.csv"),results);
    }
}
