using Vintagestory.API.Common;

namespace VintageHorizons;

/// <summary>
/// A section frozen for off-thread persistence. Runs and ColumnStart are shared
/// copy-on-write arrays. The section replaces them wholesale and never edits them
/// after publication. The owning thread copies mutable capture and snow masks and
/// resolves block codes for the palette so the storage worker can serialize independently.
/// </summary>
public sealed class LodSaveSnapshot
{
    public int Level;
    public int SX;
    public int SZ;
    /// <summary>
    /// Owning-thread persistence revision. It is not serialized; it identifies the
    /// exact frozen state that a background write acknowledges.
    /// </summary>
    public long Revision;
    public bool ApplyToParent;

    public long Key => LodWorld.SectionKey(Level, SX, SZ);

    public string[] PaletteCodes = Array.Empty<string>();
    public int[] PaletteColors = Array.Empty<int>();
    public byte[] PaletteFlags = Array.Empty<byte>();

    /// <summary>Each palette entry's <see cref="LodPaletteEntry.Variant"/>, or empty when none has one.</summary>
    public string?[] PaletteVariants = Array.Empty<string?>();

    public ulong[] Runs = Array.Empty<ulong>();
    public int[] ColumnStart = Array.Empty<int>();
    public bool[] Captured = Array.Empty<bool>();
    public ulong[] SnowStateObservedBits = Array.Empty<ulong>();
    public ulong[] SnowCoveredBits = Array.Empty<ulong>();

    /// <summary>The section's light, shared: <see cref="LodSection.BlockLight"/> is never edited.</summary>
    public ushort[]? BlockLight;

    /// <summary>
    /// Direct-import claims for this level-0 row, written in the same transaction as the row and
    /// only when the row commits (plan phase 3). Null on every other snapshot. Each snapshot of a
    /// key carries every claim still uncommitted for it, so a newer snapshot replacing a pending
    /// one in the storage queue cannot drop an earlier quadrant's claim.
    /// </summary>
    public LodColumnClaim[]? ColumnClaims;

    /// <summary>Live-invalidated claims to remove in the same transaction as this level-0 row.</summary>
    public LodColumnClaim[]? ColumnClaimDeletions;

    /// <summary>Conservative retained bytes, including shared arrays, for server memory backpressure.</summary>
    public long EstimatedBytes =>
        Runs.LongLength * sizeof(ulong) + ColumnStart.LongLength * sizeof(int) + Captured.LongLength
        + (SnowStateObservedBits.LongLength + SnowCoveredBits.LongLength) * sizeof(ulong)
        + PaletteCodes.LongLength * 32 + PaletteColors.LongLength * sizeof(int) + PaletteFlags.LongLength;

    /// <summary>
    /// Call on the section's owning thread to capture a consistent pair of copy-on-write
    /// Runs and ColumnStart arrays along with the mutable section state.
    /// </summary>
    public static LodSaveSnapshot Of(int level, int sx, int sz, long revision,
        LodSection section, IWorldAccessor world, bool applyToParent)
    {
        int count = section.Palette.Count;
        var codes = new string[count];
        var colors = new int[count];
        var flags = new byte[count];
        string?[] variants = Array.Empty<string?>();

        for (int i = 0; i < count; i++)
        {
            LodPaletteEntry e = section.Palette[i];
            Block? block = e.BlockId > 0 ? world.Blocks[e.BlockId] : null;
            codes[i] = block?.Code?.ToShortString() ?? "";
            colors[i] = e.Color;
            flags[i] = e.Flags;
            if (e.Variant != null)
            {
                if (variants.Length == 0) variants = new string?[count];
                variants[i] = e.Variant;
            }
        }

        return new LodSaveSnapshot
        {
            Level = level,
            SX = sx,
            SZ = sz,
            Revision = revision,
            ApplyToParent = applyToParent,
            PaletteCodes = codes,
            PaletteColors = colors,
            PaletteFlags = flags,
            PaletteVariants = variants,
            Runs = section.Runs,
            ColumnStart = section.ColumnStart,
            Captured = (bool[])section.Captured.Clone(),
            SnowStateObservedBits = (ulong[])section.SnowStateObservedBits.Clone(),
            SnowCoveredBits = (ulong[])section.SnowCoveredBits.Clone(),
            BlockLight = section.BlockLight,
        };
    }

    public int RunCount(int col) => ColumnStart[col + 1] - ColumnStart[col];
}
