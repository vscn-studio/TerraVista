using OpenTK.Graphics.OpenGL;

namespace TerraVista;

internal sealed class HorizonCoverage : IDisposable
{
    private readonly int texture = GL.GenTexture();
    private int width, height, originX, originZ;
    private byte[] pixels=[];
    private readonly byte[] scratch=new byte[64*64*4];
    private readonly HashSet<ColumnPos> dirtyClimate=[];
    private readonly Dictionary<ColumnPos,byte[]> climates=[];
    public int ClimateCount=>climates.Count;
    public void SetClimate(ColumnPos p,byte[] data)
    {
        climates[p]=data;
        WriteClimate(p,data);
        dirtyClimate.Add(p);
    }

    private void WriteClimate(ColumnPos p,byte[] data)
    {
        int x0=p.X-originX,z0=p.Z-originZ;
        for (int z=Math.Max(0,-z0);z<Math.Min(SurfaceClimate.Width,height-z0);z++)
        for (int x=Math.Max(0,-x0);x<Math.Min(SurfaceClimate.Width,width-x0);x++)
        {
            int i=((z+z0)*width+x+x0)*4, s=(z*SurfaceClimate.Width+x)*2;
            pixels[i+1]=data[s]; pixels[i+2]=data[s+1]; pixels[i+3]=255;
        }
    }
    public int Texture => texture;

    public void Upload(HorizonOwnership map,HashSet<ColumnPos>? changed=null)
    {
        if (map.Width == 0 || map.Height == 0) return;
        int old = GL.GetInteger(GetPName.TextureBinding2D);
        bool resized=width!=map.Width || height!=map.Height;
        if (resized || originX!=(map.X>>5) || originZ!=(map.Z>>5))
        {
            changed=null;
            width=map.Width; height=map.Height; originX=map.X>>5; originZ=map.Z>>5;
            if (resized) pixels=new byte[width*height*4]; else Array.Clear(pixels);
            for (int z=originZ & -SurfaceClimate.Width;z<originZ+height;z+=SurfaceClimate.Width)
            for (int x=originX & -SurfaceClimate.Width;x<originX+width;x+=SurfaceClimate.Width)
                if (climates.TryGetValue(new(x,z),out var data)) WriteClimate(new(x,z),data);
        }
        GL.BindTexture(TextureTarget.Texture2D, texture);
        if (changed==null)
            for (int i=0;i<map.Steps.Length;i++) pixels[i*4]=map.Steps[i];
        if (resized)
        {
            GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8, width, height, 0,
                PixelFormat.Rgba, PixelType.UnsignedByte, pixels);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Linear);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Linear);
            GL.TexParameter(TextureTarget.Texture2D,TextureParameterName.TextureWrapS,(int)TextureWrapMode.ClampToEdge);
            GL.TexParameter(TextureTarget.Texture2D,TextureParameterName.TextureWrapT,(int)TextureWrapMode.ClampToEdge);
        }
        else if (changed==null) GL.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, width, height, PixelFormat.Rgba, PixelType.UnsignedByte, pixels);
        else
        {
            foreach (var p in changed) UploadRegion(p.X*64,p.Z*64,64);
            foreach (var p in dirtyClimate) UploadRegion(p.X,p.Z,SurfaceClimate.Width);
        }
        dirtyClimate.Clear();
        GL.BindTexture(TextureTarget.Texture2D, old);

        void UploadRegion(int x,int z,int span)
        {
            int sx=Math.Max(0,x-originX),sz=Math.Max(0,z-originZ);
            int w=Math.Min(width,x-originX+span)-sx,h=Math.Min(height,z-originZ+span)-sz;
            if (w<=0 || h<=0) return;
            for (int row=0;row<h;row++)
            {
                int i=(sz+row)*width+sx;
                for (int k=i;k<i+w;k++) pixels[k*4]=map.Steps[k];
                Array.Copy(pixels,i*4,scratch,row*w*4,w*4);
            }
            GL.TexSubImage2D(TextureTarget.Texture2D,0,sx,sz,w,h,PixelFormat.Rgba,PixelType.UnsignedByte,scratch);
        }
    }
    public void Dispose() => GL.DeleteTexture(texture);
}
