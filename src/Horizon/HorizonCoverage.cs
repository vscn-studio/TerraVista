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
        long x0=(long)p.X-originX,z0=(long)p.Z-originZ;
        int startZ=(int)Math.Clamp(-z0,0,SurfaceClimate.Width);
        int endZ=(int)Math.Clamp((long)height-z0,0,SurfaceClimate.Width);
        int startX=(int)Math.Clamp(-x0,0,SurfaceClimate.Width);
        int endX=(int)Math.Clamp((long)width-x0,0,SurfaceClimate.Width);
        for (int z=startZ;z<endZ;z++)
        for (int x=startX;x<endX;x++)
        {
            int targetX=(int)(x+x0),targetZ=(int)(z+z0);
            int i=(targetZ*width+targetX)*4, s=(z*SurfaceClimate.Width+x)*2;
            pixels[i+1]=data[s]; pixels[i+2]=data[s+1]; pixels[i+3]=byte.MaxValue;
        }
    }
    public int Texture => texture;

    public void Upload(HorizonOwnership map,HashSet<ColumnPos>? changed=null)
    {
        if (!HorizonOwnership.TryCoverageBufferLength(map.Width,map.Height,out int bufferLength) ||
            map.Steps.Length!=map.Width*map.Height) return;
        int old = GL.GetInteger(GetPName.TextureBinding2D);
        bool resized=width!=map.Width || height!=map.Height;
        if (resized || originX!=(map.X>>5) || originZ!=(map.Z>>5))
        {
            changed=null;
            width=map.Width; height=map.Height; originX=map.X>>5; originZ=map.Z>>5;
            if (resized) pixels=new byte[bufferLength]; else Array.Clear(pixels);
            for (long z=(long)originZ & -SurfaceClimate.Width;z<(long)originZ+height;z+=SurfaceClimate.Width)
            for (long x=(long)originX & -SurfaceClimate.Width;x<(long)originX+width;x+=SurfaceClimate.Width)
                if (x is >=int.MinValue and <=int.MaxValue && z is >=int.MinValue and <=int.MaxValue &&
                    climates.TryGetValue(new((int)x,(int)z),out var data)) WriteClimate(new((int)x,(int)z),data);
        }
        GL.BindTexture(TextureTarget.Texture2D, texture);
        if (changed==null)
            for (int z=0;z<height;z++) WriteOwners(0,z,width);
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
            foreach (var p in changed) UploadRegion((long)p.X*64,(long)p.Z*64,64,true);
            foreach (var p in dirtyClimate) UploadRegion(p.X,p.Z,SurfaceClimate.Width,false);
        }
        dirtyClimate.Clear();
        GL.BindTexture(TextureTarget.Texture2D, old);

        // Red stores the winning tile's step. Climate and its validity occupy GBA.
        void WriteOwners(int x,int z,int count)
        {
            for (int i=z*width+x,end=i+count;i<end;i++) pixels[i*4]=map.Steps[i];
        }
        void UploadRegion(long x,long z,int span,bool ownersChanged)
        {
            long left=x-originX,top=z-originZ;
            int sx=(int)Math.Clamp(left,0,width),sz=(int)Math.Clamp(top,0,height);
            int w=(int)(Math.Clamp(left+span,0,width)-sx),h=(int)(Math.Clamp(top+span,0,height)-sz);
            if (w<=0 || h<=0) return;
            for (int row=0;row<h;row++)
            {
                int i=(sz+row)*width+sx;
                if (ownersChanged) WriteOwners(sx,sz+row,w);
                Array.Copy(pixels,i*4,scratch,row*w*4,w*4);
            }
            GL.TexSubImage2D(TextureTarget.Texture2D,0,sx,sz,w,h,PixelFormat.Rgba,PixelType.UnsignedByte,scratch);
        }
    }
    public void Dispose() => GL.DeleteTexture(texture);
}
