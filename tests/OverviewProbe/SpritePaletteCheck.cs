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
        var upload=type.GetMethod("UploadChangedRows",BindingFlags.Instance|BindingFlags.NonPublic)!;
        int baseRow=(int)Field("spriteTableRow");
        var table=(float[])Field("table");
        foreach (var (kind,sub) in targets)
        {
            int sx=(sub&31)*8, sy=baseRow+(sub>>5);
            while (table[(sy*256+sx)*4+7]==0) yield return 0;
            // A cold world can have a measured sprite before its first LOD draw.
            // Flush through the same entry point Bind uses before reading the GPU.
            upload.Invoke(materials,null);
            var p=atlas.Positions[sub];
            int width=atlas.Size.Width,height=atlas.Size.Height;
            int x=(int)Math.Round((p.x1-atlas.SubPixelPaddingX)*width);
            int y=(int)Math.Round((p.y1-atlas.SubPixelPaddingY)*height);
            int w=(int)Math.Round((p.x2+atlas.SubPixelPaddingX)*width)-x;
            int h=(int)Math.Round((p.y2+atlas.SubPixelPaddingY)*height)-y;
            int old=GL.GetInteger(GetPName.ReadFramebufferBinding), fbo=GL.GenFramebuffer();
            int pack=GL.GetInteger(GetPName.PixelPackBufferBinding), alignment=GL.GetInteger(GetPName.PackAlignment);
            int packRowLength=GL.GetInteger(GetPName.PackRowLength), skipRows=GL.GetInteger(GetPName.PackSkipRows), skipPixels=GL.GetInteger(GetPName.PackSkipPixels);
            var pixels=new byte[w*h*4];
            var entries=new float[32];
            try
            {
                GL.BindBuffer(BufferTarget.PixelPackBuffer,0);
                GL.PixelStore(PixelStoreParameter.PackAlignment,1); GL.PixelStore(PixelStoreParameter.PackRowLength,0);
                GL.PixelStore(PixelStoreParameter.PackSkipRows,0); GL.PixelStore(PixelStoreParameter.PackSkipPixels,0);
                GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,fbo);
                void Attach(int texture)
                {
                    GL.FramebufferTexture2D(FramebufferTarget.ReadFramebuffer,FramebufferAttachment.ColorAttachment0,TextureTarget.Texture2D,texture,0);
                    GL.ReadBuffer(ReadBufferMode.ColorAttachment0);
                    var status=GL.CheckFramebufferStatus(FramebufferTarget.ReadFramebuffer);
                    if (status!=FramebufferErrorCode.FramebufferComplete) throw new InvalidDataException($"{kind} texture {texture}: {status}");
                }
                Attach(atlas.AtlasTextures[p.atlasNumber].TextureId);
                GL.ReadPixels(x,y,w,h,PixelFormat.Rgba,PixelType.UnsignedByte,pixels);
                Attach((int)Field("lookup"));
                GL.ReadPixels(sx,sy,8,1,PixelFormat.Rgba,PixelType.Float,entries);
            }
            finally
            {
                GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,old); GL.DeleteFramebuffer(fbo);
                GL.PixelStore(PixelStoreParameter.PackAlignment,alignment); GL.PixelStore(PixelStoreParameter.PackRowLength,packRowLength);
                GL.PixelStore(PixelStoreParameter.PackSkipRows,skipRows); GL.PixelStore(PixelStoreParameter.PackSkipPixels,skipPixels);
                GL.BindBuffer(BufferTarget.PixelPackBuffer,pack);
            }
            (int Color,float Coverage) Expected(double x0,double x1,double y0,double y1,int fallback)
            {
                long red=0,green=0,blue=0,alpha=0;
                int count=0;
                static int Linear(byte value)
                {
                    double c=value/255d;
                    return (int)Math.Round(65535*(c<=0.04045 ? c/12.92 : Math.Pow((c+0.055)/1.055,2.4)));
                }
                for (int j=0;j<h;j++) for (int i=0;i<w;i++)
                {
                    if (i+.5<x0*w || i+.5>=x1*w || j+.5<y0*h || j+.5>=y1*h) continue;
                    int k=4*(j*w+i), a=pixels[k+3];
                    red+=a*Linear(pixels[k]); green+=a*Linear(pixels[k+1]); blue+=a*Linear(pixels[k+2]); alpha+=a;
                    count++;
                }
                int Channel(long sum)
                {
                    double linear=sum/(65535d*alpha);
                    return (int)Math.Round(255*(linear<=0.0031308 ? linear*12.92 : 1.055*Math.Pow(linear,1d/2.4)-0.055));
                }
                return alpha==0 ? (fallback,0f) : (Channel(red)|(Channel(green)<<8)|(Channel(blue)<<16),(float)(alpha/(255d*count)));
            }
            var mean=Expected(0,1,0,1,0);
            void Match(int index,float expected)
            {
                if (entries[index]!=expected) throw new InvalidDataException($"{kind} sprite {sub}, palette index {index}: GPU {entries[index]} (ready {entries[7]}), CPU {table[(sy*256+sx)*4+index]}, atlas {expected} at {x},{y} {w}x{h}.");
            }
            Match(4,mean.Color); Match(5,Expected(0,.5,0,1,mean.Color).Color); Match(6,Expected(.5,1,0,1,mean.Color).Color); Match(7,1);
            Match(12,mean.Color); Match(13,mean.Coverage);
            int leftAlpha=(int)MathF.Round(255*Expected(0,.5,0,1,0).Coverage);
            int rightAlpha=(int)MathF.Round(255*Expected(.5,1,0,1,0).Coverage);
            Match(15,1 | leftAlpha<<1 | rightAlpha<<9);
            int packed=0;
            static int Bin(int index,int size,int n) => size>=n ? index : (int)(((int)((index+.5)*size/n)+.5)*n/size);
            for (int n=2; n<=4; n*=2)
            for (int z=0;z<n;z++) for (int i=0;i<n;i++)
            {
                int column=Bin(i,w,n),row=Bin(z,h,n);
                var region=Expected((double)column/n,(column+1d)/n,(double)row/n,(row+1d)/n,mean.Color);
                Match((n==2?8:16)+z*n+i,region.Color);
                if (n==2) packed|=(int)MathF.Round(region.Coverage*63)<<(6*(z*n+i));
            }
            Match(14,packed);
        }
    }
}
