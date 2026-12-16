using System.Diagnostics;

namespace VintageHorizons;

/// <summary>Why a <see cref="LodDrainBudget"/> last refused an item.</summary>
internal enum LodDrainRefusal
{
    None,
    Time,
    Bytes,
}

/// <summary>
/// Counts why per-tick drains stopped: ran out of work, hit the time or byte budget,
/// hit an item-count cap, or stood behind a full downstream backlog. Telemetry only.
/// </summary>
internal struct LodDrainStopStats
{
    public long Drained;
    public long Time;
    public long Bytes;
    public long Count;
    public long Backlog;

    public void Record(LodDrainRefusal refusal)
    {
        switch (refusal)
        {
            case LodDrainRefusal.Time: Time++; break;
            case LodDrainRefusal.Bytes: Bytes++; break;
        }
    }

    public readonly string Describe() =>
        $"drained {Drained}, time {Time}, bytes {Bytes}, count {Count}, backlog {Backlog}";
}

/// <summary>
/// Bounds an owning-thread FIFO drain by elapsed time and estimated content bytes.
/// The first item is always admitted: one section can exceed either limit by itself,
/// and refusing that oldest item forever would prevent every item behind it progressing.
/// </summary>
// A value type because render-frame callers create two of these every frame. Turning the
// budget itself into heap traffic would make the latency guard add steady GC pressure.
internal struct LodDrainBudget
{
    public const long DefaultMaxBytes = 512 * 1024;
    public const double DefaultMaxMilliseconds = 2.0;

    readonly long maxBytes;
    readonly long deadline;
    readonly Func<long> timestamp;

    public int Items { get; private set; }
    public long Bytes { get; private set; }
    /// <summary>Reason the most recent <see cref="TryStart"/> refused; None after a success.</summary>
    public LodDrainRefusal LastRefusal { get; private set; }
    public readonly bool Expired => timestamp() >= deadline;

    // Struct construction with `new LodDrainBudget()` otherwise zero-initializes every
    // field instead of selecting an overload whose arguments happen to be optional.
    // Keep the production shorthand explicit so its clock delegate is always present.
    public LodDrainBudget()
        : this(DefaultMaxBytes, DefaultMaxMilliseconds)
    {
    }

    static readonly Func<long> TimestampClock = Stopwatch.GetTimestamp;

    public LodDrainBudget(long maxBytes, double maxMilliseconds)
        : this(maxBytes, Stopwatch.GetTimestamp(),
            Math.Max(1, (long)Math.Ceiling(maxMilliseconds * Stopwatch.Frequency / 1000.0)),
            TimestampClock)
    {
    }

    /// <summary>Deterministic clock seam for the fast tier.</summary>
    internal LodDrainBudget(long maxBytes, long started, long durationTicks, Func<long> timestamp)
    {
        this.maxBytes = Math.Max(1, maxBytes);
        this.timestamp = timestamp;
        deadline = started + Math.Max(1, durationTicks);
    }

    /// <summary>
    /// Reserve one item whose size is known before processing. A zero estimate is valid
    /// for work such as a database read whose blob size is learned only afterward.
    /// </summary>
    public bool TryStart(long estimatedBytes)
    {
        estimatedBytes = Math.Max(0, estimatedBytes);
        if (Items > 0)
        {
            // One timestamp read only: Expired is checked first and not repeated.
            if (Expired)
            {
                LastRefusal = LodDrainRefusal.Time;
                return false;
            }
            if (WouldExceedByteLimit(estimatedBytes))
            {
                LastRefusal = LodDrainRefusal.Bytes;
                return false;
            }
        }

        LastRefusal = LodDrainRefusal.None;
        Items++;
        Bytes = SaturatingAdd(Bytes, estimatedBytes);
        return true;
    }

    /// <summary>Add size learned during an already-admitted item.</summary>
    public void AddBytes(long bytes)
    {
        if (bytes > 0) Bytes = SaturatingAdd(Bytes, bytes);
    }

    bool WouldExceedByteLimit(long nextBytes) =>
        Bytes >= maxBytes || nextBytes > maxBytes - Bytes;

    static long SaturatingAdd(long left, long right) =>
        right > long.MaxValue - left ? long.MaxValue : left + right;
}

/// <summary>Per-frame ready-load install allowance selected from live worker/upload state.</summary>
internal readonly record struct LodInstallFrameAllowance(
    double MaxMilliseconds,
    int MaxItems,
    double OverrunThresholdMilliseconds,
    bool Borrowed);

/// <summary>
/// Coordinates one per-frame loading time ceiling across ready-load installation, mesh
/// scheduling, and GPU upload. Cold-block installs that overrun pay skip-frame debt on the
/// install stage only, so downstream scheduling and uploads never starve behind an install spike.
/// </summary>
internal struct LodFrameLoadingBudget
{
    public const double DefaultFrameLoadMaxMilliseconds = 3.0;
    public const double DefaultInstallMaxMilliseconds = 1.0;
    public const long DefaultInstallMaxBytes = 4L * 1024 * 1024;
    public const int DefaultInstallMaxItems = 8;
    public const double DefaultInstallOverrunThresholdMilliseconds = 2.0;
    public const double StarvingInstallMaxMilliseconds = 2.0;
    public const int StarvingInstallMaxItems = 16;
    public const double StarvingInstallOverrunThresholdMilliseconds = DefaultFrameLoadMaxMilliseconds;
    public const int DefaultMaxInstallSkipFrames = 4;

    int installSkipFrames;

    public readonly int PendingInstallSkipFrames => installSkipFrames;

    /// <summary>
    /// Select this frame's install cap within the unchanged 3 ms shared loading ceiling.
    /// When mesh workers have idle capacity and no finished meshes wait for upload, allow
    /// installs to borrow up to 2 ms / 16 items while capping the overrun debt threshold at
    /// the 3 ms ceiling so any pass that eclipses scheduling or uploads still pays skip debt.
    /// </summary>
    public static LodInstallFrameAllowance InstallBudgetForFrame(
        int activeOrQueuedMeshes, int meshWorkerCount, int pendingMeshResults)
    {
        if (activeOrQueuedMeshes < Math.Max(1, meshWorkerCount) && pendingMeshResults == 0)
        {
            return new LodInstallFrameAllowance(
                StarvingInstallMaxMilliseconds,
                StarvingInstallMaxItems,
                StarvingInstallOverrunThresholdMilliseconds,
                Borrowed: true);
        }

        return new LodInstallFrameAllowance(
            DefaultInstallMaxMilliseconds,
            DefaultInstallMaxItems,
            DefaultInstallOverrunThresholdMilliseconds,
            Borrowed: false);
    }

    /// <summary>
    /// Whether the frame's ready-load install pump may run this frame. Returns false while
    /// paying off overrun debt from an earlier cold-block spike and consumes one skip frame.
    /// Waives the skip debt when there is no downstream work to give the frame to.
    /// </summary>
    public bool TryConsumeInstallTurn(bool hasDownstreamWork)
    {
        if (installSkipFrames <= 0) return true;
        if (!hasDownstreamWork)
        {
            installSkipFrames = 0;
            return true;
        }
        installSkipFrames--;
        return false;
    }

    /// <summary>
    /// Charges overrun debt to the install stage when a single frame's install pass exceeds
    /// the active overrun threshold (2 ms normally, or the 3 ms shared frame ceiling when
    /// borrowing on starving frames), bounding the pause while giving downstream mesh
    /// scheduling and GPU uploads uncontested frames in between.
    /// </summary>
    public void RecordInstallElapsedMs(
        double elapsedMs,
        double overrunThresholdMs = DefaultInstallOverrunThresholdMilliseconds)
    {
        double threshold = Math.Max(0.1, overrunThresholdMs);
        if (elapsedMs < threshold) return;
        int debt = Math.Clamp(
            (int)(elapsedMs / threshold),
            1, DefaultMaxInstallSkipFrames);
        if (debt > installSkipFrames) installSkipFrames = debt;
    }

    public static double RemainingStageBudgetMs(double elapsedFrameMs, double stageDefaultMs,
        double frameCeilingMs = DefaultFrameLoadMaxMilliseconds)
    {
        double remaining = frameCeilingMs - Math.Max(0.0, elapsedFrameMs);
        if (remaining <= 0.0) return 0.0;
        return Math.Min(stageDefaultMs, remaining);
    }

    public void Reset() => installSkipFrames = 0;
}
