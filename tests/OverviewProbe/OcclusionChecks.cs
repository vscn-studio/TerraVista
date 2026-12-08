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
            CheckEyeCulling((int)Field(batch,"program"),output);
        }
        finally { GL.BindTexture(TextureTarget.Texture2D,oldTexture); GL.BindBuffer(BufferTarget.ArrayBuffer,oldBuffer); }
    }

    private static void CheckEyeCulling(int program,string output)
    {
        int oldProgram=GL.GetInteger(GetPName.CurrentProgram),oldStorage=GL.GetInteger(GetPName.ShaderStorageBufferBinding);
        GL.GetInteger(GetIndexedPName.ShaderStorageBufferBinding,6,out int old6);
        GL.GetInteger(GetIndexedPName.ShaderStorageBufferBinding,7,out int old7);
        int metadata=GL.GenBuffer(),commands=GL.GenBuffer();
        try
        {
            var data=new int[12*13];
            for(int i=0;i<12;i++)
            {
                int direction=i%6,axis=direction is 0 or 5 ? 1 : direction<=2 ? 0 : 2;
                float sign=direction is 0 or 2 or 4 ? 1 : -1;
                // First six face the optical eye, last six face away.
                float plane=(axis==1?1.6f:0)+(i<6?-0.6f:0.6f)*sign;
                float[] lo=[-0.1f,1.5f,-0.1f],hi=[0.1f,1.7f,0.1f];
                lo[axis]=hi[axis]=plane;
                int at=i*13; data[at+2]=32; data[at+3]=-1; data[at+7]=6; data[at+12]=direction;
                for(int a=0;a<3;a++) { data[at+4+a]=BitConverter.SingleToInt32Bits(lo[a]); data[at+8+a]=BitConverter.SingleToInt32Bits(hi[a]); }
            }
            GL.BindBuffer(BufferTarget.ShaderStorageBuffer,metadata);
            GL.BufferData(BufferTarget.ShaderStorageBuffer,data.Length*4,data,BufferUsageHint.StreamDraw);
            GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer,6,metadata);
            GL.BindBuffer(BufferTarget.ShaderStorageBuffer,commands);
            GL.BufferData(BufferTarget.ShaderStorageBuffer,12*20,IntPtr.Zero,BufferUsageHint.StreamRead);
            GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer,7,commands);
            GL.UseProgram(program);
            int U(string name)=>GL.GetUniformLocation(program,name);
            float[] matrix=[.1f,0,0,0, 0,.1f,0,0, 0,0,.1f,0, 0,-.16f,0,1];
            GL.UniformMatrix4(U("viewProjection"),1,false,matrix);
            GL.Uniform1(U("tileCount"),12); GL.Uniform1(U("radius"),1024f);
            GL.Uniform2(U("viewport"),0,0); GL.Uniform2(U("cameraBlock"),0,0);
            GL.Uniform3(U("cameraOffset"),0f,0f,0f); GL.Uniform3(U("eyeOffset"),0f,1.6f,0f);
            GL.DispatchCompute(1,1,1);
            GL.MemoryBarrier(MemoryBarrierFlags.BufferUpdateBarrierBit);
            var draws=new int[60];
            GL.GetBufferSubData(BufferTarget.ShaderStorageBuffer,IntPtr.Zero,draws.Length*4,draws);
            for(int i=0;i<12;i++) if(draws[i*5]!=(i<6?6:0)) throw new Exception($"Optical-eye face culling failed at direction {i}");
            File.AppendAllText(Path.Combine(output,"occlusion-check.txt"),"\nPASS optical-eye backface tests: 6 facing and 6 hidden planes.");
        }
        finally
        {
            GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer,6,old6);
            GL.BindBufferBase(BufferRangeTarget.ShaderStorageBuffer,7,old7);
            GL.BindBuffer(BufferTarget.ShaderStorageBuffer,oldStorage); GL.UseProgram(oldProgram);
            GL.DeleteBuffer(metadata); GL.DeleteBuffer(commands);
        }
    }
}
