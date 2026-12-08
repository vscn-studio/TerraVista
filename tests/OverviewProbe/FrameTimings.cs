using System.Globalization;

namespace TerraVista.Tests;

internal sealed class FrameTimings
{
    private readonly List<(double End, double Ms, string Phase,double GcMs)> frames = new(16384);

    private TimeSpan previousGc=GC.GetTotalPauseDuration();
    public void Add(double seconds,double ms,string phase)
    {
        var gc=GC.GetTotalPauseDuration();
        frames.Add((seconds,ms,phase,frames.Count==0 ? 0 : (gc-previousGc).TotalMilliseconds));
        previousGc=gc;
    }

    public void Write(string directory)
    {
        using var csv = File.CreateText(Path.Combine(directory, "frames.csv"));
        csv.WriteLine("end_s,frame_ms,phase,gc_pause_ms");
        foreach (var f in frames)
            csv.WriteLine(FormattableString.Invariant($"{f.End:F5},{f.Ms:F4},{f.Phase},{f.GcMs:F4}"));
        using var stats = File.CreateText(Path.Combine(directory, "timings.csv"));
        stats.WriteLine("phase,frames,seconds,avg_fps,p50_ms,p95_ms,p99_ms,max_ms,over_16_67ms,over_50ms,over_100ms,over_1s,longest_slow_run,all_frames_60fps");
        foreach (var group in frames.GroupBy(f => f.Phase))
        {
            var times = group.Select(f => f.Ms).ToArray();
            int run = 0, longest = 0;
            foreach (double ms in times)
            {
                run = ms > 1000d/60 ? run+1 : 0;
                longest = Math.Max(longest, run);
            }
            Array.Sort(times);
            double P(double q) => times[(int)Math.Ceiling(q*times.Length)-1];
            double seconds = times.Sum()/1000;
            stats.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{group.Key},{times.Length},{seconds:F3},{times.Length/seconds:F1},{P(.50):F3},{P(.95):F3},{P(.99):F3},{times[^1]:F3},{times.Count(v=>v>1000d/60)},{times.Count(v=>v>50)},{times.Count(v=>v>100)},{times.Count(v=>v>1000)},{longest},{longest==0}"));
        }
    }
}
