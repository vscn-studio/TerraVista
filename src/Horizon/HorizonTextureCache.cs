using System.Numerics;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;

namespace TerraVista;

// A power-of-two cell stays in the same place at every mip level. Blit only
// the requested sprite and build its levels before publishing its slot.
internal sealed class HorizonTextureCache : IDisposable
{
    internal const int Grid=16;
    private readonly ICoreClientAPI api;
    private readonly TextureOptimizationSettings settings;
    private sealed class Sprite(TextureAtlasPosition position,int firstLevel)
    {
        public readonly TextureAtlasPosition Position=position;
        public readonly int FirstLevel=firstLevel;
        public int NextLevel=firstLevel;
        public int Source,SourceMip,X,Y,Width;
        public bool SourceInitialized;
        public int Slot=-1;
        public List<int>? Waiting=[];
    }
    private readonly Dictionary<int,Sprite> sprites=[];
    private readonly Queue<Sprite> pending=[];
    private readonly Action<int,int> publish;
    private Sprite? active;
    private readonly int size, distanceLevels, lastLevel;
    private int texture,readFbo,drawFbo;
    private bool enabled;
    public int Count { get; private set; }
    public long Bytes { get; private set; }
    public int Texture=>enabled ? texture : 0;
    public string Statistics=>settings.Enabled && settings.CacheProcessedTextures && size==1 ? "material colours, 0 KiB allocated for detail atlas" :
        enabled ? $"{Count}/{Grid*Grid} sprites, {Bytes/1024} KiB allocated" : "off";

    public HorizonTextureCache(ICoreClientAPI api,TextureOptimizationSettings settings,Action<int,int> publish)
    {
        this.api=api; this.settings=settings; this.publish=publish;
        // Native detail uses the game's resident atlas immediately. A compact
        // cache supplies the levels whose texels are smaller than screen pixels.
        size=settings.MaxTextureResolution==0 ? Math.Max(32,settings.MinTextureResolution) : settings.MaxTextureResolution;
        distanceLevels=settings.DistanceBasedScaling ? BitOperations.Log2((uint)(size/settings.MinTextureResolution)) : 0;
        lastLevel=settings.GenerateMipmaps ? BitOperations.Log2((uint)(size/settings.MinTextureResolution)) : distanceLevels;
        // Atlas page seven remains available to native model UVs on large modpacks.
        enabled=settings.Enabled && settings.CacheProcessedTextures && api.BlockTextureAtlas.AtlasTextures.Count is >0 and <8;
    }

    // Bits 6..9 select the finest populated level, bits 15..23 the published
    // atlas slot. The material table stores these integers exactly in a float.
    private static int Flags(Sprite sprite) => ((sprite.Slot+1)<<15)|(sprite.FirstLevel<<6);

    public int Register(int sub,TextureAtlasPosition pos,int flagIndex)
    {
        if (!enabled || size==1) return 0;
        if (!sprites.TryGetValue(sub,out var sprite))
        {
            if (pending.Count+Count+(active==null ? 0 : 1)>=Grid*Grid) return 0;
            var atlas=api.BlockTextureAtlas;
            int w=(int)MathF.Round((pos.x2-pos.x1+2*atlas.SubPixelPaddingX)*atlas.Size.Width);
            int h=(int)MathF.Round((pos.y2-pos.y1+2*atlas.SubPixelPaddingY)*atlas.Size.Height);
            if (w!=h || w<1 || !BitOperations.IsPow2(w) || (uint)pos.atlasNumber>=atlas.AtlasTextures.Count) return 0;
            int firstLevel=w<size ? BitOperations.Log2((uint)(size/w)) : 0;
            if (firstLevel>lastLevel) return 0;
            sprites.Add(sub,sprite=new(pos,firstLevel));
            pending.Enqueue(sprite);
        }
        sprite.Waiting?.Add(flagIndex);
        return sprite.Slot<0 ? 0 : Flags(sprite);
    }

    public void Prepare(int limit)
    {
        if (!enabled) return;
        if (api.BlockTextureAtlas.AtlasTextures.Count>=8) { enabled=false; Dispose(); return; }
        if (pending.Count==0) return;
        int read=GL.GetInteger(GetPName.ReadFramebufferBinding),draw=GL.GetInteger(GetPName.DrawFramebufferBinding);
        int bound=GL.GetInteger(GetPName.TextureBinding2D);
        bool scissor=GL.IsEnabled(EnableCap.ScissorTest),srgb=GL.IsEnabled(EnableCap.FramebufferSrgb);
        try
        {
            GL.Disable(EnableCap.ScissorTest); GL.Disable(EnableCap.FramebufferSrgb);
            if (texture==0)
            {
                readFbo=GL.GenFramebuffer(); drawFbo=GL.GenFramebuffer();
                texture=GL.GenTexture();
                GL.BindTexture(TextureTarget.Texture2D,texture);
                for (int level=0;level<=lastLevel;level++)
                {
                    int width=(Grid*size)>>level;
                    GL.TexImage2D(TextureTarget.Texture2D,level,PixelInternalFormat.Rgba8,width,width,0,PixelFormat.Rgba,PixelType.UnsignedByte,IntPtr.Zero);
                    Bytes+=(long)width*width*4;
                }
                GL.TexParameter(TextureTarget.Texture2D,TextureParameterName.TextureMaxLevel,lastLevel);
                // Match the native terrain sampler: nearest texels within a mip,
                // with linear interpolation between adjacent mip levels. Blending
                // texels within each level softens distant detail prematurely.
                GL.TexParameter(TextureTarget.Texture2D,TextureParameterName.TextureMinFilter,(int)TextureMinFilter.NearestMipmapLinear);
                GL.TexParameter(TextureTarget.Texture2D,TextureParameterName.TextureMagFilter,(int)TextureMagFilter.Nearest);
            }
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,readFbo);
            GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer,drawFbo);
            GL.ReadBuffer(ReadBufferMode.ColorAttachment0); GL.DrawBuffer(DrawBufferMode.ColorAttachment0);
            for (int n=0;n<limit;n++)
            {
                var sprite=active;
                if(sprite==null)
                {
                    if(!pending.TryDequeue(out sprite)) break;
                    active=sprite;
                }
                if (Copy(Count,sprite))
                {
                    if(sprite.NextLevel>lastLevel)
                    {
                        sprite.Slot=Count++;
                        foreach (int index in sprite.Waiting!) publish(index,Flags(sprite));
                        sprite.Waiting=null;
                        active=null;
                    }
                }
                else { sprite.Waiting=null; active=null; }
            }
        }
        finally
        {
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,read);
            GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer,draw);
            GL.BindTexture(TextureTarget.Texture2D,bound);
            if (scissor) GL.Enable(EnableCap.ScissorTest);
            if (srgb) GL.Enable(EnableCap.FramebufferSrgb);
        }
    }

    private bool Copy(int slot,Sprite sprite)
    {
        var atlas=api.BlockTextureAtlas;
        if(!sprite.SourceInitialized)
        {
            var p=sprite.Position;
            sprite.X=(int)MathF.Round((p.x1-atlas.SubPixelPaddingX)*atlas.Size.Width);
            sprite.Y=(int)MathF.Round((p.y1-atlas.SubPixelPaddingY)*atlas.Size.Height);
            sprite.Width=(int)MathF.Round((p.x2-p.x1+2*atlas.SubPixelPaddingX)*atlas.Size.Width);
            sprite.Source=atlas.AtlasTextures[p.atlasNumber].TextureId;
            GL.BindTexture(TextureTarget.Texture2D,sprite.Source);
            // When a pack supplies high-resolution textures, start with an aligned
            // native mip so that a linear blit integrates the entire source area.
            while (sprite.Width>2*size && ((sprite.X|sprite.Y)&1)==0)
            {
                GL.GetTexLevelParameter(TextureTarget.Texture2D,sprite.SourceMip+1,GetTextureParameter.TextureWidth,out int next);
                if (next==0) return false;
                sprite.X>>=1; sprite.Y>>=1; sprite.Width>>=1; sprite.SourceMip++;
            }
            // Unaligned large source rectangles would require reading neighboring sprites.
            if (sprite.Width>2*size) return false;
            sprite.SourceInitialized=true;
        }
        int level=sprite.NextLevel;
        int cell=size>>level,dx=slot%Grid*cell,dy=slot/Grid*cell;
        int source=level==sprite.FirstLevel ? sprite.Source : texture;
        int sourceMip=level==sprite.FirstLevel ? sprite.SourceMip : level-1;
        int x=level==sprite.FirstLevel ? sprite.X : sprite.Slot%Grid*(size>>sourceMip);
        int y=level==sprite.FirstLevel ? sprite.Y : sprite.Slot/Grid*(size>>sourceMip);
        int width=level==sprite.FirstLevel ? sprite.Width : size>>sourceMip;
        GL.BindTexture(TextureTarget.Texture2D,source);
        GL.FramebufferTexture2D(FramebufferTarget.ReadFramebuffer,FramebufferAttachment.ColorAttachment0,TextureTarget.Texture2D,source,sourceMip);
        GL.FramebufferTexture2D(FramebufferTarget.DrawFramebuffer,FramebufferAttachment.ColorAttachment0,TextureTarget.Texture2D,texture,level);
        if (GL.CheckFramebufferStatus(FramebufferTarget.ReadFramebuffer)!=FramebufferErrorCode.FramebufferComplete ||
            GL.CheckFramebufferStatus(FramebufferTarget.DrawFramebuffer)!=FramebufferErrorCode.FramebufferComplete) return false;
        GL.BlitFramebuffer(x,y,x+width,y+width,dx,dy,dx+cell,dy+cell,ClearBufferMask.ColorBufferBit,BlitFramebufferFilter.Linear);
        sprite.Slot=slot;
        sprite.NextLevel++;
        return true;
    }

    public void Bind(IShaderProgram shader)
    {
        shader.Uniform("textureRange", settings.Enabled && settings.CacheProcessedTextures ? (float)settings.MaxTextureResolution : -1f,
            (float)settings.MinTextureResolution, settings.DistanceBasedScaling ? 1f : 0f, settings.GenerateMipmaps ? 1f : 0f);
        shader.Uniform("cacheSettings", enabled ? (float)Count : 0f,(float)distanceLevels,settings.GenerateMipmaps?1f:0f,(float)lastLevel);
        shader.Uniform("textureNativeDetail",enabled && settings.MaxTextureResolution==0 ? 1f : 0f);
        float average=settings.Enabled && settings.CacheProcessedTextures && settings.MinTextureResolution==1 ?
            size==1 ? 2f : settings.DistanceBasedScaling ? 1f : 0f : 0f;
        shader.Uniform("textureAverageAllowed",average);
    }

    public void Dispose()
    {
        GL.DeleteFramebuffer(readFbo); GL.DeleteFramebuffer(drawFbo); GL.DeleteTexture(texture);
        readFbo=drawFbo=texture=0; Bytes=0; Count=0;
        active=null; pending.Clear(); sprites.Clear();
    }
}
