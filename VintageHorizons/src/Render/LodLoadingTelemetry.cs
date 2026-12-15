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
/// Measures how a join's cached terrain fills in, on one consistent unit: 32-block cells.
/// Pure logic with no game client, so every rule here is checked offline.
///
/// A section (level, sx, sz) spans (64 &lt;&lt; level) / 32 = (2 &lt;&lt; level) cells along each
/// axis. Overlapping parent and child sections are counted once, because coverage is a set of
/// cells, not a sum of sections. Cells are clipped to a circle of the planning range around the
/// camera position frozen at the first usable camera.
///
/// Two denominators, because "percent loaded" has no single honest answer:
///  1. The frozen starting footprint, built once from the local data set: every cell some cached
///     section covers (any), and every cell the exact wanted level covers (target).
///  2. The final settled footprint, which is only known once loading settles: the cells selected
///     at the end. Its milestones are computed retroactively from each cell's first-covered
///     sample, kept as two bytes per cell rather than a snapshot per sample, so memory is bounded
///     by the range and never by the length of the join.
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
    public const int MaxRangeBlocks = 16384;
    public const int DefaultRangeBlocks = 8192;

    static readonly int[] Percents = { 50, 90, 95, 100 };

    /// <summary>Longest a join is watched, in ms from <see cref="Begin"/>.</summary>
    public long MaxWindowMs { get; set; } = DefaultMaxWindowMs;

    // ---- Clocks (ms from join start; -1 until seen) ----
    bool started;
    long joinStartTick;
    public bool Started => started;
    public long CacheOpenMs { get; private set; } = -1;
    public long FirstCameraMs { get; private set; } = -1;
    public long FirstControllableMs { get; private set; } = -1;
    public long FirstDrawMs { get; private set; } = -1;

    // ---- Frozen starting footprint ----
    bool frozen;
    double originX, originZ;
    int range, minCx, minCz, across;
    ulong[] frozenAny = Array.Empty<ulong>();
    ulong[] frozenTarget = Array.Empty<ulong>();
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
    public int LastSelectedKeys { get; private set; }
    int selectedKeys;

    // ---- Milestones (ms from join; -1 unset) ----
    public long FirstCoveredMs { get; private set; } = -1;
    readonly long[] anyMs = { -1, -1, -1, -1 };
    readonly long[] targetMs = { -1, -1, -1, -1 };
    public long StableSinceMs => stableSinceMs;
    public long SettledAtMs { get; private set; } = -1;
    public bool Settled { get; private set; }
    public bool Finished { get; private set; }

    // ---- Settled footprint (retroactive) ----
    public int SettledCells { get; private set; }
    public int SettledGroundCells { get; private set; }
    public int SettledWaterOnlyCells { get; private set; }
    public int SettledTargetCells { get; private set; }
    readonly long[] settledAnyMs = { -1, -1, -1, -1 };
    readonly long[] settledTargetMs = { -1, -1, -1, -1 };

    string? report;
    bool reportTaken;

    public long[] FrozenAnyMilestones => (long[])anyMs.Clone();
    public long[] FrozenTargetMilestones => (long[])targetMs.Clone();
    public long[] SettledAnyMilestones => (long[])settledAnyMs.Clone();
    public long[] SettledTargetMilestones => (long[])settledTargetMs.Clone();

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
        report = null;
        CacheOpenMs = FirstCameraMs = FirstControllableMs = FirstDrawMs = FirstCoveredMs = -1;
        stableSinceMs = SettledAtMs = -1;
        for (int i = 0; i < Percents.Length; i++)
            anyMs[i] = targetMs[i] = settledAnyMs[i] = settledTargetMs[i] = -1;
        Array.Clear(FrozenSectorCells);
        FrozenAnyCells = FrozenTargetCells = 0;
        FrozenL0OutsideVanillaCells = FrozenL0UnderVanillaCells = -1;
        FreezeUs = WorstSampleUs = 0;
        SettledCells = SettledGroundCells = SettledWaterOnlyCells = SettledTargetCells = 0;
        LastCoveredCells = LastGroundCells = LastTargetCells = LastVanillaOwnedCells = LastSelectedKeys = selectedKeys = 0;
        RegressionSamples = MaxRegressedCells = 0;
        HistoryTruncated = false;
        ReleaseScratchBuffers();
    }

    void ReleaseScratchBuffers()
    {
        sampleMs.Clear();
        // Fresh arrays on the next freeze: releasing on Complete/Reset ensures steady play retains 0 bytes.
        frozenAny = frozenTarget = covered = ground = target = vanillaOwned = everCovered = everTarget = Array.Empty<ulong>();
        firstCovered = firstTarget = Array.Empty<ushort>();
    }

    long Ms(long nowTick) => Math.Max(0, nowTick - joinStartTick);

    public void NoteCacheOpened(long nowTick)
    {
        if (started && CacheOpenMs < 0) CacheOpenMs = Ms(nowTick);
    }

    /// <summary>
    /// Once per render frame with a valid camera. The first call is the first camera; the first
    /// call while the game is running (not paused) is the moment control returns.
    /// </summary>
    public void NoteFrame(long nowTick, bool paused)
    {
        if (!started || (FirstCameraMs >= 0 && FirstControllableMs >= 0)) return;
        long ms = Ms(nowTick);
        if (FirstCameraMs < 0) FirstCameraMs = ms;
        if (!paused && FirstControllableMs < 0) FirstControllableMs = ms;
    }

    public void NoteFirstDraw(long nowTick)
    {
        if (started && FirstDrawMs < 0) FirstDrawMs = Ms(nowTick);
    }

    // ------------------------------------------------------------ frozen start

    /// <summary>
    /// Builds the starting footprint once, from the sections the local data set knows at the first
    /// usable camera. A section is eligible when it is within range and no finer than the level
    /// its nearest edge wants; it covers "any" cells, and "target" cells when it is exactly the
    /// wanted level. <paramref name="vanillaRadiusBlocks"/> (optional) splits the level-0 cells
    /// into those beyond the vanilla view distance and those the vanilla world also covers.
    /// </summary>
    public void Freeze(long nowTick, double cameraX, double cameraZ, int rangeBlocks,
        IEnumerable<long> available, int vanillaRadiusBlocks = 0)
    {
        if (!started || frozen) return;
        long t0 = Stopwatch.GetTimestamp();
        frozen = true;
        originX = cameraX;
        originZ = cameraZ;
        range = Math.Clamp(rangeBlocks <= 0 ? DefaultRangeBlocks : rangeBlocks, CellBlocks, MaxRangeBlocks);
        minCx = FloorCell(cameraX - range);
        minCz = FloorCell(cameraZ - range);
        across = Math.Max(FloorCell(cameraX + range) - minCx, FloorCell(cameraZ + range) - minCz) + 1;
        int words = (across * across + 63) >> 6;
        frozenAny = new ulong[words];
        frozenTarget = new ulong[words];
        covered = new ulong[words];
        ground = new ulong[words];
        target = new ulong[words];
        vanillaOwned = new ulong[words];
        everCovered = new ulong[words];
        everTarget = new ulong[words];
        firstCovered = new ushort[words * 64];
        firstTarget = new ushort[words * 64];

        ulong[]? level0 = vanillaRadiusBlocks > 0 ? new ulong[words] : null;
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
                int index = (w << 6) + BitOperations.TrailingZeroCount(bits);
                bits &= bits - 1;
                CellCenterOffset(index, out double dx, out double dz);
                FrozenSectorCells[Sector(dx, dz)]++;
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
                    int index = (w << 6) + BitOperations.TrailingZeroCount(bits);
                    bits &= bits - 1;
                    CellCenterOffset(index, out double dx, out double dz);
                    if (dx * dx + dz * dz > vanillaSq) outside++;
                    else under++;
                }
            }
            FrozenL0OutsideVanillaCells = outside;
            FrozenL0UnderVanillaCells = under;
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
    /// </summary>
    public void AddSelected(long key, bool atTarget, bool waterOnly,
        int quarterMask = LodStandInPolicy.AllQuarters,
        System.Func<int, int, bool>? isVanillaOwned = null)
    {
        if (!sampling) return;
        selectedKeys++;
        MarkKey(key, covered, waterOnly ? null : ground, atTarget ? target : null,
            quarterMask, isVanillaOwned, vanillaOwned);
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
        System.Func<int, int, bool>? isVanillaOwned = null)
    {
        bool opaque = hasOpaque(key);
        bool water = hasWater(key);
        bool hasMesh = opaque || water;
        int level = LodWorld.KeyLevel(key);
        int wanted = LodWorld.WantedLevelForSq(LodWorld.NearestDistanceSqTo(key, cameraX, cameraZ));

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
                    LodStandInPolicy.AllQuarters, isVanillaOwned);
                return true;
            }

            int quarters = LodStandInPolicy.StandInQuarters(uncovered,
                standInFix && (clusterDrawing || !opaque));
            if (quarters != 0) CollectChildren(key, skipQuarters: quarters);
            telemetry.AddSelected(key, atTarget: false, waterOnly: !opaque,
                quarters != 0 ? quarters : LodStandInPolicy.AllQuarters, isVanillaOwned);
            return true;
        }

        if (level > 0 && !hasMesh) return CollectChildren(key, skipQuarters: 0);

        if (hasMesh)
        {
            telemetry.AddSelected(key, atTarget: level <= wanted, waterOnly: !opaque,
                LodStandInPolicy.AllQuarters, isVanillaOwned);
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
                            hasOpaque, hasWater, hasData, uncoveredChildren, telemetry, isVanillaOwned);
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
        Note(anyMs, PopAnd(covered, frozenAny), FrozenAnyCells, ms);
        Note(targetMs, PopAnd(target, frozenTarget), FrozenTargetCells, ms);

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
            ReleaseScratchBuffers();
            return;
        }
        Complete(reason, Ms(nowTick), settled: false, startedTimestamp: 0);
    }

    /// <summary>The finished report, once; null until the join settled, timed out or was left.</summary>
    public bool TryTakeReport(out string line)
    {
        if (report != null && !reportTaken)
        {
            reportTaken = true;
            line = report;
            return true;
        }
        line = "";
        return false;
    }

    public string? Report => report;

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
        // Capture WorstSampleUs after the retroactive histogram pass so the formatted report's
        // worstSampleUs reflects finalization cost too, then release scratch buffers.
        if (startedTimestamp > 0)
            WorstSampleUs = Math.Max(WorstSampleUs, (long)ElapsedUs(startedTimestamp));
        report = BuildReport(reason, hasSettled: true);
        ReleaseScratchBuffers();
    }

    void Retroactive(ulong[] finalSet, ushort[] stamps, int total, long[] result)
    {
        if (total <= 0 || sampleMs.Count == 0) return;
        var histogram = new int[sampleMs.Count + 1];
        for (int w = 0; w < finalSet.Length; w++)
        {
            ulong bits = finalSet[w];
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

    string BuildReport(string reason, bool hasSettled)
    {
        long control = FirstControllableMs;
        string T(long ms)
        {
            if (ms < 0) return "-";
            string total = (ms / 1000.0).ToString("0.0", CultureInfo.InvariantCulture);
            if (control < 0) return total + "s";
            string after = ((ms - control) / 1000.0).ToString("+0.0;-0.0", CultureInfo.InvariantCulture);
            return total + "s(" + after + ")";
        }
        string Quad(long[] values) => string.Join("/", values.Select(T));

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
