namespace VintageHorizons.Checks;

public static class DrainBudgetChecks
{
    public static void Run(Check c)
    {
        c.True(typeof(LodDrainBudget).IsValueType,
            "per-frame drain budgets do not allocate a heap object");

        var productionDefault = new LodDrainBudget();
        c.True(productionDefault.TryStart(1), "the production parameterless budget admits its first item");
        c.True(productionDefault.TryStart(1), "the production parameterless budget has an initialized clock");
        PipelinePresets(c);

        long now = 100;
        var bytes = new LodDrainBudget(100, now, 10, () => now);
        c.True(bytes.TryStart(80), "the first ordinary item starts");
        c.False(bytes.TryStart(30), "an item that crosses the byte ceiling waits");
        c.True(bytes.TryStart(20), "an item that exactly fills the byte ceiling starts");
        c.Eq(2, bytes.Items, "only admitted items are counted");
        c.Eq(100L, bytes.Bytes, "admitted estimates accumulate exactly");

        now = 111;
        c.False(bytes.TryStart(0), "elapsed time stops later items even when they are empty");

        var oversized = new LodDrainBudget(100, 0, 10, () => 1000);
        c.True(oversized.TryStart(500), "an oversized oldest item still makes progress");
        c.False(oversized.TryStart(0), "nothing follows an oversized item in the same drain");

        var learnedLate = new LodDrainBudget(100, 0, 10, () => 0);
        c.True(learnedLate.TryStart(0), "work with an unknown size can start");
        learnedLate.AddBytes(150);
        c.Eq(150L, learnedLate.Bytes, "size learned during work is recorded");
        c.False(learnedLate.TryStart(0), "late-discovered oversize stops the next item");

        var negative = new LodDrainBudget(100, 0, 10, () => 0);
        c.True(negative.TryStart(-1), "a defensive negative estimate is treated as zero");
        negative.AddBytes(-1);
        c.Eq(0L, negative.Bytes, "a defensive negative measured size is ignored");

        var section = new LodSection
        {
            Runs = new ulong[2],
            PendingPaletteCodes = new string[] { "stone", null! },
        };
        section.Palette.Add(default);
        long expected = section.ColumnStart.LongLength * sizeof(int)
            + section.Runs.LongLength * sizeof(ulong)
            + section.Captured.LongLength
            + section.SnowStateObservedBits.LongLength * sizeof(ulong)
            + section.SnowCoveredBits.LongLength * sizeof(ulong)
            + 12
            + (24 + "stone".Length * sizeof(char))
            + 24;
        c.Eq(expected, section.EstimatedContentBytes,
            "section byte estimates include arrays, palette entries, and pending codes");

        section.Runs = new ulong[3];
        section.FindOrAddPaletteEntry(blockId: 1, color: 2, flags: 3);
        long expectedSnapshot = section.Runs.LongLength * sizeof(ulong)
            + section.ColumnStart.LongLength * sizeof(int)
            + section.Captured.LongLength
            + section.SnowStateObservedBits.LongLength * sizeof(ulong)
            + section.SnowCoveredBits.LongLength * sizeof(ulong)
            // Colour, flags, tint slot, and the two-byte texture slot the block texture
            // table indexes with.
            + section.Palette.Count * (sizeof(int) + 2L + sizeof(ushort));
        c.Eq(expectedSnapshot, SectionSnapshot.EstimateRetainedBytes(section),
            "mesh snapshot estimates include shared and copied array payloads");
        c.Eq(expectedSnapshot, SectionSnapshot.Of(section).EstimatedRetainedBytes,
            "pre-snapshot and completed-snapshot estimates agree");

        long expectedPlainSnapshot = expectedSnapshot
            - section.Palette.Count * sizeof(ushort);
        SectionSnapshot plainSnapshot = SectionSnapshot.Of(section, includeTextureSlots: false);
        c.Eq(expectedPlainSnapshot,
            SectionSnapshot.EstimateRetainedBytes(section, includeTextureSlots: false),
            "an off-pipeline snapshot estimate excludes the texture-slot array");
        c.Eq(0, plainSnapshot.PaletteTextureSlots.Length,
            "an off-pipeline snapshot does not copy derived texture slots");
        c.Eq(expectedPlainSnapshot, plainSnapshot.EstimatedRetainedBytes,
            "the off-pipeline estimate matches the completed snapshot");

        long sharedBytes = section.Runs.LongLength * sizeof(ulong) + section.ColumnStart.LongLength * sizeof(int);
        c.Eq(expectedSnapshot - sharedBytes, SectionSnapshot.EstimateCopiedBytes(section),
            "a snapshot reservation excludes shared runs and offsets");
        c.Eq(expectedPlainSnapshot - sharedBytes, plainSnapshot.EstimatedCopiedBytes,
            "a completed snapshot counts the arrays it actually copied");
        SeasonalSnapshotBytes(c);

        var meshResult = new MeshResult
        {
            Xyz = Array.Empty<float>(),
            Rgba = Array.Empty<byte>(),
            Indices = Array.Empty<int>(),
            VertexCount = 10,
            IndexCount = 20,
            WaterVertexCount = 30,
            WaterIndexCount = 40,
        };
        c.Eq(880L, meshResult.EstimatedUploadBytes,
            "mesh upload estimates use live vertex and index counts for both passes");
        meshResult.Xyz = new float[64];
        meshResult.Rgba = new byte[80];
        meshResult.Indices = new int[40];
        meshResult.PackedOpaqueQuads = new uint[24];
        meshResult.ClusteredPackedOpaqueQuads = new uint[36];
        meshResult.PackedOpaqueClusters = new LodPackedCluster[3];
        meshResult.WaterXyz = new float[120];
        meshResult.WaterRgba = new byte[160];
        meshResult.WaterIndices = new int[80];
        meshResult.ShadowTops = new ushort[25];
        meshResult.FineShadowTops = new ushort[81];
        c.Eq(4L * (64 + 40 + 24 + 36 + 120 + 80) + 80 + 160 + 3 * 36 + 2 * (25 + 81),
            meshResult.ComputeRetainedBytes(), "mesh retention includes allocated capacities for every array");
        meshResult.Failed = true;
        c.Eq(0L, meshResult.ComputeRetainedBytes(), "a terminal failure counts no retained payload");

        c.Eq(long.MaxValue, SectionSnapshot.SaturatingAdd(long.MaxValue - 1, 2),
            "mesh byte accounting saturates instead of wrapping");
        c.True(LodTerrainRenderer.MeshSnapshotMaxBytesPerFrame > 0
            && LodTerrainRenderer.MeshSnapshotMaxMillisecondsPerFrame > 0,
            "mesh snapshot production has byte and elapsed-time ceilings");
        c.True(LodTerrainRenderer.MeshUploadMaxBytesPerFrame > 0
            && LodTerrainRenderer.MeshUploadMaxMillisecondsPerFrame > 0,
            "mesh result upload has byte and elapsed-time ceilings");
    }

    static void SeasonalSnapshotBytes(Check c)
    {
        var section = new LodSection();
        int pid = section.FindOrAddPaletteEntry(1, 0, 0, variant: "cherry:bare");
        ulong[] run = { LodSection.PackRun(pid, 8, 0) };
        section.SetColumn(0, run);
        section.SetColumn(1, run);

        var plain = SectionSnapshot.Of(section);
        var singleLook = SectionSnapshot.Of(section, seasonal: new SeasonalLooks(false));
        c.True(ReferenceEquals(section.Runs, singleLook.Runs), "a uniform seasonal look keeps shared runs");
        c.Eq(plain.EstimatedCopiedBytes, singleLook.EstimatedCopiedBytes,
            "asking about seasons alone does not charge a run clone");

        var split = SectionSnapshot.Of(section, seasonal: new SeasonalLooks(true),
            wallColors: _ => (0, 0), crossedShapes: _ => 0, nonTerrainShadow: new[] { false, true },
            seeThroughInVanilla: new[] { false, true }, subBlocks: new ushort[] { 0, 1 });
        c.False(ReferenceEquals(section.Runs, split.Runs), "different seasonal looks clone the runs");
        c.True(ReferenceEquals(section.ColumnStart, split.ColumnStart), "column offsets stay shared");
        c.Eq(plain.EstimatedCopiedBytes + run.LongLength * 2 * sizeof(ulong) + 8 + 2 * (8 + 1 + 1 + 1 + 2),
            split.EstimatedCopiedBytes, "a split charges the run clone, extra palette entry and optional arrays");
        c.Eq(plain.EstimatedCopiedBytes + section.Runs.LongLength * sizeof(ulong),
            SectionSnapshot.EstimateCopiedBytes(section, includeSeasonalRunClone: true),
            "a known seasonal clone can be included in the reservation");
    }

    sealed class SeasonalLooks(bool split) : ISeasonalLooks
    {
        public int SlotOf(LodPaletteEntry entry, int column, ulong run) => split ? column : 0;

        public LodPaletteEntry? Resolve(LodPaletteEntry entry, int slot)
        {
            if (slot == 0) return null;
            entry.Variant = "cherry:bloom";
            return entry;
        }
    }

    static void PipelinePresets(Check c)
    {
        const long sectionBytes = 394 * 1024;
        var cases = new[]
        {
            (LodPipelineTickBudgets.ClientDefault,
                new LodPipelineTickBudgets(8, 512 << 10, 2.0, 3, 12, 512 << 10, 2.0, 4 << 20, 2.0), 1),
            (LodPipelineTickBudgets.ServerLiveSingleplayer,
                new LodPipelineTickBudgets(8, 2 << 20, 2.0, 6, 24, 2 << 20, 2.0, 2 << 20, 2.0), 5),
            (LodPipelineTickBudgets.ServerLiveDedicated,
                new LodPipelineTickBudgets(16, 6 << 20, 2.0, 8, 24, 4 << 20, 2.0, 6 << 20, 2.0), 15),
            (LodPipelineTickBudgets.ServerPaused,
                new LodPipelineTickBudgets(16, 8 << 20, 4.0, 12, 32, 6 << 20, 4.0, 8 << 20, 4.0), 16),
        };
        foreach (var (preset, expected, sections) in cases)
        {
            c.Eq(expected, preset, $"preset for a {sections}-snapshot drain has the expected limits");
            long tick = 0;
            long deadline = (long)(preset.SnapshotMaxMs * 1_000);
            var budget = new LodDrainBudget(preset.SnapshotMaxBytes, tick, deadline, () => tick);
            while (budget.Items < preset.SnapshotsPerTick && budget.TryStart(sectionBytes)) { }
            c.Eq(sections, budget.Items, "394 KiB snapshots stop at the byte or count cap");

            budget = new LodDrainBudget(preset.SnapshotMaxBytes, tick, deadline, () => tick);
            c.True(budget.TryStart(1), "an ordinary snapshot starts before the deadline");
            tick = deadline;
            c.False(budget.TryStart(1), "the time cap stops the drain with bytes and count to spare");

            budget = new LodDrainBudget(preset.SnapshotMaxBytes, 0, deadline, () => tick);
            c.True(budget.TryStart(preset.SnapshotMaxBytes + 1), "an oversized first snapshot still makes progress");
            c.False(budget.TryStart(1), "a later snapshot waits after the oversized first item");
        }
    }
}
