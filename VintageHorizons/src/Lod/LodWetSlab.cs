using Vintagestory.API.Common;

namespace VintageHorizons;

/// <summary>
/// A slab at the waterline: the game keeps the slab and the water in one cell, in two layers,
/// and fills the slab's empty top half with the water. A run holds one block per cell, so
/// capture used to keep the water and lose the slab, and a slab-smoothed shore became flat
/// ground a block lower under water (owner's shots, 2026-12-03).
///
/// The slab keeps the cell and its palette entry carries a variant naming its liquid,
/// <c>"wet:" + liquid code</c>, in the variant tail that already exists (0.5.2-dev.12), so the
/// stored and sent format is unchanged. The liquid keeps a palette entry of its own beside it
/// (capture adds one, merges copy it). The mesher draws the slab half a block tall and that
/// liquid over its top half, and the whole cell as the liquid where half blocks are not drawn
/// (<see cref="LodMesher"/>); parents vote it as its liquid (<see cref="LodMip"/>).
/// </summary>
public static class LodWetSlab
{
    public const string Prefix = "wet:";

    public static bool IsWet(string? variant) =>
        variant != null && variant.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>
    /// The variant for a slab wet with each liquid, by liquid block id (null elsewhere), so capture
    /// hands every wet slab of one liquid the same string and a run never splits on a copy.
    /// </summary>
    public static string?[] VariantTable(IList<Block> blocks, byte[] submergedSlabs)
    {
        var table = new string?[blocks.Count];
        for (int id = 0; id < table.Length && id < submergedSlabs.Length; id++)
        {
            if ((submergedSlabs[id] & LodBlockPolicy.LiquidBit) == 0 || blocks[id]?.Code is not { } code) continue;
            // A variant past the store's cap refuses the whole section on load; a slab wet with
            // a liquid named that long stays its water, as before.
            string variant = Prefix + code;
            if (System.Text.Encoding.UTF8.GetByteCount(variant) <= LodStore.MaxVariantBytes) table[id] = variant;
        }
        return table;
    }

    /// <summary>
    /// Each wet variant's liquid block id (<see cref="VariantTable"/> turned round). Built by its owner
    /// on the thread that owns the block registry, for the world it was built in, and handed to the
    /// snapshots and jobs that need it: workers never touch the registry, and no other world's
    /// pipeline can change it under them.
    /// </summary>
    public static IReadOnlyDictionary<string, int> LiquidIds(string?[] variants)
    {
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int id = 0; id < variants.Length; id++)
        {
            if (variants[id] is { } v) ids[v] = id;
        }
        return ids;
    }

    /// <summary>
    /// Which palette entry is this wet slab's own liquid, or -1 where the palette has none or the
    /// liquid is unknown: the slab is then drawn dry. Never a different liquid.
    /// </summary>
    public static int WaterEntryOf(IReadOnlyList<LodPaletteEntry> palette, string variant,
        IReadOnlyDictionary<string, int>? liquids)
    {
        if (liquids == null || !liquids.TryGetValue(variant, out int liquid) || liquid <= 0) return -1;
        for (int i = 0; i < palette.Count; i++)
        {
            if (palette[i].BlockId == liquid && palette[i].Variant == null
                && (palette[i].Flags & LodPaletteEntry.FlagWater) != 0)
                return i;
        }
        return -1;
    }

    /// <summary>
    /// For each entry of <paramref name="palette"/>, its liquid's entry where it is a wet slab whose
    /// liquid is known, else -1; null where the palette holds none.
    /// </summary>
    public static int[]? WetToWater(IReadOnlyList<LodPaletteEntry> palette, IReadOnlyDictionary<string, int>? liquids)
    {
        int[]? map = null;
        for (int i = 0; i < palette.Count; i++)
        {
            if (!IsWet(palette[i].Variant)) continue;
            int water = WaterEntryOf(palette, palette[i].Variant!, liquids);
            if (water < 0) continue;
            if (map == null)
            {
                map = new int[palette.Count];
                Array.Fill(map, -1);
            }
            map[i] = water;
        }
        return map;
    }

    /// <summary>
    /// Where entry <paramref name="copied"/> is a wet slab, every liquid entry of the palette it was
    /// copied from, so its own liquid travels with it into another palette (a merge, a parent).
    /// </summary>
    public static IEnumerable<int> CompanionsOf(IReadOnlyList<LodPaletteEntry> source, int copied)
    {
        if (!IsWet(source[copied].Variant)) yield break;
        for (int i = 0; i < source.Count; i++)
        {
            if (source[i].Variant == null && (source[i].Flags & LodPaletteEntry.FlagWater) != 0)
                yield return i;
        }
    }
}
