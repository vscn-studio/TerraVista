using OpenTK.Graphics.OpenGL;

namespace TerraVista;

// The native depth range has only a handful of distinct values left at the
// horizon. Keep the nearest visible eye-space depth per pixel before drawing
// the same faces into the game's colour and depth attachments.
internal sealed class HorizonDepth : IDisposable
{
    private readonly int framebuffer=GL.GenFramebuffer();
    private readonly int texture=GL.GenTexture();
    private readonly int depthBuffer=GL.GenRenderbuffer();
    private static readonly float[] Clear=[float.MaxValue,0,0,0];
    private static readonly float[] ClearDepth=[0f];
    private int width,height,previousFramebuffer;
    // The dedicated server scans every type in this assembly without OpenTK.Graphics.
    // Keep the raw GL values here and use the enum only inside render methods.
    private int previousDepthFunction,previousClipOrigin,previousClipDepth,previousBlendEquationRgb,previousBlendEquationAlpha;
    private bool previousBlend,previousDepthWrite,previousDepthTest;
    public bool ReversedDepth { get; }=SupportsClipControl();
    private static bool SupportsClipControl()
    {
        int major=GL.GetInteger(GetPName.MajorVersion),minor=GL.GetInteger(GetPName.MinorVersion);
        if (major>4 || major==4 && minor>=5) return true;
        int count=GL.GetInteger(GetPName.NumExtensions);
        for(int i=0;i<count;i++) if(GL.GetString(StringNameIndexed.Extensions,i)=="GL_ARB_clip_control") return true;
        return false;
    }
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
            int oldRenderbuffer=GL.GetInteger(GetPName.RenderbufferBinding);
            GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer,depthBuffer);
            GL.RenderbufferStorage(RenderbufferTarget.Renderbuffer,RenderbufferStorage.DepthComponent32f,w,h);
            GL.FramebufferRenderbuffer(FramebufferTarget.DrawFramebuffer,FramebufferAttachment.DepthAttachment,RenderbufferTarget.Renderbuffer,depthBuffer);
            GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer,oldRenderbuffer);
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
        previousDepthFunction=GL.GetInteger(GetPName.DepthFunc);
        previousDepthWrite=GL.GetBoolean(GetPName.DepthWritemask);
        previousDepthTest=GL.IsEnabled(EnableCap.DepthTest);
        if(ReversedDepth)
        {
            previousClipOrigin=GL.GetInteger((GetPName)0x935C);
            previousClipDepth=GL.GetInteger((GetPName)0x935D);
            GL.ClipControl((ClipOrigin)previousClipOrigin,ClipDepthMode.ZeroToOne);
            GL.Disable(IndexedEnableCap.Blend,0);
            GL.Enable(EnableCap.DepthTest);
            GL.DepthFunc(DepthFunction.Greater);
            GL.DepthMask(true);
            GL.ClearBuffer(ClearBuffer.Depth,0,ClearDepth);
        }
        else
        {
            // Older GL contexts keep the exact eye-depth MIN reduction.
            // A linearly interpolated vertex depth is incorrect on sloped faces.
            GL.GetInteger((GetIndexedPName)0x8009,0,out previousBlendEquationRgb);
            GL.GetInteger((GetIndexedPName)0x883D,0,out previousBlendEquationAlpha);
            GL.Disable(EnableCap.DepthTest);
            GL.DepthMask(false);
            GL.Enable(IndexedEnableCap.Blend,0);
            GL.BlendEquation(0,BlendEquationMode.Min);
        }
        GL.ClearBuffer(ClearBuffer.Color,0,Clear);
    }

    public void End()
    {
        if(ReversedDepth) GL.ClipControl((ClipOrigin)previousClipOrigin,(ClipDepthMode)previousClipDepth);
        else GL.BlendEquationSeparate(0,(BlendEquationMode)previousBlendEquationRgb,(BlendEquationMode)previousBlendEquationAlpha);
        GL.DepthFunc((DepthFunction)previousDepthFunction);
        GL.DepthMask(previousDepthWrite);
        if (previousBlend) GL.Enable(IndexedEnableCap.Blend,0);
        else GL.Disable(IndexedEnableCap.Blend,0);
        if(previousDepthTest) GL.Enable(EnableCap.DepthTest); else GL.Disable(EnableCap.DepthTest);
        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer,previousFramebuffer);
    }

    public void Dispose() { GL.DeleteFramebuffer(framebuffer); GL.DeleteTexture(texture); GL.DeleteRenderbuffer(depthBuffer); }
}
