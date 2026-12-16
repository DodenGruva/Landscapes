using System.Runtime.CompilerServices;
using Vintagestory.API.MathTools;

namespace VintageHorizons;

/// <summary>
/// One entry in a section's palette: a block resolved to its LOD appearance.
/// Color is RGBA-packed (R in the low byte), resolved on the main thread when the
/// palette entry is first registered (Block.GetColor touches client-only state).
/// </summary>
public struct LodPaletteEntry
{
    public int BlockId;

    /// <summary>Untinted base color; seasonal/climate tint is applied live in the shader.</summary>
    public int Color;

    public byte Flags;

    /// <summary>
    /// Which live tint applies (see LodTintRegistry). Derived from the block, never
    /// persisted: an existing cache gets correct per-species tints without re-capturing,
    /// and the mapping stays right if a game update moves a block to a different map.
    /// </summary>
    public byte TintSlot;

    /// <summary>
    /// Which entry of <see cref="LodBlockTextureRegistry"/> holds this block's texture, or 0
    /// for none. Derived from the live Block on load and never persisted, exactly like
    /// <see cref="TintSlot"/>: an existing cache gains textures with no re-exploration, and
    /// the mapping stays right if a game update moves a block's texture in the atlas.
    /// </summary>
    public ushort TextureSlot;

    /// <summary>
    /// What this block is showing when one block id can show several things, or null for the
    /// block's ordinary look. Only a fruit tree's foliage has one: the game has a single foliage
    /// block for every species, and keeps the species and its season in the block entity
    /// (<see cref="LodFruitTrees"/>). Two entries may share a block id and differ here. Saved in
    /// a tail of its own, because no live block can give this back the way flags are given back.
    /// </summary>
    public string? Variant;

    public const byte FlagWater = 1;

    /// <summary>
    /// The block fills only the LOWER HALF of its cell - a terrain slab, or a shallow
    /// snow layer. Capture stores whole-block runs, so without this a slab is rebuilt as
    /// a full cube and the smoothing a slab mod exists to provide is thrown away: on the
    /// owner's world roughly a third of all ground-surface columns end in one. The mesher
    /// lowers the run's top surface by half a block instead.
    ///
    /// Derived from the live Block, never trusted from storage - see LodStore.Reclassify,
    /// which is why an existing cache gains half-block terrain with no re-exploration.
    /// </summary>
    public const byte FlagHalf = 2;

    /// <summary>
    /// The game does not draw this block as a solid cube, so it hides nothing beside it -
    /// a crop, tall grass, a berry bush, a vine. The LOD still draws it as a cube, because
    /// that is what makes a meadow read as a meadow at distance, but it must not be treated
    /// as COVER: vanilla's own block data says <c>sideopaque: {all: false}</c>, and claiming
    /// an occlusion the game does not provide is what opens a hole at the seam. The block
    /// beside a crop keeps its wall and the soil under one keeps its top face.
    ///
    /// Distinct from <see cref="FlagThin"/>, which also changes how the block is DRAWN. This
    /// one changes only what it covers.
    ///
    /// Derived from the live Block, never trusted from storage - see LodStore.Reclassify,
    /// which is why an existing cache gains this with no re-exploration.
    /// </summary>
    public const byte FlagCutout = 4;

    /// <summary>
    /// Not terrain at all (fire, meta markers): dropped at capture so it never becomes
    /// geometry. Thin ground cover is NOT skipped - see FlagThin.
    /// </summary>
    public const byte FlagSkip = 8;

    /// <summary>
    /// Thin decorative geometry (flowers) that vanilla draws as crossed quads. As a
    /// solid LOD cube it reads as a grey blob; drawn see-through it reads as a plant
    /// and the ground shows through it.
    /// </summary>
    public const byte FlagThin = 16;

    /// <summary>
    /// A real snow layer/block captured from vanilla. It remains in the durable runs for
    /// mixed-version compatibility, but current meshers treat it as surface appearance
    /// rather than building another slab/cube above the cached terrain.
    /// </summary>
    public const byte FlagSnowLayer = 32;

    /// <summary>
    /// A block variant whose own model carries vanilla snow (normally Variant["cover"] ==
    /// "snow"). Unlike FlagSnowLayer this block remains terrain; the flag contributes the
    /// column's observed snow answer during capture.
    /// </summary>
    public const byte FlagSnowCovered = 64;

    /// <summary>
    /// A reed, which the game draws about three blocks tall. A cube a block high is the wrong
    /// shape and height at the seam, so the nearest level draws two crossed planes the way the
    /// game's own far model does, and coarser levels, where a reed is under two pixels wide, a
    /// flat patch of its colour. With <see cref="FlagHalf"/> it is one of the short ones.
    /// Derived from the live Block like the flags above.
    /// </summary>
    public const byte FlagCrossed = 128;
}

/// <summary>How a second copy of a section is merged into the one already held.</summary>
public enum LodMergeMode
{
    /// <summary>Copy only the columns this copy has never captured; every column it holds wins.</summary>
    FillMissing,

    /// <summary>
    /// The other copy is a later save of the same ground: its captured columns replace ours,
    /// except that terrain with no snow observation never replaces a column that has one.
    /// Columns only this copy holds are kept. The owner's rule for level 0 (2026-09-12);
    /// parents only ever fill, because the client rebuilds them from level 0.
    /// </summary>
    NewerWins,
}

/// <summary>What <see cref="LodSection.MergeFrom"/> changed.</summary>
/// <param name="TouchedEdges">Edges whose content or snow state moved, for neighbour meshes.</param>
/// <param name="ColumnsFilled">Columns this copy had never captured and now has.</param>
/// <param name="ColumnsReplaced">Held columns whose runs a newer copy replaced.</param>
/// <param name="ColumnsKeptObserved">Held observed columns a newer but unobserved copy did not replace.</param>
public readonly record struct LodMergeResult(
    int TouchedEdges, bool ContentChanged, bool SnowStateChanged, bool SnowAppearanceChanged,
    int ColumnsFilled, int ColumnsReplaced, int ColumnsKeptObserved, byte ChangedQuadrants = 0);

/// <summary>
/// The M4 leaf data model: a section holds 64×64 vertical RLE columns over a local
/// palette. At level L each column covers (ColumnStepBlocks &lt;&lt; L) blocks, so a
/// section spans SectionBlocks &lt;&lt; L. Runs are packed ulongs, stored top-down,
/// contiguous per column, addressed by a prefix-offset table - compact, fast to
/// serialize, and cheap to mip (concepts per DESIGN.md §4, informed by DH/Voxy).
/// </summary>
public class LodSection
{
    public const int GridSize = 64;                 // columns per section edge
    public const int ColumnStepBlocks = 1;          // blocks per column at level 0 - full DH-parity resolution
    public const int SectionBlocks = GridSize * ColumnStepBlocks; // 64 at level 0
    public const int SnowStateObservedWordCount = (GridSize * GridSize + 63) / 64;
    public const int SnowStateObservedByteCount = SnowStateObservedWordCount * sizeof(ulong);

    /// <summary>Run packing: paletteId(16) | yTop(14) | yBottom(14). Run spans [yBottom, yTop).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong PackRun(int paletteId, int yTop, int yBottom) =>
        ((ulong)(uint)paletteId << 28) | ((ulong)(uint)(yTop & 0x3FFF) << 14) | (uint)(yBottom & 0x3FFF);

    public static int RunPaletteId(ulong run) => (int)(run >> 28);
    public static int RunYTop(ulong run) => (int)((run >> 14) & 0x3FFF);
    public static int RunYBottom(ulong run) => (int)(run & 0x3FFF);

    /// <summary>
    /// Prefix offsets into Runs. Column c owns Runs[ColumnStart[c] .. ColumnStart[c+1]).
    /// Copy-on-write: never edited in place after publication. The owning thread replaces the array wholesale.
    /// </summary>
    public int[] ColumnStart = new int[GridSize * GridSize + 1];

    /// <summary>
    /// Packed column runs. Copy-on-write: never edited in place after publication.
    /// The owning thread replaces the array wholesale.
    /// </summary>
    public ulong[] Runs = Array.Empty<ulong>();

    public readonly List<LodPaletteEntry> Palette = new();

    /// <summary>Columns that have been captured at least once (empty column ≠ uncaptured column).</summary>
    public readonly bool[] Captured = new bool[GridSize * GridSize];

    public int CapturedColumns;

    /// <summary>
    /// One bit per column saying capture read the live/savegame block state, including its
    /// real snow layer or snow-covered variant. Generated peeks deliberately leave the bit
    /// clear: their terrain is useful, but climate remains the only snow answer for them.
    /// </summary>
    public readonly ulong[] SnowStateObservedBits = new ulong[SnowStateObservedWordCount];

    /// <summary>
    /// One bit per column carrying the observed yes/no snow answer. This is deliberately
    /// separate from the run palette: thin snow can disappear during majority material
    /// downsampling while its areal coverage must survive to inform the parent surface.
    /// Meaningful only where the corresponding SnowStateObservedBits bit is set.
    /// </summary>
    public readonly ulong[] SnowCoveredBits = new ulong[SnowStateObservedWordCount];

    /// <summary>
    /// Each column's <see cref="LodBlockLight"/> value, or null with no light anywhere in the
    /// section, which is nearly every section. Replaced whole and never edited, as
    /// <see cref="Runs"/> is, so a worker job may keep a reference.
    /// </summary>
    public ushort[]? BlockLight;

    /// <summary>
    /// Set when a section was deserialized off the main thread: palette BlockIds are
    /// not resolved yet, because the game's block registry may only be touched from
    /// the main thread. Resolved and cleared on install, before anything reads ids.
    /// </summary>
    public string[]? PendingPaletteCodes;

    public bool IsEmpty => Runs.Length == 0;

    /// <summary>
    /// Approximate content retained by this section's arrays and palette. Object headers
    /// are deliberately omitted: the install budget needs a stable measure proportional
    /// to section complexity, not a runtime-specific heap profiler.
    /// </summary>
    public long EstimatedContentBytes
    {
        get
        {
            long bytes = ColumnStart.LongLength * sizeof(int)
                + Runs.LongLength * sizeof(ulong)
                + Captured.LongLength
                + SnowStateObservedBits.LongLength * sizeof(ulong)
                + SnowCoveredBits.LongLength * sizeof(ulong)
                + (BlockLight?.LongLength ?? 0L) * sizeof(ushort)
                + Palette.Count * 12L;
            if (PendingPaletteCodes != null)
            {
                foreach (string? code in PendingPaletteCodes)
                    bytes += 24L + (code?.Length ?? 0) * sizeof(char);
            }
            return bytes;
        }
    }

    public int RunCount(int col) => ColumnStart[col + 1] - ColumnStart[col];

    public bool IsSnowStateObserved(int col) =>
        (SnowStateObservedBits[col >> 6] & (1UL << (col & 63))) != 0;

    public bool IsSnowCovered(int col) =>
        (SnowCoveredBits[col >> 6] & (1UL << (col & 63))) != 0;

    public bool HasAnyObservedSnowState
    {
        get
        {
            foreach (ulong word in SnowStateObservedBits)
                if (word != 0) return true;
            return false;
        }
    }

    /// <summary>Set one column's snow-source provenance and report whether it changed.</summary>
    public bool SetSnowStateObserved(int col, bool observed)
    {
        int word = col >> 6;
        ulong mask = 1UL << (col & 63);
        ulong before = SnowStateObservedBits[word];
        ulong after = observed ? before | mask : before & ~mask;
        if (before == after) return false;
        SnowStateObservedBits[word] = after;
        return true;
    }

    /// <summary>Set one column's observed snow coverage and report whether it changed.</summary>
    public bool SetSnowCovered(int col, bool covered)
    {
        int word = col >> 6;
        ulong mask = 1UL << (col & 63);
        ulong before = SnowCoveredBits[word];
        ulong after = covered ? before | mask : before & ~mask;
        if (before == after) return false;
        SnowCoveredBits[word] = after;
        return true;
    }

    /// <summary>Enumerate a column's runs: callback(paletteId, yTop, yBottom).</summary>
    public ReadOnlySpan<ulong> ColumnRuns(int col) =>
        Runs.AsSpan(ColumnStart[col], ColumnStart[col + 1] - ColumnStart[col]);

    public int FindOrAddPaletteEntry(
        int blockId, int color, byte flags, byte tintSlot = 0, ushort textureSlot = 0,
        string? variant = null)
    {
        for (int i = 0; i < Palette.Count; i++)
        {
            if (Palette[i].BlockId == blockId && Palette[i].Variant == variant) return i;
        }
        Palette.Add(new LodPaletteEntry
        {
            BlockId = blockId,
            Color = color,
            Flags = flags,
            TintSlot = tintSlot,
            TextureSlot = textureSlot,
            Variant = variant,
        });
        return Palette.Count - 1;
    }

    /// <summary>
    /// Drop every run whose palette entry carries <paramref name="flag"/>, rebuilding the
    /// run storage. Applied after a section is loaded so terrain already in the cache is
    /// corrected in place - no re-exploration, no cache wipe.
    /// </summary>
    public void RemoveRunsWithFlag(byte flag)
    {
        bool anyFlagged = false;
        for (int i = 0; i < Palette.Count; i++)
        {
            if ((Palette[i].Flags & flag) != 0) { anyFlagged = true; break; }
        }
        if (!anyFlagged) return;

        int total = GridSize * GridSize;
        var nextRuns = new ulong[Runs.Length];
        var nextStart = new int[total + 1];
        int offset = 0;

        for (int col = 0; col < total; col++)
        {
            nextStart[col] = offset;
            int from = ColumnStart[col], to = ColumnStart[col + 1];
            for (int r = from; r < to; r++)
            {
                if ((Palette[RunPaletteId(Runs[r])].Flags & flag) != 0) continue;
                nextRuns[offset++] = Runs[r];
            }
        }
        nextStart[total] = offset;

        Array.Resize(ref nextRuns, offset);
        Runs = nextRuns;
        ColumnStart = nextStart;
    }

    /// <summary>
    /// Replace one column's runs. Run values must already reference this section's
    /// palette. Returns true if the column content actually changed.
    /// </summary>
    public bool SetColumn(int col, ReadOnlySpan<ulong> newRuns)
    {
        ReadOnlySpan<ulong> oldRuns = ColumnRuns(col);
        bool same = Captured[col] && oldRuns.Length == newRuns.Length;
        if (same)
        {
            for (int i = 0; i < newRuns.Length; i++)
            {
                if (oldRuns[i] != newRuns[i]) { same = false; break; }
            }
        }
        if (same) return false;

        if (!Captured[col])
        {
            Captured[col] = true;
            CapturedColumns++;
        }

        int oldLen = oldRuns.Length;
        int delta = newRuns.Length - oldLen;
        int start = ColumnStart[col];

        if (delta == 0)
        {
            var replacement = new ulong[Runs.Length];
            Runs.AsSpan().CopyTo(replacement);
            newRuns.CopyTo(replacement.AsSpan(start, oldLen));
            Runs = replacement;
            return true;
        }

        var next = new ulong[Runs.Length + delta];
        Runs.AsSpan(0, start).CopyTo(next);
        newRuns.CopyTo(next.AsSpan(start));
        Runs.AsSpan(start + oldLen).CopyTo(next.AsSpan(start + newRuns.Length));

        var nextStart = (int[])ColumnStart.Clone();
        for (int c = col + 1; c < nextStart.Length; c++) nextStart[c] += delta;
        Runs = next;
        ColumnStart = nextStart;
        return true;
    }

    /// <summary>
    /// Replace many columns in one pass (one array rebuild total, not one per column) -
    /// the capture path applies a whole chunk column's worth of LOD columns at once.
    /// Entries in newRunsByCol may be null to leave that column untouched.
    ///
    /// Returns the edges the change touched, and reports whether anything changed at all
    /// through <paramref name="contentChanged"/>. The two are SEPARATE answers and the caller
    /// needs both: an interior placement changes the section and touches no edge, so it returns
    /// <see cref="EdgeNone"/> with contentChanged true. Collapsing them into the edge mask alone
    /// meant "changed nothing" and "changed nothing a neighbour can see" were the same value,
    /// and a placed block could enter resident RAM without dirtying the mesh, the save row or
    /// the mip obligation. See G138.
    ///
    /// The loop below already knows exactly which columns moved; it simply did not say so, and
    /// every caller then had to assume all four neighbours needed rebuilding.
    /// </summary>
    public int ReplaceColumns(ulong[]?[] newRunsByCol, out bool contentChanged)
    {
        int total = GridSize * GridSize;
        int touchedEdges = EdgeNone;
        bool changed = false;
        int newLength = 0;

        for (int col = 0; col < total; col++)
        {
            ulong[]? repl = newRunsByCol[col];
            if (repl == null)
            {
                newLength += RunCount(col);
                continue;
            }

            ReadOnlySpan<ulong> oldRuns = ColumnRuns(col);
            bool same = Captured[col] && oldRuns.Length == repl.Length;
            if (same)
            {
                for (int i = 0; i < repl.Length; i++)
                {
                    if (oldRuns[i] != repl[i]) { same = false; break; }
                }
            }

            if (same)
            {
                newRunsByCol[col] = null; // no-op, keep existing storage
                newLength += oldRuns.Length;
            }
            else
            {
                changed = true;
                touchedEdges |= ColumnEdges(col);
                if (!Captured[col])
                {
                    Captured[col] = true;
                    CapturedColumns++;
                }
                newLength += repl.Length;
            }
        }

        contentChanged = changed;
        if (!changed) return EdgeNone;

        var nextRuns = new ulong[newLength];
        var nextStart = new int[total + 1];
        int offset = 0;

        for (int col = 0; col < total; col++)
        {
            nextStart[col] = offset;
            ulong[]? repl = newRunsByCol[col];
            if (repl != null)
            {
                repl.CopyTo(nextRuns, offset);
                offset += repl.Length;
            }
            else
            {
                ReadOnlySpan<ulong> keep = ColumnRuns(col);
                keep.CopyTo(nextRuns.AsSpan(offset));
                offset += keep.Length;
            }
        }
        nextStart[total] = offset;

        Runs = nextRuns;
        ColumnStart = nextStart;
        return touchedEdges;
    }

    /// <summary>
    /// Take the light of every column <paramref name="written"/> holds, before
    /// <see cref="ReplaceColumns"/> clears the ones whose runs did not change. A lamp can come or
    /// go with no block moving in the column it lights, so light has its own answer: whether
    /// anything changed. <paramref name="light"/> is by column, null for no light at all.
    /// </summary>
    public bool SetLight(ulong[]?[] written, ushort[]? light)
    {
        if (BlockLight == null && light == null) return false;

        ushort[]? next = null;
        for (int col = 0; col < written.Length; col++)
        {
            if (written[col] == null) continue;
            ushort value = light != null ? light[col] : (ushort)0;
            if ((BlockLight != null ? BlockLight[col] : 0) == value) continue;
            next ??= BlockLight != null ? (ushort[])BlockLight.Clone() : new ushort[GridSize * GridSize];
            next[col] = value;
        }
        if (next == null) return false;

        BlockLight = Array.TrueForAll(next, value => value == 0) ? null : next;
        return true;
    }

    /// <summary>
    /// Merge another copy of this same section key into this one, column by column.
    ///
    /// The other copy comes from the server half's cache. A far section is typically copied
    /// while vanilla pregen has filled only its western edge, and a near one may hold only
    /// the columns this client captured itself; either way the server's row can have columns
    /// this copy lacks. Replacing the whole section, as the level-0 refresh path used to, also
    /// erased every column only this copy held. Merging keeps them.
    ///
    /// Palette ids are remapped into this palette as mip publication does it
    /// (<see cref="LodMip.ApplyToParent(MipResult, LodSection, out bool)"/>), because the two
    /// copies number their blocks independently. A copied column brings its snow provenance
    /// and coverage with it; every other column keeps its own.
    /// </summary>
    public LodMergeResult MergeFrom(LodSection source, LodMergeMode mode)
    {
        int total = GridSize * GridSize;
        var batch = new ulong[]?[total];
        var paletteMap = new int[source.Palette.Count];
        Array.Fill(paletteMap, -1);
        int capturedBefore = CapturedColumns;
        int snowEdges = EdgeNone;
        bool snowStateChanged = false;
        bool snowAppearanceChanged = false;
        int keptObserved = 0;
        byte changedQuadrants = 0;

        for (int col = 0; col < total; col++)
        {
            if (!source.Captured[col]) continue;
            if (Captured[col])
            {
                if (mode == LodMergeMode.FillMissing) continue;

                // A generated peek carries terrain but no snow observation. Capture never lets
                // one erase observed ground, and a newer save of the same key may not either.
                if (IsSnowStateObserved(col) && !source.IsSnowStateObserved(col))
                {
                    keptObserved++;
                    continue;
                }
            }

            ReadOnlySpan<ulong> runs = source.ColumnRuns(col);
            var remapped = new ulong[runs.Length];
            for (int i = 0; i < runs.Length; i++)
            {
                int sourceId = RunPaletteId(runs[i]);
                int id = paletteMap[sourceId];
                if (id < 0)
                {
                    LodPaletteEntry e = source.Palette[sourceId];
                    id = FindOrAddPaletteEntry(e.BlockId, e.Color, e.Flags, e.TintSlot, e.TextureSlot,
                        e.Variant);
                    paletteMap[sourceId] = id;
                    // A wet slab's liquid has no run of its own where the slab is the only water.
                    foreach (int liquid in LodWetSlab.CompanionsOf(source.Palette, sourceId))
                    {
                        if (paletteMap[liquid] >= 0) continue;
                        LodPaletteEntry w = source.Palette[liquid];
                        paletteMap[liquid] = FindOrAddPaletteEntry(w.BlockId, w.Color, w.Flags,
                            w.TintSlot, w.TextureSlot, w.Variant);
                    }
                }
                remapped[i] = PackRun(id, RunYTop(runs[i]), RunYBottom(runs[i]));
            }
            batch[col] = remapped;

            bool observed = source.IsSnowStateObserved(col);
            bool covered = observed && source.IsSnowCovered(col);
            bool wasCovered = IsSnowStateObserved(col) && IsSnowCovered(col);
            bool observedChanged = SetSnowStateObserved(col, observed);
            bool coveredChanged = SetSnowCovered(col, covered);
            if (observedChanged || coveredChanged)
            {
                snowStateChanged = true;
                snowEdges |= ColumnEdges(col);
                changedQuadrants |= (byte)(1 << LodSeenDays.QuadrantOfColumn(col));
            }
            // Packed top caps encode per-face ObservedCapBit (bit 14), so observation upgrades
            // also alter the packed mesh words and require a mesh rebuild.
            snowAppearanceChanged |= wasCovered != covered || observedChanged;
        }

        // ReplaceColumns clears every entry whose runs were already identical, so what is left
        // afterwards is exactly the set of columns whose content moved.
        bool lightChanged = SetLight(batch, source.BlockLight);
        int contentEdges = ReplaceColumns(batch, out bool contentChanged);
        contentChanged |= lightChanged;
        int moved = 0;
        for (int col = 0; col < batch.Length; col++)
        {
            if (batch[col] != null)
            {
                moved++;
                changedQuadrants |= (byte)(1 << LodSeenDays.QuadrantOfColumn(col));
            }
        }
        int filled = CapturedColumns - capturedBefore;
        return new LodMergeResult(contentEdges | snowEdges, contentChanged, snowStateChanged,
            snowAppearanceChanged, filled, moved - filled, keptObserved, changedQuadrants);
    }

    public static int ColumnIndex(int cx, int cz) => cz * GridSize + cx;

    /// <summary>
    /// Which of a section's four edges a mutation touched. A neighbour's mesh hides its
    /// faces against our edge columns, so it only has to be rebuilt when a column on the
    /// shared edge changed; an interior change is invisible to all four of them.
    ///
    /// Bit order is -X, +X, -Z, +Z, matching <see cref="LodGpuSectionFacts"/>'s open-edge
    /// bits and the neighbour order in <see cref="LodWorld.MarkChanged"/>. One convention
    /// for sides in this codebase, not three.
    /// </summary>
    public const int EdgeNone = 0;
    public const int EdgeMinusX = 1 << 0;
    public const int EdgePlusX = 1 << 1;
    public const int EdgeMinusZ = 1 << 2;
    public const int EdgePlusZ = 1 << 3;
    public const int EdgeAll = EdgeMinusX | EdgePlusX | EdgeMinusZ | EdgePlusZ;

    /// <summary>The edges a single column sits on; 0 for an interior column.</summary>
    public static int ColumnEdges(int col)
    {
        int cx = col % GridSize;
        int cz = col / GridSize;
        int edges = EdgeNone;
        if (cx == 0) edges |= EdgeMinusX;
        if (cx == GridSize - 1) edges |= EdgePlusX;
        if (cz == 0) edges |= EdgeMinusZ;
        if (cz == GridSize - 1) edges |= EdgePlusZ;
        return edges;
    }
}
