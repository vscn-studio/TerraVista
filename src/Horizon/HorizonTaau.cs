using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;

namespace TerraVista;

// Owns only distant opaque shading, never the game's framebuffer allocation.
// Raw GL handles keep dedicated-server type discovery independent of OpenTK.
internal sealed class HorizonTaau : IDisposable
{
    private readonly IShaderProgram shader;
    private readonly int vao=GL.GenVertexArray();
    private readonly int low=GL.GenFramebuffer(),lowDepth=GL.GenRenderbuffer();
    private readonly int[] colors=new int[4],history=new int[2],historyBuffers=new int[2];
    private readonly float[] previousMatrix=new float[16],inverseView=new float[16];
    private readonly int[] viewport=new int[4];
    private static readonly float[] Zero=new float[4];
    private readonly bool[] blends=new bool[4];
    private readonly int[] samplers=new int[6],textures=new int[6];
    private int width,height,index,frame,oldFramebuffer,oldClipOrigin,oldClipDepth,oldDepthFunction;
    private bool valid;
    private Vec3d previousCamera=new();
    private float previousProjection;
    public int Width { get; private set; }
    public int Height { get; private set; }
    public float JitterX { get; private set; }
    public float JitterY { get; private set; }

    public HorizonTaau(ICoreClientAPI api)
    {
        shader=api.Shader.NewShaderProgram(); shader.AssetDomain="terravista";
        shader.VertexShader=api.Shader.NewShader(EnumShaderType.VertexShader);
        shader.FragmentShader=api.Shader.NewShader(EnumShaderType.FragmentShader);
        api.Shader.RegisterFileShaderProgram("terravistataau",shader);
        if(!shader.Compile()) { Dispose(); throw new InvalidOperationException("TAAU shader compilation failed"); }
        for(int i=0;i<4;i++) if(i!=1) colors[i]=GL.GenTexture();
        for(int i=0;i<2;i++) { history[i]=GL.GenTexture(); historyBuffers[i]=GL.GenFramebuffer(); }
    }

    public void Reset() { valid=false; frame=0; }

    public void Prepare(int w,int h,Vec3d camera,float projection)
    {
        if(w!=width || h!=height)
        {
            int framebuffer=GL.GetInteger(GetPName.DrawFramebufferBinding),texture=GL.GetInteger(GetPName.TextureBinding2D);
            int renderbuffer=GL.GetInteger(GetPName.RenderbufferBinding);
            try
            {
                width=w; height=h; Width=Math.Max(1,(w*2+2)/3); Height=Math.Max(1,(h*2+2)/3);
                GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer,low);
                for(int i=0;i<4;i++)
                {
                    if(i==1) continue; // Distant terrain has no emissive output.
                    Allocate(colors[i],Width,Height,i==3?PixelInternalFormat.Rg32f:PixelInternalFormat.Rgba16f);
                    GL.FramebufferTexture2D(FramebufferTarget.DrawFramebuffer,FramebufferAttachment.ColorAttachment0+i,TextureTarget.Texture2D,colors[i],0);
                }
                GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer,lowDepth);
                GL.RenderbufferStorage(RenderbufferTarget.Renderbuffer,RenderbufferStorage.DepthComponent32f,Width,Height);
                GL.FramebufferRenderbuffer(FramebufferTarget.DrawFramebuffer,FramebufferAttachment.DepthAttachment,RenderbufferTarget.Renderbuffer,lowDepth);
                GL.DrawBuffers(4,[DrawBuffersEnum.ColorAttachment0,DrawBuffersEnum.None,DrawBuffersEnum.ColorAttachment2,DrawBuffersEnum.ColorAttachment3]);
                Check();
                for(int i=0;i<2;i++)
                {
                    GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer,historyBuffers[i]);
                    // RGB already originates in the half-float colour buffer.
                    // Reciprocal depth in alpha retains relative validation
                    // precision without doubling history bandwidth/storage.
                    Allocate(history[i],w,h,PixelInternalFormat.Rgba16f);
                    GL.FramebufferTexture2D(FramebufferTarget.DrawFramebuffer,FramebufferAttachment.ColorAttachment0,TextureTarget.Texture2D,history[i],0);
                    GL.DrawBuffer(DrawBufferMode.ColorAttachment0); Check();
                }
                Reset();
            }
            finally
            {
                GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer,framebuffer);
                GL.BindTexture(TextureTarget.Texture2D,texture);
                GL.BindRenderbuffer(RenderbufferTarget.Renderbuffer,renderbuffer);
            }
        }
        if(camera.SquareDistanceTo(previousCamera)>64*64 || Math.Abs(projection-previousProjection)>0.0001f) Reset();
        JitterX=(Halton(frame%8+1,2)-0.5f)*2/Width;
        JitterY=(Halton(frame%8+1,3)-0.5f)*2/Height;
    }

    internal static float Halton(int value,int radix)
    {
        float fraction=1,result=0;
        while(value>0) { fraction/=radix; result+=fraction*(value%radix); value/=radix; }
        return result;
    }

    private static void Allocate(int id,int w,int h,PixelInternalFormat format)
    {
        GL.BindTexture(TextureTarget.Texture2D,id);
        GL.TexImage2D(TextureTarget.Texture2D,0,format,w,h,0,PixelFormat.Rgba,PixelType.Float,IntPtr.Zero);
        GL.TexParameter(TextureTarget.Texture2D,TextureParameterName.TextureMinFilter,(int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D,TextureParameterName.TextureMagFilter,(int)TextureMagFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D,TextureParameterName.TextureWrapS,(int)TextureWrapMode.ClampToEdge);
        GL.TexParameter(TextureTarget.Texture2D,TextureParameterName.TextureWrapT,(int)TextureWrapMode.ClampToEdge);
    }
    private static void Check()
    {
        if(GL.CheckFramebufferStatus(FramebufferTarget.DrawFramebuffer)!=FramebufferErrorCode.FramebufferComplete)
            throw new InvalidOperationException("Incomplete TAAU framebuffer");
    }

    public void Begin()
    {
        oldFramebuffer=GL.GetInteger(GetPName.DrawFramebufferBinding);
        oldDepthFunction=GL.GetInteger(GetPName.DepthFunc);
        oldClipOrigin=GL.GetInteger((GetPName)0x935C); oldClipDepth=GL.GetInteger((GetPName)0x935D);
        GL.GetInteger(GetPName.Viewport,viewport);
        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer,low);
        GL.Viewport(0,0,Width,Height);
        GL.ClipControl((ClipOrigin)oldClipOrigin,ClipDepthMode.ZeroToOne);
        GL.DepthFunc(DepthFunction.Greater);
        for(int i=0;i<4;i++) if(i!=1) GL.ClearBuffer(ClearBuffer.Color,i,Zero);
        GL.ClearBuffer(ClearBuffer.Depth,0,Zero);
    }
    public void End()
    {
        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer,oldFramebuffer);
        GL.Viewport(viewport[0],viewport[1],viewport[2],viewport[3]);
        GL.ClipControl((ClipOrigin)oldClipOrigin,(ClipDepthMode)oldClipDepth);
        GL.DepthFunc((DepthFunction)oldDepthFunction);
    }

    public void Resolve(int depth,float[] rotation,float[] projection,float[] matrix,Vec3d camera,int native)
    {
        int framebuffer=GL.GetInteger(GetPName.DrawFramebufferBinding),oldVao=GL.GetInteger(GetPName.VertexArrayBinding);
        bool depthTest=GL.IsEnabled(EnableCap.DepthTest),mask=GL.GetBoolean(GetPName.DepthWritemask);
        int activeTexture=GL.GetInteger(GetPName.ActiveTexture);
        for(int i=0;i<4;i++) { blends[i]=GL.IsEnabled(IndexedEnableCap.Blend,i); GL.Disable(IndexedEnableCap.Blend,i); }
        for(int i=0;i<6;i++)
        {
            GL.ActiveTexture(TextureUnit.Texture0+i); textures[i]=GL.GetInteger(GetPName.TextureBinding2D);
            GL.GetInteger((GetIndexedPName)0x8919,i,out samplers[i]); GL.BindSampler(i,0);
        }
        try
        {
            shader.Use(); GL.BindVertexArray(vao);
            shader.BindTexture2D("currentColor",colors[0],0);
            shader.BindTexture2D("currentNormal",colors[2],1);
            shader.BindTexture2D("currentPosition",colors[3],2);
            shader.BindTexture2D("exactDepth",depth,3);
            shader.BindTexture2D("history",history[1-index],4);
            shader.BindTexture2D("resolved",history[1-index],5);
            shader.Uniform("jitter",JitterX,JitterY);
            shader.Uniform("projectionScale",projection[0],projection[5]);
            shader.Uniform("nativePlanes",projection[14]/(projection[10]-1),projection[14]/(projection[10]+1));
            shader.Uniform("nativeRadius",(float)native);
            Mat4f.Invert(inverseView,rotation);
            shader.UniformMatrix("inverseView",inverseView);
            shader.UniformMatrix("previousViewProjection",previousMatrix);
            shader.Uniform("cameraDelta",(float)(camera.X-previousCamera.X),(float)(camera.Y-previousCamera.Y),(float)(camera.Z-previousCamera.Z));
            shader.Uniform("validHistory",valid?1:0);
            GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer,historyBuffers[index]);
            GL.Disable(EnableCap.DepthTest); GL.DepthMask(false);
            shader.Uniform("resolvePass",0);
            GL.DrawArrays(PrimitiveType.Triangles,0,3);
            GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer,framebuffer);
            GL.Enable(EnableCap.DepthTest); GL.DepthMask(true);
            shader.BindTexture2D("resolved",history[index],5);
            shader.Uniform("resolvePass",1);
            GL.DrawArrays(PrimitiveType.Triangles,0,3);
            matrix.CopyTo(previousMatrix,0); previousCamera.Set(camera); previousProjection=projection[5];
            valid=true; index=1-index; frame++;
        }
        finally
        {
            shader.Stop(); GL.BindVertexArray(oldVao); GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer,framebuffer);
            GL.DepthMask(mask); if(depthTest) GL.Enable(EnableCap.DepthTest); else GL.Disable(EnableCap.DepthTest);
            for(int i=0;i<4;i++) if(blends[i]) GL.Enable(IndexedEnableCap.Blend,i);
            for(int i=0;i<6;i++)
            {
                GL.ActiveTexture(TextureUnit.Texture0+i); GL.BindTexture(TextureTarget.Texture2D,textures[i]);
                GL.BindSampler(i,samplers[i]);
            }
            GL.ActiveTexture((TextureUnit)activeTexture);
        }
    }

    public void Dispose()
    {
        shader.Dispose(); GL.DeleteVertexArray(vao); GL.DeleteFramebuffer(low); GL.DeleteRenderbuffer(lowDepth);
        foreach(int id in colors) if(id!=0) GL.DeleteTexture(id);
        foreach(int id in history) if(id!=0) GL.DeleteTexture(id);
        foreach(int id in historyBuffers) if(id!=0) GL.DeleteFramebuffer(id);
    }
}
