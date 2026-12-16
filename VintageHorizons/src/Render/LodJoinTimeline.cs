using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace VintageHorizons;

/// <summary>
/// Everything one 250 ms join-timeline sample reads. Fields named Total are monotonic,
/// never-reset counters; the timeline diffs consecutive readings, so interval resets elsewhere
/// (the Stats line's) cannot corrupt it. The worker sample is already an interval.
/// </summary>
internal readonly record struct LodJoinTimelineInput(
    long Ms,
    LodWorkerBusySample Workers,
    LodInstallTotals InstallTotals,
    long ScheduleStopsPendingJobsTotal,
    long ScheduleStopsRetainedBytesTotal,
    long OverrunSkipFramesTotal,
    long ReadsTotal,
    long ReadTicksTotal,
    int PendingLoadRequests,
    int PendingLoadResults,
    int PendingMeshResults,
    int FrozenAnyCovered,
    int FrozenAnyCells,
    int FrozenTargetCovered,
    int FrozenTargetCells);

/// <summary>
/// A bounded record of 250 ms samples through a join's convergence: worker busy time (with cave
/// culling split out), completions by level, unique vs replacement builds, cancellations, cold
/// vs warm installs, retained-byte vs pending-job schedule stops, overrun skip frames, travel
/// discards, reads, and worker idle time while decoded sections waited to be installed.
///
/// Idle-while-installs-queued is a sample-point measure: an interval counts its idle worker
/// capacity when, at its end, the load-result queue was non-empty. Completions are point events
/// attributed to the interval they finished in; mesh and cave time are phase spans split exactly
/// across intervals. Pure: no game client, no clock of its own. Capped at
/// <see cref="MaxSamples"/> (40 s); cleared on world reset or leave.
/// </summary>
internal sealed class LodJoinTimeline
{
    public const int IntervalMs = 250;
    public const int MaxSamples = 160;
    public const string LinePrefix = "  join-timeline: ";

    readonly List<string> lines = new();
    bool active;
    bool haveBaseline;
    long nextDueMs;
    LodJoinTimelineInput previous;
    double idleWhileInstallsQueuedMs, busyMs, capacityMs, caveMs;
    long coldItems, coldTicks, warmItems, warmTicks;

    public bool Active => active;
    public int SampleCount => lines.Count;
    public bool Truncated { get; private set; }
    public double IdleWhileInstallsQueuedMs => idleWhileInstallsQueuedMs;
    public double TotalBusyMs => busyMs;
    public double TotalCapacityMs => capacityMs;
    public long ColdInstallItems => coldItems;
    public long WarmInstallItems => warmItems;
    public double ColdInstallMs => TicksMs(coldTicks);
    public double WarmInstallMs => TicksMs(warmTicks);

    /// <summary>Starts a new join's timeline, dropping anything from the last one.</summary>
    public void Begin()
    {
        Reset();
        active = true;
    }

    public void Reset()
    {
        lines.Clear();
        lines.TrimExcess();
        active = haveBaseline = Truncated = false;
        nextDueMs = 0;
        previous = default;
        idleWhileInstallsQueuedMs = busyMs = capacityMs = caveMs = 0;
        coldItems = coldTicks = warmItems = warmTicks = 0;
    }

    /// <summary>True about every 250 ms while the join is watched and the cap is not reached.</summary>
    public bool ShouldSample(long ms) => active && ms >= nextDueMs;

    /// <summary>
    /// Records one sample. The first call only sets the baseline for the monotonic totals (its
    /// worker sample, the epoch's first, is empty by construction).
    /// </summary>
    public void Add(in LodJoinTimelineInput now)
    {
        if (!active) return;
        nextDueMs = now.Ms + IntervalMs;
        if (!haveBaseline)
        {
            haveBaseline = true;
            previous = now;
            return;
        }
        if (lines.Count >= MaxSamples)
        {
            Truncated = true;
            active = false;
            return;
        }

        LodWorkerBusySample w = now.Workers;
        long dColdItems = now.InstallTotals.ColdItems - previous.InstallTotals.ColdItems;
        long dColdTicks = now.InstallTotals.ColdTicks - previous.InstallTotals.ColdTicks;
        long dWarmItems = now.InstallTotals.WarmItems - previous.InstallTotals.WarmItems;
        long dWarmTicks = now.InstallTotals.WarmTicks - previous.InstallTotals.WarmTicks;
        long dDiscards = now.InstallTotals.TravelDiscards - previous.InstallTotals.TravelDiscards;
        long dYields = now.InstallTotals.ColdYields - previous.InstallTotals.ColdYields;
        long dPending = now.ScheduleStopsPendingJobsTotal - previous.ScheduleStopsPendingJobsTotal;
        long dRetained = now.ScheduleStopsRetainedBytesTotal - previous.ScheduleStopsRetainedBytesTotal;
        long dSkips = now.OverrunSkipFramesTotal - previous.OverrunSkipFramesTotal;
        long dReads = now.ReadsTotal - previous.ReadsTotal;
        long dReadTicks = now.ReadTicksTotal - previous.ReadTicksTotal;

        double idleQueued = now.PendingLoadResults > 0 && w.BusyMs < w.CapacityMs ? w.IdleMs : 0;
        idleWhileInstallsQueuedMs += idleQueued;
        busyMs += w.BusyMs;
        capacityMs += w.CapacityMs;
        caveMs += w.CaveMs;
        coldItems += dColdItems;
        coldTicks += dColdTicks;
        warmItems += dWarmItems;
        warmTicks += dWarmTicks;

        var line = new StringBuilder(LinePrefix);
        line.Append(CultureInfo.InvariantCulture,
            $"t {now.Ms / 1000.0:0.00}s +{w.WindowMs:0}ms | workers busy {w.BusyMs:0.0}/{w.CapacityMs:0}ms (cave {w.CaveMs:0.0}, mesh {w.MeshMs:0.0}), active {w.ActiveWorkers}/{w.Workers}, idle-with-installs-queued {idleQueued:0.0}ms");
        line.Append(" | built L0-L6 ").Append(string.Join('/', w.CompletionsByLevel ?? Array.Empty<int>()))
            .Append(CultureInfo.InvariantCulture,
                $", unique {w.UniqueBuilds}, replace {w.ReplacementBuilds}, cancelled {w.Cancellations}, failed {w.Failures}, late-epoch {w.LateEpochCompletions}, meshQ {w.QueuedJobs} (oldest {w.OldestQueuedMs}ms), hi-water {w.HighWaterBytes / (1024.0 * 1024.0):0.0}MiB");
        line.Append(CultureInfo.InvariantCulture,
            $" | install cold {dColdItems}/{TicksMs(dColdTicks):0.00}ms warm {dWarmItems}/{TicksMs(dWarmTicks):0.00}ms, cold yields {dYields}, overrun skips {dSkips}, travel discards {dDiscards}");
        line.Append(CultureInfo.InvariantCulture,
            $" | sched stops pending-job {dPending} retained-bytes {dRetained} | reads {dReads}/{TicksMs(dReadTicks):0.0}ms, loadQ req {now.PendingLoadRequests} res {now.PendingLoadResults}, meshResQ {now.PendingMeshResults}");
        line.Append(CultureInfo.InvariantCulture,
            $" | cover any {now.FrozenAnyCovered}/{now.FrozenAnyCells}, target {now.FrozenTargetCovered}/{now.FrozenTargetCells}");
        lines.Add(line.ToString());
        previous = now;
    }

    /// <summary>
    /// Ends the timeline and hands back its lines plus one summary line (all prefixed
    /// <see cref="LinePrefix"/>), once; empty when nothing was recorded.
    /// </summary>
    public List<string> Flush(string reason)
    {
        var result = new List<string>(lines.Count + 1);
        if (lines.Count == 0 && !haveBaseline)
        {
            Reset();
            return result;
        }
        result.AddRange(lines);
        result.Add(LinePrefix + string.Format(CultureInfo.InvariantCulture,
            "summary ({0}): {1} samples{2}, workers busy {3:0}/{4:0}ms ({5:0.0}%), cave {6:0}ms, idle-with-installs-queued {7:0}ms, install cold {8}/{9:0.0}ms warm {10}/{11:0.0}ms",
            reason, lines.Count, Truncated ? " (truncated at 40s)" : "",
            busyMs, capacityMs, capacityMs > 0 ? 100.0 * busyMs / capacityMs : 0,
            caveMs, idleWhileInstallsQueuedMs,
            coldItems, TicksMs(coldTicks), warmItems, TicksMs(warmTicks)));
        Reset();
        return result;
    }

    static double TicksMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
}
