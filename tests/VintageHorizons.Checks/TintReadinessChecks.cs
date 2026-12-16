using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace VintageHorizons.Checks;

public static class TintReadinessChecks
{
    public static void Run(Check c)
    {
        LateSlotBypassesCadence(c);
        MeshWaitsForEveryUsedSlot(c);
        FrostIdentityDoesNotLeak(c);
        ReservedUnmappedFrostSlotStaysReadyAndFlagged(c);
        LeafNoiseScaleSeparatesSlots(c);
        CompleteRefreshPrefixLeavesLaterSlotsUnready(c);
        IdleLateSlotSamplesSuffixWithoutClimateRebuild(c);
        MidClimateSlotSampledWithoutShiftingRowsAndEarlyPublishes(c);
        StartupBudgetBatchesUnitsCouplesPublishAndResetsCursors(c);
    }

    static void LateSlotBypassesCadence(Check c)
    {
        const long cadence = 30_000;

        c.True(!LodTintRegistry.RefreshDue(
                initialized: true,
                hasUnreadySlots: false,
                elapsedMilliseconds: 1_000,
                intervalMilliseconds: cadence),
            "a stable published table keeps the ordinary 30-second cadence");
        c.True(LodTintRegistry.RefreshDue(
                initialized: true,
                hasUnreadySlots: true,
                elapsedMilliseconds: 1_000,
                intervalMilliseconds: cadence),
            "a tint registered after publication bypasses the 30-second cadence");
        c.True(LodTintRegistry.RefreshDue(
                initialized: false,
                hasUnreadySlots: false,
                elapsedMilliseconds: 0,
                intervalMilliseconds: cadence),
            "a fresh world samples its tint table immediately");
        c.True(LodTintRegistry.RefreshDue(
                initialized: true,
                hasUnreadySlots: false,
                elapsedMilliseconds: cadence,
                intervalMilliseconds: cadence),
            "the stable table still refreshes when its ordinary cadence expires");
    }

    static void MeshWaitsForEveryUsedSlot(Check c)
    {
        var section = new LodSection();
        section.Palette.Add(new LodPaletteEntry { TintSlot = LodTintRegistry.SlotNone });
        section.Palette.Add(new LodPaletteEntry { TintSlot = 1 });
        section.Palette.Add(new LodPaletteEntry { TintSlot = 3 });

        c.True(!LodTintRegistry.SectionTintsReady(section, readySlotCount: 3),
            "a mesh waits when any used registered tint has not been published");
        c.True(LodTintRegistry.SectionTintsReady(section, readySlotCount: 4),
            "the mesh becomes eligible when every used registered tint is published");

        section.Palette.Add(new LodPaletteEntry { TintSlot = LodTintRegistry.MaxSlots });
        c.True(LodTintRegistry.SectionTintsReady(section, readySlotCount: 4),
            "an unencodable tint agrees with the mesher's identity-tint fallback");

        var plain = new LodSection();
        plain.Palette.Add(new LodPaletteEntry { TintSlot = LodTintRegistry.SlotNone });
        c.True(LodTintRegistry.SectionTintsReady(plain, readySlotCount: 1),
            "untinted terrain does not wait for climate sampling");
    }

    static void FrostIdentityDoesNotLeak(Check c)
    {
        var map = new ColorMap();
        Block Plain(bool frostable) => new()
        {
            ClimateColorMap = "shared",
            ClimateColorMapResolved = map,
            Frostable = frostable,
        };

        var registry = new LodTintRegistry();
        int ordinary = registry.SlotFor(Plain(false), LodUntintedShare.None);
        int frosted = registry.SlotFor(Plain(true), LodUntintedShare.None);
        c.True(ordinary != frosted,
            "blocks sharing colour maps cannot borrow each other's frostable state");
        c.Eq(frosted, registry.SlotFor(Plain(true), LodUntintedShare.None),
            "the frostable material identity is stable across equivalent blocks");

        registry.AssignPages(new LodClimateMapPages(), new LodSeasonMapPages());
        registry.CompleteRefresh();
        int ordinaryFlags = registry.SlotTable[
            LodTintRegistry.SlotTableTexel(ordinary, LodTintRegistry.PageRow)] & 0xFF;
        int frostedFlags = registry.SlotTable[
            LodTintRegistry.SlotTableTexel(frosted, LodTintRegistry.PageRow)] & 0xFF;
        c.Eq(0, ordinaryFlags & 2,
            "an ordinary slot publishes no frostable material flag");
        c.Eq(2, frostedFlags & 2,
            "a frostable slot publishes the flag consumed by the terrain shader");
    }

    static void ReservedUnmappedFrostSlotStaysReadyAndFlagged(Check c)
    {
        var registry = new LodTintRegistry();
        c.Eq(LodTintRegistry.FirstDynamicSlot, registry.SlotCount,
            "registry starts with reserved identity (0) and unmapped-frost (1) slots");
        c.Eq(LodTintRegistry.FirstDynamicSlot, registry.ReadySlotCount,
            "both static slots are ready from construction");
        c.False(registry.HasUnreadySlots,
            "static slots never stall initial meshing");

        void CheckSlotOne(string stage)
        {
            int pageWord = registry.SlotTable[
                LodTintRegistry.SlotTableTexel(LodTintRegistry.SlotFrostableUnmapped, LodTintRegistry.PageRow)];
            int fallbackWord = registry.SlotTable[
                LodTintRegistry.SlotTableTexel(LodTintRegistry.SlotFrostableUnmapped, LodTintRegistry.FallbackRow)];
            c.Eq(LodClimateMapPages.NoPage, (pageWord >> 16) & 0xFF, $"slot 1 has NoPage climate ({stage})");
            c.Eq(LodSeasonMapPages.NoPage, (pageWord >> 8) & 0xFF, $"slot 1 has NoPage season ({stage})");
            c.Eq(LodTintRegistry.FlagFrostable | LodTintRegistry.FlagUnmappedFrost, pageWord & 0xFF,
                $"slot 1 carries frostable + unmapped-frost flags ({stage})");
            c.Eq(unchecked((int)0xFFFFFFFF), fallbackWord, $"slot 1 keeps white fallback ({stage})");
            int u = LodTintRegistry.SlotFrostableUnmapped * 4;
            c.Eq(LodTintRegistry.FlagFrostable | LodTintRegistry.FlagUnmappedFrost,
                (int)MathF.Round(registry.PageUniforms[u + 2] * 255f),
                $"slot 1 uniform mirror matches page flags ({stage})");
            c.Eq(1f, registry.FallbackUniforms[u + 0], $"slot 1 fallback uniform stays white ({stage})");
        }

        CheckSlotOne("construction");
        registry.AssignPages(new LodClimateMapPages(), new LodSeasonMapPages());
        registry.CompleteRefresh();
        CheckSlotOne("after AssignPages and CompleteRefresh");

        registry.InvalidateReadiness();
        c.Eq(LodTintRegistry.FirstDynamicSlot, registry.ReadySlotCount,
            "InvalidateReadiness keeps static slot 1 ready");

        var unmappedSection = new LodSection();
        unmappedSection.Palette.Add(new LodPaletteEntry { TintSlot = LodTintRegistry.SlotNone });
        unmappedSection.Palette.Add(new LodPaletteEntry { TintSlot = LodTintRegistry.SlotFrostableUnmapped });
        c.True(registry.SectionTintsReady(unmappedSection),
            "sections using only SlotNone and SlotFrostableUnmapped never wait for climate refresh");

        var frostableCrop = new Block { Code = new AssetLocation("game", "crop-rye-1"), Frostable = true };
        var plainStone = new Block { Code = new AssetLocation("game", "rock-granite"), Frostable = false };
        var frostableWoodWithUnusedMap = new Block
        {
            Code = new AssetLocation("game", "fruittreebranch"),
            Frostable = true,
            ClimateColorMap = "climatePlantTint",
            ClimateColorMapResolved = new ColorMap(),
        };

        // Install a plant tint donor and verify mapless BlockSapling (e.g. wild bamboo shoots)
        // takes SlotFrostableUnmapped instead of inheriting the donor's colour map.
        var plantDonor = new Block
        {
            Code = new AssetLocation("game", "tallfern"),
            ClimateColorMap = "climatePlantTint",
            ClimateColorMapResolved = new ColorMap(),
            Frostable = true,
            BlockMaterial = EnumBlockMaterial.Plant,
        };
        registry.PlantTintFallback = plantDonor;
        var bambooShoots = new Vintagestory.GameContent.BlockSapling
        {
            Code = new AssetLocation("game", "sapling-greenbambooshoots-free"),
            BlockMaterial = EnumBlockMaterial.Plant,
            Frostable = true,
        };
        var croton = new Vintagestory.GameContent.BlockPlant
        {
            Code = new AssetLocation("game", "flower-croton-small-crimson-green"),
            BlockMaterial = EnumBlockMaterial.Plant,
            Frostable = true,
        };
        var rafflesia = new Vintagestory.GameContent.BlockPlant
        {
            Code = new AssetLocation("game", "flower-rafflesia-red"),
            BlockMaterial = EnumBlockMaterial.Plant,
            Frostable = true,
        };
        var deadCrop = new Vintagestory.GameContent.BlockDeadCrop
        {
            Code = new AssetLocation("game", "deadcrop"),
            BlockMaterial = EnumBlockMaterial.Plant,
            Frostable = true,
        };

        int slotsBefore = registry.SlotCount;
        c.Eq(LodTintRegistry.SlotFrostableUnmapped, registry.PeekSlot(frostableCrop, LodUntintedShare.None),
            "PeekSlot resolves mapless frostable blocks to slot 1 without mutating");
        c.Eq(LodTintRegistry.SlotFrostableUnmapped, registry.PeekSlot(bambooShoots, LodUntintedShare.None),
            "PeekSlot resolves mapless frostable saplings (bamboo shoots) to slot 1 even with a plant donor installed");
        c.Eq(LodTintRegistry.SlotFrostableUnmapped, registry.PeekSlot(croton, LodUntintedShare.None),
            "PeekSlot resolves full-colour croton to slot 1 even with a plant donor installed");
        c.Eq(LodTintRegistry.SlotFrostableUnmapped, registry.PeekSlot(rafflesia, LodUntintedShare.None),
            "PeekSlot resolves full-colour rafflesia to slot 1 even with a plant donor installed");
        c.Eq(LodTintRegistry.SlotFrostableUnmapped, registry.PeekSlot(deadCrop, LodUntintedShare.None),
            "PeekSlot resolves dead crop to slot 1 even with a plant donor installed");
        c.Eq(slotsBefore, registry.SlotCount, "PeekSlot does not allocate slots");
        c.Eq(LodTintRegistry.SlotFrostableUnmapped, registry.SlotFor(frostableCrop, LodUntintedShare.None),
            "SlotFor resolves mapless frostable blocks to slot 1");
        c.Eq(LodTintRegistry.SlotFrostableUnmapped, registry.SlotFor(bambooShoots, LodUntintedShare.None),
            "SlotFor resolves mapless frostable saplings (bamboo shoots) to slot 1 instead of PlantTintFallback");
        c.Eq(LodTintRegistry.SlotFrostableUnmapped, registry.SlotFor(croton, LodUntintedShare.None),
            "SlotFor resolves full-colour croton to slot 1 instead of PlantTintFallback");
        c.Eq(LodTintRegistry.SlotFrostableUnmapped, registry.SlotFor(rafflesia, LodUntintedShare.None),
            "SlotFor resolves full-colour rafflesia to slot 1 instead of PlantTintFallback");
        c.Eq(LodTintRegistry.SlotFrostableUnmapped, registry.SlotFor(deadCrop, LodUntintedShare.None),
            "SlotFor resolves dead crop to slot 1 instead of PlantTintFallback");
        c.Eq(LodTintRegistry.SlotNone, registry.SlotFor(plainStone, LodUntintedShare.None),
            "mapless unfrostable blocks stay on SlotNone");
        c.Eq(LodTintRegistry.SlotFrostableUnmapped, registry.UnmappedSlotFor(frostableWoodWithUnusedMap),
            "UnmappedSlotFor ignores unused block maps and honours Frostable");
        c.Eq(LodTintRegistry.SlotNone, registry.UnmappedSlotFor(plainStone),
            "UnmappedSlotFor returns SlotNone when Frostable is false");
        c.Eq(slotsBefore, registry.SlotCount,
            "mapless frostable blocks consume zero dynamic slots");

        string[] lines = registry.Describe(null!, frostableCrop, LodTintRegistry.SlotFrostableUnmapped,
            LodUntintedShare.None, 0, 110, 0).ToArray();
        c.True(lines.Length == 1 && lines[0].Contains("frostable unmapped", StringComparison.Ordinal)
                && !lines[0].Contains('<') && !lines[0].Contains('>'),
            "Describe reports slot 1 cleanly with no VTML-breaking angle brackets");
    }

    static void LeafNoiseScaleSeparatesSlots(Check c)
    {
        var climateMap = new ColorMap();
        var seasonMap = new ColorMap();
        var sedge = new Block
        {
            ClimateColorMap = "climateDarkerPlantTint",
            SeasonColorMap = "seasonalFoliage",
            ClimateColorMapResolved = climateMap,
            SeasonColorMapResolved = seasonMap,
            Frostable = true,
            BlockMaterial = EnumBlockMaterial.Plant,
        };
        var orangeFoliage = new Block
        {
            ClimateColorMap = "climateDarkerPlantTint",
            SeasonColorMap = "seasonalFoliage",
            ClimateColorMapResolved = climateMap,
            SeasonColorMapResolved = seasonMap,
            Frostable = true,
            BlockMaterial = EnumBlockMaterial.Leaves,
        };

        var registry = new LodTintRegistry();
        int sedgeSlot = registry.SlotFor(sedge, LodUntintedShare.None);
        int orangeSlot = registry.SlotFor(orangeFoliage, LodUntintedShare.None);
        c.True(sedgeSlot != orangeSlot,
            "leaves and ground plants sharing a seasonal map get separate slots for leaf-scale noise");
        c.Eq(orangeSlot, registry.PeekSlot(orangeFoliage, LodUntintedShare.None),
            "PeekSlot matches SlotFor across leaf-material separation");

        registry.AssignPages(new LodClimateMapPages(), new LodSeasonMapPages());
        registry.CompleteRefresh();
        int sedgeFlags = registry.SlotTable[
            LodTintRegistry.SlotTableTexel(sedgeSlot, LodTintRegistry.PageRow)] & 0xFF;
        int orangeFlags = registry.SlotTable[
            LodTintRegistry.SlotTableTexel(orangeSlot, LodTintRegistry.PageRow)] & 0xFF;
        c.Eq(LodTintRegistry.FlagFrostable, sedgeFlags, "ground plant gets frostable without leaves flag");
        c.Eq(LodTintRegistry.FlagLeaves | LodTintRegistry.FlagFrostable, orangeFlags,
            "fruit tree foliage gets both leaves and frostable flags");
    }

    static Block MakeTintedBlock(string climateName, string? seasonName = null)
    {
        var climateMap = new ColorMap { Pixels = new int[256 * 256], OuterSize = new Size2i(256, 256) };
        ColorMap? seasonMap = seasonName != null
            ? new ColorMap
            {
                Pixels = new int[LodSeasonMapPages.PageWidth * LodSeasonMapPages.PageHeight],
                OuterSize = new Size2i(LodSeasonMapPages.PageWidth, LodSeasonMapPages.PageHeight),
            }
            : null;
        return new Block
        {
            ClimateColorMap = climateName,
            ClimateColorMapResolved = climateMap,
            SeasonColorMap = seasonName,
            SeasonColorMapResolved = seasonMap,
            Frostable = true,
        };
    }

    static void CompleteRefreshPrefixLeavesLaterSlotsUnready(Check c)
    {
        var registry = new LodTintRegistry();
        var climatePages = new LodClimateMapPages();
        var seasonPages = new LodSeasonMapPages();
        int slotA = registry.SlotFor(MakeTintedBlock("climateA", "seasonA"), LodUntintedShare.None);
        int slotB = registry.SlotFor(MakeTintedBlock("climateB", "seasonB"), LodUntintedShare.None);
        c.Eq(LodTintRegistry.FirstDynamicSlot, slotA, "first dynamic slot lands at FirstDynamicSlot");
        c.Eq(slotA + 1, slotB, "second dynamic slot lands at slotA + 1");

        // Publish only through slotA + 1: slotA becomes ready while slotB stays unready.
        int versionBefore = registry.Version;
        registry.AdoptPages(climatePages, seasonPages);
        int climateVer1 = climatePages.Version;
        int seasonVer1 = seasonPages.Version;
        registry.CompleteRefresh(slotA + 1);
        c.Eq(slotA + 1, registry.ReadySlotCount, "CompleteRefresh(sampledUpTo) stops at sampledUpTo");
        c.True(registry.HasUnreadySlots, "later-registered slotB remains unready until sampled");
        c.True(registry.Version > versionBefore, "partial prefix publish bumps slot table version");

        // Append a new slot with a new map page and publish through the full prefix.
        int slotC = registry.SlotFor(MakeTintedBlock("climateC", "seasonC"), LodUntintedShare.None);
        registry.AdoptPages(climatePages, seasonPages);
        registry.CompleteRefresh(slotC + 1);
        c.Eq(slotC + 1, registry.ReadySlotCount, "full prefix publish marks all sampled slots ready");
        c.False(registry.HasUnreadySlots, "no unready slots remain after full prefix publish");
        c.True(climatePages.Version > climateVer1, "newly adopted climate page bumps climatePages.Version");
        c.True(seasonPages.Version > seasonVer1, "newly adopted season page bumps seasonPages.Version");
        c.False(LodTerrainRenderer.IsSeasonAtlasReady(true, seasonVer1, seasonPages.Version),
            "stale uploaded season atlas version is detected before draw after late page adoption");
    }

    static void IdleLateSlotSamplesSuffixWithoutClimateRebuild(Check c)
    {
        const long freq = 1_000_000; // 1 tick = 1 us, 1 ms = 1000 ticks
        long now = 0;
        var sampled = new List<int>();
        var published = new List<int>();
        int climateRebuilds = 0;

        // 3 late slots (5, 6, 7); each takes 600 us so frame 1 samples 2 (1200 us >= 1000 us) and
        // publishes prefix 7, leaving slot 7 for frame 2 — zero climate rows touched.
        LodSeasonalRefreshStepper.StepIdleUnreadySlots(
            readySlotCount: 5,
            totalTintSlots: 8,
            slot => { sampled.Add(slot); now += 600; },
            prefix => published.Add(prefix),
            maxMilliseconds: 1.0,
            timestamp: () => now,
            ticksPerSecond: freq);
        c.SeqEq(new[] { 5, 6 }, sampled.ToArray(), "idle fast path samples only unready suffix within 1 ms budget");
        c.SeqEq(new[] { 7 }, published.ToArray(), "idle fast path publishes exact sampled prefix");

        LodSeasonalRefreshStepper.StepIdleUnreadySlots(
            readySlotCount: 7,
            totalTintSlots: 8,
            slot => { sampled.Add(slot); now += 600; },
            prefix => published.Add(prefix),
            maxMilliseconds: 1.0,
            timestamp: () => now,
            ticksPerSecond: freq);
        c.SeqEq(new[] { 5, 6, 7 }, sampled.ToArray(), "second frame finishes remaining unready slot");
        c.SeqEq(new[] { 7, 8 }, published.ToArray(), "second frame advances published prefix to 8");
        c.Eq(0, climateRebuilds, "idle unready-slot fast path never rebuilds the climate field");

        // Post-teleport check: idle late-slot sampling uses the current camera coordinates rather
        // than the previous full pass's departure coordinates so destination biome climate is read.
        string renderer = File.ReadAllText(Path.Combine(
            GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render", "LodTerrainRenderer.cs"));
        int idleAt = renderer.IndexOf("StepIdleUnreadySlots(", StringComparison.Ordinal);
        string idleSlice = idleAt >= 0 ? renderer.Substring(Math.Max(0, idleAt - 220), 500) : "";
        c.True(idleSlice.Contains("int sampleX = (int)camPos.X;", StringComparison.Ordinal)
            && idleSlice.Contains("int sampleZ = (int)camPos.Z;", StringComparison.Ordinal)
            && idleSlice.Contains("tints.RefreshUnit(capi.World, sampleX, sampleZ, slot)", StringComparison.Ordinal),
            "idle unready-slot fast path samples at the current camera position (not stale departure origin)");
    }

    static void MidClimateSlotSampledWithoutShiftingRowsAndEarlyPublishes(Check c)
    {
        const long freq = 1_000_000;
        long now = 0;
        int totalSlots = 4;   // dynamic slots 2, 3
        int readySlots = 4;   // already initialized
        var sampledTints = new List<int>();
        var sampledRows = new List<int>();
        var earlyPublishes = new List<int>();
        int fullCompletions = 0;

        var stepper = new LodSeasonalRefreshStepper();
        stepper.BeginFullPass();

        void Tick() => stepper.StepActiveFullPass(
            initialized: true,
            hasUnreadySlots: () => readySlots < totalSlots,
            totalTintSlots: () => totalSlots,
            totalClimateRows: 4,
            sampleTintSlot: slot => { sampledTints.Add(slot); now += 100; },
            sampleClimateRow: row => { sampledRows.Add(row); now += 100; },
            publishTintPrefix: prefix => { earlyPublishes.Add(prefix); readySlots = prefix; },
            completeFullPass: prefix => { fullCompletions++; readySlots = prefix; },
            blockingMaxMilliseconds: 1.0,
            timestamp: () => now,
            ticksPerSecond: freq);

        // Non-blocking periodic pass: strictly 1 unit per frame (slots 2, 3, then climate rows 0, 1).
        Tick(); Tick(); Tick(); Tick();
        c.SeqEq(new[] { 2, 3 }, sampledTints.ToArray(), "periodic pass samples 1 tint slot per frame");
        c.SeqEq(new[] { 0, 1 }, sampledRows.ToArray(), "periodic pass samples 1 climate row per frame");
        c.Eq(0, earlyPublishes.Count, "no early publish while all slots are already ready");

        // Late slot 4 arrives while climate rows are at row 2!
        totalSlots = 5;
        Tick();
        c.SeqEq(new[] { 2, 3, 4 }, sampledTints.ToArray(),
            "slot appended during climate rows is sampled immediately before resuming climate");
        c.SeqEq(new[] { 5 }, earlyPublishes.ToArray(),
            "caught-up tints publish immediately without waiting for remaining climate rows");
        c.Eq(5, readySlots, "late slot becomes ready right after sampling");
        c.SeqEq(new[] { 0, 1 }, sampledRows.ToArray(),
            "climate cursor stays at row 2 without shifting backward or burning an extra row");
        c.Eq(0, fullCompletions, "climate field stays untouched until remaining climate rows finish");

        // Remaining climate rows resume at 1 row/frame, then complete cleanly.
        Tick();
        c.SeqEq(new[] { 0, 1, 2 }, sampledRows.ToArray(), "climate row 2 resumes cleanly at 1 row/frame");
        Tick();
        c.SeqEq(new[] { 0, 1, 2, 3 }, sampledRows.ToArray(), "climate row 3 runs at 1 row/frame");
        c.Eq(0, fullCompletions, "periodic pass defers completion to the following frame");
        Tick();
        c.Eq(1, fullCompletions, "full pass completes once all climate rows finish");
        c.False(stepper.Active, "stepper becomes idle after completion");
    }

    static void StartupBudgetBatchesUnitsCouplesPublishAndResetsCursors(Check c)
    {
        const long freq = 1_000_000;
        long now = 0;
        int totalSlots = 4; // dynamic slots 2, 3
        int readySlots = 2;
        bool initialized = false;
        var sampledTints = new List<int>();
        var sampledRows = new List<int>();
        int earlyPublishes = 0;
        int fullCompletions = 0;

        var stepper = new LodSeasonalRefreshStepper();
        stepper.BeginFullPass();

        void Tick() => stepper.StepActiveFullPass(
            initialized: initialized,
            hasUnreadySlots: () => readySlots < totalSlots,
            totalTintSlots: () => totalSlots,
            totalClimateRows: 4,
            sampleTintSlot: slot => { sampledTints.Add(slot); now += 300; },
            sampleClimateRow: row => { sampledRows.Add(row); now += 300; },
            publishTintPrefix: _ => earlyPublishes++,
            completeFullPass: prefix => { fullCompletions++; readySlots = prefix; initialized = true; },
            blockingMaxMilliseconds: 1.0,
            timestamp: () => now,
            ticksPerSecond: freq);

        // Frame 1 (1000 us budget, 300 us/unit): batches 4 units (tints 2,3 + climate rows 0,1 = 1200 us).
        Tick();
        c.SeqEq(new[] { 2, 3 }, sampledTints.ToArray(), "startup frame 1 batches both tint slots");
        c.SeqEq(new[] { 0, 1 }, sampledRows.ToArray(), "startup frame 1 continues into climate rows inside 1 ms");
        c.Eq(0, earlyPublishes, "startup keeps tint and climate publication coupled (no early tint publish)");
        c.Eq(0, fullCompletions, "startup waits until all climate rows finish");

        // Frame 2: finishes climate rows 2, 3 (600 us < 1000 us) and couples final completion on the same frame.
        Tick();
        c.SeqEq(new[] { 0, 1, 2, 3 }, sampledRows.ToArray(), "startup frame 2 finishes remaining climate rows");
        c.Eq(1, fullCompletions, "startup couples tint + climate completion once under budget");
        c.True(initialized && !stepper.Active, "startup marks initialized and clears Active");

        // Deferral check: when the last sampling unit exhausts the 1 ms budget, final sweep defers to next frame.
        stepper.BeginFullPass();
        initialized = false;
        fullCompletions = 0;
        stepper.StepActiveFullPass(
            initialized: false,
            hasUnreadySlots: () => true,
            totalTintSlots: () => 2,
            totalClimateRows: 1,
            sampleTintSlot: _ => { },
            sampleClimateRow: _ => now += 1200,
            publishTintPrefix: _ => { },
            completeFullPass: _ => fullCompletions++,
            blockingMaxMilliseconds: 1.0,
            timestamp: () => now,
            ticksPerSecond: freq);
        c.Eq(0, fullCompletions, "exhausted 1 ms sampling frame defers final sweep to next frame");
        c.True(stepper.Active, "stepper remains active for the deferred completion frame");

        // Reset clears both cursors and Active atomically (calendar jump / world clear).
        stepper.Reset();
        c.False(stepper.Active, "Reset clears Active");
        c.Eq(0, stepper.TintSlot, "Reset clears TintSlot");
        c.Eq(0, stepper.ClimateRow, "Reset clears ClimateRow");
    }
}
