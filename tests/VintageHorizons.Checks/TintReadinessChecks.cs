using Vintagestory.API.Client;
using Vintagestory.API.Common;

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
}
