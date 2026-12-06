namespace VintageHorizons;

/// <summary>
/// Immutable child-section input for mip construction. The large run arrays are safe to
/// share because section writes replace them wholesale; the mutable capture mask and
/// palette are copied while the owning thread creates the job.
/// </summary>
public sealed class MipJob
{
    public long Epoch;
    public long ChildKey;
    public long ChildRevision;
    public int Qx, Qz;
    public required ulong[] Runs;
    public required int[] ColumnStart;
    public required bool[] Captured;
    public required ulong[] SnowStateObservedBits;
    public required ulong[] SnowCoveredBits;
    public required LodPaletteEntry[] Palette;
    public ushort[]? BlockLight;

    /// <summary>
    /// The child palette entry each entry votes as in the coarse vote (<see cref="LodMip.VoteAs"/>),
    /// or -1 for itself; resolved where the job was made; null with none.
    /// </summary>
    public int[]? VoteAs;
}

/// <summary>
/// Worker-built parent-quadrant columns. Runs still use child palette ids; remapping and
/// publication into the live parent stay on the owning thread.
/// </summary>
public sealed class MipResult
{
    public long Epoch;
    public long ChildKey;
    public long ChildRevision;
    public required ulong[]?[] RunsByParentColumn;
    public required ulong[] SnowStateObservedBits;
    public required ulong[] SnowCoveredBits;
    public required LodPaletteEntry[] ChildPalette;

    /// <summary>The quadrant's light by parent column, null with none.</summary>
    public ushort[]? BlockLight;
    public bool Failed;
}

/// <summary>
/// Child→parent section downsampling: every 2×2 child columns merge into one parent
/// column via a y-boundary slice sweep (DH's approach). A slice is solid when at
/// least two of the four child columns cover it; the slice takes the most common
/// covering block. Adjacent same-block slices re-merge into runs.
/// </summary>
public static class LodMip
{
    [ThreadStatic] static List<int>? boundaries;
    [ThreadStatic] static List<ulong>? outRuns;

    /// <summary>
    /// Compatibility helper for checks and isolated callers. Runtime propagation uses
    /// <see cref="BuildResult"/> on the mip worker and only applies its result here.
    ///
    /// Answers whether the parent's CONTENT changed, not whether an edge moved. It used to test
    /// the edge mask against EdgeNone, which is the same conflation G138 records: a mip that
    /// rewrites only the parent's interior would have reported "nothing happened".
    /// </summary>
    public static bool DownsampleIntoParent(LodSection child, LodSection parent, int qx, int qz,
        IReadOnlyDictionary<string, int>? wetLiquids = null)
    {
        MipJob job = CreateJob(epoch: 0, childKey: 0, childRevision: 0, child, qx, qz, wetLiquids);
        ApplyToParent(BuildResult(job), parent, out bool contentChanged);
        return contentChanged;
    }

    public static MipJob CreateJob(long epoch, long childKey, long childRevision,
        LodSection child, int qx, int qz, IReadOnlyDictionary<string, int>? wetLiquids = null)
    {
        return new MipJob
        {
            Epoch = epoch,
            ChildKey = childKey,
            ChildRevision = childRevision,
            Qx = qx,
            Qz = qz,
            Runs = child.Runs,
            ColumnStart = child.ColumnStart,
            Captured = (bool[])child.Captured.Clone(),
            SnowStateObservedBits = (ulong[])child.SnowStateObservedBits.Clone(),
            SnowCoveredBits = (ulong[])child.SnowCoveredBits.Clone(),
            Palette = child.Palette.ToArray(),
            BlockLight = child.BlockLight,
            VoteAs = VoteAs(child.Palette, wetLiquids),
        };
    }

    /// <summary>What <see cref="VoteAs"/> gives an entry the vote passes over as air.</summary>
    public const int Abstains = -2;

    /// <summary>
    /// Which entry each child palette entry votes as when four columns merge into one, -1 for
    /// itself; null when every entry votes as itself. A wet slab votes as its water
    /// (<see cref="LodWetSlab.WetToWater"/>). A fruit tree's wood votes as the first entry of its
    /// block with the same look (LodFruitTrees.LookKey): since 0.5.4-dev.37 its variant carries the
    /// axis the game draws it along, which only level 0 uses, and one tree's wood split by axis
    /// could lose a cell it holds three columns of to the one stone beside it (Sol, review of
    /// dev.37). The parent takes the variant without the axis (ApplyToParent).
    /// </summary>
    public static int[]? VoteAs(IReadOnlyList<LodPaletteEntry> palette, IReadOnlyDictionary<string, int>? wetLiquids)
    {
        int[]? map = LodWetSlab.WetToWater(palette, wetLiquids);

        // A bare crown's twigs (LodFruitTwigs) are drawn at level 0 only and are air to the vote:
        // no slice boundary and no voice (Sol).
        for (int i = 0; i < palette.Count; i++)
        {
            if (!LodFruitTwigs.IsTwigs(palette[i].Variant)) continue;
            if (map == null)
            {
                map = new int[palette.Count];
                Array.Fill(map, -1);
            }
            map[i] = Abstains;
        }

        // One tree's wood is one look however it is split: by axis, and against wood captured before
        // axes, which carries the look alone. Each look votes as one entry, chosen the same whatever
        // order the palette was filled in: its axis-free entry where it has one, else its first
        // (Sol, review of dev.37).
        Dictionary<(int, string), int>? looks = null;
        for (int i = 0; i < palette.Count; i++)
        {
            if (LodFruitTrees.AxisOf(palette[i].Variant) == '\0') continue;
            var key = (palette[i].BlockId, LodFruitTrees.LookKey(palette[i].Variant!));
            looks ??= new Dictionary<(int, string), int>();
            if (!looks.ContainsKey(key)) looks[key] = i;
        }
        if (looks == null) return map;
        for (int i = 0; i < palette.Count; i++)
        {
            if (palette[i].Variant is not { } plain || LodFruitTrees.AxisOf(plain) != '\0') continue;
            var key = (palette[i].BlockId, plain);
            if (looks.TryGetValue(key, out int first) && LodFruitTrees.AxisOf(palette[first].Variant) != '\0')
                looks[key] = i;
        }
        for (int i = 0; i < palette.Count; i++)
        {
            if (palette[i].Variant is not { } variant || (map != null && map[i] >= 0)) continue;
            if (!looks.TryGetValue((palette[i].BlockId, LodFruitTrees.LookKey(variant)), out int voter) || voter == i)
                continue;
            if (map == null)
            {
                map = new int[palette.Count];
                Array.Fill(map, -1);
            }
            map[i] = voter;
        }
        return map;
    }

    /// <summary>
    /// Perform the expensive boundary collection, sorting and slice merging without
    /// touching a live section. Safe on a worker thread.
    /// </summary>
    public static MipResult BuildResult(MipJob job)
    {
        const int gs = LodSection.GridSize;
        const int half = gs / 2;

        var batch = new ulong[]?[gs * gs];
        var snowStateObservedBits = new ulong[LodSection.SnowStateObservedWordCount];
        var snowCoveredBits = new ulong[LodSection.SnowStateObservedWordCount];
        ushort[]? blockLight = null;

        // The four child columns are described by where they sit in the child's own run
        // array, rather than copied out of it. Copying cost four allocations per parent
        // column and there are 1024 of those per call, three calls per tick, on the game
        // thread. Hoisted out of the loops: a stackalloc inside one grows the frame every
        // iteration.
        Span<int> colStart = stackalloc int[4];
        Span<int> colEnd = stackalloc int[4];

        // A slab at the waterline is drawn half a block tall with its water over it, and only
        // level 0 draws half blocks; a parent that took the slab whole would stand the shore
        // ring as dry ground at the water's height. It votes as its water instead, the way the
        // cache held it before 0.5.4-dev.26 (LodWetSlab).
        int[]? wetToWater = job.VoteAs;

        for (int pz = 0; pz < half; pz++)
        {
            for (int px = 0; px < half; px++)
            {
                int captured = 0;
                int snowCovered = 0;
                bool allCapturedSnowStatesObserved = true;
                ushort brightest = 0;
                for (int dz = 0; dz < 2; dz++)
                {
                    for (int dx = 0; dx < 2; dx++)
                    {
                        int ci = LodSection.ColumnIndex(px * 2 + dx, pz * 2 + dz);
                        if (!job.Captured[ci]) continue;
                        // The brightest of the four, not their mean: one torch is one column,
                        // and it should still be there when a column is a neighbourhood.
                        if (job.BlockLight != null
                            && LodBlockLight.Level(job.BlockLight[ci]) > LodBlockLight.Level(brightest))
                        {
                            brightest = job.BlockLight[ci];
                        }
                        if ((job.SnowStateObservedBits[ci >> 6] & (1UL << (ci & 63))) == 0)
                            allCapturedSnowStatesObserved = false;
                        else if ((job.SnowCoveredBits[ci >> 6] & (1UL << (ci & 63))) != 0)
                            snowCovered++;
                        colStart[captured] = job.ColumnStart[ci];
                        colEnd[captured] = job.ColumnStart[ci + 1];
                        captured++;
                    }
                }
                if (captured == 0) continue;

                int parentCol = LodSection.ColumnIndex(
                    job.Qx * half + px, job.Qz * half + pz);
                batch[parentCol] = MergeColumns(job.Runs, colStart, colEnd, captured, wetToWater);
                if (brightest != 0)
                    (blockLight ??= new ushort[gs * gs])[parentCol] = brightest;
                if (allCapturedSnowStatesObserved)
                {
                    snowStateObservedBits[parentCol >> 6] |= 1UL << (parentCol & 63);
                    // Areal majority, independent of which block material survives the
                    // vertical slice vote. At an exact tie retaining snow avoids punching
                    // tiny bare holes through an otherwise continuous winter surface.
                    if (snowCovered * 2 >= captured)
                        snowCoveredBits[parentCol >> 6] |= 1UL << (parentCol & 63);
                }
            }
        }

        return new MipResult
        {
            Epoch = job.Epoch,
            ChildKey = job.ChildKey,
            ChildRevision = job.ChildRevision,
            RunsByParentColumn = batch,
            SnowStateObservedBits = snowStateObservedBits,
            SnowCoveredBits = snowCoveredBits,
            ChildPalette = job.Palette,
            BlockLight = blockLight,
        };
    }

    /// <summary>
    /// Remap worker output into the live parent's palette and publish the quadrant.
    /// This owning-thread tail is linear and allocation-bounded; the combinatorial
    /// boundary sweep has already finished on the worker.
    ///
    /// Returns the parent edges the quadrant moved, or <see cref="LodSection.EdgeNone"/>
    /// if it changed nothing. A quadrant covers a quarter of the parent, so it can only
    /// ever reach two of the parent's four edges, and often reaches none of them.
    /// </summary>
    public static int ApplyToParent(
        MipResult result, LodSection parent, out bool contentChanged)
    {
        return ApplyToParent(result, parent, out contentChanged, out _, out _);
    }

    /// <summary>
    /// Runtime publication also reports snow-source provenance separately. It affects
    /// persistence, later mips, and the climate overlay, but never requires remeshing an
    /// otherwise identical parent.
    /// </summary>
    public static int ApplyToParent(
        MipResult result, LodSection parent, out bool contentChanged,
        out bool snowStateChanged)
    {
        return ApplyToParent(result, parent, out contentChanged,
            out snowStateChanged, out _);
    }

    /// <summary>
    /// Reports whether the effective observed-and-covered answer changed separately from
    /// metadata provenance. Only that narrower answer alters the current mesh appearance.
    /// </summary>
    public static int ApplyToParent(
        MipResult result, LodSection parent, out bool contentChanged,
        out bool snowStateChanged, out bool snowAppearanceChanged)
    {
        ulong[]?[] batch = result.RunsByParentColumn;
        var paletteMap = new int[result.ChildPalette.Length];
        Array.Fill(paletteMap, -1);
        int snowStateEdges = LodSection.EdgeNone;
        snowStateChanged = false;
        snowAppearanceChanged = false;

        for (int col = 0; col < batch.Length; col++)
        {
            ulong[]? merged = batch[col];
            if (merged == null) continue;

            bool observed = (result.SnowStateObservedBits[col >> 6]
                & (1UL << (col & 63))) != 0;
            bool covered = observed && (result.SnowCoveredBits[col >> 6]
                & (1UL << (col & 63))) != 0;
            bool wasEffectivelyCovered = parent.IsSnowStateObserved(col)
                && parent.IsSnowCovered(col);
            bool observedChanged = parent.SetSnowStateObserved(col, observed);
            if (observedChanged)
            {
                snowStateChanged = true;
                snowStateEdges |= LodSection.ColumnEdges(col);
            }
            if (parent.SetSnowCovered(col, covered))
            {
                snowStateChanged = true;
                snowStateEdges |= LodSection.ColumnEdges(col);
            }
            bool isEffectivelyCovered = parent.IsSnowStateObserved(col)
                && parent.IsSnowCovered(col);
            // Packed top caps encode per-face ObservedCapBit (bit 14), so observation upgrades
            // also alter the parent's packed mesh words and require a mesh rebuild.
            snowAppearanceChanged |= wasEffectivelyCovered != isEffectivelyCovered || observedChanged;

            for (int i = 0; i < merged.Length; i++)
            {
                int cpid = LodSection.RunPaletteId(merged[i]);
                int ppid = paletteMap[cpid];
                if (ppid < 0)
                {
                    LodPaletteEntry e = result.ChildPalette[cpid];
                    // A fruit tree's wood keeps its look and loses its axis (VoteAs).
                    string? variant = LodFruitTrees.AxisOf(e.Variant) == '\0' ? e.Variant : LodFruitTrees.LookKey(e.Variant!);
                    ppid = parent.FindOrAddPaletteEntry(
                        e.BlockId, e.Color, e.Flags, e.TintSlot, e.TextureSlot, variant);
                    paletteMap[cpid] = ppid;
                    // A wet slab only reaches a parent when its liquid was unknown; its liquid
                    // still travels with it (LodWetSlab).
                    foreach (int liquid in LodWetSlab.CompanionsOf(result.ChildPalette, cpid))
                    {
                        if (paletteMap[liquid] >= 0) continue;
                        LodPaletteEntry w = result.ChildPalette[liquid];
                        paletteMap[liquid] = parent.FindOrAddPaletteEntry(
                            w.BlockId, w.Color, w.Flags, w.TintSlot, w.TextureSlot, w.Variant);
                    }
                }
                merged[i] = LodSection.PackRun(ppid, LodSection.RunYTop(merged[i]), LodSection.RunYBottom(merged[i]));
            }
        }

        bool lightChanged = parent.SetLight(batch, result.BlockLight);
        int contentEdges = parent.ReplaceColumns(batch, out contentChanged);
        contentChanged |= lightChanged;
        return contentEdges | snowStateEdges;
    }

    static bool Abstaining(ulong run, int[]? voteAs)
    {
        int pid = LodSection.RunPaletteId(run);
        return voteAs != null && (uint)pid < (uint)voteAs.Length && voteAs[pid] == Abstains;
    }

    /// <summary>
    /// Merge up to four columns' runs into one, majority-occupancy per slice.
    ///
    /// The columns are given as ranges into the child section's own run array. That array
    /// is immutable once created (writes swap the whole array), which is the same property
    /// the worker snapshots rely on, so reading through it here needs no copy.
    /// </summary>
    static ulong[] MergeColumns(ulong[] runs, ReadOnlySpan<int> colStart, ReadOnlySpan<int> colEnd, int count,
        int[]? wetToWater)
    {
        var bounds = boundaries ??= new List<int>(64);
        bounds.Clear();

        // Sliced once per column and walked with foreach, not indexed with a running
        // offset: the JIT drops the bounds check on a foreach over a span, and cannot on
        // an index it is unable to prove in range.
        for (int c = 0; c < count; c++)
        {
            foreach (ulong run in runs.AsSpan(colStart[c], colEnd[c] - colStart[c]))
            {
                if (Abstaining(run, wetToWater)) continue;
                bounds.Add(LodSection.RunYTop(run));
                bounds.Add(LodSection.RunYBottom(run));
            }
        }
        if (bounds.Count == 0) return Array.Empty<ulong>();

        bounds.Sort();
        // Deduplicate in place, then walk slices top-down.
        int uniqueCount = 0;
        for (int i = 0; i < bounds.Count; i++)
        {
            if (uniqueCount == 0 || bounds[uniqueCount - 1] != bounds[i]) bounds[uniqueCount++] = bounds[i];
        }

        var result = outRuns ??= new List<ulong>(16);
        result.Clear();

        int majority = count >= 2 ? 2 : 1;

        for (int i = uniqueCount - 1; i > 0; i--)
        {
            int sliceTop = bounds[i];
            int sliceBottom = bounds[i - 1];
            int mid = (sliceTop + sliceBottom) / 2;

            // Which columns cover this slice, and with what block?
            int covering = 0;
            int bestPid = -1;
            int bestPidCount = 0;
            for (int c = 0; c < count; c++)
            {
                foreach (ulong run in runs.AsSpan(colStart[c], colEnd[c] - colStart[c]))
                {
                    if (LodSection.RunYBottom(run) <= mid && mid < LodSection.RunYTop(run))
                    {
                        if (Abstaining(run, wetToWater)) break;
                        covering++;
                        int pid = LodSection.RunPaletteId(run);
                        if (wetToWater != null && (uint)pid < (uint)wetToWater.Length && wetToWater[pid] >= 0)
                            pid = wetToWater[pid];
                        // Cheap mode estimate over ≤4 values (Boyer–Moore style).
                        if (bestPidCount == 0) { bestPid = pid; bestPidCount = 1; }
                        else if (pid == bestPid) bestPidCount++;
                        else bestPidCount--;
                        break;
                    }
                }
            }

            if (covering < majority) continue;

            // Merge with the previous run when contiguous and same block.
            if (result.Count > 0)
            {
                ulong prev = result[^1];
                if (LodSection.RunYBottom(prev) == sliceTop && LodSection.RunPaletteId(prev) == bestPid)
                {
                    result[^1] = LodSection.PackRun(bestPid, LodSection.RunYTop(prev), sliceBottom);
                    continue;
                }
            }
            result.Add(LodSection.PackRun(bestPid, sliceTop, sliceBottom));
        }

        return result.ToArray();
    }
}
