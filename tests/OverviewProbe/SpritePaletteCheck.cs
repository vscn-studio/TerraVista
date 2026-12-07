using System.Reflection;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.Client.NoObf;

namespace TerraVista.Tests;

internal static class SpritePaletteCheck
{
    public static IEnumerable<int> Run(ICoreClientAPI api, object materials)
    {
        var type=materials.GetType();
        object Field(string name)=>type.GetField(name,BindingFlags.NonPublic|BindingFlags.Instance)!.GetValue(materials)!;
        var atlas=api.BlockTextureAtlas;
        var targets=new Dictionary<string,int>();
        foreach (var b in api.World.Blocks)
        {
            if (b?.Textures==null) continue;
            string kind=b.BlockMaterial.ToString();
            if (kind is "Leaves" or "Ice" or "Water" && !targets.ContainsKey(kind))
            {
                var texture=b.Textures.Values.FirstOrDefault(t=>t?.Baked?.TextureSubId>0);
                if (texture!=null) targets.Add(kind,texture.Baked.TextureSubId);
            }
            if (b.DrawType==EnumDrawType.TopSoil && !targets.ContainsKey("Grass") &&
                ((ClientMain)api.World).FastBlockTextureSubidsByBlockAndFace[b.Id] is { Length: >6 } faces && faces[6]>0)
                targets.Add("Grass",faces[6]);
            if (targets.Count==4) break;
        }
        if (targets.Count!=4) throw new InvalidDataException("Missing foliage, ice, water or grass texture fixture.");
        var use=type.GetMethod("UseSprite")!;
        foreach (int sub in targets.Values) use.Invoke(materials,[sub]);
        int baseRow=(int)Field("spriteTableRow");
        var table=(float[])Field("table");
        foreach (var (kind,sub) in targets)
        {
            int sx=(sub&31)*8, sy=baseRow+(sub>>5);
            while (table[(sy*256+sx)*4+7]==0) yield return 0;
            var p=atlas.Positions[sub];
            int width=atlas.Size.Width,height=atlas.Size.Height;
            int x=(int)Math.Round((p.x1-atlas.SubPixelPaddingX)*width);
            int y=(int)Math.Round((p.y1-atlas.SubPixelPaddingY)*height);
            int w=(int)Math.Round((p.x2+atlas.SubPixelPaddingX)*width)-x;
            int h=(int)Math.Round((p.y2+atlas.SubPixelPaddingY)*height)-y;
            int old=GL.GetInteger(GetPName.ReadFramebufferBinding), fbo=GL.GenFramebuffer();
            var pixels=new byte[w*h*4];
            var entries=new float[32];
            try
            {
                GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,fbo);
                GL.FramebufferTexture2D(FramebufferTarget.ReadFramebuffer,FramebufferAttachment.ColorAttachment0,TextureTarget.Texture2D,atlas.AtlasTextures[p.atlasNumber].TextureId,0);
                GL.ReadPixels(x,y,w,h,PixelFormat.Rgba,PixelType.UnsignedByte,pixels);
                GL.FramebufferTexture2D(FramebufferTarget.ReadFramebuffer,FramebufferAttachment.ColorAttachment0,TextureTarget.Texture2D,(int)Field("lookup"),0);
                GL.ReadPixels(sx,sy,8,1,PixelFormat.Rgba,PixelType.Float,entries);
            }
            finally { GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,old); GL.DeleteFramebuffer(fbo); }
            int Expected(double x0,double x1,double y0,double y1,int fallback)
            {
                long red=0,green=0,blue=0,alpha=0;
                for (int j=0;j<h;j++) for (int i=0;i<w;i++)
                {
                    if (i+.5<x0*w || i+.5>=x1*w || j+.5<y0*h || j+.5>=y1*h) continue;
                    int k=4*(j*w+i), a=pixels[k+3];
                    red+=a*pixels[k]; green+=a*pixels[k+1]; blue+=a*pixels[k+2]; alpha+=a;
                }
                int Channel(long sum)=>(int)Math.Floor((double)sum/alpha+.5);
                return alpha==0 ? fallback : Channel(red)|(Channel(green)<<8)|(Channel(blue)<<16);
            }
            int mean=Expected(0,1,0,1,0);
            void Match(int index,int expected)
            {
                if (entries[index]!=expected) throw new InvalidDataException($"{kind} palette texel {index}: GPU {entries[index]}, source {expected}.");
            }
            Match(4,mean); Match(5,Expected(0,.5,0,1,mean)); Match(6,Expected(.5,1,0,1,mean)); Match(7,1);
            for (int n=2; n<=4; n*=2)
            for (int z=0;z<n;z++) for (int i=0;i<n;i++)
                Match((n==2?8:16)+z*n+i,Expected((double)i/n,(i+1d)/n,(double)z/n,(z+1d)/n,mean));
        }
    }
}
