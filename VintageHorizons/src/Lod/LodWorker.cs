using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace VintageHorizons;

/// <summary>Immutable view of a section for off-thread meshing. Arrays are never edited in place, only swapped.</summary>
public class SectionSnapshot
{
    public required ulong[] Runs;
    public required int[] ColumnStart;
    public required bool[] Captured;
    public ulong[] SnowStateObservedBits = Array.Empty<ulong>();
    public ulong[] SnowCoveredBits = Array.Empty<ulong>();
    public required int[] PaletteColors;
    public required byte[] PaletteFlags;
    public required byte[] PaletteTintSlots;
    public required ushort[] PaletteTextureSlots;

    /// <summary>
    /// The colour each palette entry's walls draw at, along X and along Z, where it differs
    /// from <see cref="PaletteColors"/>; zero, or an empty array, means the block's own colour.
    /// A block's colour is its TOP's texture, which for a standing log is the cut end, so
    /// without these every distant trunk wore the colour of its rings. Read through
    /// <see cref="WallColor"/>.
    /// </summary>
    public int[] PaletteWallXColors = Array.Empty<int>();
    public int[] PaletteWallZColors = Array.Empty<int>();

    /// <summary>
    /// How each palette entry stands if it is a crossed plant (<see cref="LodBlockPolicy"/>'s
    /// CrossedShape values); an empty array means by its flags. Read through
    /// <see cref="CrossedShape"/>.
    /// </summary>
    public byte[] PaletteCrossedShapes = Array.Empty<byte>();

    public byte CrossedShape(int pid) => (uint)pid < (uint)PaletteCrossedShapes.Length
        ? PaletteCrossedShapes[pid]
        : LodBlockPolicy.CrossedShapeByFlags;

    const byte CanopyKindMask = 0x1F;
    const byte CanopyLoweredWater = 0x20;
    const byte CanopyAllowSnow = 0x40;
    const byte CanopySkipTerrainShadow = 0x80;
    const byte CanopyLeaf = 1;
    const byte CanopyWood = 2;
    const byte CanopyResin = 3;
    const byte CanopyBush = 4;

    /// <summary>
    /// Which palette entries are leaf planes or the wood of a fruit tree, only where leaves are
    /// drawn as planes; otherwise empty. A neighbour's leaves are asked about too, which
    /// <see cref="PaletteCrossedShapes"/> cannot answer, since neighbours carry none. Logs holding
    /// resin are marked here too, where they are drawn. The high bit (<see cref="CanopySkipTerrainShadow"/>)
    /// marks vegetation and natural tree trunks skipped when measuring bare-earth mountain heights.
    /// </summary>
    public byte[] PaletteCanopy = Array.Empty<byte>();

    public bool IsLeafPlane(int pid) => (uint)pid < (uint)PaletteCanopy.Length && (PaletteCanopy[pid] & CanopyKindMask) == CanopyLeaf;

    public bool IsCanopyWood(int pid) => (uint)pid < (uint)PaletteCanopy.Length && (PaletteCanopy[pid] & CanopyKindMask) == CanopyWood;

    public bool IsResinLog(int pid) => (uint)pid < (uint)PaletteCanopy.Length && (PaletteCanopy[pid] & CanopyKindMask) == CanopyResin;

    public bool IsBushSheet(int pid) => (uint)pid < (uint)PaletteCanopy.Length && (PaletteCanopy[pid] & CanopyKindMask) == CanopyBush;

    public bool IsNonTerrainShadow(int pid) => (uint)pid < (uint)PaletteCanopy.Length && (PaletteCanopy[pid] & CanopySkipTerrainShadow) != 0;

    public bool AllowsSnow(int pid) => (uint)pid < (uint)PaletteCanopy.Length && (PaletteCanopy[pid] & CanopyAllowSnow) != 0;
    public bool IsLoweredWater(int pid) => (uint)pid < (uint)PaletteCanopy.Length && (PaletteCanopy[pid] & CanopyLoweredWater) != 0;

    /// <summary>
    /// Which palette entries the game draws see-through while this mod draws them as solid cubes
    /// (<see cref="LodBlockPolicy.IsSeeThroughGlacierIce"/>), at level 0 only; otherwise empty.
    /// On a 32-block vanilla chunk plane such a block covers nothing, because vanilla may own the
    /// chunk it stands in and draw it as ice the eye sees through (<see cref="LodMesher"/>).
    /// Neighbours carry it too, since they answer what covers what.
    /// </summary>
    public bool[] PaletteSeeThroughInVanilla = Array.Empty<bool>();

    public bool IsSeeThroughInVanilla(int pid) =>
        (uint)pid < (uint)PaletteSeeThroughInVanilla.Length && PaletteSeeThroughInVanilla[pid];

    /// <summary>
    /// For a slab at the waterline (<see cref="LodWetSlab"/>), the palette entry of the liquid
    /// filling its top half; -1 for every other entry, and empty where the section holds none.
    /// Neighbours carry it too: it answers what covers a water wall. Read through <see cref="WetWater"/>.
    /// </summary>
    public short[] PaletteWetWater = Array.Empty<short>();

    public int WetWater(int pid) => (uint)pid < (uint)PaletteWetWater.Length ? PaletteWetWater[pid] : -1;

    /// <summary>
    /// Each palette entry's sub-block boxes (<see cref="LodSubBlockProfiles.Pack"/>): the box or two
    /// a level-0 cell of it draws instead of a whole cube, and whether coarser levels leave it out.
    /// Empty where the section holds none. Neighbours carry it too: a sub-block covers nothing.
    /// Read through <see cref="SubBlock"/>.
    /// </summary>
    public ushort[] PaletteSubBlock = Array.Empty<ushort>();

    public ushort SubBlock(int pid) => (uint)pid < (uint)PaletteSubBlock.Length ? PaletteSubBlock[pid] : (ushort)0;

    /// <summary>The colour a wall of this palette entry draws at, along X or along Z.</summary>
    public int WallColor(int pid, bool xWall)
    {
        int[] walls = xWall ? PaletteWallXColors : PaletteWallZColors;
        int wall = (uint)pid < (uint)walls.Length ? walls[pid] : 0;
        return wall != 0 ? wall : PaletteColors[pid];
    }

    /// <summary>
    /// Array payload retained by a mesh job. Runs and column offsets are immutable shared
    /// arrays, but they still count: replacing either live array cannot release the old
    /// one while a queued snapshot references it.
    /// </summary>
    public long EstimatedRetainedBytes => EstimateRetainedBytes(
        Runs.LongLength, ColumnStart.LongLength, Captured.LongLength,
        SnowStateObservedBits.LongLength, SnowCoveredBits.LongLength,
        PaletteColors.LongLength + PaletteWallXColors.LongLength + PaletteWallZColors.LongLength,
        PaletteFlags.LongLength + PaletteCrossedShapes.LongLength + PaletteCanopy.LongLength
            + PaletteSeeThroughInVanilla.LongLength + 2L * PaletteWetWater.LongLength
            + 2L * PaletteSubBlock.LongLength,
        PaletteTintSlots.LongLength, PaletteTextureSlots.LongLength);

    bool copiedRuns;

    /// <summary>Snapshot array payload allocated on the scheduling thread.</summary>
    public long EstimatedCopiedBytes => EstimatedRetainedBytes - ColumnStart.LongLength * sizeof(int)
        - (copiedRuns ? 0 : Runs.LongLength * sizeof(ulong));

    public Span<ulong> ColumnRuns(int col) =>
        Runs.AsSpan(ColumnStart[col], ColumnStart[col + 1] - ColumnStart[col]);

    /// <param name="wallColors">
    /// A block id's wall colours (see <see cref="PaletteWallXColors"/>), or null to leave every
    /// wall at its block's colour. Only the section being meshed needs them: neighbours are
    /// asked what covers what, never what colour anything is.
    /// </param>
    /// <param name="crossedShapes">
    /// A block id's <see cref="PaletteCrossedShapes"/> value, or null to stand every crossed plant
    /// by its flags. Only the section being meshed needs them, as with wall colours.
    /// </param>
    /// <param name="leafPlanes">
    /// Block ids that are leaves, when this level draws them as planes (<see cref="LodLeafShape"/>);
    /// otherwise null. A leaf then reads as a crossed plant here and only here, which is the rule
    /// wanted for cover as well as for drawing, so neighbours need it too. A leaf with no texture
    /// slot has nothing to cut its planes out with, and stays a cube.
    /// </param>
    /// <param name="canopyWood">
    /// Block ids that are a fruit tree's wood, which stop at the canopy when leaves are planes.
    /// Only the section being meshed needs them.
    /// </param>
    /// <param name="resinLogs">
    /// Block ids that are logs holding resin, where this level marks them; otherwise null.
    /// </param>
    /// <param name="bushSheets">
    /// Block ids that are berry bushes, where this level stands them up as sheets; otherwise null.
    /// Like a leaf plane a bush then covers nothing, so neighbours need it too, and one with no
    /// texture slot stays a cube.
    /// </param>
    /// <param name="seeThroughInVanilla">
    /// Block ids the game draws see-through (<see cref="PaletteSeeThroughInVanilla"/>), at level 0;
    /// otherwise null. Neighbours need it too.
    /// </param>
    /// <param name="wetLiquids">
    /// The world's wet-slab liquids (<see cref="LodWetSlab.LiquidIds"/>), or null to draw every wet
    /// slab dry. Neighbours need it too.
    /// </param>
    /// <param name="subBlocks">
    /// A block id's sub-block boxes (<see cref="LodBlockPolicy.SubBlockTable"/>), or null to draw
    /// every block whole. Neighbours need it too.
    /// </param>
    public static SectionSnapshot Of(LodSection s, bool includeTextureSlots = true,
        System.Func<int, (int X, int Z)>? wallColors = null,
        System.Func<int, byte>? crossedShapes = null, bool[]? leafPlanes = null,
        bool[]? canopyWood = null, bool[]? resinLogs = null, bool[]? bushSheets = null,
        bool[]? nonTerrainShadow = null, bool[]? seeThroughInVanilla = null,
        IReadOnlyDictionary<string, int>? wetLiquids = null, ushort[]? subBlocks = null,
        ISeasonalLooks? seasonal = null, bool[]? snowableBlocks = null,
        bool[]? loweredWater = null)
    {
        // A distant fruit tree's crown in the season's look (LodFruitSeasonView), asked per slot:
        // the vanilla chunk column it stands in and whether that run was seen there, as each was
        // seen on its own day or not at all. Its stand-in is classified in place of the captured
        // entry, so look, twig flags and cover agree. Where one entry's slots disagree, the others
        // get copies of it, and their runs point at those (0.5.4-dev.42).
        LodPaletteEntry[] palette = SeasonalPalette(s, seasonal, out ulong[] runs);
        int count = palette.Length;
        var colors = new int[count];
        var flags = new byte[count];
        var slots = new byte[count];
        var textureSlots = includeTextureSlots
            ? new ushort[count]
            : Array.Empty<ushort>();
        int[] wallX = wallColors != null ? new int[count] : Array.Empty<int>();
        int[] wallZ = wallColors != null ? new int[count] : Array.Empty<int>();
        byte[] shapes = crossedShapes != null ? new byte[count] : Array.Empty<byte>();
        byte[] canopy = leafPlanes != null || resinLogs != null || bushSheets != null
            || nonTerrainShadow != null || snowableBlocks != null || loweredWater != null
            ? new byte[count]
            : Array.Empty<byte>();
        bool[] seeThrough = Array.Empty<bool>();
        short[] wetWater = Array.Empty<short>();
        ushort[] subBlock = Array.Empty<ushort>();
        for (int i = 0; i < count; i++)
        {
            LodPaletteEntry entry = palette[i];
            colors[i] = entry.Color;
            if (subBlocks != null && (uint)entry.BlockId < (uint)subBlocks.Length
                && subBlocks[entry.BlockId] != 0)
            {
                // Most sections hold none, so the array exists only where one does.
                if (subBlock.Length == 0) subBlock = new ushort[count];
                subBlock[i] = FruitWoodBox(subBlocks[entry.BlockId], entry.Variant);
            }
            if (LodWetSlab.IsWet(entry.Variant))
            {
                // Most sections hold no shore, so the array exists only where one does.
                if (wetWater.Length == 0)
                {
                    wetWater = new short[count];
                    Array.Fill(wetWater, (short)-1);
                }
                wetWater[i] = (short)LodWetSlab.WaterEntryOf(s.Palette, entry.Variant!, wetLiquids);
            }
            if (seeThroughInVanilla != null
                && (uint)entry.BlockId < (uint)seeThroughInVanilla.Length
                && seeThroughInVanilla[entry.BlockId])
            {
                // Most sections hold no glacier, so the array exists only where one does.
                if (seeThrough.Length == 0) seeThrough = new bool[count];
                seeThrough[i] = true;
            }
            flags[i] = entry.Flags;
            slots[i] = entry.TintSlot;
            if (includeTextureSlots) textureSlots[i] = entry.TextureSlot;
            if (wallColors != null) (wallX[i], wallZ[i]) = wallColors(entry.BlockId);
            int twigs = LodFruitTwigs.DirectionOf(entry.Variant);
            if (twigs >= 0)
            {
                // A bare crown's twigs (LodFruitTwigs): cards at level 0, air to every other
                // reader. Ahead of the leaf test, which knows only the foliage block's id.
                flags[i] = LodBlockPolicy.VariantFlags(flags[i], entry.Variant);
                if (crossedShapes != null) shapes[i] = (byte)(LodBlockPolicy.CrossedShapeTwigs + twigs);
            }
            else if (bushSheets != null && includeTextureSlots && textureSlots[i] != 0
                && (uint)entry.BlockId < (uint)bushSheets.Length && bushSheets[entry.BlockId])
            {
                flags[i] |= LodPaletteEntry.FlagCrossed;
                canopy[i] = CanopyBush;
            }
            else if (leafPlanes != null && includeTextureSlots && textureSlots[i] != 0
                && (uint)entry.BlockId < (uint)leafPlanes.Length && leafPlanes[entry.BlockId])
            {
                flags[i] |= LodPaletteEntry.FlagCrossed;
                canopy[i] = CanopyLeaf;
                if (crossedShapes != null) shapes[i] = LodBlockPolicy.CrossedShapeLeaf;
            }
            // Most sections hold no crossed plant, and flags are the cheap way to know.
            else if (crossedShapes != null && (flags[i] & LodPaletteEntry.FlagCrossed) != 0)
            {
                shapes[i] = crossedShapes(entry.BlockId);
            }
            else if (leafPlanes != null && canopyWood != null
                && (uint)entry.BlockId < (uint)canopyWood.Length && canopyWood[entry.BlockId])
            {
                // It stops at the foliage, and low foliage stops it at its foot, so it covers
                // nothing: the ground under it keeps its top, or the sky shows through there.
                flags[i] |= LodPaletteEntry.FlagCutout;
                canopy[i] = CanopyWood;
            }
            else if (resinLogs != null
                && (uint)entry.BlockId < (uint)resinLogs.Length && resinLogs[entry.BlockId])
            {
                canopy[i] = CanopyResin;
            }
            if (nonTerrainShadow != null
                && (uint)entry.BlockId < (uint)nonTerrainShadow.Length
                && nonTerrainShadow[entry.BlockId])
            {
                canopy[i] |= CanopySkipTerrainShadow;
            }
            if (snowableBlocks != null
                && (uint)entry.BlockId < (uint)snowableBlocks.Length
                && snowableBlocks[entry.BlockId])
            {
                canopy[i] |= CanopyAllowSnow;
            }
            if (loweredWater != null
                && (flags[i] & LodPaletteEntry.FlagWater) != 0
                && (uint)entry.BlockId < (uint)loweredWater.Length
                && loweredWater[entry.BlockId])
            {
                canopy[i] |= CanopyLoweredWater;
            }
        }
        return new SectionSnapshot
        {
            Runs = runs,
            copiedRuns = !ReferenceEquals(runs, s.Runs),
            ColumnStart = s.ColumnStart,
            Captured = (bool[])s.Captured.Clone(),
            SnowStateObservedBits = (ulong[])s.SnowStateObservedBits.Clone(),
            SnowCoveredBits = (ulong[])s.SnowCoveredBits.Clone(),
            PaletteColors = colors,
            PaletteFlags = flags,
            PaletteTintSlots = slots,
            PaletteTextureSlots = textureSlots,
            PaletteWallXColors = wallX,
            PaletteWallZColors = wallZ,
            PaletteCrossedShapes = shapes,
            PaletteCanopy = canopy,
            PaletteSeeThroughInVanilla = seeThrough,
            PaletteWetWater = wetWater,
            PaletteSubBlock = subBlock,
        };
    }

    /// <summary>
    /// The palette a snapshot classifies: the section's own, each crown entry as the season shows it
    /// in its first slot, and a copy of an entry for each other slot that shows it otherwise, with
    /// those slots' runs repointed in a copy of the runs. With no season, or none that differs
    /// between quadrants, the section's own palette and runs (the runs shared, as before).
    /// </summary>
    internal static LodPaletteEntry[] SeasonalPalette(LodSection s, ISeasonalLooks? seasonal, out ulong[] runs)
    {
        runs = s.Runs;
        int n = s.Palette.Count;
        var palette = new LodPaletteEntry[n];
        s.Palette.CopyTo(palette);
        if (seasonal == null) return palette;

        // Which slots each entry with a variant stands in: only those are asked.
        int[]? standsIn = null;
        for (int i = 0; i < n; i++)
        {
            if (palette[i].Variant == null) continue;
            standsIn ??= new int[n];
        }
        if (standsIn == null) return palette;
        for (int column = 0; column < LodSection.GridSize * LodSection.GridSize; column++)
        {
            for (int j = s.ColumnStart[column]; j < s.ColumnStart[column + 1]; j++)
            {
                int pid = LodSection.RunPaletteId(s.Runs[j]);
                if ((uint)pid < (uint)n && palette[pid].Variant != null)
                    standsIn[pid] |= 1 << seasonal.SlotOf(palette[pid], column, s.Runs[j]);
            }
        }

        List<LodPaletteEntry>? copies = null;
        int[]? copyOf = null;
        for (int i = 0; i < n; i++)
        {
            LodPaletteEntry captured = palette[i];
            if (captured.Variant == null || standsIn[i] == 0) continue;
            bool first = true;
            LodPaletteEntry shown = captured;
            for (int slot = 0; slot < ISeasonalLooks.Slots; slot++)
            {
                if ((standsIn[i] & (1 << slot)) == 0) continue;
                LodPaletteEntry here = seasonal.Resolve(captured, slot) ?? captured;
                if (first)
                {
                    shown = here;
                    first = false;
                }
                else if (here.BlockId != shown.BlockId || !string.Equals(here.Variant, shown.Variant, StringComparison.Ordinal))
                {
                    copyOf ??= new int[n * ISeasonalLooks.Slots];
                    copies ??= new List<LodPaletteEntry>();
                    copyOf[i * ISeasonalLooks.Slots + slot] = n + copies.Count + 1;   // 0 means none
                    copies.Add(here);
                }
            }
            palette[i] = shown;
        }
        if (copies == null) return palette;

        runs = (ulong[])s.Runs.Clone();
        for (int column = 0; column < LodSection.GridSize * LodSection.GridSize; column++)
        {
            for (int j = s.ColumnStart[column]; j < s.ColumnStart[column + 1]; j++)
            {
                int pid = LodSection.RunPaletteId(runs[j]);
                if ((uint)pid >= (uint)n || s.Palette[pid].Variant == null) continue;
                int copy = copyOf![pid * ISeasonalLooks.Slots + seasonal.SlotOf(s.Palette[pid], column, s.Runs[j])];
                if (copy == 0) continue;
                runs[j] = LodSection.PackRun(copy - 1, LodSection.RunYTop(runs[j]), LodSection.RunYBottom(runs[j]));
            }
        }
        var all = new LodPaletteEntry[n + copies.Count];
        palette.CopyTo(all, 0);
        copies.CopyTo(all, n);
        return all;
    }

    /// <summary>
    /// A fruit tree's wood takes the box its captured shape names (LodFruitTrees.AxisOf): a bar
    /// along X or Z, or a pole wherever it stands. Without one it keeps the legacy pole, which the
    /// mesher draws only from the ground up.
    /// </summary>
    internal static ushort FruitWoodBox(ushort packed, string? variant)
    {
        if (LodSubBlockProfiles.First(packed) != LodSubBlockProfiles.FruitPole) return packed;
        return LodFruitTrees.AxisOf(variant) switch
        {
            'x' => LodSubBlockProfiles.Pack(LodSubBlockProfiles.FruitBarX),
            'z' => LodSubBlockProfiles.Pack(LodSubBlockProfiles.FruitBarZ),
            'y' => LodSubBlockProfiles.Pack(LodSubBlockProfiles.FruitStem),
            _ => packed,
        };
    }

    /// <param name="includeSeeThroughInVanilla">
    /// Whether the snapshot may carry <see cref="PaletteSeeThroughInVanilla"/>, a byte per entry.
    /// </param>
    public static long EstimateRetainedBytes(LodSection s, bool includeTextureSlots = true,
        bool includeWallColors = false, bool includeCrossedShapes = false,
        bool includeSeeThroughInVanilla = false) => EstimateRetainedBytes(
        s.Runs.LongLength, s.ColumnStart.LongLength, s.Captured.LongLength,
        s.SnowStateObservedBits.LongLength, s.SnowCoveredBits.LongLength,
        includeWallColors ? 3L * s.Palette.Count : s.Palette.Count,
        (includeCrossedShapes ? 2L * s.Palette.Count : s.Palette.Count)
            + (includeSeeThroughInVanilla ? s.Palette.Count : 0), s.Palette.Count,
        includeTextureSlots ? s.Palette.Count : 0);

    /// <summary>Prices a snapshot before allocation. Seasonal palette expansion and lazy arrays
    /// can be measured from the completed snapshot.</summary>
    public static long EstimateCopiedBytes(LodSection s, bool includeTextureSlots = true,
        bool includeWallColors = false, bool includeCrossedShapes = false,
        bool includeSeeThroughInVanilla = false, bool includeSeasonalRunClone = false) =>
        EstimateRetainedBytes(s, includeTextureSlots, includeWallColors, includeCrossedShapes,
            includeSeeThroughInVanilla) - s.ColumnStart.LongLength * sizeof(int)
            - (includeSeasonalRunClone ? 0 : s.Runs.LongLength * sizeof(ulong));

    static long EstimateRetainedBytes(long runs, long columnStarts, long captured,
        long snowStateObserved, long snowCovered,
        long paletteColors, long paletteFlags, long paletteTintSlots, long paletteTextureSlots)
    {
        long bytes = SaturatingMultiply(runs, sizeof(ulong));
        bytes = SaturatingAdd(bytes, SaturatingMultiply(columnStarts, sizeof(int)));
        bytes = SaturatingAdd(bytes, captured);
        bytes = SaturatingAdd(bytes, SaturatingMultiply(snowStateObserved, sizeof(ulong)));
        bytes = SaturatingAdd(bytes, SaturatingMultiply(snowCovered, sizeof(ulong)));
        bytes = SaturatingAdd(bytes, SaturatingMultiply(paletteColors, sizeof(int)));
        bytes = SaturatingAdd(bytes, paletteFlags);
        bytes = SaturatingAdd(bytes, paletteTintSlots);
        return SaturatingAdd(bytes, SaturatingMultiply(paletteTextureSlots, sizeof(ushort)));
    }

    static long SaturatingMultiply(long value, int factor) =>
        value > long.MaxValue / factor ? long.MaxValue : value * factor;

    internal static long SaturatingAdd(long left, long right) =>
        right > long.MaxValue - left ? long.MaxValue : left + right;
}

public class CaptureJob
{
    public long Epoch;
    public long CaptureSequence;
    public int Cx, Cz;
    public bool SnowStateObserved;
    /// <summary>The in-game day the chunks were read, for an observed capture (LodSeenDays); NaN otherwise.</summary>
    public double ObservedDay = double.NaN;
    /// <summary>Client calendar-jump generation snapshotted at capture acquisition (0.5.4-dev.47).</summary>
    public int JumpGeneration;
    public bool AllowFreshSnow = true;
    public required IWorldChunk?[] Chunks; // indexed by chunkY
    public required ushort[] RainMap;      // copied on the main thread

    /// <summary>
    /// Where the blocks come from. <see cref="EnumCaptureSource.Live"/> reads <see cref="Chunks"/>;
    /// <see cref="EnumCaptureSource.DirectSavegameImport"/> reads <see cref="Decoded"/> instead, and
    /// reads its saved block light whatever <see cref="SnowStateObserved"/> says.
    /// </summary>
    public EnumCaptureSource Source = EnumCaptureSource.Live;

    /// <summary>The privately decoded column a <see cref="EnumCaptureSource.DirectSavegameImport"/> job reads.</summary>
    public LodDecodedColumn? Decoded;

    /// <summary>
    /// What the column's chiselled blocks are made of, copied where the job was created
    /// (LodChiselStandIn.Collect); null when it has none. The worker records each one as its
    /// most visible material instead of as the chisel.
    /// </summary>
    public List<LodChiselRecord>? Chisels;

    /// <summary>Block ids that are reeds (<see cref="LodBlockPolicy.ReedTable"/>), shared and read-only.</summary>
    public bool[]? Reeds;

    /// <summary>Liquids and slabs by block id (<see cref="LodBlockPolicy.SubmergedSlabTable"/>), shared and read-only.</summary>
    public byte[]? SubmergedSlabs;

    /// <summary>
    /// The wet-slab variant of each liquid (<see cref="LodWetSlab.VariantTable"/>), shared and
    /// read-only; null leaves a slab at the waterline as its water, as before 0.5.4-dev.26.
    /// </summary>
    public string?[]? WetVariants;

    /// <summary>
    /// What the column's fruit tree foliage is showing, copied where the job was created
    /// (LodFruitTrees.Collect), by column-local index; null when it has none. A null variant is a
    /// crown with no leaves, which capture records as air.
    /// </summary>
    public Dictionary<int, (int BlockId, string? Variant)>? Foliage;
}

/// <summary>Runs carry raw BLOCK ids (not palette ids); the main thread remaps on apply.</summary>
public class CaptureResult
{
    public long Epoch;
    public long CaptureSequence;
    public long SectionKey;
    public int Cx, Cz;
    public bool SnowStateObserved;

    /// <summary>
    /// The job's <see cref="CaptureJob.Source"/>, carried to apply: a savegame import's snow and
    /// light are as saved, not a sighting (phase 3 keys live-only clocks to it).
    /// </summary>
    public EnumCaptureSource Source = EnumCaptureSource.Live;
    public double ObservedDay = double.NaN;
    public int JumpGeneration;
    public bool AllowFreshSnow = true;
    public required ulong[]?[] RunsByColumn; // GridSize² entries, only this chunk's quadrant filled
    public long EstimatedBytes;
    public long ReadyAtMilliseconds;

    /// <summary>
    /// For each run whose top block is a chisel recorded as its material, the chisel's own
    /// block id, keyed by LodChiselStandIn.RunKey. Apply reads the chisel's flags for the
    /// column's snow, because a snowy chisel variant is not its material. Null when none.
    /// </summary>
    public Dictionary<int, int>? StandInOriginals;

    /// <summary>
    /// The palette variant of each run that has one (LodFruitTrees), keyed by
    /// LodChiselStandIn.RunKey. Null when none.
    /// </summary>
    public Dictionary<int, string>? RunVariants;

    /// <summary>
    /// What block light reaches each column's top (<see cref="LodBlockLight"/>), by section column,
    /// or null with none. Read only with <see cref="SnowStateObserved"/> or from a savegame import:
    /// a generated peek has no lighting yet, and must not read as every lamp having gone out.
    /// </summary>
    public ushort[]? BlockLight;

    /// <summary>Blocks recorded as their material, and read chisels with no material to use.</summary>
    public int ChiselStandIns;
    public int ChiselsWithoutMaterial;
}

/// <summary>
/// Lightweight shared cancellation flag for an in-flight <see cref="MeshJob"/>. Held by both
/// the renderer's active-job table and the job itself so the renderer never retains immutable
/// input snapshots past worker completion.
/// </summary>
public sealed class MeshCancellation
{
    volatile bool superseded;

    public bool IsSuperseded => superseded;
    public void MarkSuperseded() => superseded = true;
}

public class MeshJob
{
    internal long trackedRetainedBytes;

    /// <summary>Optional cooperative cancellation flag signalled when this job is superseded.</summary>
    public MeshCancellation? Cancellation;
    internal bool IsSuperseded => Cancellation is { IsSuperseded: true };

    /// <summary>
    /// World identity captured before this immutable snapshot leaves the render thread.
    /// Queue clearing cannot stop a job already owned by a worker, so publication must reject
    /// a result whose epoch no longer matches before it touches any new-world bookkeeping.
    /// </summary>
    public long WorldEpoch;

    public long Key;

    /// <summary>
    /// Renderer-assigned, monotonic per world: which scheduling of <see cref="Key"/> this is.
    /// The result carries it back so an older completion can never release the in-flight
    /// slot of a newer job for the same key.
    /// </summary>
    public long JobId;

    /// <summary>
    /// Renderer-assigned travel demand generation active when this job was scheduled.
    /// Travel cleanup evaluates only jobs whose generation predates the latest large jump.
    /// </summary>
    public long DemandGeneration;

    /// <summary>
    /// Content identity of <see cref="Self"/> when the snapshot was taken, carried through
    /// the worker for diagnostics and correlation. Publication deliberately gates on
    /// <see cref="RenderRevision"/> instead: provenance-only snow changes advance content
    /// revisions for mip correctness without changing the mesh.
    /// </summary>
    public long ContentRevision;

    /// <summary>
    /// Identity of the complete render obligation, including neighbour-edge and render-mode
    /// changes that do not alter this section's own content.
    /// </summary>
    public long RenderRevision;

    public required SectionSnapshot Self;
    public required SectionSnapshot?[] Neighbors; // W, E, N, S, NW, NE, SW, SE
    public long EstimatedRetainedBytes;
    public long ReadyAtMilliseconds;

    /// <summary>
    /// Whether this immutable job may replace an L0 packed quad's colour with a block-texture
    /// slot. This belongs to the job, never a process-wide static: changing the saved blend
    /// setting while workers are busy must not change the format half way through a mesh.
    /// </summary>
    public bool EmitTextureSlots;

    /// <summary>
    /// Renderer-owned identity for <see cref="EmitTextureSlots"/>. A result built for an old
    /// setting is discarded and re-queued instead of being published after the player has
    /// crossed the toggle boundary.
    /// </summary>
    public long TextureModeRevision;

    /// <summary>
    /// Bit per side (W, E, N, S) whose neighbour section holds captured data we have
    /// simply not loaded into RAM yet. Those sides are NOT the frontier and must not be
    /// walled off; see LodMesher.CollectSide. The renderer re-meshes the section when
    /// the missing neighbour lands, which is what restores the real wall.
    /// </summary>
    public byte AssumedCoveredSides;

    /// <summary>
    /// Daylight reach for cave culling, in world blocks; zero leaves every cavity alone.
    /// Carried on the job rather than read from a static so that a switch flipped mid-flight
    /// cannot change the rule half way through a batch of meshes and leave the world built
    /// two different ways. See <see cref="LodCaveCull"/>.
    /// </summary>
    public int CaveCullReach;

    /// <summary>
    /// How many detail levels draw terrain slabs at their real half-block height, counting
    /// from the finest: 0 is off, 1 is level 0 alone, and anything past the deepest level is
    /// everywhere. Carried on the job for the same reason the cave reach is.
    ///
    /// Not free, and the cost lands as geometry rather than as shading. A slab beside a full
    /// block exposes the top half of that block's wall, and a half-height plane between two
    /// whole ones splits both of them - measured on the owner's slab-generated world at
    /// +32% opaque vertices at level 0 and +23% to +41% at coarser levels when every run is
    /// exact. The surface-only level-0 default measured +7.95% ordinary geometry and +7.84%
    /// clustered geometry instead. It buys the near landscape, where a half block is a step
    /// the eye can resolve and where the seam with vanilla's own smoothed ground actually is,
    /// and declines to pay for it in distant caves or where columns already span many blocks.
    /// </summary>
    public int HalfBlockLevels;

    /// <summary>
    /// Whether a block the GAME draws see-through - a crop, tall grass, a vine - may still
    /// hide the faces around it here. False is correct and is the default; true restores the
    /// behaviour before 0.3.163 for comparison.
    ///
    /// Carried on the job for the same reason the cave reach and the slab levels are: a
    /// switch flipped mid-flight must not build one half of the world by one rule and the
    /// other half by another.
    ///
    /// The cost is geometry - a top face under every crop and a wall between neighbouring
    /// ones - and all of it is sealed inside solid ground except at the vanilla seam, which
    /// is the one place it is needed. See <see cref="LodPaletteEntry.FlagCutout"/>.
    /// </summary>
    public bool CutoutBlocksCover;

    /// <summary>
    /// Brightness of a surface under n whole blocks of water, as a share of the same surface in
    /// open air, indexed by depth. Null leaves every surface at open-air brightness, which is
    /// what every build before this one drew.
    ///
    /// Handed in rather than derived here because the ramp is the world's, not a constant: a
    /// server may replace <c>SunLightLevels</c> or the maximum sun level, and both are public.
    /// The mesher runs off-thread with no world access, so the renderer resolves it once and
    /// passes the finished table. See LodMesher.SubmergedColor for why a fixed factor is exact
    /// at every time of day.
    /// </summary>
    public float[]? WaterAbsorption;

    /// <summary>
    /// How many blocks either side of a 32-block vanilla chunk plane keep one water quad per
    /// block, so the surface can carry vanilla's wave where a seam can appear. 0 merges water
    /// as before. See <see cref="LodMesher.SeamCellFor"/> for why the chunk grid is the right
    /// place and why it needs no view.
    /// </summary>
    public int WaterSeamStripBlocks;

    /// <summary>
    /// Never emit a water wall against a neighbour whose column was not captured, rather than
    /// only against an absent section. See <see cref="LodMesher.CollectSide"/>; false is the
    /// established behaviour.
    /// </summary>
    public bool SuppressUnknownWaterWalls;

    /// <summary>
    /// Apply half-block detail only to the highest solid run in each column. Water and
    /// thin cover do not disqualify the ground beneath them. This preserves outdoor terrain
    /// slabs while declining the much larger geometry cost of distant cave and overhang
    /// slabs; false retains the exact all-runs behaviour.
    /// </summary>
    public bool SurfaceHalfBlocksOnly;

    /// <summary>
    /// How leaves the snapshots mark as planes are laid out. Carried on the job for the same reason
    /// the cave reach is: a mesh built half way through a change must not mix two.
    /// </summary>
    public LodLeafShape LeafShape;

    /// <summary>
    /// Which opaque geometry representations the mesher should build. Defaults to
    /// <see cref="LodGpuGeometryRetention.All"/> so offline checks and diagnostic fixtures
    /// continue receiving every format; production mesh jobs request only the active
    /// regional format (clustered packed).
    /// </summary>
    internal LodGpuGeometryRetention OpaqueOutput = LodGpuGeometryRetention.All;

    /// <summary>
    /// Telemetry only: the key already had a live mesh when this job was scheduled, so the
    /// build replaces one rather than adding unique coverage. Never read by the mesher.
    /// </summary>
    internal bool IsReplacement;
}

public class MeshResult
{
    internal long trackedRetainedBytes;

    /// <summary>The originating job's world identity; see <see cref="MeshJob.WorldEpoch"/>.</summary>
    public long WorldEpoch;

    public long Key;

    /// <summary>The originating job's <see cref="MeshJob.JobId"/>.</summary>
    public long JobId;

    /// <summary>The originating job's <see cref="MeshJob.DemandGeneration"/>.</summary>
    public long DemandGeneration;

    public long ContentRevision;
    public long RenderRevision;

    /// <summary>
    /// The build threw: a terminal outcome carrying only the job's identity and empty
    /// geometry, so the renderer can release the in-flight slot and decide on a retry
    /// instead of stranding the key behind it forever. Never published as a mesh.
    /// </summary>
    public bool Failed;

    /// <summary>
    /// The job was cooperatively cancelled before completion because a newer obligation,
    /// texture-mode switch or world reset superseded it. Terminal and zero-byte like
    /// <see cref="Failed"/>, but never counts as an error or consumes failure retries.
    /// </summary>
    public bool Superseded;

    public required float[] Xyz;
    public required byte[] Rgba;
    public required int[] Indices;
    public int VertexCount;
    public int IndexCount;

    /// <summary>
    /// Exact 32-block cells spanned by opaque top surfaces in this result. Kept with the mesh
    /// through publication so Farseer can yield to what is actually resident, at every level.
    /// </summary>
    internal LodMeshGroundCoverage OpaqueGroundCoverage;

    /// <summary>
    /// The mean top of each 8-block cell of this section, leaves included, for terrain shadows
    /// (<see cref="LodShadowHeightField"/>); <see cref="ShadowTopsSide"/> cells a side. Null at
    /// levels whose columns are coarser than a cell.
    /// </summary>
    internal ushort[]? ShadowTops;
    internal int ShadowTopsSide;

    /// <summary>The highest top of each 2-block cell, level 0 only, for small terrain shadows (dev.18).</summary>
    internal ushort[]? FineShadowTops;
    internal int FineShadowTopsSide;

    // Exact worker-produced opaque quads for the optional Phase 7 renderer. Kept beside
    // the expanded arrays until the packed path has passed its visual/performance gates.
    public uint[] PackedOpaqueQuads = Array.Empty<uint>();
    public int PackedOpaqueQuadCount;

    /// <summary>Whether any packed opaque quad stores a texture slot instead of RGB.</summary>
    public bool HasTextureSlots;

    /// <summary>The originating job's texture-mode identity, used for stale-result rejection.</summary>
    public long TextureModeRevision;

    // Phase 8 comparison stream. Quads are split at a 4x4 section grid and stored
    // contiguously per populated cell; the accepted whole-section stream above remains
    // the control and same-frame fallback.
    public uint[] ClusteredPackedOpaqueQuads = Array.Empty<uint>();
    public int ClusteredPackedOpaqueQuadCount;
    // Exact-sized (<=16 entries), never rented from ArrayPool: ownership transfers directly
    // into LodGpuGeometryMirror.MirroredSection without cloning.
    public LodPackedCluster[] PackedOpaqueClusters = Array.Empty<LodPackedCluster>();

    // Water/translucent geometry, drawn in a second blended pass.
    public float[]? WaterXyz;
    public byte[]? WaterRgba;
    public int[]? WaterIndices;
    public int WaterVertexCount;
    public int WaterIndexCount;

    /// <summary>
    /// How tall the emitted geometry actually is, per pass. Derived in RAM from work the
    /// mesher already does, so it costs no cache blob, protocol or schema change and an
    /// old cache produces it on load like any other. See <see cref="LodHeightSpan"/>.
    /// </summary>
    public LodSectionHeights Heights;

    public long ReadyAtMilliseconds;

    /// <summary>
    /// The job's <see cref="MeshJob.AssumedCoveredSides"/>, carried back so the renderer
    /// records what this mesh guessed at against the mesh it actually installs.
    /// </summary>
    public byte AssumedCoveredSides;

    /// <summary>
    /// Whether <see cref="Xyz"/>, <see cref="Rgba"/>, <see cref="Indices"/>,
    /// <see cref="PackedOpaqueQuads"/> and the water arrays were rented from the shared array
    /// pool (0.4.131): the game's mesh threads build this way, so a mesh's output stops being
    /// garbage the moment it is uploaded. They are then longer than their counts, which every
    /// reader already goes by, and the renderer hands them back through
    /// <see cref="ReturnPooledArrays"/> once the upload has copied them.
    /// </summary>
    internal bool ArraysPooled;
    int pooledArraysReturned;

    /// <summary>
    /// Returns rented arrays to the pool and leaves this result holding empty ones, so nothing
    /// can read an array another mesh is already reusing. Owning thread, once per result.
    /// </summary>
    internal void ReturnPooledArrays()
    {
        if (!ArraysPooled || Interlocked.Exchange(ref pooledArraysReturned, 1) != 0) return;
        ArraysPooled = false;
        LodMeshArrays.Return(Xyz);
        LodMeshArrays.Return(Rgba);
        LodMeshArrays.Return(Indices);
        LodMeshArrays.Return(PackedOpaqueQuads);
        LodMeshArrays.Return(ClusteredPackedOpaqueQuads);
        LodMeshArrays.Return(WaterXyz);
        LodMeshArrays.Return(WaterRgba);
        LodMeshArrays.Return(WaterIndices);
        Xyz = Array.Empty<float>();
        Rgba = Array.Empty<byte>();
        Indices = Array.Empty<int>();
        PackedOpaqueQuads = Array.Empty<uint>();
        ClusteredPackedOpaqueQuads = Array.Empty<uint>();
        PackedOpaqueClusters = Array.Empty<LodPackedCluster>();
        WaterXyz = null;
        WaterRgba = null;
        WaterIndices = null;
    }

    /// <summary>
    /// Opaque geometry formats requested when this result was built. Used to charge accurate
    /// upload-budget bytes when expanded arrays are omitted in production.
    /// </summary>
    internal LodGpuGeometryRetention OpaqueOutput = LodGpuGeometryRetention.All;

    /// <summary>Bytes passed to the GPU, excluding unused pooled-array capacity.</summary>
    public long EstimatedUploadBytes => SectionSnapshot.SaturatingAdd(
        EstimatedOpaqueUploadBytes,
        UploadBytes(WaterVertexCount, WaterIndexCount));

    internal long ComputeRetainedBytes() => (Failed || Superseded) ? 0 :
        Xyz.LongLength * sizeof(float) + Rgba.LongLength + Indices.LongLength * sizeof(int)
        + PackedOpaqueQuads.LongLength * sizeof(uint) + ClusteredPackedOpaqueQuads.LongLength * sizeof(uint)
        + PackedOpaqueClusters.LongLength * Unsafe.SizeOf<LodPackedCluster>()
        + (WaterXyz?.LongLength ?? 0) * sizeof(float) + (WaterRgba?.LongLength ?? 0)
        + (WaterIndices?.LongLength ?? 0) * sizeof(int)
        + ((ShadowTops?.LongLength ?? 0) + (FineShadowTops?.LongLength ?? 0)) * sizeof(ushort);

    long EstimatedOpaqueUploadBytes =>
        OpaqueOutput.HasFlag(LodGpuGeometryRetention.Expanded)
            ? UploadBytes(VertexCount, IndexCount)
            : OpaqueOutput.HasFlag(LodGpuGeometryRetention.ClusteredPacked)
                ? EstimatedClusteredPackedOpaqueBytes
                : OpaqueOutput.HasFlag(LodGpuGeometryRetention.Packed)
                    ? EstimatedPackedOpaqueBytes
                    : 0;

    public long EstimatedPackedOpaqueBytes =>
        LodPackedQuadFormat.Bytes(PackedOpaqueQuadCount);

    public long EstimatedClusteredPackedOpaqueBytes =>
        LodPackedQuadFormat.Bytes(ClusteredPackedOpaqueQuadCount);

    static long UploadBytes(int vertexCount, int indexCount)
    {
        long vertices = Math.Max(0, vertexCount);
        long indices = Math.Max(0, indexCount);
        long vertexBytes = vertices > long.MaxValue / 16 ? long.MaxValue : vertices * 16;
        long indexBytes = indices > long.MaxValue / sizeof(int)
            ? long.MaxValue : indices * sizeof(int);
        return SectionSnapshot.SaturatingAdd(vertexBytes, indexBytes);
    }
}

/// <summary>
/// The background thread: converts chunk block data into RLE columns (capture) and
/// sections into vertex data (meshing). Capture jobs take priority - meshes are only
/// as good as the data beneath them. All game-state access is via refs the main
/// thread handed over; chunk reads are guarded against concurrent disposal.
/// </summary>
public class LodWorker : IDisposable
{
    const int ChunkSize = GlobalConstants.ChunkSize;

    readonly ConcurrentQueue<CaptureJob> captureJobs = new();
    readonly ConcurrentQueue<MeshJob> meshJobs = new();
    readonly ConcurrentQueue<MipJob> mipJobs = new();
    readonly ConcurrentQueue<CaptureResult> captureResults = new();
    public readonly ConcurrentQueue<MeshResult> MeshResults = new();
    public readonly ConcurrentQueue<MipResult> MipResults = new();
    int activeCaptures;
    long outstandingMeshBytes;
    int activeOrQueuedMeshes;
    long pendingMeshBytes;
    long pendingMeshResultBytes;

    /// <summary>Wakes the capture thread. One job, one thread, so auto-reset is right.</summary>
    readonly AutoResetEvent captureSignal = new(false);

    /// <summary>
    /// One permit per queued mesh job, so N waiting threads wake for N jobs. An
    /// AutoResetEvent would wake exactly one however many were queued.
    /// </summary>
    readonly SemaphoreSlim meshSignal = new(0);
    readonly AutoResetEvent mipSignal = new(false);

    readonly Thread captureThread;
    readonly Thread mipThread;
    readonly Thread[] meshThreads;
    readonly System.Func<MeshJob, MeshResult> buildMesh;
    readonly object meshPublishLock = new();
    bool meshOutputClosed;
    volatile bool running = true;

    /// <summary>
    /// Mesh builders. Meshing reads only immutable SectionSnapshots - the reason the
    /// snapshot discipline exists - so it parallelises with no locking. Capture does not
    /// get the same treatment: it reads live IWorldChunk objects the engine owns, and
    /// multiplying that by a thread count multiplies the risk for no comparable gain.
    ///
    /// Capture and mip each have one dedicated worker as well. The control reserves
    /// four processors before clamping, with at least one mesh worker for progress.
    /// The eight-worker trial is limited to clients with at least 16 logical processors.
    /// </summary>
    internal static int ResolveMeshWorkerCount(int processorCount, bool isClient, int? overrideCount = null)
    {
        // A positive benchmark override may use up to 16 workers, bounded by the processor count.
        if (overrideCount is int count && count > 0)
            return Math.Clamp(count, 1, Math.Max(1, Math.Min(processorCount, 16)));
        return isClient && processorCount >= 16 ? 8 : Math.Clamp(processorCount - 4, 1, 6);
    }

    static int? ReadMeshWorkerOverride() =>
        int.TryParse(Environment.GetEnvironmentVariable("VINTAGEHORIZONS_MESH_WORKERS"), out int count)
            ? count : null;

    public int MeshThreads => meshThreads.Length;

    // Include the job currently owned by the worker so producer backpressure cannot
    // briefly admit a 25th retained capture while that job is between the two queues.
    public int PendingCaptures => captureJobs.Count + Volatile.Read(ref activeCaptures);
    public int PendingCaptureResults => captureResults.Count;
    public long PendingCaptureResultBytes =>
        captureResults.Sum(result => result.EstimatedBytes);
    public long OldestCaptureResultAgeMs => captureResults.TryPeek(out CaptureResult? oldest)
        ? Math.Max(0, Environment.TickCount64 - oldest.ReadyAtMilliseconds)
        : 0;
    public int PendingMeshes => meshJobs.Count;
    public long PendingMeshBytes => Math.Max(0, Volatile.Read(ref pendingMeshBytes));
    public long OldestMeshAgeMs => meshJobs.TryPeek(out MeshJob? oldestMesh)
        ? Math.Max(0, Environment.TickCount64 - oldestMesh.ReadyAtMilliseconds)
        : 0;
    public int PendingMeshResults => MeshResults.Count;
    public long PendingMeshResultBytes => Math.Max(0, Volatile.Read(ref pendingMeshResultBytes));
    public long OutstandingMeshBytes => Math.Max(0, Volatile.Read(ref outstandingMeshBytes));
    public int ActiveOrQueuedMeshes => Math.Max(0, Volatile.Read(ref activeOrQueuedMeshes));
    public long OldestMeshResultAgeMs => MeshResults.TryPeek(out MeshResult? oldestResult)
        ? Math.Max(0, Environment.TickCount64 - oldestResult.ReadyAtMilliseconds)
        : 0;
    public int PendingMips => mipJobs.Count;

    public int CaptureErrors;
    public int MeshErrors;
    public int MipErrors;

    /// <summary>First swallowed exception of each kind, for soak-log diagnosis.</summary>
    public string? FirstCaptureError;
    public string? FirstMeshError;
    public string? FirstMipError;

    public LodWorker() : this(isClient: false) { }

    internal LodWorker(bool isClient) : this(job => LodMesher.BuildMesh(job, pooledOutput: true),
        ResolveMeshWorkerCount(Environment.ProcessorCount, isClient, isClient ? ReadMeshWorkerOverride() : null)) { }

    internal LodWorker(System.Func<MeshJob, MeshResult> buildMesh, int? meshThreadCount = null)
    {
        this.buildMesh = buildMesh;
        captureThread = new Thread(CaptureLoop)
        {
            Name = "dodenslandscapes-capture",
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
        };
        captureThread.Start();

        // Mip construction is CPU-heavy but reads only immutable snapshots. Keeping it
        // off both capture and mesh queues prevents a propagation burst from delaying
        // newly explored columns or every visible mesh behind it.
        mipThread = new Thread(MipLoop)
        {
            Name = "dodenslandscapes-mip",
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal,
        };
        mipThread.Start();

        meshThreads = new Thread[meshThreadCount ?? ResolveMeshWorkerCount(Environment.ProcessorCount, isClient: false)];
        busy = new LodWorkerBusyLedger(meshThreads.Length);
        for (int i = 0; i < meshThreads.Length; i++)
        {
            int workerIndex = i;
            meshThreads[i] = new Thread(() =>
            {
                meshWorkerIndex = workerIndex;
                currentLedger = busy;
                MeshLoop();
            })
            {
                Name = "dodenslandscapes-mesh-" + i,
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
            };
            meshThreads[i].Start();
        }
    }

    public void EnqueueCapture(CaptureJob job)
    {
        captureJobs.Enqueue(job);
        captureSignal.Set();
    }

    public void EnqueueMesh(MeshJob job)
    {
        lock (meshPublishLock)
        {
            if (meshOutputClosed) return;
            long bytes = Math.Max(0, job.EstimatedRetainedBytes);
            job.trackedRetainedBytes = bytes;
            Interlocked.Increment(ref activeOrQueuedMeshes);
            Interlocked.Add(ref outstandingMeshBytes, bytes);
            Interlocked.Add(ref pendingMeshBytes, bytes);
            meshJobs.Enqueue(job);
            meshSignal.Release();
        }
        NoteOutstandingHighWater();
    }

    internal bool TryTakeMeshResult([NotNullWhen(true)] out MeshResult? result)
    {
        if (!MeshResults.TryDequeue(out result)) return false;
        Interlocked.Add(ref pendingMeshResultBytes, -result.EstimatedUploadBytes);
        return true;
    }

    internal void ReleaseMeshResult(MeshResult result)
    {
        Interlocked.Add(ref outstandingMeshBytes, -Interlocked.Exchange(ref result.trackedRetainedBytes, 0));
        result.ReturnPooledArrays();
    }

    public void EnqueueMip(MipJob job)
    {
        mipJobs.Enqueue(job);
        mipSignal.Set();
    }

    public bool TryPeekCaptureResult(out CaptureResult result) =>
        captureResults.TryPeek(out result!);

    public bool TryTakeCaptureResult(out CaptureResult result)
    {
        return captureResults.TryDequeue(out result!);
    }

    public void ClearCaptureResults() => captureResults.Clear();

    /// <summary>
    /// Drop queued/results from the world being closed. A job already executing may still
    /// publish later; its world epoch makes the next world reject it.
    /// </summary>
    public void ClearMeshWork()
    {
        while (meshJobs.TryDequeue(out MeshJob? droppedJob))
        {
            long bytes = Interlocked.Exchange(ref droppedJob.trackedRetainedBytes, 0);
            Interlocked.Add(ref pendingMeshBytes, -bytes);
            Interlocked.Add(ref outstandingMeshBytes, -bytes);
            Interlocked.Decrement(ref activeOrQueuedMeshes);
        }
        while (TryTakeMeshResult(out MeshResult? dropped))
            ReleaseMeshResult(dropped);
    }

    /// <summary>
    /// Drop queued/results from the world being closed. A job already executing may
    /// still publish later; its epoch makes the next world reject it.
    /// </summary>
    public void ClearMipWork()
    {
        mipJobs.Clear();
        MipResults.Clear();
    }

    // Separate loops, not one. The old shared loop drained EVERY queued capture before
    // taking a single mesh job, so exploring - which is exactly when new terrain most needs
    // drawing - starved meshing and left coarse parents on screen for minutes.

    void CaptureLoop()
    {
        while (running)
        {
            bool didWork = false;
            while (captureJobs.TryDequeue(out CaptureJob? job))
            {
                didWork = true;
                Interlocked.Increment(ref activeCaptures);
                try
                {
                    CaptureResult? result = Capture(job);
                    if (result != null) captureResults.Enqueue(result);
                }
                catch (Exception e)
                {
                    // Chunk disposed mid-read or similar; the column re-enqueues on its next ChunkDirty.
                    Interlocked.Increment(ref CaptureErrors);
                    Interlocked.CompareExchange(ref FirstCaptureError, e.ToString(), null);
                }
                finally
                {
                    Interlocked.Decrement(ref activeCaptures);
                }
            }

            if (!didWork) captureSignal.WaitOne(250);
        }
    }

    /// <summary>This mesh thread's slot in the busy ledger, set once when the thread starts.</summary>
    [ThreadStatic] static int meshWorkerIndex;

    void MeshLoop()
    {
        int workerIndex = meshWorkerIndex;
        while (running)
        {
            // Timed wait rather than indefinite, so shutdown never depends on a permit.
            if (!meshSignal.Wait(250)) continue;
            if (!meshJobs.TryDequeue(out MeshJob? job)) continue;
            Interlocked.Add(ref pendingMeshBytes, -job.trackedRetainedBytes);
            // Busy spans exclude the semaphore wait and the dequeue: only the build and its
            // publication count, so idle-while-installs-queued stays measurable.
            busy.BeginJob(workerIndex, job.WorldEpoch, System.Diagnostics.Stopwatch.GetTimestamp());
            try
            {
                ProcessMeshJob(job, buildMesh);
            }
            finally
            {
                busy.EndJob(workerIndex, System.Diagnostics.Stopwatch.GetTimestamp());
            }
        }
    }

    // ---------------------------------------------------------------- join telemetry

    readonly LodWorkerBusyLedger busy;

    /// <summary>
    /// The current telemetry epoch's counters. A reset publishes a brand-new object; a job only
    /// ever increments the object it captured after checking that object's epoch against its
    /// own, so an old-world job can never touch the new epoch's counts and nothing is ever zeroed.
    /// </summary>
    WorkerEpochCounters epochCounters = new(long.MinValue);

    /// <summary>Completions from a world other than the counters' (monotonic, never reset).</summary>
    long lateEpochCompletions;

    /// <summary>This mesh thread's ledger; null on any other thread (tests, offline meshing).</summary>
    [ThreadStatic] static LodWorkerBusyLedger? currentLedger;

    /// <summary>The calling mesh thread's job enters its cave-cull phase at <paramref name="nowTicks"/>.</summary>
    internal static void BeginCurrentJobCave(long nowTicks) => currentLedger?.BeginCave(meshWorkerIndex, nowTicks);

    /// <summary>The calling mesh thread's job returns to its mesh phase at <paramref name="nowTicks"/>.</summary>
    internal static void EndCurrentJobCave(long nowTicks) => currentLedger?.EndCave(meshWorkerIndex, nowTicks);

    enum MeshJobOutcome { Built, Cancelled, Failed }

    void NoteCompletion(MeshJob job, MeshJobOutcome outcome) =>
        RecordCompletion(Volatile.Read(ref epochCounters), job.WorldEpoch, LodWorld.KeyLevel(job.Key),
            job.IsReplacement,
            outcome == MeshJobOutcome.Cancelled, outcome == MeshJobOutcome.Failed);

    /// <summary>
    /// Records one completion into <paramref name="counters"/>, the object the caller captured,
    /// only when it belongs to <paramref name="jobEpoch"/>; otherwise it is a late completion.
    /// </summary>
    internal void RecordCompletion(WorkerEpochCounters counters, long jobEpoch, int level,
        bool replacement, bool cancelled, bool failed)
    {
        if (counters.Epoch != jobEpoch)
        {
            Interlocked.Increment(ref lateEpochCompletions);
            return;
        }
        if (cancelled) { Interlocked.Increment(ref counters.Cancelled); return; }
        if (failed) { Interlocked.Increment(ref counters.Failed); return; }
        if ((uint)level < (uint)counters.CompletionsByLevel.Length)
            Interlocked.Increment(ref counters.CompletionsByLevel[level]);
        if (replacement) Interlocked.Increment(ref counters.Replacement);
        else Interlocked.Increment(ref counters.Unique);
    }

    /// <summary>The current epoch's counters (telemetry and checks).</summary>
    internal WorkerEpochCounters CurrentEpochCounters => Volatile.Read(ref epochCounters);

    /// <summary>
    /// Publishes a fresh counters object for <paramref name="worldEpoch"/> unless the current one
    /// already belongs to it. The old object is abandoned, never cleared.
    /// </summary>
    internal WorkerEpochCounters BeginTelemetryEpoch(long worldEpoch)
    {
        WorkerEpochCounters current = Volatile.Read(ref epochCounters);
        if (current.Epoch == worldEpoch) return current;
        var fresh = new WorkerEpochCounters(worldEpoch);
        Interlocked.Exchange(ref epochCounters, fresh);
        return fresh;
    }

    /// <summary>Running maximum of outstanding mesh bytes in the current epoch's counters (CAS, never lowered).</summary>
    void NoteOutstandingHighWater()
    {
        WorkerEpochCounters counters = Volatile.Read(ref epochCounters);
        long now = Volatile.Read(ref outstandingMeshBytes);
        long seen = Volatile.Read(ref counters.HighWaterBytes);
        while (now > seen)
        {
            long previous = Interlocked.CompareExchange(ref counters.HighWaterBytes, now, seen);
            if (previous == seen) break;
            seen = previous;
        }
    }

    /// <summary>
    /// One interval of the 250 ms join timeline: every mesh and cave span of
    /// <paramref name="worldEpoch"/> intersected with [<paramref name="windowStartTicks"/>,
    /// <paramref name="windowEndTicks"/>] (Stopwatch ticks), and completion counts since the
    /// previous sample. A new epoch publishes fresh counters. High water is the epoch's running
    /// maximum. Single caller (main thread); it only reads shared counters, never writes them.
    /// </summary>
    internal LodWorkerBusySample SampleWorkerBusy(long windowStartTicks, long windowEndTicks, long worldEpoch)
    {
        WorkerEpochCounters counters = BeginTelemetryEpoch(worldEpoch);
        if (!ReferenceEquals(counters, sampledCounters))
        {
            // The sampler's own baseline; the counters object itself is never zeroed.
            sampledCounters = counters;
            Array.Clear(lastCompletions);
            lastUnique = lastReplacement = lastCancelled = lastFailed = 0;
        }
        LodWorkerBusyLedger.Interval interval = busy.Sample(windowStartTicks, windowEndTicks, worldEpoch);

        var byLevel = new int[counters.CompletionsByLevel.Length];
        for (int i = 0; i < byLevel.Length; i++)
        {
            long total = Interlocked.Read(ref counters.CompletionsByLevel[i]);
            byLevel[i] = (int)(total - lastCompletions[i]);
            lastCompletions[i] = total;
        }
        static int Delta(ref long counter, ref long last)
        {
            long total = Interlocked.Read(ref counter);
            int delta = (int)(total - last);
            last = total;
            return delta;
        }
        long highWater = Math.Max(Interlocked.Read(ref counters.HighWaterBytes), OutstandingMeshBytes);
        return new LodWorkerBusySample(
            interval.WindowTicks, interval.MeshTicks, interval.CaveTicks, interval.ActiveWorkers,
            MeshThreads, byLevel,
            Delta(ref counters.Unique, ref lastUnique), Delta(ref counters.Replacement, ref lastReplacement),
            Delta(ref counters.Cancelled, ref lastCancelled), Delta(ref counters.Failed, ref lastFailed),
            Delta(ref lateEpochCompletions, ref lastLate),
            highWater, PendingMeshes, OldestMeshAgeMs, interval.SkippedWorkers);
    }

    // Sampler-owned baselines.
    WorkerEpochCounters? sampledCounters;
    readonly long[] lastCompletions = new long[LodWorld.MaxLevel + 1];
    long lastUnique, lastReplacement, lastCancelled, lastFailed, lastLate;

    /// <summary>
    /// Builds one job and publishes exactly one result for it: the mesh, or - when the build
    /// throws - a terminal <see cref="MeshResult.Failed"/> outcome carrying the job's identity.
    /// Dropping the job instead left the renderer's in-flight slot held forever, which blocks
    /// every later dirty obligation for that key.
    /// </summary>
    void ProcessMeshJob(MeshJob job, System.Func<MeshJob, MeshResult> build)
    {
        try
        {
            MeshResult result;
            if (job.IsSuperseded)
            {
                result = SupersededMeshResult(job);
            }
            else
            {
                try
                {
                    result = build(job);
                }
                catch (Exception e)
                {
                    // Snapshot inconsistency; the renderer decides whether to retry.
                    Interlocked.Increment(ref MeshErrors);
                    Interlocked.CompareExchange(ref FirstMeshError, e.ToString(), null);
                    result = FailedMeshResult(job);
                }
            }

            long resultBytes = result.ComputeRetainedBytes();
            result.trackedRetainedBytes = resultBytes;
            long jobBytes = Interlocked.Exchange(ref job.trackedRetainedBytes, 0);
            Interlocked.Add(ref outstandingMeshBytes, resultBytes - jobBytes);
            NoteOutstandingHighWater();
            // Counted before publication, so a consumer that has seen the result sees its count.
            NoteCompletion(job, result.Superseded ? MeshJobOutcome.Cancelled
                : result.Failed ? MeshJobOutcome.Failed
                : MeshJobOutcome.Built);
            PublishMeshResult(result);
        }
        finally
        {
            Interlocked.Decrement(ref activeOrQueuedMeshes);
        }
    }

    /// <summary>
    /// A terminal cooperative-cancellation outcome for <paramref name="job"/>: identity only,
    /// empty unpooled arrays and zero counts, so the owning thread releases the slot cleanly
    /// without treating cancellation as a build fault.
    /// </summary>
    internal static MeshResult SupersededMeshResult(MeshJob job) => new()
    {
        WorldEpoch = job.WorldEpoch,
        Key = job.Key,
        JobId = job.JobId,
        DemandGeneration = job.DemandGeneration,
        ContentRevision = job.ContentRevision,
        RenderRevision = job.RenderRevision,
        TextureModeRevision = job.TextureModeRevision,
        AssumedCoveredSides = job.AssumedCoveredSides,
        Superseded = true,
        Xyz = Array.Empty<float>(),
        Rgba = Array.Empty<byte>(),
        Indices = Array.Empty<int>(),
        ArraysPooled = false,
        OpaqueOutput = job.OpaqueOutput,
        ReadyAtMilliseconds = Environment.TickCount64,
    };

    /// <summary>
    /// A terminal failure outcome for <paramref name="job"/>: identity only, empty unpooled
    /// arrays (so <see cref="MeshResult.ReturnPooledArrays"/> is a no-op) and zero counts.
    /// </summary>
    internal static MeshResult FailedMeshResult(MeshJob job) => new()
    {
        WorldEpoch = job.WorldEpoch,
        Key = job.Key,
        JobId = job.JobId,
        DemandGeneration = job.DemandGeneration,
        ContentRevision = job.ContentRevision,
        RenderRevision = job.RenderRevision,
        TextureModeRevision = job.TextureModeRevision,
        AssumedCoveredSides = job.AssumedCoveredSides,
        Failed = true,
        Xyz = Array.Empty<float>(),
        Rgba = Array.Empty<byte>(),
        Indices = Array.Empty<int>(),
        ArraysPooled = false,
        OpaqueOutput = job.OpaqueOutput,
        ReadyAtMilliseconds = Environment.TickCount64,
    };

    /// <summary>
    /// Enqueues a finished mesh result unless shutdown has closed the queue, in which case
    /// any rented arrays are returned immediately so an in-flight build finishing after
    /// <see cref="Dispose"/> never strands pooled buffers.
    /// </summary>
    internal void PublishMeshResult(MeshResult result)
    {
        bool accepted;
        lock (meshPublishLock)
        {
            accepted = !meshOutputClosed;
            if (accepted)
            {
                Interlocked.Add(ref pendingMeshResultBytes, result.EstimatedUploadBytes);
                MeshResults.Enqueue(result);
            }
        }
        if (!accepted) ReleaseMeshResult(result);
    }

    void MipLoop()
    {
        while (running)
        {
            bool didWork = false;
            while (mipJobs.TryDequeue(out MipJob? job))
            {
                didWork = true;
                try
                {
                    MipResults.Enqueue(LodMip.BuildResult(job));
                }
                catch (Exception e)
                {
                    Interlocked.Increment(ref MipErrors);
                    Interlocked.CompareExchange(ref FirstMipError, e.ToString(), null);
                    // Always return the identity so the owning thread releases the
                    // in-flight slot and leaves the dirty obligation retryable.
                    MipResults.Enqueue(new MipResult
                    {
                        Epoch = job.Epoch,
                        ChildKey = job.ChildKey,
                        ChildRevision = job.ChildRevision,
                        RunsByParentColumn = new ulong[]?[LodSection.GridSize * LodSection.GridSize],
                        SnowStateObservedBits = new ulong[LodSection.SnowStateObservedWordCount],
                        SnowCoveredBits = new ulong[LodSection.SnowStateObservedWordCount],
                        ChildPalette = job.Palette,
                        Failed = true,
                    });
                }
            }

            if (!didWork) mipSignal.WaitOne(250);
        }
    }

    // ---- Capture: chunk column → RLE columns with raw block ids ----

    /// <summary>
    /// Internal so the fast checks can drive it over proxy chunks; nothing else calls it.
    /// A live or peek job walks its engine chunks; a savegame import walks its privately decoded
    /// column. Both go through the one walk below, so they cannot drift apart.
    /// </summary>
    internal static CaptureResult? Capture(CaptureJob job)
    {
        if (job.Source == EnumCaptureSource.DirectSavegameImport)
        {
            return job.Decoded is { } decoded ? CaptureCore(job, new DecodedColumnSource(decoded)) : null;
        }
        return CaptureCore(job, new LiveChunkColumnSource(job.Chunks, job.RainMap));
    }

    /// <summary>
    /// The vertical walk, generic over where blocks are read from. <typeparamref name="TSource"/>
    /// is always a struct, so each source gets its own compiled walk with the reads inlined.
    /// </summary>
    static CaptureResult? CaptureCore<TSource>(CaptureJob job, TSource source)
        where TSource : struct, IColumnBlockSource
    {
        const int step = LodSection.ColumnStepBlocks;
        const int colsPerChunk = ChunkSize / step;

        int colOffsetX = Net.LodWorldGenSections.ChunkColumnOffset(job.Cx);
        int colOffsetZ = Net.LodWorldGenSections.ChunkColumnOffset(job.Cz);

        // Rented (0.4.131): the owning thread hands it back once the capture is applied.
        ulong[]?[] batch = LodMeshArrays.RentColumnBatch();
        var runs = new List<ulong>(24);
        bool anyColumn = false;
        long estimatedBytes = 0;

        // A chiselled block is recorded as the material that shows most (LodChiselStandIn),
        // here where runs are built, so a run splits wherever the material changes and the
        // palette never sees the chisel at all.
        Dictionary<int, (int Chisel, int StandIn)>? standIns =
            LodChiselStandIn.Resolve(job.Chisels, out int chiselsWithoutMaterial);
        Dictionary<int, int>? standInOriginals = null;
        int chiselStandIns = 0;
        Dictionary<int, string>? runVariants = null;
        ushort[]? blockLight = null;

        // Rain map values can sit at/above map height on freshly streamed columns
        // (uninitialized sentinel) - clamp so the y walk stays inside the chunk stack.
        int maxY = source.MaxY;

        // A generated peek has no lighting; a live sighting and a saved column do.
        bool readLight = job.SnowStateObserved || job.Source == EnumCaptureSource.DirectSavegameImport;

        for (int cz = 0; cz < colsPerChunk; cz++)
        {
            for (int cx = 0; cx < colsPerChunk; cx++)
            {
                int lx = cx * step;
                int lz = cz * step;
                int startY = Math.Min(source.RainHeight(lx, lz), maxY);
                if (startY <= 0)
                {
                    // A rain height of 0 can hide terrain (or be genuinely empty). Scan the stack:
                    // an incomplete one is never taken for air.
                    if (!source.TryFindHighestOccupiedY(lx, lz, out int foundY)) continue;
                    if (foundY <= 0)
                    {
                        batch[LodSection.ColumnIndex(colOffsetX + cx, colOffsetZ + cz)] = Array.Empty<ulong>();
                        anyColumn = true;
                        continue;
                    }
                    startY = Math.Min(foundY, maxY);
                }

                // The rain map ends under a reed; the reed is one block taller than the ground.
                if (startY < maxY && source.TryReadSolid(lx, startY + 1, lz, out int above)
                    && IsReed(job, above))
                {
                    startY++;
                }

                int col = LodSection.ColumnIndex(colOffsetX + cx, colOffsetZ + cz);

                // The cell above the top block is the one its top face is lit from.
                int lightY = Math.Min(startY + 1, maxY);
                if (readLight && source.TryReadLight(lx, lightY, lz, out ushort word, out int saturation))
                {
                    ushort light = LodBlockLight.FromChunkLight(word, saturation);
                    if (light != 0)
                        (blockLight ??= new ushort[LodSection.GridSize * LodSection.GridSize])[col] = light;
                }

                runs.Clear();
                int currentBlock = 0;
                int currentChisel = 0; // the chisel under the run's top block, when it stands in
                string? currentVariant = null;
                int runTop = 0;
                bool complete = true;
                // Whether the cell above held liquid as the game stores it, whatever the run made
                // of it: a waterline slab keeps its cell but is still water to the cell below.
                bool liquidAboveCell = false;

                for (int y = startY; y >= 1; y--)
                {
                    if (!source.TryReadFluidOrSolid(lx, y, lz, out int blockId))
                    {
                        complete = false;
                        break;
                    }

                    // A reed in water shares its cell with the water, and that read answers the
                    // water. A run holds one block per cell, so the reed goes in the air above
                    // and the water keeps its cell: replacing it would cut a hole in the surface.
                    // Asked only where a run changes, so a deep sea costs one extra read.
                    if (job.Reeds != null && blockId != currentBlock && currentBlock == 0)
                    {
                        // The chunk just read: a disposed one answers 0, as the game's read does.
                        source.TryReadSolid(lx, y, lz, out int solid);
                        if (solid != blockId && IsReed(job, solid))
                        {
                            AddRun(runs, solid, y + 2, y + 1, col, 0, null,
                                ref standInOriginals, ref runVariants);
                        }
                    }

                    // The waterline: the first cell of liquid with no liquid resting on it. A slab
                    // there shares its cell with the water's surface, and the game fills the slab's
                    // top half with it. The slab takes the cell and carries its liquid as a variant,
                    // which the mesher draws over that half (LodWetSlab, owner, 2026-12-03). Asked
                    // once per surface, whatever lies below it.
                    string? wetVariant = null;
                    bool liquidHere = job.SubmergedSlabs is { } liquids && Has(liquids, blockId, LodBlockPolicy.LiquidBit);
                    bool waterline = liquidHere && !liquidAboveCell;
                    liquidAboveCell = liquidHere;
                    if (waterline && job.WetVariants is { } wetVariants
                        && job.SubmergedSlabs is { } surfaceTable
                        && blockId < wetVariants.Length && wetVariants[blockId] is { } wet)
                    {
                        source.TryReadSolid(lx, y, lz, out int solid);
                        if (Has(surfaceTable, solid, LodBlockPolicy.SubmergedHalfBit))
                        {
                            blockId = solid;
                            wetVariant = wet;
                        }
                    }

                    // Only while the block is still the chisel that was read: one replaced
                    // since the job was created keeps whatever is there now.
                    int chisel = 0;
                    if (standIns != null
                        && standIns.TryGetValue(LodChiselStandIn.IndexOf(lx, y, lz), out var standIn)
                        && standIn.Chisel == blockId)
                    {
                        chisel = blockId;
                        blockId = standIn.StandIn;
                        chiselStandIns++;
                    }

                    // Two trees touching are two runs of one block. A block replaced since the job
                    // was created keeps whatever is there now.
                    string? variant = wetVariant;
                    if (variant == null && job.Foliage != null
                        && job.Foliage.TryGetValue(LodChiselStandIn.IndexOf(lx, y, lz), out var foliage)
                        && foliage.BlockId == blockId)
                    {
                        variant = foliage.Variant;
                        // A bare or dead crown is a few twigs in the game (LodFruitTwigs), and
                        // a variant-less one, which no capture makes since 0.5.4-dev.38, nothing.
                        if (variant == null) blockId = 0;
                    }

                    // A slab under water shares its cell with the water, and the read above
                    // answers the water, so the sea floor lost its slabs. Where a run of liquid
                    // ends, the solid half of its last cell is asked once: a slab there takes
                    // the cell, drawn half a block tall like vanilla's (owner, 2026-12-03).
                    // Only while liquid stays above it, in this run or the one resting on it
                    // (flowing water splits a body into runs): a run holds one block per cell,
                    // and the slab must not take a shallow shelf's only water (the waterline
                    // probe above gives that one to the slab, marked wet).
                    if (blockId != currentBlock && job.SubmergedSlabs is { } submerged
                        && Has(submerged, currentBlock, LodBlockPolicy.LiquidBit)
                        && (runTop > y + 2
                            || (runs.Count > 0 && LodSection.RunYBottom(runs[^1]) == runTop
                                && (Has(submerged, LodSection.RunPaletteId(runs[^1]), LodBlockPolicy.LiquidBit)
                                    || IsWetRun(runVariants, col, runs[^1]))))
                        && source.TryReadSolid(lx, y + 1, lz, out int floorSolid))
                    {
                        if (Has(submerged, floorSolid, LodBlockPolicy.SubmergedHalfBit))
                        {
                            if (runTop > y + 2)
                            {
                                AddRun(runs, currentBlock, runTop, y + 2, col, currentChisel, currentVariant,
                                    ref standInOriginals, ref runVariants);
                            }
                            currentBlock = floorSolid;
                            currentChisel = 0;
                            currentVariant = null;
                            runTop = y + 2;
                        }
                    }

                    if (blockId != currentBlock || !ReferenceEquals(variant, currentVariant))
                    {
                        if (currentBlock != 0)
                        {
                            AddRun(runs, currentBlock, runTop, y + 1, col, currentChisel, currentVariant,
                                ref standInOriginals, ref runVariants);
                        }
                        currentBlock = blockId;
                        currentChisel = chisel;
                        currentVariant = variant;
                        runTop = y + 1;
                    }
                }

                if (!complete) continue;
                if (currentBlock != 0)
                {
                    AddRun(runs, currentBlock, runTop, 1, col, currentChisel, currentVariant,
                        ref standInOriginals, ref runVariants);
                }

                ulong[] capturedRuns = runs.ToArray();
                batch[col] = capturedRuns;
                estimatedBytes += capturedRuns.LongLength * sizeof(ulong);
                anyColumn = true;
            }
        }

        if (!anyColumn)
        {
            LodMeshArrays.ReturnColumnBatch(batch);
            return null;
        }

        return new CaptureResult
        {
            Epoch = job.Epoch,
            CaptureSequence = job.CaptureSequence,
            SectionKey = Net.LodWorldGenSections.KeyForChunk(job.Cx, job.Cz),
            Cx = job.Cx,
            Cz = job.Cz,
            SnowStateObserved = job.SnowStateObserved,
            Source = job.Source,
            ObservedDay = job.ObservedDay,
            JumpGeneration = job.JumpGeneration,
            AllowFreshSnow = job.AllowFreshSnow,
            RunsByColumn = batch,
            EstimatedBytes = estimatedBytes,
            ReadyAtMilliseconds = Environment.TickCount64,
            StandInOriginals = standInOriginals,
            RunVariants = runVariants,
            BlockLight = blockLight,
            ChiselStandIns = chiselStandIns,
            ChiselsWithoutMaterial = chiselsWithoutMaterial,
        };
    }

    static bool Has(byte[] table, int blockId, byte bit) =>
        blockId > 0 && blockId < table.Length && (table[blockId] & bit) != 0;

    /// <summary>A waterline slab already recorded (LodWetSlab): its cell holds the water's surface.</summary>
    static bool IsWetRun(Dictionary<int, string>? runVariants, int col, ulong run) =>
        runVariants != null
        && runVariants.TryGetValue(LodChiselStandIn.RunKey(col, LodSection.RunYTop(run)), out string? v)
        && LodWetSlab.IsWet(v);

    static bool IsReed(CaptureJob job, int blockId) =>
        job.Reeds is { } reeds && blockId > 0 && blockId < reeds.Length && reeds[blockId];

    /// <summary>
    /// Append a run, remembering the chisel beneath its top block when that block stands in
    /// for one: the apply step reads the chisel's own flags for the column's snow. A run's
    /// palette variant travels the same way, runs holding only a block id.
    /// </summary>
    static void AddRun(List<ulong> runs, int blockId, int yTop, int yBottom, int col, int chisel,
        string? variant, ref Dictionary<int, int>? standInOriginals,
        ref Dictionary<int, string>? runVariants)
    {
        runs.Add(LodSection.PackRun(blockId, yTop, yBottom));
        if (chisel != 0)
        {
            (standInOriginals ??= new Dictionary<int, int>())[LodChiselStandIn.RunKey(col, yTop)] = chisel;
        }
        if (variant != null)
        {
            (runVariants ??= new Dictionary<int, string>())[LodChiselStandIn.RunKey(col, yTop)] = variant;
        }
    }

    public void Dispose()
    {
        running = false;
        lock (meshPublishLock)
        {
            meshOutputClosed = true;
        }
        ClearMeshWork();
        captureSignal.Set();
        mipSignal.Set();
        meshSignal.Release(meshThreads.Length);

        captureThread.Join(2000);
        mipThread.Join(2000);
        foreach (Thread t in meshThreads) t.Join(2000);

        captureSignal.Dispose();
        mipSignal.Dispose();
        meshSignal.Dispose();
    }
}

/// <summary>One interval of mesh-worker activity for the join timeline (telemetry only).</summary>
internal readonly record struct LodWorkerBusySample(
    long WindowTicks,
    long MeshTicks,
    long CaveTicks,
    int ActiveWorkers,
    int Workers,
    int[] CompletionsByLevel,
    int UniqueBuilds,
    int ReplacementBuilds,
    int Cancellations,
    int Failures,
    int LateEpochCompletions,
    long HighWaterBytes,
    int QueuedJobs,
    long OldestQueuedMs,
    int SkippedWorkers = 0)
{
    static double Ms(long ticks) => ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
    /// <summary>Mesh plus cave time inside the window.</summary>
    public long BusyTicks => MeshTicks + CaveTicks;
    public double WindowMs => Ms(WindowTicks);
    public double BusyMs => Ms(BusyTicks);
    /// <summary>Cave-cull spans intersected with the window.</summary>
    public double CaveMs => Ms(CaveTicks);
    /// <summary>Mesh-phase spans (build and publication, not cave culling) intersected with the window.</summary>
    public double MeshMs => Ms(MeshTicks);
    public double CapacityMs => WindowMs * Workers;
    public double IdleMs => Math.Max(0, CapacityMs - BusyMs);
}

/// <summary>
/// The completion counters of one telemetry epoch (Interlocked fields). A reset publishes a new
/// instance rather than zeroing this one, so a job that captured an older instance can only
/// ever write into that abandoned object.
/// </summary>
internal sealed class WorkerEpochCounters
{
    public readonly long Epoch;
    public readonly long[] CompletionsByLevel = new long[LodWorld.MaxLevel + 1];
    public long Unique, Replacement, Cancelled, Failed, HighWaterBytes;

    public WorkerEpochCounters(long epoch) => Epoch = epoch;
}

/// <summary>
/// Per-worker phase spans on the monotonic Stopwatch clock. Each worker keeps a fixed ring of
/// <see cref="SpansPerWorker"/> completed spans (start, end, cave or mesh, world epoch) plus its
/// active span. A job runs as mesh, then cave while <c>LodCaveCull.Prepare</c> runs, then mesh
/// again; each switch closes one span and opens the next, so cave time is recorded as it happens,
/// never subtracted afterwards. A sample intersects every span of its epoch with the window
/// [start, end] it is given, so a job finishing before a late poll is still split exactly at the
/// window boundary and nothing is counted twice across adjacent windows.
///
/// Each worker's slot is a seqlock: the single writer makes the sequence odd while it edits. The
/// reader retries at most <see cref="MaxReadSpins"/> times and then skips that worker for the
/// interval (reported as <see cref="Interval.SkippedWorkers"/>), so the render thread never spins
/// unboundedly. A worker that completes more spans than the ring holds between two samples
/// loses the oldest ones (an undercount, never an overcount). Writers: one mesh thread per slot.
/// Reader: one sampling thread.
/// </summary>
internal sealed class LodWorkerBusyLedger
{
    public const int SpansPerWorker = 128;
    public const int MaxReadSpins = 64;

    sealed class Slot
    {
        public int Seq;
        public readonly long[] Start = new long[SpansPerWorker];
        public readonly long[] End = new long[SpansPerWorker];
        public readonly long[] Epoch = new long[SpansPerWorker];
        public readonly bool[] Cave = new bool[SpansPerWorker];
        /// <summary>Spans ever written; the ring holds the last min(Count, SpansPerWorker).</summary>
        public int Count;
        public bool Active;
        public long ActiveStart;
        public bool ActiveCave;
        public long ActiveEpoch;
    }

    internal readonly record struct Interval(long WindowTicks, long MeshTicks, long CaveTicks,
        int ActiveWorkers, int SkippedWorkers = 0)
    {
        public long BusyTicks => MeshTicks + CaveTicks;
    }

    readonly Slot[] slots;

    public LodWorkerBusyLedger(int workers)
    {
        int n = Math.Max(1, workers);
        slots = new Slot[n];
        for (int i = 0; i < n; i++) slots[i] = new Slot();
    }

    public int Workers => slots.Length;

    /// <summary>Test hook: makes reads of <paramref name="worker"/> see a write in progress until released.</summary>
    internal void HoldWriteForTest(int worker) => Interlocked.Increment(ref slots[worker].Seq);

    static void Open(Slot s) => Interlocked.Increment(ref s.Seq);   // odd: write in progress
    static void Close(Slot s) => Interlocked.Increment(ref s.Seq);  // even: published

    static void Push(Slot s, long start, long end, bool cave, long epoch)
    {
        if (end <= start) return;
        int i = s.Count % SpansPerWorker;
        s.Start[i] = start;
        s.End[i] = end;
        s.Cave[i] = cave;
        s.Epoch[i] = epoch;
        s.Count = s.Count == int.MaxValue ? SpansPerWorker : s.Count + 1;
    }

    /// <summary>The worker started a job of <paramref name="worldEpoch"/>: a mesh span opens.</summary>
    public void BeginJob(int worker, long worldEpoch, long nowTicks)
    {
        if ((uint)worker >= (uint)slots.Length) return;
        Slot s = slots[worker];
        Open(s);
        if (s.Active) Push(s, s.ActiveStart, nowTicks, s.ActiveCave, s.ActiveEpoch);
        s.Active = true;
        s.ActiveStart = nowTicks;
        s.ActiveCave = false;
        s.ActiveEpoch = worldEpoch;
        Close(s);
    }

    /// <summary>The active job switches to its cave phase: its mesh span closes, a cave span opens.</summary>
    public void BeginCave(int worker, long nowTicks) => SwitchPhase(worker, nowTicks, cave: true);

    /// <summary>The active job leaves its cave phase: its cave span closes, a mesh span opens.</summary>
    public void EndCave(int worker, long nowTicks) => SwitchPhase(worker, nowTicks, cave: false);

    void SwitchPhase(int worker, long nowTicks, bool cave)
    {
        if ((uint)worker >= (uint)slots.Length) return;
        Slot s = slots[worker];
        if (!s.Active || s.ActiveCave == cave) return;
        Open(s);
        Push(s, s.ActiveStart, nowTicks, s.ActiveCave, s.ActiveEpoch);
        s.ActiveStart = nowTicks;
        s.ActiveCave = cave;
        Close(s);
    }

    /// <summary>The worker's current job ended (built, cancelled or failed): its active span closes.</summary>
    public void EndJob(int worker, long nowTicks)
    {
        if ((uint)worker >= (uint)slots.Length) return;
        Slot s = slots[worker];
        if (!s.Active) return;
        Open(s);
        Push(s, s.ActiveStart, nowTicks, s.ActiveCave, s.ActiveEpoch);
        s.Active = false;
        s.ActiveCave = false;
        Close(s);
    }

    static long Overlap(long start, long end, long windowStart, long windowEnd) =>
        Math.Max(0, Math.Min(end, windowEnd) - Math.Max(start, windowStart));

    /// <summary>
    /// One worker's mesh and cave ticks of <paramref name="epoch"/> inside the window, read
    /// tear-free; false when the writer held the slot through every bounded retry.
    /// </summary>
    static bool TryRead(Slot s, long windowStart, long windowEnd, long epoch,
        out long mesh, out long cave, out bool active)
    {
        for (int attempt = 0; attempt < MaxReadSpins; attempt++)
        {
            int before = Volatile.Read(ref s.Seq);
            if ((before & 1) == 0)
            {
                long m = 0, c = 0;
                int held = Math.Min(s.Count, SpansPerWorker);
                for (int k = 0; k < held; k++)
                {
                    if (s.Epoch[k] != epoch) continue;
                    long overlap = Overlap(s.Start[k], s.End[k], windowStart, windowEnd);
                    if (s.Cave[k]) c += overlap; else m += overlap;
                }
                bool isActive = s.Active && s.ActiveEpoch == epoch;
                if (isActive)
                {
                    long overlap = Overlap(s.ActiveStart, windowEnd, windowStart, windowEnd);
                    if (s.ActiveCave) c += overlap; else m += overlap;
                }
                Interlocked.MemoryBarrier();
                if (Volatile.Read(ref s.Seq) == before)
                {
                    mesh = m;
                    cave = c;
                    active = isActive;
                    return true;
                }
            }
            Thread.SpinWait(4);
        }
        mesh = cave = 0;
        active = false;
        return false;
    }

    /// <summary>
    /// Mesh and cave time of <paramref name="worldEpoch"/> in [<paramref name="windowStartTicks"/>,
    /// <paramref name="windowEndTicks"/>]. A worker's total is at most the window; a worker whose
    /// slot could not be read within the retry limit contributes nothing and is counted as skipped.
    /// </summary>
    public Interval Sample(long windowStartTicks, long windowEndTicks, long worldEpoch)
    {
        long window = Math.Max(0, windowEndTicks - windowStartTicks);
        if (window == 0) return new Interval(0, 0, 0, 0);
        long meshTotal = 0, caveTotal = 0;
        int activeWorkers = 0, skipped = 0;
        for (int w = 0; w < slots.Length; w++)
        {
            if (!TryRead(slots[w], windowStartTicks, windowEndTicks, worldEpoch,
                    out long mesh, out long cave, out bool active))
            {
                skipped++;
                continue;
            }
            if (active) activeWorkers++;
            // One worker's spans never overlap, so this only guards a clock anomaly.
            if (mesh + cave > window)
            {
                cave = Math.Min(cave, window);
                mesh = window - cave;
            }
            meshTotal += mesh;
            caveTotal += cave;
        }
        return new Interval(window, meshTotal, caveTotal, activeWorkers, skipped);
    }
}


/// <summary>
/// The season's looks for a level-0 section being copied for meshing (LodFruitSeasonView,
/// 0.5.4-dev.42). A run takes its look from its slot: the vanilla chunk column it stands in, and
/// whether this client saw that very run there (LodSeenDays), as quadrant * 2 + seen.
/// </summary>
public interface ISeasonalLooks
{
    public const int Slots = 8;

    /// <summary>The slot of one run of an entry with a variant, in a column of the section.</summary>
    int SlotOf(LodPaletteEntry entry, int column, ulong run);

    /// <summary>What an entry shows in a slot, or null to keep it as captured.</summary>
    LodPaletteEntry? Resolve(LodPaletteEntry entry, int slot);
}
