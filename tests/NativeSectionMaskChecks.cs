using TerraVista;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;

internal static class NativeSectionMaskChecks
{
    public static void Run()
    {
        CheckNativePools();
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

    private static void CheckNativePools()
    {
        var culler=new FrustumCulling {lod0BiasSq=0,lod2BiasSq=256};
        culler.UpdateViewDistance(32);
        var projection=Mat4d.Perspective(Mat4d.Create(),Math.PI/2,1,0.1,128);
        culler.CalcFrustumEquations(new BlockPos(0,0,0,0),projection,Mat4d.Create());
        ModelDataPoolLocation Part(int z,int lod,bool visible)=>new()
        {
            FrustumCullSphere=new Sphere(0,0,z,2,2,2), LodLevel=lod,
            FrustumVisible=visible, IndicesEnd=6
        };
        var far=Part(-28,3,true);
        Check(NativeSections.OwnsPart([Part(-28,0,false),Part(-28,2,false),far],culler),
            "the active native far LOD did not replace the cached terrain at native distance 32");
        Check(NativeSections.OwnsPart([Part(-8,0,false),Part(-8,2,true),Part(-8,3,false)],culler),
            "disabled native detail kept cached geometry over a ready nearby section");
        Check(!NativeSections.OwnsPart([Part(-8,3,true)],culler) &&
            !NativeSections.OwnsPart([Part(-48,1,true)],culler) && !NativeSections.OwnsPart([Part(16,1,true)],culler),
            "stale pool flags outside the active LOD, distance or frustum removed the terrain fallback");
        var otherPass=Part(-28,3,false);
        otherPass.PoolId=9;
        Check(!NativeSections.OwnsPart([far,otherPass],culler),
            "a visible material claimed a partition while another active material was still pending");
        Check(NativeSections.OwnsPart([otherPass,far],culler,[9]) && !NativeSections.OwnsPart([otherPass],culler,[9]),
            "an optional disabled render pass vetoed or claimed a native partition");
        otherPass.FrustumVisible=true;
        Check(NativeSections.OwnsPart([far,otherPass],culler),"a delayed material never handed back its ready partition");
        Check(!NativeSections.OwnsPart(null,culler) && !NativeSections.OwnsPart([],culler) &&
            !NativeSections.OwnsPart([Part(-8,2,false)],culler),
            "a missing or undrawn native partition took ownership");
        far.Hide=true;
        Check(!NativeSections.OwnsPart([far],culler),"a hidden native pool took ownership");
        far.Hide=false;
        int previous=ModelDataPoolLocation.VisibleBufIndex;
        try
        {
            far.CullVisible[0]=true;
            far.CullVisible[1]=false;
            ModelDataPoolLocation.VisibleBufIndex=1;
            Check(!NativeSections.OwnsPart([far],culler),"the native handoff ignored the active occlusion buffer");
            ModelDataPoolLocation.VisibleBufIndex=0;
            Check(NativeSections.OwnsPart([far],culler),"a newly visible native pool did not take ownership");
        }
        finally { ModelDataPoolLocation.VisibleBufIndex=previous; }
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
