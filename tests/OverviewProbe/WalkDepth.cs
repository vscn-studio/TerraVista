using OpenTK.Graphics.OpenGL;

namespace TerraVista.Tests;

// Read the opaque skyline after native terrain and TerraVista on the same frame.
// Keep the render thread moving when the GPU has not finished an earlier sample.
internal sealed class WalkDepth : IDisposable
{
    internal readonly record struct Pose(int Frame,double Seconds,double X,double Y,double Z,float Yaw,
        double Horizon,double Tilt,int Height,bool Grounded,bool Jump);
    private readonly Queue<(int Buffer,IntPtr Fence,Pose Pose)> pending=new();
    private readonly Stack<int> free=new();
    private readonly float[] pixels;
    private readonly List<(Pose Pose,int Left,int Middle,int Right)> rows=new();
    private readonly int height;
    public int Dropped { get; private set; }

    public WalkDepth(int height)
    {
        this.height=height;
        pixels=new float[height*3];
        int old=GL.GetInteger(GetPName.PixelPackBufferBinding);
        for (int i=0;i<4;i++)
        {
            int buffer=GL.GenBuffer();
            GL.BindBuffer(BufferTarget.PixelPackBuffer,buffer);
            GL.BufferData(BufferTarget.PixelPackBuffer,pixels.Length*sizeof(float),IntPtr.Zero,BufferUsageHint.StreamRead);
            free.Push(buffer);
        }
        GL.BindBuffer(BufferTarget.PixelPackBuffer,old);
    }

    public void Capture(Pose pose,int width)
    {
        int old=GL.GetInteger(GetPName.PixelPackBufferBinding);
        try
        {
            while (pending.TryPeek(out var job))
            {
                var status=GL.ClientWaitSync(job.Fence,ClientWaitSyncFlags.None,0);
                if (status==WaitSyncStatus.TimeoutExpired) break;
                if (status==WaitSyncStatus.WaitFailed) throw new InvalidOperationException("Terrain depth fence failed.");
                pending.Dequeue();
                GL.DeleteSync(job.Fence);
                GL.BindBuffer(BufferTarget.PixelPackBuffer,job.Buffer);
                GL.GetBufferSubData(BufferTarget.PixelPackBuffer,IntPtr.Zero,pixels.Length*sizeof(float),pixels);
                int Skyline(int lane)
                {
                    for (int y=height-1;y>=0;y--)
                        if (pixels[lane*height+y] is >=0 and <1) return y;
                    return -1;
                }
                rows.Add((job.Pose,Skyline(0),Skyline(1),Skyline(2)));
                free.Push(job.Buffer);
            }
            if (pose.Height!=height || !free.TryPop(out int next)) { Dropped++; return; }
            GL.BindBuffer(BufferTarget.PixelPackBuffer,next);
            for (int lane=0;lane<3;lane++)
                GL.ReadPixels(width*(3+lane)/8,0,1,height,PixelFormat.DepthComponent,PixelType.Float,(IntPtr)(lane*height*sizeof(float)));
            pending.Enqueue((next,GL.FenceSync(SyncCondition.SyncGpuCommandsComplete,WaitSyncFlags.None),pose));
        }
        finally { GL.BindBuffer(BufferTarget.PixelPackBuffer,old); }
    }

    public (int Samples,int Candidates,int Comparable,int JumpCandidates) Write(string directory)
    {
        using var csv=File.CreateText(Path.Combine(directory,"walk-skyline.csv"));
        csv.WriteLine("frame,t_s,horizon_px,horizon_tilt_px,left_y,center_y,right_y,comparable,reversal_candidate,on_ground,jump_key,airborne_or_jumping_in_window");
        int candidates=0, comparable=0,jumpCandidates=0;
        for (int i=0;i<rows.Count;i++)
        {
            var b=rows[i];
            bool eligible=false,flag=false,jumping=false;
            if (i>0 && i+1<rows.Count)
            {
                var a=rows[i-1]; var c=rows[i+1];
                jumping=a.Pose.Jump || b.Pose.Jump || c.Pose.Jump || !(a.Pose.Grounded && b.Pose.Grounded && c.Pose.Grounded);
                static bool Close(Pose p,Pose q)=>q.Frame==p.Frame+1 && q.Seconds-p.Seconds<0.06 &&
                    Math.Abs(p.Yaw-q.Yaw)<0.0005 && Math.Abs(p.Y-q.Y)<0.12 &&
                    Math.Abs(p.X-q.X)+Math.Abs(p.Z-q.Z)<0.5;
                int Vote(int l,int m,int r,int lane)
                {
                    if (Math.Min(l,Math.Min(m,r))<1 || Math.Max(l,Math.Max(m,r))>=height-1) return 0;
                    double first=m-l-(b.Pose.Horizon-a.Pose.Horizon)-lane*(b.Pose.Tilt-a.Pose.Tilt);
                    double second=r-m-(c.Pose.Horizon-b.Pose.Horizon)-lane*(c.Pose.Tilt-b.Pose.Tilt);
                    double threshold=Math.Max(3,height*0.004);
                    if (first*second>=0 || Math.Min(Math.Abs(first),Math.Abs(second))<threshold) return 0;
                    return Math.Sign(first);
                }
                eligible=Close(a.Pose,b.Pose) && Close(b.Pose,c.Pose) &&
                    new[]{(a.Left,b.Left,c.Left),(a.Middle,b.Middle,c.Middle),(a.Right,b.Right,c.Right)}
                        .Count(t=>Math.Min(t.Item1,Math.Min(t.Item2,t.Item3))>0 && Math.Max(t.Item1,Math.Max(t.Item2,t.Item3))<height-1)>=2;
                if (eligible)
                {
                    comparable++;
                    int l=Vote(a.Left,b.Left,c.Left,-1),m=Vote(a.Middle,b.Middle,c.Middle,0),r=Vote(a.Right,b.Right,c.Right,1);
                    flag=l!=0 && (l==m || l==r) || m!=0 && m==r;
                    if (flag) { candidates++; if (jumping) jumpCandidates++; }
                }
            }
            csv.WriteLine(FormattableString.Invariant($"{b.Pose.Frame},{b.Pose.Seconds:F5},{b.Pose.Horizon:F3},{b.Pose.Tilt:F3},{b.Left},{b.Middle},{b.Right},{eligible},{flag},{b.Pose.Grounded},{b.Pose.Jump},{jumping}"));
        }
        return (rows.Count,candidates,comparable,jumpCandidates);
    }

    public void Dispose()
    {
        foreach (var job in pending) { GL.DeleteSync(job.Fence); GL.DeleteBuffer(job.Buffer); }
        foreach (int buffer in free) GL.DeleteBuffer(buffer);
    }
}
