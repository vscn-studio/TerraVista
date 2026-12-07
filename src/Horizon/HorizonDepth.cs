using OpenTK.Graphics.OpenGL;

namespace TerraVista;

// The native depth range has only a handful of distinct values left at the
// horizon. Keep the nearest visible eye-space depth per pixel before drawing
// the same faces into the game's colour and depth attachments.
internal sealed class HorizonDepth : IDisposable
{
    private readonly int framebuffer=GL.GenFramebuffer();
    private readonly int texture=GL.GenTexture();
    private readonly bool indexedBlend=GL.GetInteger(GetPName.MajorVersion)>=4;
    private static readonly float[] Clear=[float.MaxValue,0,0,0];
    private int width,height,previousFramebuffer;
    // The dedicated server scans every type in this assembly without OpenTK.Graphics.
    // Keep the raw GL values here and use the enum only inside render methods.
    private int previousRgb,previousAlpha;
    private bool previousBlend;
    public int Texture=>texture;

    public void Begin(int w,int h)
    {
        previousFramebuffer=GL.GetInteger(GetPName.DrawFramebufferBinding);
        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer,framebuffer);
        if (w!=width || h!=height)
        {
            int bound=GL.GetInteger(GetPName.TextureBinding2D);
            GL.BindTexture(TextureTarget.Texture2D,texture);
            GL.TexImage2D(TextureTarget.Texture2D,0,PixelInternalFormat.R32f,w,h,0,PixelFormat.Red,PixelType.Float,IntPtr.Zero);
            GL.TexParameter(TextureTarget.Texture2D,TextureParameterName.TextureMinFilter,(int)TextureMinFilter.Nearest);
            GL.TexParameter(TextureTarget.Texture2D,TextureParameterName.TextureMagFilter,(int)TextureMagFilter.Nearest);
            GL.BindTexture(TextureTarget.Texture2D,bound);
            GL.FramebufferTexture2D(FramebufferTarget.DrawFramebuffer,FramebufferAttachment.ColorAttachment0,TextureTarget.Texture2D,texture,0);
            GL.DrawBuffer(DrawBufferMode.ColorAttachment0);
            var status=GL.CheckFramebufferStatus(FramebufferTarget.DrawFramebuffer);
            if (status!=FramebufferErrorCode.FramebufferComplete)
            {
                GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer,previousFramebuffer);
                throw new InvalidOperationException($"Incomplete horizon depth framebuffer ({status}).");
            }
            width=w; height=h;
        }
        previousBlend=GL.IsEnabled(IndexedEnableCap.Blend,0);
        previousRgb=GL.GetInteger(GetPName.BlendEquationRgb);
        previousAlpha=GL.GetInteger(GetPName.BlendEquationAlpha);
        GL.Enable(IndexedEnableCap.Blend,0);
        if (indexedBlend) GL.BlendEquation(0,BlendEquationMode.Min);
        else GL.BlendEquation(BlendEquationMode.Min);
        GL.ClearBuffer(ClearBuffer.Color,0,Clear);
    }

    public void End()
    {
        var rgb=(BlendEquationMode)previousRgb;
        var alpha=(BlendEquationMode)previousAlpha;
        if (indexedBlend) GL.BlendEquationSeparate(0,rgb,alpha);
        else GL.BlendEquationSeparate(rgb,alpha);
        if (!previousBlend) GL.Disable(IndexedEnableCap.Blend,0);
        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer,previousFramebuffer);
    }

    public void Dispose() { GL.DeleteFramebuffer(framebuffer); GL.DeleteTexture(texture); }
}
