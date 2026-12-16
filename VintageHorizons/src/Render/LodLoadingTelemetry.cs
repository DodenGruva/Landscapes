using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace VintageHorizons;

/// <summary>How one 32-block cell is covered by what the renderer selected.</summary>
internal enum CellCoverage
{
    None,
    /// <summary>Live opaque ground.</summary>
    Ground,
    /// <summary>Only live water: the opaque layer is absent or withheld.</summary>
    WaterOnly,
}

/// <summary>
/// Tracks the first instantaneous crossing of a percentage and the start of the first
/// uninterrupted run at or above it lasting <see cref="LodLoadingTelemetry.StreakMs"/>. A sample
/// below the threshold, or a sampling gap longer than <see cref="LodLoadingTelemetry.SampleGapMs"/>,
/// restarts the run: a gap means nobody saw whether coverage held. Pure and clock-free.
/// </summary>
internal sealed class LodPercentStreak
{
    long candidate = -1;
    long lastMs = -1;

    public long FirstCrossMs { get; private set; } = -1;
    public long StreakStartMs { get; private set; } = -1;
    public int Restarts { get; private set; }

    public void Reset()
    {
        candidate = lastMs = FirstCrossMs = StreakStartMs = -1;
        Restarts = 0;
    }

    public void Note(long ms, bool atOrAbove)
    {
        bool gap = lastMs >= 0 && ms - lastMs > LodLoadingTelemetry.SampleGapMs;
        lastMs = ms;
        if (!atOrAbove)
        {
            if (candidate >= 0 && StreakStartMs < 0) Restarts++;
            candidate = -1;
            return;
        }
        if (FirstCrossMs < 0) FirstCrossMs = ms;
        if (candidate < 0 || gap)
        {
            if (gap && candidate >= 0 && StreakStartMs < 0) Restarts++;
            candidate = ms;
        }
        if (StreakStartMs < 0 && ms - candidate >= LodLoadingTelemetry.StreakMs) StreakStartMs = candidate;
    }

    public static bool AtOrAbove(long covered, long denominator, int percent) =>
        denominator > 0 && covered * 100 >= (long)percent * denominator;
}

/// <summary>
/// Measures how a join's cached terrain fills in, on one consistent unit: 32-block cells.
/// Pure logic with no game client, so every rule here is checked offline.
///
/// A section (level, sx, sz) spans (64 &lt;&lt; level) / 32 = (2 &lt;&lt; level) cells along each
/// axis. Overlapping parent and child sections are counted once, because coverage is a set of
/// cells, not a sum of sections. Cells are clipped to a circle of the planning range
/// (<see cref="LodRadialDemandPlanner.EffectivePlanningRadius"/>, up to 32,768 blocks) around the
/// camera position frozen at the first usable camera. The frozen footprint stays anchored at
/// that start pose even though the planner's own centre follows the camera.
///
/// Two denominators, because "percent loaded" has no single honest answer:
///  1. The frozen starting footprint, built once from the local data set: every cell some cached
///     section covers (any), and every cell the exact wanted level covers (target).
///  2. The final settled footprint, which is only known once loading settles: the cells selected
///     at the end. Its milestones are computed retroactively from each cell's first-covered
///     sample, kept as two bytes per cell rather than a snapshot per sample, so memory is bounded
///     by the range and never by the length of the join.
///
/// When the measured range exceeds <see cref="InnerComparisonBlocks"/>, an inner comparison
/// series is derived from the same frozen reference and the same samples by masking cells whose
/// centre lies within 16,384 blocks of the frozen origin; it is never a second freeze.
///
/// Ordinary joins release their scratch arrays at the end of the measurement. Benchmark joins
/// keep one set for reuse until <see cref="ReleaseScratchBuffers"/> is called.
///
/// The sampler runs at 4 Hz. <see cref="ShouldSample"/> is one integer comparison and is false on
/// nearly every frame; a sample costs a few passes over a bitset, timed in
/// <see cref="WorstSampleUs"/>. Settled means the covered-cell hash (not merely its count, so
/// equal counts over different cells are a change) held for a second with nothing left to do.
///
/// All times are milliseconds on the monotonic clock the caller supplies (Environment.TickCount64
/// in the mod), recorded from <see cref="Begin"/>, which the join calls before the cache opens.
/// </summary>
internal sealed class LodLoadingTelemetry
{
    public const int CellBlocks = 32;
    public const int SampleIntervalMs = 250;
    public const long StableMs = 1000;
    public const long DefaultMaxWindowMs = 180_000;
    public const int InnerComparisonBlocks = 16384;
    public const int MaxRangeBlocks = InnerComparisonBlocks;
    public const int DefaultRangeBlocks = 8192;
    public const int FullRangeBlocks = LodWorld.MaxLevelThreshold;

    /// <summary>Set to 1 to measure benchmark joins at the full 32,768-block range.</summary>
    internal const string FullRangeEnvironmentVariable = "VINTAGEHORIZONS_FULL_JOIN_TELEMETRY";

    /// <summary>True when <see cref="FullRangeEnvironmentVariable"/> is exactly "1".</summary>
    internal static bool FullRangeFromEnvironment() =>
        Environment.GetEnvironmentVariable(FullRangeEnvironmentVariable) == "1";

    /// <summary>
    /// Benchmark-only: the 32,768-block footprint, its 16,384 inner series, sectors, the level-0
    /// split and withheld ground, with scratch arrays kept for reuse across joins. Off for
    /// ordinary joins, which keep the dev.17 footprint (at most 16,384 blocks) and release
    /// everything when the measurement ends.
    /// </summary>
    internal bool FullRangeTelemetry { get; }
    int MaxMeasuredRange => FullRangeTelemetry ? FullRangeBlocks : MaxRangeBlocks;

    public LodLoadingTelemetry(bool fullRangeTelemetry = false)
    {
        FullRangeTelemetry = fullRangeTelemetry;
    }
    /// <summary>The headline percentage for first-crossing and one-second-streak reporting.</summary>
    public const int StreakPercent = 95;
    public const long StreakMs = 1000;
    /// <summary>A gap between samples longer than this restarts a streak and counts as a missed sample.</summary>
    public const long SampleGapMs = 600;

    static readonly int[] Percents = { 50, 90, 95, 100 };
    static readonly string[] SectorNames = { "+x", "+x+z", "+z", "-x+z", "-x", "-x-z", "-z", "+x-z" };

    /// <summary>Longest a join is watched, in ms from <see cref="Begin"/>.</summary>
    public long MaxWindowMs { get; set; } = DefaultMaxWindowMs;

    // ---- Clocks (ms from join start; -1 until seen) ----
    bool started;
    long joinStartTick;
    public bool Started => started;
    public long CacheOpenMs { get; private set; } = -1;
    public long FirstCameraMs { get; private set; } = -1;
    /// <summary>The first unpaused frame with a usable camera: a proxy for control returning.</summary>
    public long FirstControllableMs { get; private set; } = -1;
    /// <summary>The first frame whose selection walk chose something to draw.</summary>
    public long FirstSelectedMs { get; private set; } = -1;
    /// <summary>The first frame that actually submitted cached opaque draws.</summary>
    public long FirstDrawMs { get; private set; } = -1;

    // ---- Frozen starting footprint ----
    bool frozen;
    double originX, originZ;
    int range, minCx, minCz, across;
    ulong[] frozenAny = Array.Empty<ulong>();
    ulong[] frozenTarget = Array.Empty<ulong>();
    ulong[] frozenL0Outside = Array.Empty<ulong>();
    ulong[] frozenL0Under = Array.Empty<ulong>();
    ulong[] innerMask = Array.Empty<ulong>();
    ulong[] sector0 = Array.Empty<ulong>(), sector1 = Array.Empty<ulong>(), sector2 = Array.Empty<ulong>();
    public int FrozenAnyCells { get; private set; }
    public int FrozenTargetCells { get; private set; }
    /// <summary>Level-0 start cells beyond / within the vanilla view distance; -1 when it was not given.</summary>
    public int FrozenL0OutsideVanillaCells { get; private set; } = -1;
    public int FrozenL0UnderVanillaCells { get; private set; } = -1;
    /// <summary>Start cells per 45-degree sector: +x, +x+z, +z, -x+z, -x, -x-z, -z, +x-z.</summary>
    public readonly int[] FrozenSectorCells = new int[8];
    public double FreezeUs { get; private set; }
    public bool NeedsFreeze => started && !frozen;
    public bool IsFrozen => frozen;

    /// <summary>The configured far-view cap handed to <see cref="Freeze"/>: 0 = unlimited, -1 = not given.</summary>
    public int ConfiguredCapBlocks { get; private set; } = -1;
    /// <summary>The radius actually measured, fixed at freeze; 0 before.</summary>
    public int MeasuredRangeBlocks => frozen ? range : 0;
    /// <summary>The configured cap exceeds the measurement ceiling.</summary>
    public bool RangeTruncated => ConfiguredCapBlocks > MaxMeasuredRange;
    /// <summary>Whether the 16,384-block comparison series is emitted.</summary>
    public bool HasInnerSeries => frozen && range > InnerComparisonBlocks;
    public int InnerFrozenAnyCells { get; private set; }
    public int InnerFrozenTargetCells { get; private set; }

    /// <summary>
    /// Rejects non-finite coordinates and an all-zero Frame-1 <c>CameraPos</c> placeholder
    /// while the player entity already has a real non-zero position, while still accepting a
    /// genuine spawn at world origin (0, 0, 0).
    /// </summary>
    public static bool IsUsableCamera(double camX, double camY, double camZ,
        double posX, double posY, double posZ)
    {
        if (!double.IsFinite(camX) || !double.IsFinite(camY) || !double.IsFinite(camZ)
            || !double.IsFinite(posX) || !double.IsFinite(posY) || !double.IsFinite(posZ))
        {
            return false;
        }
        bool camZero = camX == 0.0 && camY == 0.0 && camZ == 0.0;
        bool posNonZero = posX != 0.0 || posY != 0.0 || posZ != 0.0;
        return !(camZero && posNonZero);
    }

    // ---- Live sample state ----
    ulong[] covered = Array.Empty<ulong>();
    ulong[] ground = Array.Empty<ulong>();
    ulong[] target = Array.Empty<ulong>();
    ulong[] vanillaOwned = Array.Empty<ulong>();
    ulong[] withheld = Array.Empty<ulong>();
    ulong[] everCovered = Array.Empty<ulong>();
    ulong[] everTarget = Array.Empty<ulong>();
    ushort[] firstCovered = Array.Empty<ushort>();
    ushort[] firstTarget = Array.Empty<ushort>();
    readonly List<long> sampleMs = new();
    bool sampling;
    long nextSampleTick;
    ulong lastHash;
    bool haveHash;
    long stableSinceMs = -1;

    public int SampleCount => sampleMs.Count;
    public long WorstSampleUs { get; private set; }
    public bool HistoryTruncated { get; private set; }
    public int RegressionSamples { get; private set; }
    public int MaxRegressedCells { get; private set; }
    public int LastCoveredCells { get; private set; }
    public int LastGroundCells { get; private set; }
    public int LastTargetCells { get; private set; }
    public int LastVanillaOwnedCells { get; private set; }
    public int LastWithheldGroundCells { get; private set; }
    public int LastSelectedKeys { get; private set; }
    /// <summary>Frozen-any / frozen-target cells covered by the latest sample (pre-vanilla-clip).</summary>
    public int LastFrozenAnyCovered { get; private set; }
    public int LastFrozenTargetCovered { get; private set; }
    /// <summary>Gaps between consecutive samples longer than <see cref="SampleGapMs"/>.</summary>
    public int MissedSampleGaps { get; private set; }
    int selectedKeys;

    // ---- Milestones (ms from join; -1 unset) ----
    public long FirstCoveredMs { get; private set; } = -1;
    readonly long[] anyMs = { -1, -1, -1, -1 };
    readonly long[] targetMs = { -1, -1, -1, -1 };
    readonly long[] innerAnyMs = { -1, -1, -1, -1 };
    readonly long[] innerTargetMs = { -1, -1, -1, -1 };
    public readonly LodPercentStreak AnyStreak = new();
    public readonly LodPercentStreak TargetStreak = new();
    public readonly LodPercentStreak InnerTargetStreak = new();
    /// <summary>95% of the frozen level-0 cells beyond / under vanilla first covered at target.</summary>
    public long L0Outside95Ms { get; private set; } = -1;
    public long L0Under95Ms { get; private set; } = -1;
    public int LastL0OutsideCovered { get; private set; }
    public int LastL0UnderCovered { get; private set; }
    readonly long[] sector95Ms = { -1, -1, -1, -1, -1, -1, -1, -1 };
    readonly int[] sectorLastCovered = new int[8];
    public long StableSinceMs => stableSinceMs;
    public long SettledAtMs { get; private set; } = -1;
    public bool Settled { get; private set; }
    public bool Finished { get; private set; }

    // ---- Final breakdown (computed once at completion) ----
    /// <summary>When the last frozen-eligible cell was first covered (any / target); -1 if none ever was.</summary>
    public long LastEligibleAnyMs { get; private set; } = -1;
    public long LastEligibleTargetMs { get; private set; } = -1;
    /// <summary>Frozen cells that were never covered at all during the run.</summary>
    public int NeverCoveredAnyCells { get; private set; }
    public int NeverCoveredTargetCells { get; private set; }
    /// <summary>Frozen cells not covered by the final sample.</summary>
    public int FinalGapCells { get; private set; }
    public int FinalTargetGapCells { get; private set; }
    /// <summary>Cells covered at the end that were not in the frozen footprint.</summary>
    public int LaterArrivalCells { get; private set; }
    public int FinalWithheldGroundCells { get; private set; }

    // ---- Settled footprint (retroactive) ----
    public int SettledCells { get; private set; }
    public int SettledGroundCells { get; private set; }
    public int SettledWaterOnlyCells { get; private set; }
    public int SettledTargetCells { get; private set; }
    public int SettledInnerCells { get; private set; }
    public int SettledInnerTargetCells { get; private set; }
    readonly long[] settledAnyMs = { -1, -1, -1, -1 };
    readonly long[] settledTargetMs = { -1, -1, -1, -1 };
    readonly long[] settledInnerAnyMs = { -1, -1, -1, -1 };
    readonly long[] settledInnerTargetMs = { -1, -1, -1, -1 };

    string? report;
    string? detail;
    bool reportTaken;

    public long[] FrozenAnyMilestones => (long[])anyMs.Clone();
    public long[] FrozenTargetMilestones => (long[])targetMs.Clone();
    public long[] InnerAnyMilestones => (long[])innerAnyMs.Clone();
    public long[] InnerTargetMilestones => (long[])innerTargetMs.Clone();
    public long[] SettledAnyMilestones => (long[])settledAnyMs.Clone();
    public long[] SettledTargetMilestones => (long[])settledTargetMs.Clone();
    public long[] SettledInnerAnyMilestones => (long[])settledInnerAnyMs.Clone();
    public long[] SettledInnerTargetMilestones => (long[])settledInnerTargetMs.Clone();
    public long[] Sector95Milestones => (long[])sector95Ms.Clone();
    public int[] SectorLastCovered => (int[])sectorLastCovered.Clone();

    /// <summary>Bytes held by the scratch arrays, including buffers retained for benchmark reuse.</summary>
    internal long ScratchBytes =>
        8L * (frozenAny.LongLength + frozenTarget.LongLength + frozenL0Outside.LongLength
            + frozenL0Under.LongLength + innerMask.LongLength + sector0.LongLength + sector1.LongLength
            + sector2.LongLength + covered.LongLength + ground.LongLength + target.LongLength
            + vanillaOwned.LongLength + withheld.LongLength + everCovered.LongLength + everTarget.LongLength)
        + 2L * (firstCovered.LongLength + firstTarget.LongLength);

    // ------------------------------------------------------------------ clocks

    /// <summary>Starts a join's clocks and drops everything from the previous one.</summary>
    public void Begin(long nowTick)
    {
        Reset();
        started = true;
        joinStartTick = nowTick;
    }

    /// <summary>Forgets everything; nothing is measured until the next <see cref="Begin"/>.</summary>
    public void Reset()
    {
        started = frozen = sampling = haveHash = Settled = Finished = reportTaken = false;
        report = detail = null;
        CacheOpenMs = FirstCameraMs = FirstControllableMs = FirstSelectedMs = FirstDrawMs = FirstCoveredMs = -1;
        stableSinceMs = SettledAtMs = -1;
        for (int i = 0; i < Percents.Length; i++)
        {
            anyMs[i] = targetMs[i] = settledAnyMs[i] = settledTargetMs[i] = -1;
            innerAnyMs[i] = innerTargetMs[i] = settledInnerAnyMs[i] = settledInnerTargetMs[i] = -1;
        }
        Array.Clear(FrozenSectorCells);
        Array.Fill(sector95Ms, -1L);
        Array.Clear(sectorLastCovered);
        AnyStreak.Reset();
        TargetStreak.Reset();
        InnerTargetStreak.Reset();
        FrozenAnyCells = FrozenTargetCells = InnerFrozenAnyCells = InnerFrozenTargetCells = 0;
        FrozenL0OutsideVanillaCells = FrozenL0UnderVanillaCells = -1;
        ConfiguredCapBlocks = -1;
        range = 0;
        FreezeUs = WorstSampleUs = 0;
        SettledCells = SettledGroundCells = SettledWaterOnlyCells = SettledTargetCells = 0;
        SettledInnerCells = SettledInnerTargetCells = 0;
        LastCoveredCells = LastGroundCells = LastTargetCells = LastVanillaOwnedCells = LastSelectedKeys = selectedKeys = 0;
        LastWithheldGroundCells = LastFrozenAnyCovered = LastFrozenTargetCovered = 0;
        LastL0OutsideCovered = LastL0UnderCovered = 0;
        L0Outside95Ms = L0Under95Ms = -1;
        LastEligibleAnyMs = LastEligibleTargetMs = -1;
        NeverCoveredAnyCells = NeverCoveredTargetCells = FinalGapCells = FinalTargetGapCells = 0;
        LaterArrivalCells = FinalWithheldGroundCells = 0;
        RegressionSamples = MaxRegressedCells = MissedSampleGaps = 0;
        HistoryTruncated = false;
        EndScratchUse();
    }

    void EndScratchUse()
    {
        sampleMs.Clear();
        if (!FullRangeTelemetry) ReleaseScratchBuffers();
    }

    /// <summary>Drops all scratch storage, including the buffers retained between benchmark joins.</summary>
    internal void ReleaseScratchBuffers()
    {
        sampling = false;
        sampleMs.Clear();
        sampleMs.TrimExcess();
        frozenAny = frozenTarget = frozenL0Outside = frozenL0Under = innerMask = Array.Empty<ulong>();
        sector0 = sector1 = sector2 = Array.Empty<ulong>();
        covered = ground = target = vanillaOwned = withheld = everCovered = everTarget = Array.Empty<ulong>();
        firstCovered = firstTarget = Array.Empty<ushort>();
    }

    /// <summary>
    /// Reuses a retained buffer when it fits within an eighth of slack (the full-range grid
    /// varies by a row with the camera's offset in its cell); the unused tail stays zero, which
    /// every pass over the words treats as empty cells. Otherwise allocates exactly.
    /// </summary>
    static T[] ClearOrAllocate<T>(T[] buffer, int length)
    {
        if (length == 0) return Array.Empty<T>();
        if (buffer.Length < length || buffer.Length > length + (length >> 3) + 64) return new T[length];
        Array.Clear(buffer);
        return buffer;
    }

    long Ms(long nowTick) => Math.Max(0, nowTick - joinStartTick);

    public void NoteCacheOpened(long nowTick)
    {
        if (started && CacheOpenMs < 0) CacheOpenMs = Ms(nowTick);
    }

    /// <summary>
    /// Once per render frame with a valid camera. The first call is the first camera; the first
    /// call while the game is running (not paused) is the moment control returns (a proxy: the
    /// first unpaused frame).
    /// </summary>
    public void NoteFrame(long nowTick, bool paused)
    {
        if (!started || (FirstCameraMs >= 0 && FirstControllableMs >= 0)) return;
        long ms = Ms(nowTick);
        if (FirstCameraMs < 0) FirstCameraMs = ms;
        if (!paused && FirstControllableMs < 0) FirstControllableMs = ms;
    }

    /// <summary>The selection walk chose at least one section to draw.</summary>
    public void NoteFirstSelected(long nowTick)
    {
        if (started && FirstSelectedMs < 0) FirstSelectedMs = Ms(nowTick);
    }

    internal bool AwaitingFirstDraw => started && !Finished && FirstDrawMs < 0;

    /// <summary>Records the first cached terrain or water batch submitted.</summary>
    public void NoteFirstDraw(long nowTick, int submittedBatches)
    {
        if (submittedBatches > 0 && AwaitingFirstDraw) FirstDrawMs = Ms(nowTick);
    }

    // ------------------------------------------------------------ frozen start

    /// <summary>
    /// Builds the starting footprint once, from the sections the local data set knows at the first
    /// usable camera. A section is eligible when it is within range and no finer than the level
    /// its nearest edge wants; it covers "any" cells, and "target" cells when it is exactly the
    /// wanted level. <paramref name="rangeBlocks"/> is the requested measurement radius (0 or less
    /// uses the default for the mode). <paramref name="vanillaRadiusBlocks"/> (optional) splits the
    /// level-0 cells into those beyond the vanilla view distance and those the vanilla world also
    /// covers. <paramref name="configuredCapBlocks"/> is the player's raw far-view cap (0 =
    /// unlimited), reported beside the measured radius.
    /// </summary>
    public void Freeze(long nowTick, double cameraX, double cameraZ, int rangeBlocks,
        IEnumerable<long> available, int vanillaRadiusBlocks = 0, int configuredCapBlocks = -1)
    {
        if (!started || frozen) return;
        long t0 = Stopwatch.GetTimestamp();
        frozen = true;
        originX = cameraX;
        originZ = cameraZ;
        ConfiguredCapBlocks = configuredCapBlocks;
        int defaultRange = FullRangeTelemetry ? FullRangeBlocks : DefaultRangeBlocks;
        range = Math.Clamp(rangeBlocks <= 0 ? defaultRange : rangeBlocks, CellBlocks, MaxMeasuredRange);
        minCx = FloorCell(cameraX - range);
        minCz = FloorCell(cameraZ - range);
        across = Math.Max(FloorCell(cameraX + range) - minCx, FloorCell(cameraZ + range) - minCz) + 1;
        int words = (int)(((long)across * across + 63) >> 6);
        frozenAny = ClearOrAllocate(frozenAny, words);
        frozenTarget = ClearOrAllocate(frozenTarget, words);
        covered = ClearOrAllocate(covered, words);
        ground = ClearOrAllocate(ground, words);
        target = ClearOrAllocate(target, words);
        vanillaOwned = ClearOrAllocate(vanillaOwned, words);
        everCovered = ClearOrAllocate(everCovered, words);
        everTarget = ClearOrAllocate(everTarget, words);
        firstCovered = ClearOrAllocate(firstCovered, words * 64);
        firstTarget = ClearOrAllocate(firstTarget, words * 64);

        ulong[]? level0 = null;
        if (FullRangeTelemetry)
        {
            withheld = ClearOrAllocate(withheld, words);
            sector0 = ClearOrAllocate(sector0, words);
            sector1 = ClearOrAllocate(sector1, words);
            sector2 = ClearOrAllocate(sector2, words);
            int splitWords = vanillaRadiusBlocks > 0 ? words : 0;
            frozenL0Outside = ClearOrAllocate(frozenL0Outside, splitWords);
            frozenL0Under = ClearOrAllocate(frozenL0Under, splitWords);
            if (splitWords > 0) level0 = frozenL0Under;
            innerMask = ClearOrAllocate(innerMask, HasInnerSeries ? words : 0);
        }
        else if (vanillaRadiusBlocks > 0)
        {
            level0 = new ulong[words];
        }
        double rangeSq = (double)range * range;
        foreach (long key in available)
        {
            int level = LodWorld.KeyLevel(key);
            if (level > LodWorld.MaxLevel) continue;
            double nearSq = LodWorld.NearestDistanceSqTo(key, cameraX, cameraZ);
            if (nearSq > rangeSq) continue;
            int wanted = LodWorld.WantedLevelForSq(nearSq);
            if (level < wanted) continue;
            MarkKey(key, frozenAny, level == wanted ? frozenTarget : null, level == 0 ? level0 : null);
        }

        FrozenAnyCells = Pop(frozenAny);
        FrozenTargetCells = Pop(frozenTarget);
        Array.Clear(FrozenSectorCells);
        for (int w = 0; w < frozenAny.Length; w++)
        {
            ulong bits = frozenAny[w];
            while (bits != 0)
            {
                int bit = BitOperations.TrailingZeroCount(bits);
                bits &= bits - 1;
                CellCenterOffset((w << 6) + bit, out double dx, out double dz);
                int sector = Sector(dx, dz);
                FrozenSectorCells[sector]++;
                if (!FullRangeTelemetry) continue;
                ulong one = 1UL << bit;
                if ((sector & 1) != 0) sector0[w] |= one;
                if ((sector & 2) != 0) sector1[w] |= one;
                if ((sector & 4) != 0) sector2[w] |= one;
            }
        }

        if (level0 != null)
        {
            int outside = 0, under = 0;
            double vanillaSq = (double)vanillaRadiusBlocks * vanillaRadiusBlocks;
            for (int w = 0; w < level0.Length; w++)
            {
                ulong bits = level0[w];
                while (bits != 0)
                {
                    int bit = BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                    CellCenterOffset((w << 6) + bit, out double dx, out double dz);
                    if (dx * dx + dz * dz > vanillaSq)
                    {
                        outside++;
                        if (FullRangeTelemetry)
                        {
                            frozenL0Outside[w] |= 1UL << bit;
                            frozenL0Under[w] &= ~(1UL << bit);
                        }
                    }
                    else under++;
                }
            }
            FrozenL0OutsideVanillaCells = outside;
            FrozenL0UnderVanillaCells = under;
        }

        if (HasInnerSeries)
        {
            FillCircle(innerMask, InnerComparisonBlocks);
            InnerFrozenAnyCells = PopAnd(frozenAny, innerMask);
            InnerFrozenTargetCells = PopAnd(frozenTarget, innerMask);
        }

        sampling = true;
        nextSampleTick = nowTick;
        FreezeUs = ElapsedUs(t0);
    }

    // ----------------------------------------------------------------- sampler

    /// <summary>One comparison; true about every 250 ms while a join is being watched.</summary>
    public bool ShouldSample(long nowTick) => sampling && nowTick >= nextSampleTick;

    /// <summary>Starts a sample. Returns the timestamp to hand back to <see cref="EndSample"/>.</summary>
    public long BeginSample()
    {
        if (!sampling) return 0;
        long started = Stopwatch.GetTimestamp();
        Array.Clear(covered);
        Array.Clear(ground);
        Array.Clear(target);
        Array.Clear(vanillaOwned);
        Array.Clear(withheld);
        selectedKeys = 0;
        return started;
    }

    /// <summary>
    /// One section the renderer selected to draw. <paramref name="waterOnly"/> means its opaque
    /// layer is absent or withheld and only live water draws; it covers the cell but is not
    /// ground. <paramref name="atTarget"/> means its level is no coarser than the one wanted.
    /// <paramref name="quarterMask"/> restricts a stand-in parent to only the quarters it actually
    /// covers (<see cref="LodStandInPolicy"/>); 0 or <see cref="LodStandInPolicy.AllQuarters"/>
    /// covers the whole section. When <paramref name="isVanillaOwned"/> returns true for a 32-block
    /// cell, that cell is clipped to vanilla ownership rather than credited to LOD ground/water.
    /// <paramref name="withheldGround"/> marks a water-only section whose opaque ground exists but
    /// is withheld, counted separately and never as ground.
    /// </summary>
    public void AddSelected(long key, bool atTarget, bool waterOnly,
        int quarterMask = LodStandInPolicy.AllQuarters,
        System.Func<int, int, bool>? isVanillaOwned = null,
        bool withheldGround = false)
    {
        if (!sampling) return;
        selectedKeys++;
        MarkKey(key, covered, waterOnly ? null : ground, atTarget ? target : null,
            quarterMask, isVanillaOwned, vanillaOwned);
        if (FullRangeTelemetry && waterOnly && withheldGround) MarkKey(key, withheld, null, null, quarterMask);
    }

    /// <summary>
    /// Runs the renderer's exact quadtree coverage selection rules without a frustum, so both
    /// live sampling and offline checks exercise the same stand-in quarter, withheld-opaque,
    /// water-only and vanilla-ownership decisions.
    /// </summary>
    internal static bool CollectCoverageTree(
        long key,
        double cameraX,
        double cameraZ,
        bool standInFix,
        bool clusterDrawing,
        System.Func<long, bool> hasOpaque,
        System.Func<long, bool> hasWater,
        System.Func<long, bool> hasData,
        System.Func<long, int> uncoveredChildren,
        LodLoadingTelemetry telemetry,
        System.Func<int, int, bool>? isVanillaOwned = null,
        System.Func<long, bool>? opaqueWithheld = null)
    {
        bool opaque = hasOpaque(key);
        bool water = hasWater(key);
        bool hasMesh = opaque || water;
        int level = LodWorld.KeyLevel(key);
        int wanted = LodWorld.WantedLevelForSq(LodWorld.NearestDistanceSqTo(key, cameraX, cameraZ));
        bool withheldHere = !opaque && opaqueWithheld != null && opaqueWithheld(key);

        if (level > 0 && level > wanted)
        {
            if (!hasMesh)
            {
                return CollectChildren(key, skipQuarters: 0);
            }

            int uncovered = uncoveredChildren(key);
            if (uncovered == 0)
            {
                if (CollectChildren(key, skipQuarters: 0)) return true;
                telemetry.AddSelected(key, atTarget: false, waterOnly: !opaque,
                    LodStandInPolicy.AllQuarters, isVanillaOwned, withheldHere);
                return true;
            }

            int quarters = LodStandInPolicy.StandInQuarters(uncovered,
                standInFix && (clusterDrawing || !opaque));
            if (quarters != 0) CollectChildren(key, skipQuarters: quarters);
            telemetry.AddSelected(key, atTarget: false, waterOnly: !opaque,
                quarters != 0 ? quarters : LodStandInPolicy.AllQuarters, isVanillaOwned, withheldHere);
            return true;
        }

        if (level > 0 && !hasMesh) return CollectChildren(key, skipQuarters: 0);

        if (hasMesh)
        {
            telemetry.AddSelected(key, atTarget: level <= wanted, waterOnly: !opaque,
                LodStandInPolicy.AllQuarters, isVanillaOwned, withheldHere);
            return true;
        }
        return false;

        bool CollectChildren(long parentKey, int skipQuarters)
        {
            bool anyChildDrew = false;
            for (int qz = 0; qz < 2; qz++)
            {
                for (int qx = 0; qx < 2; qx++)
                {
                    if ((skipQuarters & LodStandInPolicy.QuarterBit(qx, qz)) != 0) continue;
                    long ck = LodWorld.ChildKey(parentKey, qx, qz);
                    if (hasData(ck))
                    {
                        anyChildDrew |= CollectCoverageTree(
                            ck, cameraX, cameraZ, standInFix, clusterDrawing,
                            hasOpaque, hasWater, hasData, uncoveredChildren, telemetry, isVanillaOwned,
                            opaqueWithheld);
                    }
                }
            }
            return anyChildDrew;
        }
    }

    /// <param name="pendingWork">True while any eligible work (loads, builds, uploads) remains.</param>
    public void EndSample(long nowTick, bool pendingWork, long startedTimestamp)
    {
        if (!sampling) return;
        long ms = Ms(nowTick);
        if (sampleMs.Count > 0 && ms - sampleMs[^1] > SampleGapMs) MissedSampleGaps++;
        sampleMs.Add(ms);
        int index = sampleMs.Count; // 1-based, and what a cell's first-covered stamp stores

        int coveredCells = Pop(covered);
        int groundCells = Pop(ground);
        int targetCells = Pop(target);
        int vanillaCells = Pop(vanillaOwned);
        LastCoveredCells = coveredCells;
        LastGroundCells = groundCells;
        LastTargetCells = targetCells;
        LastVanillaOwnedCells = vanillaCells;
        LastWithheldGroundCells = Pop(withheld);
        LastSelectedKeys = selectedKeys;

        ulong hash = HashWords(covered, 0x1)
            ^ BitOperations.RotateLeft(HashWords(ground, 0x2), 21)
            ^ BitOperations.RotateLeft(HashWords(target, 0x3), 42);

        int regressed = Stamp(covered, everCovered, firstCovered, (ushort)index)
            + Stamp(target, everTarget, firstTarget, (ushort)index);
        if (regressed > 0)
        {
            RegressionSamples++;
            MaxRegressedCells = Math.Max(MaxRegressedCells, regressed);
        }

        if (coveredCells > 0 && FirstCoveredMs < 0) FirstCoveredMs = ms;
        // Keep the original frozen denominators constant through the run; vanilla overlap is
        // tracked separately in LastVanillaOwnedCells so later handoff cannot inflate progress.
        int anyFrozen = PopAnd(covered, frozenAny);
        int targetFrozen = PopAnd(target, frozenTarget);
        LastFrozenAnyCovered = anyFrozen;
        LastFrozenTargetCovered = targetFrozen;
        Note(anyMs, anyFrozen, FrozenAnyCells, ms);
        Note(targetMs, targetFrozen, FrozenTargetCells, ms);
        AnyStreak.Note(ms, LodPercentStreak.AtOrAbove(anyFrozen, FrozenAnyCells, StreakPercent));
        TargetStreak.Note(ms, LodPercentStreak.AtOrAbove(targetFrozen, FrozenTargetCells, StreakPercent));

        if (innerMask.Length > 0)
        {
            int innerAny = PopAnd3(covered, frozenAny, innerMask);
            int innerTarget = PopAnd3(target, frozenTarget, innerMask);
            Note(innerAnyMs, innerAny, InnerFrozenAnyCells, ms);
            Note(innerTargetMs, innerTarget, InnerFrozenTargetCells, ms);
            InnerTargetStreak.Note(ms, LodPercentStreak.AtOrAbove(innerTarget, InnerFrozenTargetCells, StreakPercent));
        }

        if (frozenL0Outside.Length > 0)
        {
            LastL0OutsideCovered = PopAnd(target, frozenL0Outside);
            LastL0UnderCovered = PopAnd(target, frozenL0Under);
            if (L0Outside95Ms < 0 && LodPercentStreak.AtOrAbove(LastL0OutsideCovered, FrozenL0OutsideVanillaCells, StreakPercent))
                L0Outside95Ms = ms;
            if (L0Under95Ms < 0 && LodPercentStreak.AtOrAbove(LastL0UnderCovered, FrozenL0UnderVanillaCells, StreakPercent))
                L0Under95Ms = ms;
        }

        if (FullRangeTelemetry)
        {
            CountSectors();
            for (int s = 0; s < 8; s++)
            {
                if (sector95Ms[s] < 0 && LodPercentStreak.AtOrAbove(sectorLastCovered[s], FrozenSectorCells[s], StreakPercent))
                    sector95Ms[s] = ms;
            }
        }

        if (!haveHash || hash != lastHash)
        {
            lastHash = hash;
            haveHash = true;
            stableSinceMs = ms;
        }

        bool full = index >= ushort.MaxValue - 1;
        if (full) HistoryTruncated = true;
        bool settled = ms - stableSinceMs >= StableMs && !pendingWork && coveredCells > 0;
        if (settled || ms >= MaxWindowMs || full)
        {
            Complete(settled ? "settled" : full ? "sample history full" : "timed out", ms, settled, startedTimestamp);
            return;
        }

        WorstSampleUs = Math.Max(WorstSampleUs, (long)ElapsedUs(startedTimestamp));
        nextSampleTick = nowTick + SampleIntervalMs;
    }

    /// <summary>Covered frozen-any cells per direction sector, in one pass over the words.</summary>
    void CountSectors()
    {
        Array.Clear(sectorLastCovered);
        int len = Math.Min(Math.Min(covered.Length, frozenAny.Length),
            Math.Min(sector0.Length, Math.Min(sector1.Length, sector2.Length)));
        for (int w = 0; w < len; w++)
        {
            ulong x = covered[w] & frozenAny[w];
            if (x == 0) continue;
            ulong b0 = sector0[w], b1 = sector1[w], b2 = sector2[w];
            for (int s = 0; s < 8; s++)
            {
                ulong m = x & ((s & 1) != 0 ? b0 : ~b0) & ((s & 2) != 0 ? b1 : ~b1) & ((s & 4) != 0 ? b2 : ~b2);
                if (m != 0) sectorLastCovered[s] += BitOperations.PopCount(m);
            }
        }
    }

    /// <summary>
    /// Ends a join that is still being watched (the world is left). Writes the report from what
    /// the last sample saw; harmless when already finished or never started.
    /// </summary>
    public void Flush(long nowTick, string reason)
    {
        if (!started || Finished) return;
        if (!frozen || sampleMs.Count == 0)
        {
            Finished = true;
            sampling = false;
            report = BuildReport(reason, hasSettled: false);
            detail = frozen ? BuildDetail(reason) : null;
            EndScratchUse();
            return;
        }
        Complete(reason, Ms(nowTick), settled: false, startedTimestamp: 0);
    }

    /// <summary>The finished report, once; null until the join settled, timed out or was left.</summary>
    public bool TryTakeReport(out string line) => TryTakeReport(out line, out _);

    /// <summary>
    /// The finished summary line (the historic <c>Coverage (</c> format) and the detailed
    /// breakdown (one extra line, or empty when there is nothing to break down), once.
    /// </summary>
    public bool TryTakeReport(out string line, out string detailLine)
    {
        if (report != null && !reportTaken)
        {
            reportTaken = true;
            line = report;
            detailLine = detail ?? "";
            return true;
        }
        line = "";
        detailLine = "";
        return false;
    }

    public string? Report => report;
    public string? Detail => detail;

    // ----------------------------------------------------------------- finish

    void Complete(string reason, long ms, bool settled, long startedTimestamp)
    {
        sampling = false;
        Finished = true;
        Settled = settled;
        if (settled) SettledAtMs = ms;

        // The final selected footprint is the denominator now; each of its cells knows the first
        // sample that covered it, so its 50/90/95/100% times fall out of one cumulative pass.
        SettledCells = Pop(covered);
        SettledGroundCells = Pop(ground);
        SettledWaterOnlyCells = Math.Max(0, SettledCells - SettledGroundCells);
        SettledTargetCells = Pop(target);
        Retroactive(covered, firstCovered, SettledCells, settledAnyMs);
        Retroactive(target, firstTarget, SettledTargetCells, settledTargetMs);
        if (innerMask.Length > 0)
        {
            SettledInnerCells = PopAnd(covered, innerMask);
            SettledInnerTargetCells = PopAnd(target, innerMask);
            Retroactive(covered, firstCovered, SettledInnerCells, settledInnerAnyMs, innerMask);
            Retroactive(target, firstTarget, SettledInnerTargetCells, settledInnerTargetMs, innerMask);
        }

        LastEligibleAnyMs = LatestStamp(frozenAny, everCovered, firstCovered);
        LastEligibleTargetMs = LatestStamp(frozenTarget, everTarget, firstTarget);
        NeverCoveredAnyCells = PopAndNot(frozenAny, everCovered);
        NeverCoveredTargetCells = PopAndNot(frozenTarget, everTarget);
        FinalGapCells = PopAndNot(frozenAny, covered);
        FinalTargetGapCells = PopAndNot(frozenTarget, target);
        LaterArrivalCells = PopAndNot(covered, frozenAny);
        FinalWithheldGroundCells = Pop(withheld);

        // Capture WorstSampleUs after the retroactive histogram pass so the formatted report's
        // worstSampleUs reflects finalization cost too, then release scratch buffers.
        if (startedTimestamp > 0)
            WorstSampleUs = Math.Max(WorstSampleUs, (long)ElapsedUs(startedTimestamp));
        report = BuildReport(reason, hasSettled: true);
        detail = BuildDetail(reason);
        EndScratchUse();
    }

    void Retroactive(ulong[] finalSet, ushort[] stamps, int total, long[] result, ulong[]? mask = null)
    {
        if (total <= 0 || sampleMs.Count == 0) return;
        var histogram = new int[sampleMs.Count + 1];
        for (int w = 0; w < finalSet.Length; w++)
        {
            ulong bits = finalSet[w];
            if (mask != null) bits &= w < mask.Length ? mask[w] : 0UL;
            while (bits != 0)
            {
                int stamp = stamps[(w << 6) + BitOperations.TrailingZeroCount(bits)];
                bits &= bits - 1;
                // A cell in the final set was covered by the last sample, so it always has a stamp.
                histogram[Math.Clamp(stamp, 1, sampleMs.Count)]++;
            }
        }

        long cumulative = 0;
        int next = 0;
        for (int s = 1; s <= sampleMs.Count && next < Percents.Length; s++)
        {
            cumulative += histogram[s];
            while (next < Percents.Length && cumulative * 100 >= (long)Percents[next] * total)
                result[next++] = sampleMs[s - 1];
        }
    }

    /// <summary>The latest first-covered sample time among cells of <paramref name="set"/> ever covered.</summary>
    long LatestStamp(ulong[] set, ulong[] ever, ushort[] stamps)
    {
        int latest = 0;
        for (int w = 0; w < set.Length; w++)
        {
            ulong bits = set[w] & ever[w];
            while (bits != 0)
            {
                int stamp = stamps[(w << 6) + BitOperations.TrailingZeroCount(bits)];
                bits &= bits - 1;
                if (stamp > latest) latest = stamp;
            }
        }
        return latest > 0 && latest <= sampleMs.Count ? sampleMs[latest - 1] : -1;
    }

    string T(long ms)
    {
        if (ms < 0) return "-";
        long control = FirstControllableMs;
        string total = (ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture);
        if (control < 0) return total + "s";
        string after = ((ms - control) / 1000.0).ToString("+0.0;-0.0", CultureInfo.InvariantCulture);
        return total + "s(" + after + ")";
    }

    string Quad(long[] values) => string.Join("/", values.Select(T));

    string BuildReport(string reason, bool hasSettled)
    {
        var text = new StringBuilder("Coverage (").Append(reason).Append("): clocks open ")
            .Append(T(CacheOpenMs)).Append(", camera ").Append(T(FirstCameraMs))
            .Append(", control ").Append(T(FirstControllableMs))
            .Append(", first draw ").Append(T(FirstDrawMs))
            .Append("; times are s from join (+/- s after control returned)");
        if (!frozen)
        {
            return text.Append("; no usable camera, nothing sampled").ToString();
        }

        text.Append(CultureInfo.InvariantCulture,
                $" | cells of {CellBlocks} blocks within {range} at ({originX:0},{originZ:0}): start any {FrozenAnyCells}, target {FrozenTargetCells}, sectors ")
            .Append(string.Join(',', FrozenSectorCells));
        if (FrozenL0OutsideVanillaCells >= 0)
        {
            text.Append(CultureInfo.InvariantCulture,
                $", L0 beyond vanilla {FrozenL0OutsideVanillaCells} under {FrozenL0UnderVanillaCells}");
        }
        text.Append(" | selected (pre-vanilla-clip) vs start: first ").Append(T(FirstCoveredMs))
            .Append(", any 50/90/95/100% ").Append(Quad(anyMs))
            .Append(", target ").Append(Quad(targetMs));

        if (hasSettled)
        {
            text.Append(CultureInfo.InvariantCulture,
                $" | settled selected {SettledCells} cells (ground {SettledGroundCells}, water-only {SettledWaterOnlyCells}, target {SettledTargetCells}, vanilla-ground-overlap {LastVanillaOwnedCells}): any ")
                .Append(Quad(settledAnyMs)).Append(", target ").Append(Quad(settledTargetMs))
                .Append(", stable since ").Append(T(stableSinceMs))
                .Append(Settled ? ", settled at " + T(SettledAtMs) : ", not settled");
        }

        text.Append(CultureInfo.InvariantCulture,
            $" | {SampleCount} samples, worstSampleUs {WorstSampleUs}, freezeUs {FreezeUs:0}, regressions {RegressionSamples} (max {MaxRegressedCells} cells)");
        if (HistoryTruncated) text.Append(", history truncated");
        return text.ToString();
    }

    /// <summary>The detailed breakdown, logged on its own line after the summary.</summary>
    string BuildDetail(string reason)
    {
        var text = new StringBuilder("  coverage-detail (").Append(reason).Append("): range configured ")
            .Append(ConfiguredCapBlocks < 0 ? "?" : ConfiguredCapBlocks == 0 ? "unlimited" : ConfiguredCapBlocks.ToString(CultureInfo.InvariantCulture))
            .Append(CultureInfo.InvariantCulture, $", measured {range}")
            .Append(RangeTruncated ? FullRangeTelemetry ? " (truncated to the coarsest level's reach)"
                : " (truncated to the telemetry limit)" : "")
            .Append(", footprint anchored at the start pose")
            .Append(" | clocks selected ").Append(T(FirstSelectedMs))
            .Append(", draw submitted ").Append(T(FirstDrawMs))
            .Append(", control = first unpaused frame (proxy)");

        if (!Finished || SampleCount == 0)
            text.Append(" | incomplete: no samples");
        else if (!Settled)
            text.Append(" | incomplete: ").Append(reason);
        if (FrozenTargetCells == 0) text.Append(" | zero eligible target cells");
        if (FrozenAnyCells == 0) text.Append(" | zero eligible cells");

        text.Append(CultureInfo.InvariantCulture, $" | {StreakPercent}% any first ").Append(T(AnyStreak.FirstCrossMs))
            .Append(", held 1s from ").Append(T(AnyStreak.StreakStartMs))
            .Append(CultureInfo.InvariantCulture, $"; target first ").Append(T(TargetStreak.FirstCrossMs))
            .Append(", held 1s from ").Append(T(TargetStreak.StreakStartMs))
            .Append(CultureInfo.InvariantCulture, $" (restarts {AnyStreak.Restarts}/{TargetStreak.Restarts})");

        text.Append(" | last eligible cell any ").Append(T(LastEligibleAnyMs))
            .Append(", target ").Append(T(LastEligibleTargetMs))
            .Append(", final stable selection with queues empty ")
            .Append(Settled ? T(stableSinceMs) : "-");

        if (FullRangeTelemetry && FrozenL0OutsideVanillaCells >= 0)
        {
            text.Append(CultureInfo.InvariantCulture,
                    $" | near L0 outside vanilla {LastL0OutsideCovered}/{FrozenL0OutsideVanillaCells} 95% ")
                .Append(T(L0Outside95Ms))
                .Append(CultureInfo.InvariantCulture,
                    $", L0 reserve beneath vanilla {LastL0UnderCovered}/{FrozenL0UnderVanillaCells} 95% ")
                .Append(T(L0Under95Ms));
        }

        int worst = WorstSector();
        if (worst >= 0)
        {
            text.Append(" | worst sector ").Append(SectorNames[worst])
                .Append(CultureInfo.InvariantCulture, $" {sectorLastCovered[worst]}/{FrozenSectorCells[worst]} 95% ")
                .Append(T(sector95Ms[worst]));
        }

        text.Append(CultureInfo.InvariantCulture,
            $" | cells ground {LastGroundCells}, water-only {Math.Max(0, LastCoveredCells - LastGroundCells)}, withheld ground {FinalWithheldGroundCells}, vanilla overlap {LastVanillaOwnedCells}, gaps {FinalGapCells} (target {FinalTargetGapCells}, never covered {NeverCoveredAnyCells}/{NeverCoveredTargetCells}), later arrivals {LaterArrivalCells}");

        if (HasInnerSeries)
        {
            text.Append(CultureInfo.InvariantCulture,
                    $" | inner {InnerComparisonBlocks} same sample: start any {InnerFrozenAnyCells}, target {InnerFrozenTargetCells}, any 50/90/95/100% ")
                .Append(Quad(innerAnyMs)).Append(", target ").Append(Quad(innerTargetMs))
                .Append(", target 95% held 1s from ").Append(T(InnerTargetStreak.StreakStartMs));
            if (Settled || SettledCells > 0)
            {
                text.Append(CultureInfo.InvariantCulture, $", settled {SettledInnerCells} (target {SettledInnerTargetCells}) any ")
                    .Append(Quad(settledInnerAnyMs)).Append(", target ").Append(Quad(settledInnerTargetMs));
            }
        }

        text.Append(CultureInfo.InvariantCulture,
            $" | worstSampleUs {WorstSampleUs}, freezeUs {FreezeUs:0}, missed sample gaps {MissedSampleGaps}");
        return text.ToString();
    }

    /// <summary>
    /// The populated sector that never reached 95% with the lowest coverage, else the one that
    /// reached it last; -1 with no populated sector.
    /// </summary>
    internal int WorstSector()
    {
        if (!FullRangeTelemetry) return -1;
        int worst = -1;
        double worstShare = double.MaxValue;
        for (int s = 0; s < 8; s++)
        {
            if (FrozenSectorCells[s] <= 0 || sector95Ms[s] >= 0) continue;
            double share = sectorLastCovered[s] / (double)FrozenSectorCells[s];
            if (share < worstShare) { worstShare = share; worst = s; }
        }
        if (worst >= 0) return worst;
        long latest = -1;
        for (int s = 0; s < 8; s++)
        {
            if (FrozenSectorCells[s] <= 0) continue;
            if (sector95Ms[s] > latest) { latest = sector95Ms[s]; worst = s; }
        }
        return worst;
    }

    // ------------------------------------------------------------ cell geometry

    /// <summary>
    /// Whether a cell counts as ground, water-only or nothing. Withheld opaque is not ground:
    /// the cell is covered only if live water draws there.
    /// </summary>
    public static CellCoverage ClassifyCell(bool hasOpaqueGround, bool hasLiveWater, bool opaqueWithheld) =>
        hasOpaqueGround && !opaqueWithheld ? CellCoverage.Ground
        : hasLiveWater ? CellCoverage.WaterOnly
        : CellCoverage.None;

    /// <summary>Cells in <paramref name="set"/> that are not in <paramref name="mask"/> (for example vanilla-owned cells).</summary>
    public static int CountExcluding(ulong[] set, ulong[] mask)
    {
        int count = 0;
        for (int i = 0; i < set.Length; i++)
            count += BitOperations.PopCount(set[i] & ~(i < mask.Length ? mask[i] : 0UL));
        return count;
    }

    /// <summary>Cell coordinates a section covers: (2 &lt;&lt; level) cells per axis.</summary>
    public static int CellsPerSide(int level) => 2 << level;

    static int FloorCell(double blocks) => (int)Math.Floor(blocks / CellBlocks);

    void CellCenterOffset(int index, out double dx, out double dz)
    {
        int cx = index % across + minCx;
        int cz = index / across + minCz;
        dx = cx * (double)CellBlocks + CellBlocks / 2.0 - originX;
        dz = cz * (double)CellBlocks + CellBlocks / 2.0 - originZ;
    }

    static int Sector(double dx, double dz)
    {
        const double Tan = 0.41421356;
        double ax = Math.Abs(dx), az = Math.Abs(dz);
        if (ax > Tan * az && az > Tan * ax)
            return dx >= 0 ? (dz >= 0 ? 1 : 7) : (dz >= 0 ? 3 : 5);
        if (ax >= az) return dx >= 0 ? 0 : 4;
        return dz >= 0 ? 2 : 6;
    }

    /// <summary>Sets every cell of the grid whose centre lies within <paramref name="radius"/> of the origin.</summary>
    void FillCircle(ulong[] words, int radius)
    {
        double radiusSq = (double)radius * radius;
        for (long cz = minCz; cz < minCz + across; cz++)
        {
            double dz = cz * (double)CellBlocks + CellBlocks / 2.0 - originZ;
            double remaining = radiusSq - dz * dz;
            if (remaining < 0) continue;
            double half = Math.Sqrt(remaining);
            long lo = Math.Max(minCx, (long)Math.Ceiling((originX - half - CellBlocks / 2.0) / CellBlocks));
            long hi = Math.Min(minCx + across - 1, (long)Math.Floor((originX + half - CellBlocks / 2.0) / CellBlocks));
            if (lo > hi) continue;
            int rowBase = (int)((cz - minCz) * across - minCx);
            SetRange(words, rowBase + (int)lo, rowBase + (int)hi + 1);
        }
    }

    /// <summary>Sets every in-range cell of a section (or selected stand-in quarters) in up to three sets.</summary>
    void MarkKey(long key, ulong[] a, ulong[]? b, ulong[]? c,
        int quarterMask = LodStandInPolicy.AllQuarters,
        System.Func<int, int, bool>? isVanillaOwned = null,
        ulong[]? vanillaTarget = null)
    {
        int level = LodWorld.KeyLevel(key);
        if (level > LodWorld.MaxLevel) return;
        long cells = CellsPerSide(level);
        long x0 = LodWorld.KeySx(key) * cells;
        long z0 = LodWorld.KeySz(key) * cells;
        int mask = quarterMask == 0 ? LodStandInPolicy.AllQuarters : (quarterMask & LodStandInPolicy.AllQuarters);
        if (mask == 0) return;

        if (mask == LodStandInPolicy.AllQuarters || cells < 2)
        {
            MarkBox(x0, z0, cells, a, b, c, isVanillaOwned, vanillaTarget);
            return;
        }

        long half = cells >> 1;
        for (int qz = 0; qz < 2; qz++)
        {
            for (int qx = 0; qx < 2; qx++)
            {
                if ((mask & LodStandInPolicy.QuarterBit(qx, qz)) == 0) continue;
                MarkBox(x0 + qx * half, z0 + qz * half, half, a, b, c, isVanillaOwned, vanillaTarget);
            }
        }
    }

    void MarkBox(long x0, long z0, long size, ulong[] a, ulong[]? b, ulong[]? c,
        System.Func<int, int, bool>? isVanillaOwned, ulong[]? vanillaTarget)
    {
        long xLo = Math.Max(x0, minCx), xHi = Math.Min(x0 + size - 1, minCx + across - 1);
        long zLo = Math.Max(z0, minCz), zHi = Math.Min(z0 + size - 1, minCz + across - 1);
        if (xLo > xHi || zLo > zHi) return;
        double rangeSq = (double)range * range;
        for (long cz = zLo; cz <= zHi; cz++)
        {
            double dz = cz * (double)CellBlocks + CellBlocks / 2.0 - originZ;
            double remaining = rangeSq - dz * dz;
            if (remaining < 0) continue;
            double half = Math.Sqrt(remaining);
            // Cells whose centre lies inside the circle on this row.
            long lo = Math.Max(xLo, (long)Math.Ceiling((originX - half - CellBlocks / 2.0) / CellBlocks));
            long hi = Math.Min(xHi, (long)Math.Floor((originX + half - CellBlocks / 2.0) / CellBlocks));
            if (lo > hi) continue;
            int rowBase = (int)((cz - minCz) * across - minCx);
            int start = rowBase + (int)lo, end = rowBase + (int)hi + 1;
            SetRange(a, start, end);
            if (b != null) SetRange(b, start, end);
            if (c != null) SetRange(c, start, end);
            if (isVanillaOwned != null && vanillaTarget != null)
            {
                int cellZ = (int)cz;
                for (long cx = lo; cx <= hi; cx++)
                {
                    if (!isVanillaOwned((int)cx, cellZ)) continue;
                    int bit = rowBase + (int)cx;
                    vanillaTarget[bit >> 6] |= 1UL << (bit & 63);
                }
            }
        }
    }

    /// <summary>Sets bits [start, end).</summary>
    internal static void SetRange(ulong[] words, int start, int end)
    {
        if (end <= start) return;
        int first = start >> 6, last = (end - 1) >> 6;
        ulong head = ulong.MaxValue << (start & 63);
        ulong tail = ulong.MaxValue >> (63 - ((end - 1) & 63));
        if (first == last)
        {
            words[first] |= head & tail;
            return;
        }
        words[first] |= head;
        for (int i = first + 1; i < last; i++) words[i] = ulong.MaxValue;
        words[last] |= tail;
    }

    static int Pop(ulong[] words)
    {
        int count = 0;
        for (int i = 0; i < words.Length; i++) count += BitOperations.PopCount(words[i]);
        return count;
    }

    static int PopAnd(ulong[] a, ulong[] b)
    {
        int count = 0;
        int n = Math.Min(a.Length, b.Length);
        for (int i = 0; i < n; i++) count += BitOperations.PopCount(a[i] & b[i]);
        return count;
    }

    static int PopAnd3(ulong[] a, ulong[] b, ulong[] c)
    {
        int count = 0;
        int n = Math.Min(a.Length, Math.Min(b.Length, c.Length));
        for (int i = 0; i < n; i++) count += BitOperations.PopCount(a[i] & b[i] & c[i]);
        return count;
    }

    /// <summary>Cells in <paramref name="a"/> and not in <paramref name="b"/>.</summary>
    static int PopAndNot(ulong[] a, ulong[] b)
    {
        int count = 0;
        for (int i = 0; i < a.Length; i++)
            count += BitOperations.PopCount(a[i] & ~(i < b.Length ? b[i] : 0UL));
        return count;
    }

    /// <summary>Order-independent but position-aware: the same cells always hash the same.</summary>
    static ulong HashWords(ulong[] words, ulong salt)
    {
        ulong hash = salt;
        for (int i = 0; i < words.Length; i++)
        {
            ulong value = words[i];
            if (value != 0) hash += Mix(value ^ ((ulong)(i + 1) * 0x9E3779B97F4A7C15UL));
        }
        return hash;
    }

    static ulong Mix(ulong z)
    {
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    /// <summary>
    /// Stamps cells newly covered by this sample with its index and returns how many cells that
    /// were covered earlier are not covered now (a regression a settled join should never show).
    /// </summary>
    static int Stamp(ulong[] now, ulong[] ever, ushort[] stamps, ushort index)
    {
        int regressed = 0;
        for (int w = 0; w < now.Length; w++)
        {
            ulong current = now[w], seen = ever[w];
            regressed += BitOperations.PopCount(seen & ~current);
            ulong fresh = current & ~seen;
            if (fresh == 0) continue;
            ever[w] = seen | fresh;
            while (fresh != 0)
            {
                stamps[(w << 6) + BitOperations.TrailingZeroCount(fresh)] = index;
                fresh &= fresh - 1;
            }
        }
        return regressed;
    }

    static void Note(long[] milestones, int covered, int denominator, long ms)
    {
        if (denominator <= 0) return;
        for (int i = 0; i < Percents.Length; i++)
        {
            if (milestones[i] < 0 && (long)covered * 100 >= (long)Percents[i] * denominator)
                milestones[i] = ms;
        }
    }

    static double ElapsedUs(long startedTimestamp) =>
        (Stopwatch.GetTimestamp() - startedTimestamp) * 1_000_000.0 / Stopwatch.Frequency;
}
