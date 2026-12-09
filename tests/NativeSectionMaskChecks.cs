internal static class NativeSectionMaskChecks
{
    public static void Run()
    {
        for(int first=0;first<8;first++)
        for(int last=first;last<8;last++)
        for(int interior=0;interior<256;interior++)
        for(int shell=0;shell<256;shell++)
        {
            Check(Direct((byte)interior,(byte)shell,first,last)==Grouped((byte)interior,(byte)shell,first,last),
                "grouped native-section mask differed inside an eight-section channel");
        }

        var random=new Random(193847);
        for(int iteration=0;iteration<100000;iteration++)
        {
            byte[] interiors=new byte[16],shells=new byte[16];
            random.NextBytes(interiors);
            random.NextBytes(shells);
            int first=random.Next(0,96),last=random.Next(first,128);
            Check(Direct(interiors,shells,first,last)==Grouped(interiors,shells,first,last),
                "grouped native-section mask differed across channel/height boundaries");
        }
    }

    private static bool Direct(byte interior,byte shell,int first,int last)
    {
        for(int section=first;section<=last;section++)
            if((interior&shell&(1<<(section&7)))==0) return false;
        return true;
    }

    private static bool Grouped(byte interior,byte shell,int first,int last)
    {
        int mask=((1<<(last-first+1))-1)<<first;
        return (interior&shell&mask)==mask;
    }

    private static bool Direct(ReadOnlySpan<byte> interiors,ReadOnlySpan<byte> shells,int first,int last)
    {
        for(int section=first;section<=last;section++)
        {
            int bit=1<<(section&7),group=section>>3;
            if((interiors[group]&shells[group]&bit)==0) return false;
        }
        return true;
    }

    private static bool Grouped(ReadOnlySpan<byte> interiors,ReadOnlySpan<byte> shells,int first,int last)
    {
        for(int section=first;section<=last;)
        {
            int groupEnd=Math.Min(last,(section&~7)+7);
            int mask=((1<<(groupEnd-section+1))-1)<<(section&7);
            int group=section>>3;
            if((interiors[group]&shells[group]&mask)!=mask) return false;
            section=groupEnd+1;
        }
        return true;
    }

    private static void Check(bool condition,string message)
    {
        if(!condition) throw new Exception(message);
    }
}
