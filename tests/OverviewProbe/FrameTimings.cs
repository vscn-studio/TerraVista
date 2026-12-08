using System.Globalization;
using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;

namespace TerraVista.Tests;

internal sealed class FrameTimings
{
    private readonly List<(double End, double Ms, string Phase,double GcMs)> frames = new(16384);
    private readonly List<string> memory=[];
    private readonly Process process=Process.GetCurrentProcess();
    private double nextMemory;

    private TimeSpan previousGc=GC.GetTotalPauseDuration();
    public void Add(double seconds,double ms,string phase)
    {
        var gc=GC.GetTotalPauseDuration();
        frames.Add((seconds,ms,phase,frames.Count==0 ? 0 : (gc-previousGc).TotalMilliseconds));
        previousGc=gc;
        if(seconds>=nextMemory || ms>100)
        {
            nextMemory=seconds+1;
            var info=GC.GetGCMemoryInfo();
            process.Refresh();
            memory.Add(FormattableString.Invariant($"{seconds:F5},{ms:F4},{phase},{(ms>100 ? "slow-frame" : "periodic")},{GC.GetTotalAllocatedBytes()},{GC.CollectionCount(0)},{GC.CollectionCount(1)},{GC.CollectionCount(2)},{info.HeapSizeBytes},{info.TotalCommittedBytes},{info.FragmentedBytes},{info.MemoryLoadBytes},{info.HighMemoryLoadThresholdBytes},{info.TotalAvailableMemoryBytes},{process.WorkingSet64},{process.PrivateMemorySize64},{gc.TotalMilliseconds:F4},{info.Index},{info.Generation},{info.Compacted},{info.Concurrent},{GCSettings.LatencyMode}"));
        }
    }

    public void Write(string directory)
    {
        File.WriteAllLines(Path.Combine(directory,"gc-memory.csv"),new[]{"end_s,frame_ms,phase,reason,total_allocated_bytes,gen0_collections,gen1_collections,gen2_collections,heap_bytes,committed_bytes,fragmented_bytes,memory_load_bytes,high_memory_threshold_bytes,total_available_bytes,process_working_bytes,process_private_bytes,gc_pause_total_ms,last_gc_index,last_gc_generation,compacted,concurrent,latency_mode"}.Concat(memory));
        File.WriteAllText(Path.Combine(directory,"gc-settings.json"),System.Text.Json.JsonSerializer.Serialize(new {
            Runtime=RuntimeInformation.FrameworkDescription,GCSettings.IsServerGC,LatencyMode=GCSettings.LatencyMode.ToString(),
            Sampling="Once per second and frames above 100 ms; Process object reused; process-wide counters include integrated server and probe.",
            HeapInfo="GetGCMemoryInfo describes the most recent GC, not the instantaneous allocation rate."},
            new System.Text.Json.JsonSerializerOptions {WriteIndented=true}));
        process.Dispose();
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
