using System.Reflection;
using OpenTK.Graphics.OpenGL;

namespace TerraVista.Tests;

// Runs after timed movement. Compare the actual GPU hierarchy against a
// brute-force reduction of the current full-resolution depth attachment.
internal static class OcclusionChecks
{
    public static void Run(object renderer,int width,int height,string output)
    {
        object Field(object o,string name)=>o.GetType().GetField(name,BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(o)!;
        var batch=Field(renderer,"batch");
        var depth=Field(renderer,"depth");
        int texture=(int)depth.GetType().GetProperty("Texture")!.GetValue(depth)!;
        int oldTexture=GL.GetInteger(GetPName.TextureBinding2D),oldBuffer=GL.GetInteger(GetPName.ArrayBufferBinding);
        try
        {
            GL.BindTexture(TextureTarget.Texture2D,texture);
            var pixels=new float[width*height];
            GL.GetTexImage(TextureTarget.Texture2D,0,PixelFormat.Red,PixelType.Float,pixels);
            var gpu=new float[(int)Field(batch,"depthCells")];
            GL.BindBuffer(BufferTarget.ArrayBuffer,(int)Field(batch,"depthTiles"));
            GL.GetBufferSubData(BufferTarget.ArrayBuffer,IntPtr.Zero,gpu.Length*sizeof(float),gpu);
            var reference=new float[gpu.Length];
            int w=(width+15)/16,h=(height+15)/16;
            for(int y=0;y<h;y++) for(int x=0;x<w;x++)
            {
                float max=0;
                for(int dy=0;dy<16;dy++) for(int dx=0;dx<16;dx++)
                {
                    int px=x*16+dx,py=y*16+dy;
                    max=Math.Max(max,px<width && py<height ? pixels[py*width+px] : float.MaxValue);
                }
                reference[y*w+x]=max;
            }
            int offset=0,levels=1;
            while(w>1 || h>1)
            {
                int next=offset+w*h,nw=(w+1)/2,nh=(h+1)/2;
                for(int y=0;y<nh;y++) for(int x=0;x<nw;x++)
                {
                    float max=0;
                    for(int dy=0;dy<2;dy++) for(int dx=0;dx<2;dx++)
                        if(x*2+dx<w && y*2+dy<h) max=Math.Max(max,reference[offset+(y*2+dy)*w+x*2+dx]);
                    reference[next+y*nw+x]=max;
                }
                offset=next; w=nw; h=nh; levels++;
            }
            for(int i=0;i<gpu.Length;i++)
                if(gpu[i]!=reference[i]) throw new Exception($"Occlusion hierarchy mismatch at {i}: GPU {gpu[i]}, expected {reference[i]}");
            int count=(int)Field(batch,"count");
            var commands=new uint[count*5];
            GL.BindBuffer(BufferTarget.ArrayBuffer,(int)Field(batch,"commands"));
            GL.GetBufferSubData(BufferTarget.ArrayBuffer,IntPtr.Zero,commands.Length*sizeof(uint),commands);
            var bounds=(Array)Field(batch,"bounds");
            long submitted=0,total=0; int visible=0;
            for(int i=0;i<count;i++)
            {
                var cluster=bounds.GetValue(i)!;
                total+=(int)cluster.GetType().GetProperty("Count")!.GetValue(cluster)!;
                submitted+=commands[i*5]; if(commands[i*5]>0) visible++;
            }
            File.WriteAllText(Path.Combine(output,"occlusion-check.txt"),$"PASS {gpu.Length} depth cells across {levels} levels, including odd dimensions and clear pixels\n"+
                $"Combined frustum/backface/ownership/depth culling: {visible}/{count} clusters, {submitted}/{total} indices submitted (end-of-route pose, all material passes).");
        }
        finally { GL.BindTexture(TextureTarget.Texture2D,oldTexture); GL.BindBuffer(BufferTarget.ArrayBuffer,oldBuffer); }
    }
}
