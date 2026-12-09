using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;

namespace TerraVista;

// Read each used sprite from the composed atlas, including mod textures.
// The same read supplies all the small colour levels and grass overlay halves.
internal sealed class HorizonSwatches : IDisposable
{
    private const int Edge = 128;
    private const int Capacity = Edge * Edge * 4;
    private readonly Queue<Job> waiting = [];
    private readonly Transfer[] transfers = [new(), new()];
    private readonly byte[] pixels = new byte[Capacity];
    private readonly Action<int, int, int, Mean[]> publish;
    private int framebuffer;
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

    public HorizonSwatches(Action<int, int, int, Mean[]> publish) => this.publish = publish;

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
        int read = GL.GetInteger(GetPName.ReadFramebufferBinding), buffer = GL.GetInteger(GetPName.PixelPackBufferBinding);
        int row = GL.GetInteger(GetPName.PackRowLength), alignment = GL.GetInteger(GetPName.PackAlignment);
        int skipRows = GL.GetInteger(GetPName.PackSkipRows), skipPixels = GL.GetInteger(GetPName.PackSkipPixels);
        try
        {
            GL.PixelStore(PixelStoreParameter.PackRowLength, 0); GL.PixelStore(PixelStoreParameter.PackAlignment, 1);
            GL.PixelStore(PixelStoreParameter.PackSkipRows, 0); GL.PixelStore(PixelStoreParameter.PackSkipPixels, 0);
            if (framebuffer == 0) framebuffer = GL.GenFramebuffer();
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, framebuffer);
            for (int n=0;n<limit;n++)
            {
                var transfer=transfers[cursor++ & 1];
                if (transfer.Job is {} last)
                {
                    var status = GL.ClientWaitSync(transfer.Fence, ClientWaitSyncFlags.None, 0);
                    if (status == WaitSyncStatus.TimeoutExpired) continue;
                    GL.DeleteSync(transfer.Fence); transfer.Fence = IntPtr.Zero; transfer.Job = null;
                    if (status != WaitSyncStatus.WaitFailed) Collect(transfer.Buffer, last);
                }
                if (!waiting.TryDequeue(out var job)) continue;
                if (transfer.Buffer == 0)
                {
                    transfer.Buffer = GL.GenBuffer();
                    GL.BindBuffer(BufferTarget.PixelPackBuffer, transfer.Buffer);
                    GL.BufferData(BufferTarget.PixelPackBuffer, Capacity, IntPtr.Zero, BufferUsageHint.StreamRead);
                }
                else GL.BindBuffer(BufferTarget.PixelPackBuffer, transfer.Buffer);
                GL.FramebufferTexture2D(FramebufferTarget.ReadFramebuffer, FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, job.Texture, 0);
                GL.ReadBuffer(ReadBufferMode.ColorAttachment0);
                if (GL.CheckFramebufferStatus(FramebufferTarget.ReadFramebuffer) != FramebufferErrorCode.FramebufferComplete) continue;
                GL.ReadPixels(job.X + job.Dx, job.Y + job.Dy, job.ReadWidth, job.ReadHeight, PixelFormat.Rgba, PixelType.UnsignedByte, IntPtr.Zero);
                transfer.Fence = GL.FenceSync(SyncCondition.SyncGpuCommandsComplete, WaitSyncFlags.None);
                transfer.Job = job;
            }
        }
        finally
        {
            GL.PixelStore(PixelStoreParameter.PackRowLength, row); GL.PixelStore(PixelStoreParameter.PackAlignment, alignment);
            GL.PixelStore(PixelStoreParameter.PackSkipRows, skipRows); GL.PixelStore(PixelStoreParameter.PackSkipPixels, skipPixels);
            GL.BindBuffer(BufferTarget.PixelPackBuffer, buffer);
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, read);
        }
    }

    private void Collect(int buffer, Job job)
    {
        int w = job.ReadWidth, h = job.ReadHeight;
        GL.BindBuffer(BufferTarget.PixelPackBuffer, buffer);
        GL.GetBufferSubData(BufferTarget.PixelPackBuffer, IntPtr.Zero, w * h * 4, pixels);
        for (int y = 0, i = 0; y < h; y++)
        for (int x = 0; x < w; x++, i += 4)
        {
            int sx = (2 * (job.Dx + x) + 1) * 2 / job.Width;
            int sy = (2 * (job.Dy + y) + 1) * 2 / job.Height;
            job.Cells[sy*4+sx].Add(pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]);
        }
        job.Dx += w;
        if (job.Dx == job.Width) { job.Dx = 0; job.Dy += h; }
        if (job.Dy < job.Height) { waiting.Enqueue(job); return; }
        publish(job.Sub, job.Width, job.Height, job.Cells);
    }

    public void Dispose()
    {
        foreach (var transfer in transfers)
        {
            if (transfer.Fence != IntPtr.Zero) GL.DeleteSync(transfer.Fence);
            GL.DeleteBuffer(transfer.Buffer);
        }
        GL.DeleteFramebuffer(framebuffer);
    }
}
