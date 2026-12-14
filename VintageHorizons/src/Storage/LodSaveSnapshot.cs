using Vintagestory.API.Common;

namespace VintageHorizons;

/// <summary>
/// A section frozen for off-thread persistence.
///
/// Everything the storage thread needs is copied on the main thread, because the
/// live section keeps mutating: palette entries are appended, Captured is written
/// in place, and LodSection.SetColumn edits Runs/ColumnStart in place when a
/// column's run count is unchanged. Block CODES are resolved here too - the
/// storage thread must never touch the game's block registry.
///
/// The copies are a few hundred KB of memcpy, against the ~20ms of deflate and
/// SQLite work they let us move off the render thread.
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

    /// <summary>Bytes this frozen copy holds, for the server's memory backpressure.</summary>
    public long EstimatedBytes =>
        Runs.LongLength * sizeof(ulong) + ColumnStart.LongLength * sizeof(int) + Captured.LongLength
        + (SnowStateObservedBits.LongLength + SnowCoveredBits.LongLength) * sizeof(ulong)
        + PaletteCodes.LongLength * 32 + PaletteColors.LongLength * sizeof(int) + PaletteFlags.LongLength;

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
            Runs = (ulong[])section.Runs.Clone(),
            ColumnStart = (int[])section.ColumnStart.Clone(),
            Captured = (bool[])section.Captured.Clone(),
            SnowStateObservedBits = (ulong[])section.SnowStateObservedBits.Clone(),
            SnowCoveredBits = (ulong[])section.SnowCoveredBits.Clone(),
            BlockLight = section.BlockLight,
        };
    }

    public int RunCount(int col) => ColumnStart[col + 1] - ColumnStart[col];
}
