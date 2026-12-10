using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;

namespace TerraVista;

// Read each used sprite from the composed atlas, including mod textures.
// The same read supplies all the small colour levels and grass overlay halves.
internal sealed class HorizonSwatches : IDisposable
{
    // Keep each asynchronous atlas readback small enough to finish between
    // frames. Large source sprites are accumulated over several transfers.
    private const int Edge = 64;
    private const int Capacity = Edge * Edge * 4;
    private readonly Queue<Job> waiting = [];
    private readonly Transfer[] transfers = [new(), new()];
    private readonly byte[] pixels = new byte[Capacity];
    private readonly Action<int, int, int, Mean[]> publish;
    private readonly Dictionary<int,int> readFramebuffers=new(8);
    private bool directReadback;
    private int cursor;

    internal struct Mean
    {
        private long r, g, b, weight;
        public void Add(byte red, byte green, byte blue, byte alpha)
        {
            r += LinearChannel[red] * alpha;
            g += LinearChannel[green] * alpha;
            b += LinearChannel[blue] * alpha;
            weight += alpha;
        }
        public readonly int Color(int fallback = 0) => weight == 0 ? fallback :
            Encode(r / (double)weight) | Encode(g / (double)weight) << 8 | Encode(b / (double)weight) << 16;
        public readonly float Opacity(int width,int height) => (float)(weight/(255.0*width*height));
        public static Mean operator +(Mean a, Mean b) => new()
        {
            r = a.r + b.r, g = a.g + b.g, b = a.b + b.b, weight = a.weight + b.weight
        };

        private static readonly int[] LinearChannel = CreateLinearChannel();

        private static int[] CreateLinearChannel()
        {
            var channels = new int[256];
            for (int i=0;i<channels.Length;i++)
            {
                double encoded=i/255.0;
                double linear=encoded<=0.04045 ? encoded/12.92 : Math.Pow((encoded+0.055)/1.055,2.4);
                channels[i]=(int)Math.Round(linear*65535.0);
            }
            return channels;
        }

        private static int Encode(double linear)
        {
            linear=Math.Clamp(linear/65535.0,0.0,1.0);
            double encoded=linear<=0.0031308 ? linear*12.92 : 1.055*Math.Pow(linear,1.0/2.4)-0.055;
            return Math.Clamp((int)Math.Round(encoded*255.0),0,255);
        }
    }

    // Four 6-bit quadrant coverages fit exactly in one RGBA32F table channel.
    // Bin by texel centres, replicating the only row/column of a strip sprite.
    internal static int PackCoverage(ReadOnlySpan<Mean> quarters,int width,int height)
    {
        int packed=0;
        for (int i=0;i<4;i++)
        {
            int x=width==1 ? 1 : i&1, y=height==1 ? 1 : i>>1;
            int w=x==0 ? width/2 : width-width/2, h=y==0 ? height/2 : height-height/2;
            int alpha=(int)MathF.Round(63*quarters[y*2+x].Opacity(w,h));
            packed|=alpha<<(6*i);
        }
        return packed;
    }

    private sealed class Job(int sub, int texture, int x, int y, int width, int height)
    {
        public readonly int Sub = sub, Texture = texture, X = x, Y = y, Width = width, Height = height;
        public int Dx, Dy;
        public readonly Mean[] Cells = new Mean[16];
        public int ReadWidth => Math.Min(Edge, Width - Dx);
        public int ReadHeight => Math.Min(Edge, Height - Dy);
    }
    private sealed class Transfer
    {
        public int Buffer;
        public IntPtr Fence;
        public Job? Job;
    }
    private readonly record struct ReadbackState(int Framebuffer,int Buffer,int RowLength,int ImageHeight,
        int Alignment,int SkipRows,int SkipPixels,int SkipImages);

    public HorizonSwatches(Action<int, int, int, Mean[]> publish)
    {
        this.publish=publish;
        directReadback=SupportsTextureSubImage();
    }

    private static bool SupportsTextureSubImage()
    {
        int major=GL.GetInteger(GetPName.MajorVersion),minor=GL.GetInteger(GetPName.MinorVersion);
        if(major>4 || major==4 && minor>=5) return true;
        int count=GL.GetInteger(GetPName.NumExtensions);
        for(int i=0;i<count;i++)
            if(GL.GetString(StringNameIndexed.Extensions,i)=="GL_ARB_get_texture_sub_image") return true;
        return false;
    }

    public void Add(IBlockTextureAtlasAPI atlas, int sub)
    {
        var p = atlas.Positions[sub];
        int w = atlas.Size.Width, h = atlas.Size.Height;
        int x = Math.Clamp((int)MathF.Round((p.x1 - atlas.SubPixelPaddingX) * w), 0, w);
        int y = Math.Clamp((int)MathF.Round((p.y1 - atlas.SubPixelPaddingY) * h), 0, h);
        int x1 = Math.Clamp((int)MathF.Round((p.x2 + atlas.SubPixelPaddingX) * w), 0, w);
        int y1 = Math.Clamp((int)MathF.Round((p.y2 + atlas.SubPixelPaddingY) * h), 0, h);
        if (x1 > x && y1 > y && p.atlasNumber < atlas.AtlasTextures.Count)
            waiting.Enqueue(new(sub, atlas.AtlasTextures[p.atlasNumber].TextureId, x, y, x1 - x, y1 - y));
    }

    public void Prepare(int limit)
    {
        if (waiting.Count == 0 && transfers[0].Job == null && transfers[1].Job == null) return;
        var state=CaptureReadbackState();
        try
        {
            ConfigureReadback();
            for (int n=0;n<limit;n++)
            {
                var transfer=transfers[cursor++ & 1];
                if (transfer.Job is {} last)
                {
                    WaitSyncStatus status;
                    try { status=PollFence(transfer.Fence); }
                    catch
                    {
                        RequeueFromStart(last);
                        ResetTransfer(transfer);
                        continue;
                    }
                    if (status == WaitSyncStatus.TimeoutExpired) continue;
                    DeleteFence(transfer);
                    transfer.Job=null;
                    if (status == WaitSyncStatus.WaitFailed)
                    {
                        RequeueFromStart(last);
                        ResetTransfer(transfer);
                        continue;
                    }
                    if (!Collect(transfer.Buffer,last))
                    {
                        RequeueFromStart(last);
                        ResetTransfer(transfer);
                        continue;
                    }
                }
                if (!waiting.TryDequeue(out var job)) continue;
                try
                {
                    EnsureTransferBuffer(transfer);
                    if(!directReadback && !AttachSource(job))
                    {
                        waiting.Enqueue(job);
                        continue;
                    }
                    if(!IssueReadback(transfer,job))
                    {
                        RequeueFromStart(job);
                        ResetTransfer(transfer);
                    }
                }
                catch
                {
                    // A GL wrapper/driver exception may occur after the command
                    // was submitted. Delete its PBO so stale or partial bytes
                    // can never be mistaken for this job's result.
                    RequeueFromStart(job);
                    ResetTransfer(transfer);
                    if(directReadback) directReadback=false;
                }
            }
        }
        finally
        {
            RestoreReadbackState(state);
        }
    }

    private static ReadbackState CaptureReadbackState() => new(
        GL.GetInteger(GetPName.ReadFramebufferBinding),GL.GetInteger(GetPName.PixelPackBufferBinding),
        GL.GetInteger(GetPName.PackRowLength),GL.GetInteger(GetPName.PackImageHeight),
        GL.GetInteger(GetPName.PackAlignment),GL.GetInteger(GetPName.PackSkipRows),
        GL.GetInteger(GetPName.PackSkipPixels),GL.GetInteger(GetPName.PackSkipImages));

    private void ConfigureReadback()
    {
        GL.PixelStore(PixelStoreParameter.PackRowLength,0); GL.PixelStore(PixelStoreParameter.PackAlignment,1);
        GL.PixelStore(PixelStoreParameter.PackSkipRows,0); GL.PixelStore(PixelStoreParameter.PackSkipPixels,0);
        GL.PixelStore(PixelStoreParameter.PackImageHeight,0); GL.PixelStore(PixelStoreParameter.PackSkipImages,0);
    }

    private static void RestoreReadbackState(ReadbackState state)
    {
        GL.PixelStore(PixelStoreParameter.PackRowLength,state.RowLength);
        GL.PixelStore(PixelStoreParameter.PackImageHeight,state.ImageHeight);
        GL.PixelStore(PixelStoreParameter.PackAlignment,state.Alignment);
        GL.PixelStore(PixelStoreParameter.PackSkipRows,state.SkipRows);
        GL.PixelStore(PixelStoreParameter.PackSkipPixels,state.SkipPixels);
        GL.PixelStore(PixelStoreParameter.PackSkipImages,state.SkipImages);
        GL.BindBuffer(BufferTarget.PixelPackBuffer,state.Buffer);
        GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,state.Framebuffer);
    }

    private void EnsureTransferBuffer(Transfer transfer)
    {
        if(transfer.Buffer==0)
        {
            transfer.Buffer=GL.GenBuffer();
            GL.BindBuffer(BufferTarget.PixelPackBuffer,transfer.Buffer);
            GL.BufferData(BufferTarget.PixelPackBuffer,Capacity,IntPtr.Zero,BufferUsageHint.StreamRead);
        }
        else GL.BindBuffer(BufferTarget.PixelPackBuffer,transfer.Buffer);
    }

    private bool AttachSource(Job job)
    {
        if(!readFramebuffers.TryGetValue(job.Texture,out int framebuffer))
        {
            framebuffer=CreateReadFramebuffer(job.Texture);
            if(framebuffer==0) return false;
            readFramebuffers.Add(job.Texture,framebuffer);
        }
        GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,framebuffer);
        if(GL.CheckFramebufferStatus(FramebufferTarget.ReadFramebuffer)==FramebufferErrorCode.FramebufferComplete)
            return true;
        readFramebuffers.Remove(job.Texture);
        GL.DeleteFramebuffer(framebuffer);
        return false;
    }

    private static int CreateReadFramebuffer(int texture)
    {
        // The client atlas allocates complete 2D color textures. Keep one
        // framebuffer attachment per page so the driver can reuse its state.
        int framebuffer=GL.GenFramebuffer();
        if(framebuffer==0) return 0;
        try
        {
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,framebuffer);
            GL.FramebufferTexture2D(FramebufferTarget.ReadFramebuffer,FramebufferAttachment.ColorAttachment0,
                TextureTarget.Texture2D,texture,0);
            GL.ReadBuffer(ReadBufferMode.ColorAttachment0);
            if(GL.CheckFramebufferStatus(FramebufferTarget.ReadFramebuffer)==FramebufferErrorCode.FramebufferComplete)
                return framebuffer;
        }
        catch { }
        try { GL.DeleteFramebuffer(framebuffer); }
        catch { }
        return 0;
    }

    private bool Collect(int buffer, Job job)
    {
        int w = job.ReadWidth, h = job.ReadHeight;
        try
        {
            ReadBuffer(buffer,w*h*4);
            Accumulate(job,w,h);
        }
        catch { return false; }
        job.Dx += w;
        if (job.Dx == job.Width) { job.Dx = 0; job.Dy += h; }
        if (job.Dy < job.Height) waiting.Enqueue(job);
        else publish(job.Sub, job.Width, job.Height, job.Cells);
        return true;
    }

    private static WaitSyncStatus PollFence(IntPtr fence) =>
        GL.ClientWaitSync(fence,ClientWaitSyncFlags.None,0);

    private bool IssueReadback(Transfer transfer,Job job)
    {
        if(directReadback)
            GL.GetTextureSubImage(job.Texture,0,job.X+job.Dx,job.Y+job.Dy,0,job.ReadWidth,job.ReadHeight,1,
                PixelFormat.Rgba,PixelType.UnsignedByte,job.ReadWidth*job.ReadHeight*4,IntPtr.Zero);
        else
            GL.ReadPixels(job.X+job.Dx,job.Y+job.Dy,job.ReadWidth,job.ReadHeight,
                PixelFormat.Rgba,PixelType.UnsignedByte,IntPtr.Zero);
        var fence=GL.FenceSync(SyncCondition.SyncGpuCommandsComplete,WaitSyncFlags.None);
        if(fence==IntPtr.Zero) return false;
        transfer.Fence=fence;
        transfer.Job=job;
        return true;
    }

    private void RequeueFromStart(Job job)
    {
        Array.Clear(job.Cells);
        job.Dx=job.Dy=0;
        waiting.Enqueue(job);
    }

    private static void DeleteFence(Transfer transfer)
    {
        var fence=transfer.Fence;
        transfer.Fence=IntPtr.Zero;
        if(fence!=IntPtr.Zero)
            try { GL.DeleteSync(fence); }
            catch { }
    }

    private static void ResetTransfer(Transfer transfer)
    {
        try { DeleteFence(transfer); }
        catch { }
        transfer.Job=null;
        int buffer=transfer.Buffer;
        transfer.Buffer=0;
        if(buffer!=0)
            try { GL.DeleteBuffer(buffer); }
            catch { }
    }

    private void ReadBuffer(int buffer,int bytes)
    {
        GL.BindBuffer(BufferTarget.PixelPackBuffer,buffer);
        GL.GetBufferSubData(BufferTarget.PixelPackBuffer,IntPtr.Zero,bytes,pixels);
    }

    private void Accumulate(Job job,int w,int h)
    {
        for (int y = 0, i = 0; y < h; y++)
        for (int x = 0; x < w; x++, i += 4)
        {
            int sx = (2 * (job.Dx + x) + 1) * 2 / job.Width;
            int sy = (2 * (job.Dy + y) + 1) * 2 / job.Height;
            job.Cells[sy*4+sx].Add(pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]);
        }
    }

    public void Dispose()
    {
        foreach (var transfer in transfers)
        {
            if (transfer.Fence != IntPtr.Zero) GL.DeleteSync(transfer.Fence);
            GL.DeleteBuffer(transfer.Buffer);
        }
        foreach(int framebuffer in readFramebuffers.Values) GL.DeleteFramebuffer(framebuffer);
        readFramebuffers.Clear();
    }
}
