using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;

namespace VintageHorizons;

/// <summary>
/// Independently published, vanilla-aligned seasonal snow accumulation field (0.5.4-dev.47, Stage C).
///
/// Tracks snow accumulation at vanilla's map-region corners at two heights (<c>SeaLevel</c> and
/// <c>MapSizeY - 1</c>) using <c>WeatherSimulationRegion.UpdateSnowAccumulation</c>'s exact hourly
/// formula, then incrementally updates a 128x128 RGBA8 wrapped ring (one 64-block cell = one L0
/// section = four 32-block vanilla chunk quadrants) for point-sampled lookup in the terrain shader:
/// <list type="bullet">
/// <item><b>R</b>: interpolated low-altitude accumulation at <c>SeaLevel</c>, mapped from <c>[-1, EncodedAccumMax]</c>;</item>
/// <item><b>G</b>: interpolated high-altitude accumulation at <c>MapSizeY - 1</c>, mapped from <c>[-1, EncodedAccumMax]</c>;</item>
/// <item><b>B</b>: bits 0..3 = 4-quadrant local-sighting freshness mask (32x32 chunk resolution),
/// bit 4 (<see cref="ValidFlag"/>) = prediction valid (1 only where real climate exists,
/// <c>snowAccum</c> is enabled, and the enclosing region corners have finished for the current
/// calendar jump generation).</item>
/// </list>
///
/// All work — corner stepping, single-cell freshness updates, corner-completion cell refreshes,
/// and rolling expiry scans — runs strictly inside the caller's millisecond budget.
/// </summary>
public sealed class LodSnowField
{
    public const int CellBlocks = LodClimateField.CellBlocks;
    public const int ValidFlag = 16;
    public const float AccumMin = -1.0f;

    /// <summary>
    /// Vanilla's default maximum accumulation cap (<c>SnowLayerBlocks.Count + 0.6f</c> = 8 + 0.6).
    /// Encoding the full <c>[-1, EncodedAccumMax]</c> span preserves exact altitude interpolation
    /// between <c>SeaLevel</c> and <c>MapSizeY - 1</c> (about 0.038 per byte step).
    /// </summary>
    public const float DefaultSnowCap = 8.6f;

    /// <summary>
    /// Lookback horizon in game days used on startup or calendar jumps. Offline 5-climate
    /// benchmarking showed 45 days at coprime 5-hour steps gives 94.4%-95.6% agreement with
    /// full-year hourly vanilla simulation.
    /// </summary>
    public const int ReplayLookbackDays = 45;

    /// <summary>
    /// Replay step size in game hours (coprime to 24h so sampling never phase-locks to the daily
    /// temperature cycle). Steady-state play advances corners forward in exact 1-hour steps.
    /// </summary>
    public const int ReplayStepHours = 5;

    /// <summary>Cooldown before retrying a corner whose climate sample failed.</summary>
    public const long CornerRetryCooldownMs = 2_000;

    /// <summary>
    /// If a corner fails to advance for more than this many game hours, clear its valid flag so
    /// a broken climate source cannot freeze an outdated snow prediction indefinitely.
    /// </summary>
    public const double MaxStaleCornerHours = 24.0;

    /// <summary>Maximum background expiry/late-climate scan rows per frame (inside budget).</summary>
    public const int ExpiryScanRowsPerStep = 2;

    /// <summary>
    /// Reads real (non-spread) raw climate at a world block coordinate. Returns false when neither
    /// a loaded map region nor <see cref="LodClimateMemory"/> holds real climate there.
    /// </summary>
    public delegate bool RealClimateLookup(int blockX, int blockZ, out byte rawTemperature, out byte rawRainfall);

    /// <summary>
    /// Evaluates vanilla's temperature and rainfall at <paramref name="blockX"/>,
    /// <paramref name="blockY"/>, <paramref name="blockZ"/> on <paramref name="totalDays"/>
    /// (matching <c>EnumGetClimateMode.ForSuppliedDate_TemperatureRainfallOnly</c>).
    /// </summary>
    public delegate bool ClimateSampleAt(int blockX, int blockY, int blockZ,
        byte rawTemperature, byte rawRainfall, double totalDays,
        out float temperature, out float rainfall);

    /// <summary>
    /// Whether chunk quadrant <paramref name="quadrant"/> (0..3) of the 64-block cell
    /// (<paramref name="cellX"/>, <paramref name="cellZ"/>) holds a fresh local sighting at
    /// <paramref name="totalDays"/>.
    /// </summary>
    public delegate bool QuadrantFreshLookup(int cellX, int cellZ, int quadrant, double totalDays);

    sealed class CornerState
    {
        public required int Gx;
        public required int Gz;
        public bool Valid;
        public int Generation;
        public float AccumLow;
        public float AccumHigh;
        public double LastTotalHours;
        public long RetryAfterMs;
        public bool Replaying;
        public int ReplayStepsDone;
        public int ReplayTotalSteps;
        public double ReplayStartHours;
        public float PendingLow;
        public float PendingHigh;
        public byte RawTemp;
        public byte RawRain;
        public int ProbeX;
        public int ProbeZ;
    }

    readonly int capacity;
    readonly int capacityMask;
    readonly int[] texels;
    readonly Dictionary<long, CornerState> corners = new();
    readonly List<CornerState> workOrder = new();
    readonly Queue<long> dirtyCells = new();
    readonly HashSet<long> dirtyCellSet = new();

    int minCellX;
    int minCellZ;
    int width;
    int depth;
    int activeRegionSize = 512;
    int activeGeneration = -1;
    int activeCenterCellX = int.MinValue;
    int activeCenterCellZ = int.MinValue;
    bool activeSnowAccumEnabled = true;
    bool workOrderDirty = true;
    int workCursor;
    int fullPublishCell;
    int expiryScanCell;
    int activeReplayingCount;

    public LodSnowField(int cellCapacity)
    {
        if (cellCapacity <= 0 || (cellCapacity & (cellCapacity - 1)) != 0)
            throw new ArgumentOutOfRangeException(nameof(cellCapacity),
                "Snow field capacity must be a positive power of two.");
        capacity = cellCapacity;
        capacityMask = cellCapacity - 1;
        texels = new int[checked(cellCapacity * cellCapacity)];
        fullPublishCell = texels.Length;
    }

    public int Capacity => capacity;
    public int Width => capacity;
    public int Height => capacity;
    public int[] Texels => texels;
    public int MinCellX => minCellX;
    public int MinCellZ => minCellZ;
    public bool Active => width > 0 && depth > 0;
    public bool Dirty { get; private set; }
    public float EncodedAccumMax { get; private set; } = DefaultSnowCap;
    public int PublishedGeneration { get; private set; } = -1;
    public int ValidCornerCount { get; private set; }
    public int TotalWindowCorners => workOrder.Count;
    public int PendingDirtyCells => dirtyCells.Count;

    /// <summary>
    /// True only while a jump/initial generation has not finished publishing, corners are actively
    /// replaying, or queued cells/strips remain — never permanently true just because unexplored
    /// corners lack real climate.
    /// </summary>
    public bool IsCatchingUp =>
        PublishedGeneration != activeGeneration
        || activeReplayingCount > 0
        || dirtyCells.Count > 0
        || fullPublishCell < texels.Length;
    public long ClimateCalls { get; private set; }
    public long FreshnessLookups { get; private set; }
    public long RealClimateLookups { get; private set; }
    public long Publishes { get; private set; }

    public static int TexelIndex(int cellX, int cellZ, int capacity)
    {
        int mask = capacity - 1;
        return (cellZ & mask) * capacity + (cellX & mask);
    }

    /// <summary>
    /// Vanilla's exact hourly snow accumulation step (<c>WeatherSimulationRegion.UpdateSnowAccumulation</c>),
    /// scaled by <paramref name="stepHours"/> and clamped to <c>[-1, snowCap]</c>.
    /// </summary>
    public static float StepAccumulation(float accum, float temperature, float rainfall,
        float stepHours, float snowCap = DefaultSnowCap)
    {
        float delta = (temperature > 1.5f || (rainfall < 0.05f && temperature > 0f))
            ? (-temperature / 15f) * stepHours
            : (rainfall / 3f) * stepHours;
        return Math.Clamp(accum + delta, AccumMin, Math.Max(1.6f, snowCap));
    }

    public static byte EncodeAccum(float accum, float accumMax = DefaultSnowCap)
    {
        float max = Math.Max(1.6f, accumMax);
        float t = (accum - AccumMin) / (max - AccumMin);
        return (byte)Math.Clamp((int)MathF.Round(t * 255f), 0, 255);
    }

    public static float DecodeAccum(byte encoded, float accumMax = DefaultSnowCap)
    {
        float max = Math.Max(1.6f, accumMax);
        return AccumMin + (encoded / 255f) * (max - AccumMin);
    }

    public void Clear()
    {
        Array.Clear(texels);
        corners.Clear();
        workOrder.Clear();
        dirtyCells.Clear();
        dirtyCellSet.Clear();
        width = depth = 0;
        minCellX = minCellZ = 0;
        activeGeneration = -1;
        activeCenterCellX = int.MinValue;
        activeCenterCellZ = int.MinValue;
        EncodedAccumMax = DefaultSnowCap;
        workOrderDirty = true;
        workCursor = 0;
        fullPublishCell = texels.Length;
        expiryScanCell = 0;
        activeReplayingCount = 0;
        ValidCornerCount = 0;
        PublishedGeneration = -1;
        Dirty = true;
    }

    /// <summary>
    /// Mark one 64-block cell dirty so its 4-quadrant freshness bits refresh incrementally on
    /// the next budgeted step (O(1) per capture instead of rescanning all 16,384 cells).
    /// </summary>
    public void MarkCellDirty(int cellX, int cellZ)
    {
        if (!Active) return;
        if (cellX < minCellX || cellX >= minCellX + width
            || cellZ < minCellZ || cellZ >= minCellZ + depth)
            return;
        EnqueueCell(cellX, cellZ);
    }

    /// <summary>
    /// Immediately strip all 4-quadrant freshness bits in-place (zero dictionary lookups) when
    /// a calendar jump clears local holds, so recently visited chunks flip on the next frame.
    /// </summary>
    public void ClearAllFreshnessBits()
    {
        if (!Active) return;
        for (int i = 0; i < texels.Length; i++)
            texels[i] &= ~0x0F;
        Dirty = true;
    }

    /// <summary>
    /// Advance nearest-player region corners and incrementally publish dirty cells, completed
    /// corner tiles, and rolling expiry scans strictly within <paramref name="budgetMs"/>.
    /// Returns true when any texel changed (or <see cref="Dirty"/> was raised).
    /// </summary>
    public bool Step(
        int camBlockX,
        int camBlockZ,
        double totalDays,
        float hoursPerDay,
        int regionSize,
        int seaLevel,
        int mapSizeY,
        bool snowAccumEnabled,
        float snowCap,
        int jumpGeneration,
        double budgetMs,
        long nowMs,
        RealClimateLookup realClimate,
        ClimateSampleAt sampleClimate,
        QuadrantFreshLookup isQuadrantFresh)
    {
        if (budgetMs <= 0.0) return false;
        if (regionSize <= 0) regionSize = 512;
        if (hoursPerDay <= 0f || !float.IsFinite(hoursPerDay)) hoursPerDay = 24f;
        if (!double.IsFinite(totalDays)) return false;

        float effectiveCap = Math.Max(1.6f, snowCap);
        int centerCellX = LodClimateField.CellOf(camBlockX);
        int centerCellZ = LodClimateField.CellOf(camBlockZ);
        int targetMinX = centerCellX - capacity / 2;
        int targetMinZ = centerCellZ - capacity / 2;

        bool generationChanged = jumpGeneration != activeGeneration;
        bool configChanged = snowAccumEnabled != activeSnowAccumEnabled
            || regionSize != activeRegionSize
            || MathF.Abs(effectiveCap - EncodedAccumMax) > 1e-3f;
        bool windowMoved = !Active
            || Math.Abs(centerCellX - activeCenterCellX) >= 4
            || Math.Abs(centerCellZ - activeCenterCellZ) >= 4;

        bool changed = false;
        long startTicks = Stopwatch.GetTimestamp();
        long budgetTicks = Math.Max(1L, (long)(budgetMs * Stopwatch.Frequency / 1000.0));
        bool HasBudget() => (Stopwatch.GetTimestamp() - startTicks) < budgetTicks;

        if (generationChanged || configChanged || windowMoved)
        {
            bool hadActive = Active;
            int oldMinX = minCellX;
            int oldMinZ = minCellZ;

            if (generationChanged || configChanged)
            {
                activeGeneration = jumpGeneration;
                activeSnowAccumEnabled = snowAccumEnabled;
                activeRegionSize = regionSize;
                EncodedAccumMax = effectiveCap;
                foreach (CornerState c in corners.Values)
                {
                    c.Replaying = false;
                    c.ReplayStepsDone = 0;
                    c.RetryAfterMs = 0;
                }
                // Clear ValidFlag immediately (O(N) bitwise op, zero dictionary lookups) so no
                // stale-generation prediction leaks while corners replay nearest-player-first.
                for (int i = 0; i < texels.Length; i++)
                    texels[i] &= ~ValidFlag;
                dirtyCells.Clear();
                dirtyCellSet.Clear();
                fullPublishCell = 0;
                Dirty = true;
                changed = true;
            }
            if (windowMoved || configChanged)
            {
                minCellX = targetMinX;
                minCellZ = targetMinZ;
                width = depth = capacity;
                activeCenterCellX = centerCellX;
                activeCenterCellZ = centerCellZ;
                if (!hadActive || generationChanged || configChanged)
                {
                    // Clear all slots whenever the window moves alongside a config/generation
                    // change so outgoing freshness bits can never alias into a recycled slot.
                    if (!hadActive || windowMoved) Array.Clear(texels);
                    fullPublishCell = snowAccumEnabled ? 0 : texels.Length;
                }
                else
                {
                    // Pure window shift: wrapped slots for overlapping cells already hold the
                    // exact R, G, and B bytes for those cells! Zero BOTH prediction validity AND
                    // freshness bits ONLY in the newly exposed strips, and enqueue them only when
                    // snow accumulation is enabled so disabled mode never queues undrained work.
                    for (int rz = 0; rz < depth; rz++)
                    {
                        int cz = minCellZ + rz;
                        bool zNew = cz < oldMinZ || cz >= oldMinZ + capacity;
                        int rowAt = (cz & capacityMask) * capacity;
                        for (int rx = 0; rx < width; rx++)
                        {
                            int cx = minCellX + rx;
                            if (!zNew && cx >= oldMinX && cx < oldMinX + capacity) continue;
                            texels[rowAt + (cx & capacityMask)] = 0;
                            if (snowAccumEnabled) EnqueueCell(cx, cz);
                        }
                    }
                    Dirty = true;
                    changed = true;
                }
            }
            RebuildWorkOrder(camBlockX, camBlockZ, regionSize);
            ValidCornerCount = CountValidWindowCorners();
        }
        else if (workOrderDirty)
        {
            RebuildWorkOrder(camBlockX, camBlockZ, regionSize);
        }

        if (!snowAccumEnabled)
        {
            dirtyCells.Clear();
            dirtyCellSet.Clear();
            PublishedGeneration = activeGeneration;
            activeReplayingCount = 0;
            fullPublishCell = texels.Length;
            return changed;
        }

        // 1. Drain any pending single-cell freshness, window-strip, or corner-tile updates first.
        if (DrainDirtyCells(regionSize, totalDays, realClimate, isQuadrantFresh, startTicks, budgetTicks))
            changed = true;

        // 2. Step nearest-player region corners within the remaining budget.
        double nowHours = totalDays * hoursPerDay;
        int highY = Math.Max(seaLevel + 1, mapSizeY - 1);
        int total = workOrder.Count;
        int scanned = 0;

        while (scanned < total && HasBudget())
        {
            if (workCursor >= total) workCursor = 0;
            CornerState corner = workOrder[workCursor];

            if (nowMs < corner.RetryAfterMs)
            {
                workCursor++;
                scanned++;
                continue;
            }

            // Small backward drift (< 1 day, e.g. same-day /time set rewind): keep LastTotalHours
            // ahead like vanilla's LastUpdateTotalHours and wait for the clock to catch up so the
            // same hours of weather are never simulated twice (and no 45-day replay triggers).
            if (corner.Valid && corner.Generation == activeGeneration
                && nowHours < corner.LastTotalHours
                && corner.LastTotalHours - nowHours <= 24.0)
            {
                workCursor++;
                scanned++;
                continue;
            }

            // Skip corners already up to date for this generation and hour.
            if (corner.Valid && corner.Generation == activeGeneration
                && nowHours - corner.LastTotalHours < 1.0 && nowHours >= corner.LastTotalHours)
            {
                workCursor++;
                scanned++;
                continue;
            }

            if (corner.Valid && corner.Generation == activeGeneration
                && nowHours >= corner.LastTotalHours
                && nowHours - corner.LastTotalHours <= 48.0)
            {
                if (!TryResolveCornerClimate(corner, regionSize, realClimate))
                {
                    corner.RetryAfterMs = nowMs + CornerRetryCooldownMs;
                    if (nowHours - corner.LastTotalHours > MaxStaleCornerHours)
                    {
                        corner.Valid = false;
                        EnqueueCornerCells(corner.Gx, corner.Gz, regionSize);
                    }
                    workCursor++;
                    scanned++;
                    continue;
                }

                bool advanced = false;
                bool failed = false;
                while (nowHours - corner.LastTotalHours >= 1.0 && HasBudget())
                {
                    double sampleDay = (corner.LastTotalHours + 0.5) / hoursPerDay;
                    if (!StepCornerOnce(corner, seaLevel, highY, sampleDay, 1f, effectiveCap, sampleClimate))
                    {
                        failed = true;
                        break;
                    }
                    corner.LastTotalHours += 1.0;
                    advanced = true;
                }

                if (advanced)
                    EnqueueCornerCells(corner.Gx, corner.Gz, regionSize);

                if (failed)
                {
                    corner.RetryAfterMs = nowMs + CornerRetryCooldownMs;
                    if (nowHours - corner.LastTotalHours > MaxStaleCornerHours)
                    {
                        corner.Valid = false;
                        EnqueueCornerCells(corner.Gx, corner.Gz, regionSize);
                    }
                    workCursor++;
                    scanned++;
                    continue;
                }

                if (nowHours - corner.LastTotalHours < 1.0)
                {
                    workCursor++;
                    scanned++;
                }
                continue;
            }

            // Full lookback replay (initial startup, newly entered corner, or calendar jump).
            if (!corner.Replaying)
            {
                if (!TryResolveCornerClimate(corner, regionSize, realClimate))
                {
                    corner.RetryAfterMs = nowMs + CornerRetryCooldownMs;
                    workCursor++;
                    scanned++;
                    continue;
                }

                double lookbackHours = ReplayLookbackDays * (double)hoursPerDay;
                corner.ReplayTotalSteps = Math.Max(1, (int)Math.Ceiling(lookbackHours / ReplayStepHours));
                corner.ReplayStartHours = nowHours - corner.ReplayTotalSteps * (double)ReplayStepHours;
                corner.ReplayStepsDone = 0;
                corner.PendingLow = 0f;
                corner.PendingHigh = 0f;
                corner.Replaying = true;
            }

            bool replayFailed = false;
            while (corner.ReplayStepsDone < corner.ReplayTotalSteps && HasBudget())
            {
                double h = corner.ReplayStartHours
                    + (corner.ReplayStepsDone + 0.5) * ReplayStepHours;
                double sampleDay = h / hoursPerDay;
                if (!StepCornerReplay(corner, seaLevel, highY, sampleDay, ReplayStepHours, effectiveCap, sampleClimate))
                {
                    replayFailed = true;
                    break;
                }
                corner.ReplayStepsDone++;
            }

            if (replayFailed)
            {
                corner.Replaying = false;
                corner.RetryAfterMs = nowMs + CornerRetryCooldownMs;
                workCursor++;
                scanned++;
                continue;
            }

            if (corner.ReplayStepsDone >= corner.ReplayTotalSteps)
            {
                corner.AccumLow = corner.PendingLow;
                corner.AccumHigh = corner.PendingHigh;
                corner.LastTotalHours = nowHours;
                corner.Generation = activeGeneration;
                corner.Valid = true;
                corner.Replaying = false;
                corner.RetryAfterMs = 0;
                EnqueueCornerCells(corner.Gx, corner.Gz, regionSize);
                workCursor++;
                scanned++;
            }
        }

        // 3. Drain cells queued by corners that just completed/advanced (strictly within budget).
        if (DrainDirtyCells(regionSize, totalDays, realClimate, isQuadrantFresh, startTicks, budgetTicks))
            changed = true;

        // 4. Stream any remaining full-window cells after init/jump/config change at cell granularity.
        int totalCells = texels.Length;
        while (fullPublishCell < totalCells && HasBudget())
        {
            int end = Math.Min(totalCells, fullPublishCell + 16);
            for (int idx = fullPublishCell; idx < end; idx++)
            {
                int cx = minCellX + (idx & capacityMask);
                int cz = minCellZ + (idx / capacity);
                if (UpdateCell(cx, cz, regionSize, totalDays, realClimate, isQuadrantFresh))
                    changed = true;
            }
            fullPublishCell = end;
        }

        // 5. Cheap rolling background scan (at most ExpiryScanRowsPerStep * capacity cells/frame,
        //    checked every 16 cells against the stopwatch): skips cells that are already valid and
        //    have no fresh bits set, so steady-state lookup cost stays near zero.
        if (fullPublishCell >= totalCells && dirtyCells.Count == 0)
        {
            int maxScanCells = ExpiryScanRowsPerStep * capacity;
            int scannedCells = 0;
            while (scannedCells < maxScanCells && HasBudget())
            {
                int batch = Math.Min(16, maxScanCells - scannedCells);
                for (int b = 0; b < batch; b++)
                {
                    if (expiryScanCell >= totalCells) expiryScanCell = 0;
                    int cx = minCellX + (expiryScanCell & capacityMask);
                    int cz = minCellZ + (expiryScanCell / capacity);
                    expiryScanCell++;
                    int slot = (cz & capacityMask) * capacity + (cx & capacityMask);
                    int cur = texels[slot];
                    // Only re-query cells with active fresh holds (to detect expiry) or missing
                    // ValidFlag (to pick up newly arrived real climate). For invalid cells with no
                    // active fresh bits, skip freshness lookups unless real climate now exists.
                    if ((cur & 0x0F) == 0 && (cur & ValidFlag) != 0) continue;
                    if (UpdateCell(cx, cz, regionSize, totalDays, realClimate, isQuadrantFresh,
                            skipFreshnessIfInvalid: (cur & 0x0F) == 0))
                        changed = true;
                }
                scannedCells += batch;
            }
        }

        int replaying = 0;
        int validCorners = 0;
        foreach (CornerState c in workOrder)
        {
            if (c.Valid && c.Generation == activeGeneration) validCorners++;
            else if (c.Replaying) replaying++;
        }
        ValidCornerCount = validCorners;
        activeReplayingCount = replaying;
        if (ValidCornerCount > 0 || fullPublishCell >= totalCells)
            PublishedGeneration = activeGeneration;
        if (changed)
        {
            Publishes++;
            Dirty = true;
        }
        return changed;
    }

    /// <summary>Decode one published texel for diagnostics and unit checks.</summary>
    public bool TryReadCell(int cellX, int cellZ,
        out float accumLow, out float accumHigh, out int quadFreshMask, out bool predictionValid)
    {
        accumLow = accumHigh = 0f;
        quadFreshMask = 0;
        predictionValid = false;
        if (!Active) return false;
        if (cellX < minCellX || cellX >= minCellX + capacity
            || cellZ < minCellZ || cellZ >= minCellZ + capacity)
            return false;

        int v = texels[TexelIndex(cellX, cellZ, capacity)];
        accumLow = DecodeAccum((byte)((v >> 16) & 0xFF), EncodedAccumMax);
        accumHigh = DecodeAccum((byte)((v >> 8) & 0xFF), EncodedAccumMax);
        int b = v & 0xFF;
        quadFreshMask = b & 15;
        predictionValid = (b & ValidFlag) != 0;
        return true;
    }

    public void MarkUploaded()
    {
        Dirty = false;
    }

    void EnqueueCell(int cellX, int cellZ)
    {
        long key = CornerKey(cellX, cellZ);
        if (dirtyCellSet.Add(key))
            dirtyCells.Enqueue(key);
    }

    void EnqueueCornerCells(int gx, int gz, int regionSize)
    {
        if (!Active) return;
        // A region corner (gx, gz) contributes to the 4 surrounding region squares:
        // block X in [(gx - 1) * regionSize, (gx + 1) * regionSize), same for Z.
        int blockMinX = (gx - 1) * regionSize;
        int blockMaxX = (gx + 1) * regionSize - 1;
        int blockMinZ = (gz - 1) * regionSize;
        int blockMaxZ = (gz + 1) * regionSize - 1;

        int cx0 = Math.Max(minCellX, FloorDiv(blockMinX, CellBlocks));
        int cx1 = Math.Min(minCellX + width - 1, FloorDiv(blockMaxX, CellBlocks));
        int cz0 = Math.Max(minCellZ, FloorDiv(blockMinZ, CellBlocks));
        int cz1 = Math.Min(minCellZ + depth - 1, FloorDiv(blockMaxZ, CellBlocks));

        for (int cz = cz0; cz <= cz1; cz++)
            for (int cx = cx0; cx <= cx1; cx++)
                EnqueueCell(cx, cz);
    }

    bool DrainDirtyCells(int regionSize, double totalDays, RealClimateLookup realClimate,
        QuadrantFreshLookup isQuadrantFresh, long startTicks, long budgetTicks)
    {
        bool anyChanged = false;
        while (dirtyCells.Count > 0 && (Stopwatch.GetTimestamp() - startTicks) < budgetTicks)
        {
            long key = dirtyCells.Dequeue();
            dirtyCellSet.Remove(key);
            int cellX = (int)(key >> 32);
            int cellZ = (int)key;
            if (cellX < minCellX || cellX >= minCellX + width
                || cellZ < minCellZ || cellZ >= minCellZ + depth)
                continue;
            if (UpdateCell(cellX, cellZ, regionSize, totalDays, realClimate, isQuadrantFresh))
                anyChanged = true;
        }
        return anyChanged;
    }

    bool UpdateCell(int cellX, int cellZ, int regionSize, double totalDays,
        RealClimateLookup realClimate, QuadrantFreshLookup isQuadrantFresh,
        bool skipFreshnessIfInvalid = false)
    {
        int blockX = cellX * CellBlocks + CellBlocks / 2;
        int blockZ = cellZ * CellBlocks + CellBlocks / 2;
        int gx = FloorDiv(blockX, regionSize);
        int gz = FloorDiv(blockZ, regionSize);
        float tx = Math.Clamp((blockX - gx * regionSize) / (float)regionSize, 0f, 1f);
        float tz = Math.Clamp((blockZ - gz * regionSize) / (float)regionSize, 0f, 1f);

        byte rByte = 0, gByte = 0;
        bool valid = false;
        RealClimateLookups++;
        if (activeSnowAccumEnabled
            && realClimate(blockX, blockZ, out _, out _)
            && TryGetValidCorner(gx, gz, out CornerState? c00)
            && TryGetValidCorner(gx + 1, gz, out CornerState? c10)
            && TryGetValidCorner(gx, gz + 1, out CornerState? c01)
            && TryGetValidCorner(gx + 1, gz + 1, out CornerState? c11))
        {
            float low = Lerp(Lerp(c00.AccumLow, c10.AccumLow, tx),
                             Lerp(c01.AccumLow, c11.AccumLow, tx), tz);
            float high = Lerp(Lerp(c00.AccumHigh, c10.AccumHigh, tx),
                              Lerp(c01.AccumHigh, c11.AccumHigh, tx), tz);
            rByte = EncodeAccum(low, EncodedAccumMax);
            gByte = EncodeAccum(high, EncodedAccumMax);
            valid = true;
        }

        int quadMask = 0;
        if (valid || !skipFreshnessIfInvalid)
        {
            for (int q = 0; q < 4; q++)
            {
                FreshnessLookups++;
                if (isQuadrantFresh(cellX, cellZ, q, totalDays)) quadMask |= 1 << q;
            }
        }

        int bByte = quadMask | (valid ? ValidFlag : 0);
        int slot = (cellZ & capacityMask) * capacity + (cellX & capacityMask);
        int encoded = unchecked((int)0xFF000000) | (rByte << 16) | (gByte << 8) | bByte;
        if (texels[slot] == encoded) return false;
        texels[slot] = encoded;
        return true;
    }

    void RebuildWorkOrder(int camBlockX, int camBlockZ, int regionSize)
    {
        workOrder.Clear();
        int minBlockX = minCellX * CellBlocks;
        int minBlockZ = minCellZ * CellBlocks;
        int maxBlockX = (minCellX + capacity) * CellBlocks;
        int maxBlockZ = (minCellZ + capacity) * CellBlocks;

        int minGx = FloorDiv(minBlockX, regionSize);
        int maxGx = FloorDiv(maxBlockX - 1, regionSize) + 1;
        int minGz = FloorDiv(minBlockZ, regionSize);
        int maxGz = FloorDiv(maxBlockZ - 1, regionSize) + 1;

        var activeKeys = new HashSet<long>();
        for (int gz = minGz; gz <= maxGz; gz++)
        {
            for (int gx = minGx; gx <= maxGx; gx++)
            {
                long key = CornerKey(gx, gz);
                activeKeys.Add(key);
                if (!corners.TryGetValue(key, out CornerState? state))
                {
                    state = new CornerState { Gx = gx, Gz = gz, Generation = -1 };
                    corners.Add(key, state);
                }
                workOrder.Add(state);
            }
        }

        if (corners.Count > activeKeys.Count * 2)
        {
            var stale = new List<long>();
            foreach (long key in corners.Keys)
                if (!activeKeys.Contains(key)) stale.Add(key);
            foreach (long key in stale) corners.Remove(key);
        }

        workOrder.Sort((a, b) =>
        {
            long dax = (long)a.Gx * regionSize - camBlockX;
            long daz = (long)a.Gz * regionSize - camBlockZ;
            long dbx = (long)b.Gx * regionSize - camBlockX;
            long dbz = (long)b.Gz * regionSize - camBlockZ;
            long da = dax * dax + daz * daz;
            long db = dbx * dbx + dbz * dbz;
            int c = da.CompareTo(db);
            if (c != 0) return c;
            c = a.Gx.CompareTo(b.Gx);
            return c != 0 ? c : a.Gz.CompareTo(b.Gz);
        });

        workCursor = 0;
        workOrderDirty = false;
    }

    bool TryResolveCornerClimate(CornerState corner, int regionSize, RealClimateLookup realClimate)
    {
        int x = corner.Gx * regionSize;
        int z = corner.Gz * regionSize;
        RealClimateLookups++;
        if (realClimate(x, z, out byte rt, out byte rr))
        {
            corner.ProbeX = x; corner.ProbeZ = z; corner.RawTemp = rt; corner.RawRain = rr; return true;
        }
        int ix = Math.Max(0, x - 1);
        int iz = Math.Max(0, z - 1);
        RealClimateLookups++;
        if (realClimate(ix, z, out rt, out rr))
        {
            corner.ProbeX = ix; corner.ProbeZ = z; corner.RawTemp = rt; corner.RawRain = rr; return true;
        }
        RealClimateLookups++;
        if (realClimate(x, iz, out rt, out rr))
        {
            corner.ProbeX = x; corner.ProbeZ = iz; corner.RawTemp = rt; corner.RawRain = rr; return true;
        }
        RealClimateLookups++;
        if (realClimate(ix, iz, out rt, out rr))
        {
            corner.ProbeX = ix; corner.ProbeZ = iz; corner.RawTemp = rt; corner.RawRain = rr; return true;
        }
        return false;
    }

    bool StepCornerOnce(CornerState c, int seaLevel, int highY, double sampleDay,
        float stepHours, float snowCap, ClimateSampleAt sample)
    {
        if (!sample(c.ProbeX, seaLevel, c.ProbeZ, c.RawTemp, c.RawRain, sampleDay, out float tLow, out float rLow))
            return false;
        if (!sample(c.ProbeX, highY, c.ProbeZ, c.RawTemp, c.RawRain, sampleDay, out float tHigh, out float rHigh))
            return false;
        ClimateCalls += 2;
        c.AccumLow = StepAccumulation(c.AccumLow, tLow, rLow, stepHours, snowCap);
        c.AccumHigh = StepAccumulation(c.AccumHigh, tHigh, rHigh, stepHours, snowCap);
        return true;
    }

    bool StepCornerReplay(CornerState c, int seaLevel, int highY, double sampleDay,
        float stepHours, float snowCap, ClimateSampleAt sample)
    {
        if (!sample(c.ProbeX, seaLevel, c.ProbeZ, c.RawTemp, c.RawRain, sampleDay, out float tLow, out float rLow))
            return false;
        if (!sample(c.ProbeX, highY, c.ProbeZ, c.RawTemp, c.RawRain, sampleDay, out float tHigh, out float rHigh))
            return false;
        ClimateCalls += 2;
        c.PendingLow = StepAccumulation(c.PendingLow, tLow, rLow, stepHours, snowCap);
        c.PendingHigh = StepAccumulation(c.PendingHigh, tHigh, rHigh, stepHours, snowCap);
        return true;
    }

    int CountValidWindowCorners()
    {
        int valid = 0;
        foreach (CornerState c in workOrder)
            if (c.Valid && c.Generation == activeGeneration) valid++;
        return valid;
    }

    bool TryGetValidCorner(int gx, int gz, [NotNullWhen(true)] out CornerState? corner)
    {
        if (corners.TryGetValue(CornerKey(gx, gz), out corner)
            && corner.Valid && corner.Generation == activeGeneration)
            return true;
        corner = null;
        return false;
    }

    static long CornerKey(int gx, int gz) => ((long)gx << 32) | (uint)gz;

    static int FloorDiv(int value, int divisor)
    {
        int q = value / divisor;
        int r = value % divisor;
        return r < 0 ? q - 1 : q;
    }

    static float Lerp(float a, float b, float t) => a + (b - a) * t;
}
