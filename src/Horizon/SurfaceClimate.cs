using Vintagestory.API.Datastructures;

namespace TerraVista;

internal static class SurfaceClimate
{
    public const int Width=HorizonView.PatchWidth, Bytes=2*Width*Width;
    public static ColumnPos Origin(ColumnPos p) => new(p.X & -Width,p.Z & -Width);

    // Sample the same padded regional map as the chunk tesselator. Keeping raw
    // sea-level climate lets the renderer apply altitude and the current season.
    public static byte[]? Sample(ColumnPos origin,int regionSize,Func<int,int,IntDataMap2D?> getRegion)
    {
        if (regionSize<1) return null;
        byte[]? result=null;
        int previousX=-1,previousZ=-1;
        IntDataMap2D? map=null;
        for (int z=0;z<Width;z++)
        for (int x=0;x<Width;x++)
        {
            int wx=(origin.X+x)*32+16,wz=(origin.Z+z)*32+16;
            int rx=wx/regionSize,rz=wz/regionSize;
            if (rx!=previousX || rz!=previousZ)
            {
                map=getRegion(rx,rz);
                // Network packets can use a power-of-two backing array with spare capacity.
                if (map?.InnerSize is not >0 || map.Size<2 || map.Data==null || map.Data.Length<(long)map.Size*map.Size) return null;
                previousX=rx; previousZ=rz;
            }
            float scale=(float)map!.InnerSize/regionSize;
            float min=0.5f-map.TopLeftPadding,max=MathF.BitDecrement(min+map.Size-1);
            int color=map.GetColorLerpedCorrectly(Math.Clamp((wx%regionSize)*scale,min,max),Math.Clamp((wz%regionSize)*scale,min,max));
            result??=new byte[Bytes];
            int i=(z*Width+x)*2;
            result[i]=(byte)(color>>16);
            result[i+1]=(byte)(color>>8);
        }
        return result;
    }
}
