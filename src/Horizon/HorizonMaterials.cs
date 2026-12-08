using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;

namespace TerraVista;

// Six faces per block, with an atlas rectangle and filter color for each.
// Atlas coordinates are resolved on this client, never persisted or sent by the server.
internal sealed class HorizonMaterials : IDisposable
{
    private const int Width=256;
    private const int Entries=16, OverlayFlag=1<<14;
    public const int SkyWidth=64, SkyHeight=36;
    private readonly ICoreClientAPI api;
    private readonly bool[] resolved;
    public HorizonTextureCache Cache { get; private set; }
    private readonly List<(int Sub, int FlagIndex, int AtlasFlags)> cacheableFaces = [];
    private readonly HashSet<int> usedSprites = [];
    private readonly int spriteTableRow, spriteCount;
    private HorizonSwatches? swatches;
    public int SampledSprites { get; private set; }
    public int PaletteKiB => (table.Length/(Width*4)-spriteTableRow)*Width*16/1024;
    private long nextDeferredBake;
    private readonly float[] table, row=new float[Width*4];
    private readonly HashSet<int> changed=[];
    private readonly int lookup;
    private readonly int skyFramebuffer;
    private long nextSkySample;
    public bool SkyReady { get; private set; }
    private readonly int[] previousTextures=new int[16];
    private readonly int[] touched=new int[16];
    private int touchedCount;
    private readonly int climateSampler=GL.GenSampler();
    private int previousUnit,previousClimateSampler;
    public int Count { get; private set; }
    public HorizonMaterials(ICoreClientAPI api,TextureOptimizationSettings settings)
    {
        this.api=api;
        Cache=new(api,settings,PublishSprite);
        resolved=new bool[api.World.Blocks.Count];
        spriteTableRow=(resolved.Length*Entries+Width-1)/Width;
        spriteCount=Math.Min(ModelSpriteIndex.Limit,api.BlockTextureAtlas.Positions.Length);
        int height=spriteTableRow+(spriteCount*8+Width-1)/Width;
        table=new float[Width*height*4];
        if (settings.Enabled && settings.CacheProcessedTextures) swatches=new(PublishSwatch);
        int old=GL.GetInteger(GetPName.TextureBinding2D);
        lookup=GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2D,lookup);
        // Material rows use texelFetch. The last rows can share the same sampler
        // for a filtered sky image, even on a GPU with just 16 fragment units.
        GL.TexImage2D(TextureTarget.Texture2D,0,PixelInternalFormat.Rgba32f,Width,height+SkyHeight,0,PixelFormat.Rgba,PixelType.Float,IntPtr.Zero);
        GL.TexSubImage2D(TextureTarget.Texture2D,0,0,0,Width,height,PixelFormat.Rgba,PixelType.Float,table);
        GL.TexParameter(TextureTarget.Texture2D,TextureParameterName.TextureMinFilter,(int)TextureMinFilter.Linear);
        GL.TexParameter(TextureTarget.Texture2D,TextureParameterName.TextureMagFilter,(int)TextureMagFilter.Linear);
        GL.BindTexture(TextureTarget.Texture2D,old);
        int oldDraw=GL.GetInteger(GetPName.DrawFramebufferBinding);
        skyFramebuffer=GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer,skyFramebuffer);
        GL.FramebufferTexture2D(FramebufferTarget.DrawFramebuffer,FramebufferAttachment.ColorAttachment0,TextureTarget.Texture2D,lookup,0);
        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer,oldDraw);
        GL.SamplerParameter(climateSampler,SamplerParameterName.TextureMagFilter,(int)TextureMagFilter.Linear);
        GL.SamplerParameter(climateSampler,SamplerParameterName.TextureMinFilter,(int)TextureMinFilter.NearestMipmapLinear);
    }

    // Sample after the sky dome and before the sun disk, terrain and clouds.
    public void SampleSky(FrameBufferRef scene)
    {
        long now=Environment.TickCount64;
        if (now<nextSkySample || scene.Width<=0 || scene.Height<=0) return;
        int read=GL.GetInteger(GetPName.ReadFramebufferBinding);
        int draw=GL.GetInteger(GetPName.DrawFramebufferBinding);
        GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,scene.FboId);
        int source=GL.GetInteger(GetPName.ReadBuffer);
        bool scissor=GL.IsEnabled(EnableCap.ScissorTest);
        try
        {
            GL.ReadBuffer(ReadBufferMode.ColorAttachment0);
            GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer,skyFramebuffer);
            if (scissor) GL.Disable(EnableCap.ScissorTest);
            int row=table.Length/(Width*4);
            GL.BlitFramebuffer(0,0,scene.Width,scene.Height,0,row,SkyWidth,row+SkyHeight,
                ClearBufferMask.ColorBufferBit,BlitFramebufferFilter.Linear);
            SkyReady=true;
            nextSkySample=now+64;
        }
        finally
        {
            if (scissor) GL.Enable(EnableCap.ScissorTest);
            GL.ReadBuffer((ReadBufferMode)source);
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,read);
            GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer,draw);
        }
    }
    public void Include(int[] ids)
    {
        foreach (int id in ids)
            if (id>0 && id<resolved.Length && !resolved[id]) Resolve(id);
    }

    private void Resolve(int id)
    {
        resolved[id]=true;
        var b=api.World.Blocks[id];
        if (b.IsMissing || b.Textures==null || b.Textures.Count==0) return;
        int Sub(string key) => b.Textures.TryGetValue(key,out var tex) ? ValidSub(tex?.Baked?.TextureSubId ?? -1) : -1;
        var native=((ClientMain)api.World).FastBlockTextureSubidsByBlockAndFace[id];
        int overlay=-1;
        if (b.DrawType==EnumDrawType.TopSoil)
        {
            if (native is {Length:>6}) overlay=ValidSub(native[6]);
            if (overlay<0) overlay=Sub("specialSecondTexture");
        }
        bool water=b.BlockMaterial==EnumBlockMaterial.Water;
        int first=b.Textures.Values.Select(t=>ValidSub(t?.Baked?.TextureSubId??-1)).FirstOrDefault(n=>n>=0,-1);
        int all=Sub("all"), sides=Sub("sides");
        if (sides<0) sides=Sub("side");
        int top=Sub("up");
        if (top<0) top=Sub("top");
        if (top<0) top=all>=0?all:first;
        bool leaves=b.BlockMaterial is EnumBlockMaterial.Leaves or EnumBlockMaterial.Plant;
        for (int face=0;face<6;face++)
        {
            int sub=native is {Length:>=6} ? ValidSub(native[VoxelModels.NativeFaces[face].Index]) : -1;
            if (sub<0) sub=face==0?top:Sub(FaceNames[face]);
            if (sub<0 && face==5) sub=Sub("bottom");
            if (sub<0) sub=sides>=0?sides:all>=0?all:top;
            int texel=id*Entries+face*2;
            int flags=(leaves?16:0) | (water?32:0);
            if (overlay>=0 && face!=5) flags |= OverlayFlag;
            Define(texel*4,sub,flags, !leaves && !water && b.RenderPass is (EnumChunkRenderPass.Opaque or EnumChunkRenderPass.TopSoil) && SurfaceCapture.UsesCubeFaces(b));
        }
        if (overlay>=0) Define((id*Entries+12)*4,overlay,0);
        if (water && b is IBlockFlowing liquid && liquid.FlowNormali is {} flow)
        {
            float speed=b.PushSpeed/0.00075f;
            int k=(id*Entries+14)*4;
            table[k]=flow.X*speed*0.5f; table[k+1]=flow.Z*speed*0.5f;
        }
        changed.Add(id*Entries/Width);
        Count++;
    }
    private static readonly string[] FaceNames=["up","west","east","north","south","down"];
    private int ValidSub(int id)
    {
        var atlas=api.BlockTextureAtlas;
        if (id<=0 || id>=atlas.Positions.Length || atlas.Positions[id] is not {} p || p.atlasNumber>=8) return -1;
        var u=atlas.UnknownTexturePosition;
        return u!=null && u.atlasNumber==p.atlasNumber && u.ContainsUV((p.x1+p.x2)*0.5f,(p.y1+p.y2)*0.5f) ? -1 : id;
    }
    private int SpriteIndex(int sub) => (spriteTableRow*Width+sub*8)*4;

    public bool UseSprite(int sub)
    {
        if ((uint)sub >= spriteCount) return false;
        if (!usedSprites.Add(sub)) return true;
        var atlas = api.BlockTextureAtlas;
        var p = atlas.Positions[sub];
        int k = SpriteIndex(sub);
        table[k]=p.x1; table[k+1]=p.y1; table[k+2]=p.x2; table[k+3]=p.y2;
        changed.Add(k/(Width*4));
        swatches?.Add(atlas,sub);
        return true;
    }

    private void PublishSwatch(int sub, int width, int height, HorizonSwatches.Mean[] cells)
    {
        Span<HorizonSwatches.Mean> quarters = stackalloc HorizonSwatches.Mean[4];
        quarters.Clear();
        for (int i=0;i<16;i++) quarters[(i>>3)*2+((i&3)>>1)] += cells[i];
        var left=quarters[0]+quarters[2];
        var right=quarters[1]+quarters[3];
        var combined=left+right;
        int whole=combined.Color(), k=SpriteIndex(sub);
        table[k+4]=whole; table[k+5]=left.Color(whole); table[k+6]=right.Color(whole); table[k+7]=1;
        table[k+12]=whole; table[k+13]=combined.Opacity(width,height); table[k+15]=1;
        // A one-pixel-high strip fills every thumbnail row with its own texels.
        static int Bin(int index,int length,int bins)
        {
            if (length>=bins) return index;
            int pixel=(int)((index+0.5)*length/bins);
            return (int)((pixel+0.5)*bins/length);
        }
        for (int y=0;y<2;y++) for (int x=0;x<2;x++)
            table[k+8+2*y+x]=quarters[2*Bin(y,height,2)+Bin(x,width,2)].Color(whole);
        for (int y=0;y<4;y++) for (int x=0;x<4;x++)
            table[k+16+4*y+x]=cells[4*Bin(y,height,4)+Bin(x,width,4)].Color(whole);
        changed.Add(k/(Width*4));
        SampledSprites++;
    }

    public void Prepare(bool spareTime)
    {
        long now=Environment.TickCount64;
        if (!spareTime && now<nextDeferredBake) return;
        nextDeferredBake=now+40;
        int limit=spareTime ? 2 : 1;
        Cache.Prepare(limit);
        swatches?.Prepare(limit);
    }

    private void Define(int k,int sub,int flags,bool cache=false)
    {
        var atlas=api.BlockTextureAtlas;
        if (sub<0 || sub>=atlas.Positions.Length || atlas.Positions[sub] is not {} p || p.atlasNumber>=8) return;
        table[k]=p.x1; table[k+1]=p.y1; table[k+2]=p.x2; table[k+3]=p.y2;
        int avg=atlas.GetAverageColor(sub);
        UseSprite(sub);
        table[k+4]=((sub<spriteCount ? sub : 0)<<8)|(avg&255);
        table[k+5]=((avg>>8)&255)/255f; table[k+6]=((avg>>16)&255)/255f;
        int atlasFlags = (p.atlasNumber+1) | flags | (cache ? 1<<10 : 0);
        if (cache) cacheableFaces.Add((sub, k+7, atlasFlags));
        table[k+7] = atlasFlags | (cache ? Cache.Register(sub,p,k+7) : 0);
    }

    public void SetTextureSettings(TextureOptimizationSettings settings)
    {
        Cache.Dispose();
        Cache = new(api, settings, PublishSprite);
        if (settings.Enabled && settings.CacheProcessedTextures)
        {
            if (swatches == null)
            {
                swatches = new(PublishSwatch);
                foreach (int sub in usedSprites)
                    if (table[SpriteIndex(sub)+7] == 0) swatches.Add(api.BlockTextureAtlas,sub);
            }
        }
        else { swatches?.Dispose(); swatches=null; }
        // Resident meshes reference material IDs. Restore their original atlas flags
        // until Prepare publishes fresh slots, including when the cache is switched off.
        foreach (var (sub, index, atlasFlags) in cacheableFaces)
        {
            table[index] = atlasFlags | Cache.Register(sub, api.BlockTextureAtlas.Positions[sub], index);
            changed.Add(index / (Width*4));
        }
    }
    private void PublishSprite(int flagIndex,int flags)
    {
        table[flagIndex]=(int)table[flagIndex]|flags;
        changed.Add(flagIndex/(Width*4));
    }
    private static readonly string[] Samplers=["atlas0","atlas1","atlas2","atlas3","atlas4","atlas5","atlas6","atlas7"];
    public void SaveBindings()
    {
        previousUnit=GL.GetInteger(GetPName.ActiveTexture);
        touchedCount=0;
        int pages=api.BlockTextureAtlas.AtlasTextures.Count;
        for (int i=0; i<previousTextures.Length; i++)
        {
            if (i>=4+pages && i<=11 && !(i==11 && Cache.Texture!=0)) continue;
            GL.ActiveTexture(TextureUnit.Texture0+i);
            touched[touchedCount++]=i;
            previousTextures[i]=GL.GetInteger(GetPName.TextureBinding2D);
            if (i==2) previousClimateSampler=GL.GetInteger(GetPName.SamplerBinding);
        }
    }
    public void Bind(IShaderProgram shader)
    {
        if (changed.Count>0)
        {
            int old=GL.GetInteger(GetPName.TextureBinding2D);
            GL.BindTexture(TextureTarget.Texture2D,lookup);
            foreach (int y in changed)
            {
                Array.Copy(table,y*Width*4,row,0,row.Length);
                GL.TexSubImage2D(TextureTarget.Texture2D,0,0,y,Width,1,PixelFormat.Rgba,PixelType.Float,row);
            }
            GL.BindTexture(TextureTarget.Texture2D,old); changed.Clear();
        }
        shader.BindTexture2D("materialTable",lookup,12);
        shader.Uniform("spriteTableRow",spriteTableRow);
        var atlas=api.BlockTextureAtlas.AtlasTextures;
        if (atlas.Count==0) return;
        shader.BindTexture2D("colorAtlas",atlas[0].TextureId,2);
        GL.BindSampler(2,climateSampler);
        Cache.Bind(shader);
        for (int i=0;i<8;i++)
        {
            if (i<atlas.Count) shader.BindTexture2D(Samplers[i],atlas[i].TextureId,4+i);
            else if (i==7 && Cache.Texture!=0) shader.BindTexture2D(Samplers[i],Cache.Texture,11);
            else shader.Uniform(Samplers[i],4);
        }
    }
    public void Unbind()
    {
        for (int index=0; index<touchedCount; index++)
        {
            int i=touched[index];
            GL.ActiveTexture(TextureUnit.Texture0+i);
            GL.BindTexture(TextureTarget.Texture2D,previousTextures[i]);
        }
        GL.BindSampler(2,previousClimateSampler);
        GL.ActiveTexture((TextureUnit)previousUnit);
    }
    public void Dispose() { swatches?.Dispose(); Cache.Dispose(); GL.DeleteFramebuffer(skyFramebuffer); GL.DeleteSampler(climateSampler); GL.DeleteTexture(lookup); }
}
