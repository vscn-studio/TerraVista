using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace TerraVista.Tests;

// Test-only evidence of nearby missing opaque faces. A skyline test cannot
// detect holes below a correctly rendered ridge. Compare the final opaque
// depth against an independent ray walk through fully loaded block data.
// Three-by-three depth footprints and central face hits avoid edge aliasing.
internal sealed class NearCoverageChecks : IDisposable
{
    private const int Columns=5,Rows=4,Samples=Columns*Rows,PixelsPerSample=9;
    private readonly IBlockAccessor blocks;
    private readonly BlockPos blockPos=new(0);
    private readonly Stack<int> free=[];
    private readonly Queue<Readback> pending=[];
    private readonly float[] depths=new float[Samples*PixelsPerSample];
    private readonly List<Result> results=[];
    private readonly Dictionary<(int X,int Y,int Z,int Face),double> previousMissing=[];
    private double nextSample;
    private int skippedUnknown,skippedComplex,skippedEdge,dropped;
    private readonly record struct Hit(int PixelX,int PixelY,int X,int Y,int Z,int Block,int Face,double Expected);
    private sealed record Readback(int Buffer,IntPtr Fence,int Frame,double Time,Hit?[] Hits,float P10,float P14,float P11,float P15);
    private readonly record struct Result(int Frame,double Time,Hit Hit,double Actual,bool Missing,bool Repeated);

    public NearCoverageChecks(ICoreClientAPI api)
    {
        blocks=api.World.BlockAccessor;
        int old=GL.GetInteger(GetPName.PixelPackBufferBinding);
        try
        {
            for(int i=0;i<3;i++)
            {
                int buffer=GL.GenBuffer();
                GL.BindBuffer(BufferTarget.PixelPackBuffer,buffer);
                GL.BufferData(BufferTarget.PixelPackBuffer,depths.Length*sizeof(float),IntPtr.Zero,BufferUsageHint.StreamRead);
                free.Push(buffer);
            }
        }
        finally { GL.BindBuffer(BufferTarget.PixelPackBuffer,old); }
    }

    // Call after native and horizon opaque draws, before translucent overlays.
    // This uses the native depth mapping only inside 60% of native view range.
    public void Capture(int frame,double time,int framebuffer,int width,int height,Vec3d camera,
        float[] view,float[] projection,int nativeDistance)
    {
        int oldPack=GL.GetInteger(GetPName.PixelPackBufferBinding);
        int oldRead=GL.GetInteger(GetPName.ReadFramebufferBinding);
        int row=GL.GetInteger(GetPName.PackRowLength),alignment=GL.GetInteger(GetPName.PackAlignment);
        int skipRows=GL.GetInteger(GetPName.PackSkipRows),skipPixels=GL.GetInteger(GetPName.PackSkipPixels);
        try
        {
            Poll();
            if(time<nextSample) return;
            nextSample=time+0.2;
            if(width<16 || height<16 || projection[0]==0 || projection[5]==0 || !free.TryPop(out int buffer)) { dropped++; return; }
            var hits=new Hit?[Samples];
            double eyeX=camera.X-(view[0]*view[12]+view[1]*view[13]+view[2]*view[14]);
            double eyeY=camera.Y-(view[4]*view[12]+view[5]*view[13]+view[6]*view[14]);
            double eyeZ=camera.Z-(view[8]*view[12]+view[9]*view[13]+view[10]*view[14]);
            double range=Math.Min(48,nativeDistance*0.6);
            GL.BindBuffer(BufferTarget.PixelPackBuffer,buffer);
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,framebuffer);
            GL.PixelStore(PixelStoreParameter.PackRowLength,0);
            GL.PixelStore(PixelStoreParameter.PackAlignment,1);
            GL.PixelStore(PixelStoreParameter.PackSkipRows,0);
            GL.PixelStore(PixelStoreParameter.PackSkipPixels,0);
            int eligible=0;
            for(int rowIndex=0;rowIndex<Rows;rowIndex++)
            for(int column=0;column<Columns;column++)
            {
                int sample=rowIndex*Columns+column;
                int px=(int)(width*(0.2+column*0.15)),py=(int)(height*(0.10+rowIndex*0.10));
                double vx=(2*(px+0.5)/width-1)/projection[0];
                double vy=(2*(py+0.5)/height-1)/projection[5];
                double norm=Math.Sqrt(vx*vx+vy*vy+1);
                vx/=norm; vy/=norm; double vz=-1/norm;
                double dx=view[0]*vx+view[1]*vy+view[2]*vz;
                double dy=view[4]*vx+view[5]*vy+view[6]*vz;
                double dz=view[8]*vx+view[9]*vy+view[10]*vz;
                var hit=Trace(eyeX,eyeY,eyeZ,dx,dy,dz,range,px,py,-vz);
                if(hit==null) continue;
                hits[sample]=hit; eligible++;
                GL.ReadPixels(px-1,py-1,3,3,PixelFormat.DepthComponent,PixelType.Float,
                    (IntPtr)(sample*PixelsPerSample*sizeof(float)));
            }
            if(eligible==0) { free.Push(buffer); return; }
            pending.Enqueue(new(buffer,GL.FenceSync(SyncCondition.SyncGpuCommandsComplete,WaitSyncFlags.None),
                frame,time,hits,projection[10],projection[14],projection[11],projection[15]));
        }
        finally
        {
            GL.PixelStore(PixelStoreParameter.PackRowLength,row); GL.PixelStore(PixelStoreParameter.PackAlignment,alignment);
            GL.PixelStore(PixelStoreParameter.PackSkipRows,skipRows); GL.PixelStore(PixelStoreParameter.PackSkipPixels,skipPixels);
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer,oldRead);
            GL.BindBuffer(BufferTarget.PixelPackBuffer,oldPack);
        }
    }

    private Hit? Trace(double ox,double oy,double oz,double dx,double dy,double dz,double limit,int px,int py,double eyeDepthScale)
    {
        int x=(int)Math.Floor(ox),y=(int)Math.Floor(oy),z=(int)Math.Floor(oz);
        int sx=Math.Sign(dx),sy=Math.Sign(dy),sz=Math.Sign(dz);
        double stepX=dx==0 ? double.PositiveInfinity : Math.Abs(1/dx);
        double stepY=dy==0 ? double.PositiveInfinity : Math.Abs(1/dy);
        double stepZ=dz==0 ? double.PositiveInfinity : Math.Abs(1/dz);
        double tx=dx==0 ? double.PositiveInfinity : ((sx>0 ? x+1 : x)-ox)/dx;
        double ty=dy==0 ? double.PositiveInfinity : ((sy>0 ? y+1 : y)-oy)/dy;
        double tz=dz==0 ? double.PositiveInfinity : ((sz>0 ? z+1 : z)-oz)/dz;
        double distance=0; int face=-1;
        (int X,int Y,int Z) lastChunk=(int.MinValue,0,0);
        while(distance<=limit)
        {
            if(x<0 || z<0 || y<0 || x>=blocks.MapSizeX || z>=blocks.MapSizeZ || y>=blocks.MapSizeY) return null;
            var chunk=(x>>5,y>>5,z>>5);
            if(chunk!=lastChunk)
            {
                if(blocks.GetChunk(chunk.Item1,chunk.Item2,chunk.Item3)==null) { skippedUnknown++; return null; }
                lastChunk=chunk;
            }
            blockPos.Set(x,y,z);
            if(blocks.GetBlock(blockPos,BlockLayersAccess.Fluid).Id!=0) { skippedComplex++; return null; }
            var block=blocks.GetBlock(blockPos,BlockLayersAccess.Solid);
            if(block.Id!=0 && block.DrawType!=EnumDrawType.Empty)
            {
                // Deliberately narrow whitelist: collision boxes are not proof
                // of render geometry. JSON shapes, foliage, snow layers, ice,
                // cutouts and modded authored models are not ground truth here.
                if(block.IsMissing || block.DrawType is not (EnumDrawType.Cube or EnumDrawType.TopSoil) ||
                    !block.SideOpaque.All || block.RenderPass is not (EnumChunkRenderPass.Opaque or EnumChunkRenderPass.TopSoil) ||
                    block.RandomDrawOffset!=0 || block.RandomSizeAdjust!=0)
                { skippedComplex++; return null; }
                if(distance<1.25 || face<0) return null;
                double hx=ox+dx*distance-x,hy=oy+dy*distance-y,hz=oz+dz*distance-z;
                bool Central(double a)=>a>0.12 && a<0.88;
                bool central=face==0 ? Central(hy)&&Central(hz) : face==1 ? Central(hx)&&Central(hz) : Central(hx)&&Central(hy);
                if(!central) { skippedEdge++; return null; }
                return new(px,py,x,y,z,block.Id,face,distance*eyeDepthScale);
            }
            if(tx<=ty && tx<=tz) { distance=tx; tx+=stepX; x+=sx; face=0; }
            else if(ty<=tz) { distance=ty; ty+=stepY; y+=sy; face=1; }
            else { distance=tz; tz+=stepZ; z+=sz; face=2; }
        }
        return null;
    }

    private void Poll()
    {
        while(pending.TryPeek(out var job))
        {
            var status=GL.ClientWaitSync(job.Fence,ClientWaitSyncFlags.None,0);
            if(status==WaitSyncStatus.TimeoutExpired) return;
            if(status==WaitSyncStatus.WaitFailed) throw new InvalidOperationException("Nearby coverage readback fence failed");
            pending.Dequeue(); GL.DeleteSync(job.Fence);
            GL.BindBuffer(BufferTarget.PixelPackBuffer,job.Buffer);
            GL.GetBufferSubData(BufferTarget.PixelPackBuffer,IntPtr.Zero,depths.Length*sizeof(float),depths);
            for(int i=0;i<Samples;i++)
            {
                if(job.Hits[i] is not {} hit) continue;
                double actual=double.PositiveInfinity;
                for(int j=0;j<PixelsPerSample;j++)
                {
                    float d=depths[i*PixelsPerSample+j];
                    if(d<0 || d>=1 || !float.IsFinite(d)) continue;
                    double ndc=2*d-1;
                    double denominator=ndc*job.P11-job.P10;
                    if(Math.Abs(denominator)<1e-12) continue;
                    double eyeDepth=(ndc*job.P15-job.P14)/denominator;
                    if(eyeDepth>0) actual=Math.Min(actual,eyeDepth);
                }
                bool missing=actual>hit.Expected+Math.Max(0.75,hit.Expected*0.025);
                var key=(hit.X,hit.Y,hit.Z,hit.Face);
                bool repeated=missing && previousMissing.TryGetValue(key,out double prior) && job.Time-prior is >=0.1 and <=0.65;
                if(missing) previousMissing[key]=job.Time; else previousMissing.Remove(key);
                results.Add(new(job.Frame,job.Time,hit,actual,missing,repeated));
            }
            // Bound bookkeeping on long routes; old failures cannot corroborate
            // a new sample after the temporal window anyway.
            if(previousMissing.Count>256)
                foreach(var key in previousMissing.Where(p=>job.Time-p.Value>0.65).Select(p=>p.Key).ToArray()) previousMissing.Remove(key);
            free.Push(job.Buffer);
        }
    }

    public (int Compared,int Missing,int Repeated) Write(string directory)
    {
        int old=GL.GetInteger(GetPName.PixelPackBufferBinding);
        try { Poll(); } finally { GL.BindBuffer(BufferTarget.PixelPackBuffer,old); }
        using var csv=File.CreateText(Path.Combine(directory,"nearby-coverage.csv"));
        csv.WriteLine("frame,t_s,pixel_x,pixel_y_from_bottom,block_x,block_y,block_z,block_id,face_axis,expected_eye_depth,nearest_depth_3x3,missing_candidate,repeated_candidate");
        foreach(var r in results)
            csv.WriteLine(FormattableString.Invariant($"{r.Frame},{r.Time:F5},{r.Hit.PixelX},{r.Hit.PixelY},{r.Hit.X},{r.Hit.Y},{r.Hit.Z},{r.Hit.Block},{r.Hit.Face},{r.Hit.Expected:F4},{r.Actual:F4},{r.Missing},{r.Repeated}"));
        int missing=results.Count(r=>r.Missing),repeated=results.Count(r=>r.Repeated);
        File.WriteAllText(Path.Combine(directory,"nearby-coverage.txt"),
            $"compared={results.Count} missing_candidates={missing} repeated_candidates={repeated} unknown_rays={skippedUnknown} complex_rays={skippedComplex} edge_rays={skippedEdge} dropped_batches={dropped}\n"+
            "Known opaque Cube/TopSoil faces only; excludes unknown chunks, fluids, foliage/authored models and silhouette edges. Native-depth range <= min(48, nativeDistance*0.6). Zero candidates does not prove no holes elsewhere. Pixel Y is bottom-origin.\n");
        return (results.Count,missing,repeated);
    }

    public void Dispose()
    {
        foreach(var job in pending) { GL.DeleteSync(job.Fence); GL.DeleteBuffer(job.Buffer); }
        foreach(int buffer in free) GL.DeleteBuffer(buffer);
        pending.Clear(); free.Clear();
    }
}
