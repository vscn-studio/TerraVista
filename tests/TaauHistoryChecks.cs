internal static class TaauHistoryChecks
{
    public static void Run()
    {
        // Exercise quantization at a dense logarithmic sweep, well beyond the
        // supported map/radius, against the actual reprojection tolerance.
        for(int i=0;i<=100000;i++)
        {
            double depth=.001*Math.Pow(1e9,i/100000.0);
            float stored=(float)(Half)(1024/Math.Max(depth,.02));
            double tolerance=Math.Max(.25,depth*.001);
            if(!float.IsFinite(stored) || stored<=0 ||
                Math.Abs(1024-stored*depth)>stored*tolerance)
                throw new Exception($"Half-float history rejected unchanged depth at {depth}.");
            // Half quantization must not admit a surface separated by more
            // than twice the intended tolerance.
            double moved=depth+2*tolerance;
            if(Math.Abs(1024-stored*moved)<=stored*Math.Max(.25,moved*.001))
                throw new Exception($"Half-float history accepted unrelated depth at {depth}.");
        }
        Console.WriteLine("TAAU reciprocal half-depth preserves unchanged surfaces and rejects separated surfaces within reprojection tolerance.");
    }
}
