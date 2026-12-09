using TerraVista;

internal static class HorizonTextureFilterChecks
{
    public static void Run()
    {
        var blackAndWhite=new HorizonSwatches.Mean();
        blackAndWhite.Add(0,0,0,255);
        blackAndWhite.Add(255,255,255,255);
        int linearMean=blackAndWhite.Color();
        int channel=linearMean&255;
        Check(channel is >=187 and <=188 && ((linearMean>>8)&255)==channel && ((linearMean>>16)&255)==channel,
            $"linear-light mip average should encode half radiance near sRGB 188, got 0x{linearMean:x6}");

        var transparentEdge=new HorizonSwatches.Mean();
        transparentEdge.Add(255,255,255,0);
        transparentEdge.Add(0,0,0,255);
        Check(transparentEdge.Color()==0 && Math.Abs(transparentEdge.Opacity(2,1)-0.5f)<0.0001f,
            "transparent texels contributed fringe color or changed measured alpha coverage");

        var left=new HorizonSwatches.Mean();
        var right=new HorizonSwatches.Mean();
        left.Add(32,64,96,100);
        right.Add(192,160,128,255);
        var combined=left+right;
        var direct=new HorizonSwatches.Mean();
        direct.Add(32,64,96,100);
        direct.Add(192,160,128,255);
        Check(combined.Color()==direct.Color(),"merging atlas tiles changed their alpha-weighted linear color");
    }

    private static void Check(bool condition,string message)
    {
        if(!condition) throw new Exception(message);
    }
}
