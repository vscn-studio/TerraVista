using System.Buffers;

namespace TerraVista;

// Connectivity of exact air/translucent intervals, not a height-map cutoff.
// Only sealed components surrounded by known full opaque cubes can be removed.
// Unknown column boundaries and incomplete/coarse sources remain visible.
internal sealed class ExteriorAir
{
    private readonly record struct Gap(int Bottom,int Top);
    [ThreadStatic] private static List<Gap>? gapScratch;
    private readonly int[] offsets;
    private readonly Gap[] gaps;
    private readonly bool[] exterior;
    private readonly int floor;
    public long Bytes=>96L+offsets.Length*4L+gaps.Length*9L;
    private ExteriorAir(int floor,int[] offsets,Gap[] gaps,bool[] exterior)
    { this.floor=floor; this.offsets=offsets; this.gaps=gaps; this.exterior=exterior; }

    public bool Visible(int x,int z,int bottom,int top)
    {
        if((uint)x>=32 || (uint)z>=32 || bottom<floor) return true;
        int ray=z*32+x;
        for(int i=offsets[ray];i<offsets[ray+1];i++)
        {
            if(gaps[i].Bottom>=top) break;
            if(gaps[i].Top>bottom && exterior[i]) return true;
        }
        return false;
    }

    public static ExteriorAir? Build(SurveyVoxels source,VoxelModels models)
    {
        if(source.Step!=1 || source.Floor<0 || !source.MeasuredHeights) return null;
        var offsets=new int[1025];
        var gaps=gapScratch??=new List<Gap>(1024);
        gaps.Clear();
        for(int r=0;r<1024;r++)
        {
            offsets[r]=gaps.Count;
            int bottom=source.Floor;
            foreach(var run in source.Ray(r))
            {
                var info=models.Info(run.Material);
                // Glass, liquids, foliage and authored models may admit sight.
                if(!info.Occludes || info.Model) continue;
                if(run.Bottom>bottom)
                {
                    if(gaps.Count==32768) return null;
                    gaps.Add(new(bottom,run.Bottom));
                }
                bottom=Math.Max(bottom,run.Top);
            }
            if(gaps.Count==32768) return null; // bounded fallback for complex worlds
            gaps.Add(new(bottom,65536));
        }
        offsets[1024]=gaps.Count;
        var open=new bool[gaps.Count];
        var parent=ArrayPool<int>.Shared.Rent(gaps.Count);
        try
        {
            for(int r=0;r<1024;r++)
            for(int i=offsets[r];i<offsets[r+1];i++)
            {
                parent[i]=i;
                open[i]=r%32 is 0 or 31 || r/32 is 0 or 31 || gaps[i].Bottom==source.Floor || gaps[i].Top==65536;
            }
            for(int z=0;z<32;z++) for(int x=0;x<32;x++)
            {
                int r=z*32+x;
                if(x>0) Join(r,r-1);
                if(z>0) Join(r,r-32);
            }
            for(int i=0;i<open.Length;i++) open[i]=open[Root(i)];
            // Cached connectivity owns its arrays; scratch never escapes a build.
            return new(source.Floor,offsets,gaps.ToArray(),open);
        }
        finally { ArrayPool<int>.Shared.Return(parent); }

        int Root(int i)
        {
            while(parent[i]!=i) { parent[i]=parent[parent[i]]; i=parent[i]; }
            return i;
        }
        void Join(int a,int b)
        {
            int i=offsets[a],j=offsets[b];
            while(i<offsets[a+1] && j<offsets[b+1])
            {
                var left=gaps[i]; var right=gaps[j];
                if(left.Bottom<right.Top && right.Bottom<left.Top)
                {
                    int p=Root(i),q=Root(j);
                    if(p!=q) { parent[q]=p; open[p]|=open[q]; }
                }
                if(left.Top<=right.Top) i++; else j++;
            }
        }
    }
}
