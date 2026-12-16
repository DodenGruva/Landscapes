using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace VintageHorizons;

/// <summary>
/// Maps each block to a tint SLOT, and keeps every slot's live colour up to date.
///
/// Vintage Story does not have one foliage tint: leaves pick a seasonal map per
/// species (seasonalOak, seasonalNeedles, seasonalBirch, seasonalMaple, ...) on top of
/// one of several climate maps, and water has its own climateWaterTint. Collapsing all
/// of that into a single "foliage" tint meant every leaf in the LOD took whichever
/// block the registry scan happened to hit first - a conifer, so nothing ever turned
/// for autumn - and water was left untinted grey.
///
/// A slot is one distinct (climate map, season map, frostable state) identity. The
/// captured colour stays untinted and the slot's colour is recomputed from the game's
/// own colour maps every few seconds, so distant terrain follows the calendar without
/// re-capturing anything. Keeping frostable in the identity prevents blocks sharing
/// colour maps from lending each other a winter overlay.
///
/// Slots are derived from the live Block, never persisted: an existing cache picks up
/// correct per-species tints with no re-exploration, and the mapping stays right if a
/// game or mod update changes which map a block uses.
/// </summary>
/// <summary>
/// The share of a block's stored colour that the live tint must NOT touch, per channel.
///
/// Grass-covered ground is not one surface. Vanilla's own top-soil shader draws it as
/// <c>brownSoil * (1 - grass.a) + grass * grass.a</c>: the grass overlay is colour-mapped,
/// and the bare dirt showing through it is left exactly as it is. The overlay is only about
/// 69% opaque for full coverage and less for the sparse variants, so roughly a third of
/// every grassy block is untinted brown - which is what makes vanilla ground read olive
/// rather than green, and where nearly all of its blue comes from.
///
/// A LOD vertex carries one colour, so the split has to live here instead: the stored
/// colour is the composite, and the slot's tint is diluted to
/// <c>share + (1 - share) * tint</c>, which reproduces the shader exactly for the block the
/// slot was registered from.
/// </summary>
public readonly struct LodUntintedShare
{
    public readonly float R, G, B;

    public LodUntintedShare(float r, float g, float b) { R = r; G = g; B = b; }

    /// <summary>Everything is tinted: the ordinary case, and what a plain block gets.</summary>
    public static LodUntintedShare None => default;

    /// <summary>
    /// The share as the slot table actually stores it: one byte per channel, packed.
    ///
    /// This is the slot key, and it is deliberately EXACT rather than coarse. It used to be the
    /// mean of the three channels rounded to eighths, which collapsed the base game's 29
    /// top-soil blocks onto six shares: `soil-medium-verysparse` (0.176, 0.125, 0.079) and
    /// `forestfloor-5` (0.188, 0.142, 0.107) both landed in bucket 1, so whichever registered
    /// first lent the other its share and 35% too much blue - and blue is where this shows,
    /// because the seasonal tint carries almost none and the untinted dirt carries all of it.
    ///
    /// Rounding to eighths of a MEAN was doubly lossy: two blocks can agree on the mean and
    /// disagree on every channel. A byte is the finest resolution the published table can carry,
    /// so keying on anything finer would distinguish slots the shader cannot tell apart, and
    /// anything coarser throws away accuracy the table could have held.
    ///
    /// Measured: 29 top-soil blocks hold 24 distinct shares at 1/64 per channel, so an exact key
    /// costs about two dozen slots of 64 rather than the six it costs today. Overflow is handled
    /// by falling back to the nearest registered share rather than by being coarse up front -
    /// see LodTintRegistry.SlotFor.
    /// </summary>
    public int Key => (Byte(R) << 16) | (Byte(G) << 8) | Byte(B);

    static int Byte(float v) => Math.Clamp((int)MathF.Round(v * 255f), 0, 255);

    /// <summary>How far another share is from this one, in bytes summed over the channels.</summary>
    public int DistanceTo(LodUntintedShare other) =>
        Math.Abs(Byte(R) - Byte(other.R))
        + Math.Abs(Byte(G) - Byte(other.G))
        + Math.Abs(Byte(B) - Byte(other.B));
}

/// <summary>
/// Vanilla's top-soil compositing, as arithmetic: `chunktopsoil.fsh` draws grass-covered
/// ground as <c>brownSoil * (1 - grass.a) + grass * grass.a</c>, colour-mapping only the
/// grass. A LOD vertex carries one colour, so the composite is stored and the tint is
/// diluted by the share that came from untinted dirt.
///
/// The identity that makes that exact:
///   composite * (share + (1 - share) * tint) == soil * (1 - a) + grass * a * tint
/// where composite = soil * (1 - a) + grass * a and share = soil * (1 - a) / composite.
/// A check holds it, because everything the renderer does with these two values assumes it.
/// </summary>
public static class LodTopSoil
{
    /// <summary>One channel of the composite: what the face averages to, untinted.</summary>
    public static float Composite(float soil, float grass, float coverage) =>
        soil * (1f - coverage) + grass * coverage;

    /// <summary>The share of that channel the live tint must leave alone.</summary>
    public static float UntintedShare(float soil, float grass, float coverage)
    {
        float composite = Composite(soil, grass, coverage);
        return composite <= 0f ? 0f : Math.Clamp(soil * (1f - coverage) / composite, 0f, 1f);
    }

    /// <summary>The diluted tint a slot holds, from the sampled tint and the share.</summary>
    public static float Dilute(float share, float tint) => share + (1f - share) * tint;
}

/// <summary>
/// A block whose model tints some of its parts and leaves the rest their own colour, as one
/// stored colour and an untinted share - the same pair <see cref="LodTopSoil"/> makes for grass
/// over soil, generalised to any number of parts.
///
/// Cattails are the case that needed it (owner, 2026-10-22: distant cattails sometimes drew a
/// neon green). They name no colour map on the block; the game tints only their leaves, part
/// by part in the model, and leaves the stems grey, the cobs brown and the tips tan. The mod
/// read "a plant with no colour map", lent it the full plant tint meant for ferns, and greened
/// the whole block - vividly so in the warm, wet places cattails grow.
///
/// Each part is weighted by how much of the block it covers: its face area times the texture's
/// coverage over the area that face draws. Then
///   composite = sum(w * colour) / sum(w), share = sum over untinted parts / sum over all,
/// per channel, and composite * (share + (1 - share) * tint) equals
///   (untinted + tinted * tint) / sum(w), which is the parts drawn as the game draws them.
/// </summary>
public static class LodModelParts
{
    /// <summary>One textured face of the model, averaged over the area it draws.</summary>
    public readonly record struct Part(float R, float G, float B, float Weight, bool Tinted);

    /// <summary>
    /// The composite colour and untinted share, or false when there is nothing to tint - no
    /// tinted part with any weight - which leaves the block on its ordinary path.
    /// </summary>
    public static bool TryCompose(IEnumerable<Part> parts,
        out float r, out float g, out float b, out LodUntintedShare share)
    {
        double weight = 0, tintedWeight = 0;
        double allR = 0, allG = 0, allB = 0, ownR = 0, ownG = 0, ownB = 0;
        foreach (Part part in parts)
        {
            if (!(part.Weight > 0f)) continue;
            weight += part.Weight;
            allR += part.Weight * part.R;
            allG += part.Weight * part.G;
            allB += part.Weight * part.B;
            if (part.Tinted)
            {
                tintedWeight += part.Weight;
            }
            else
            {
                ownR += part.Weight * part.R;
                ownG += part.Weight * part.G;
                ownB += part.Weight * part.B;
            }
        }

        r = g = b = 0f;
        share = LodUntintedShare.None;
        if (weight <= 0 || tintedWeight <= 0) return false;

        r = (float)(allR / weight);
        g = (float)(allG / weight);
        b = (float)(allB / weight);
        share = new LodUntintedShare(Share(ownR, allR), Share(ownG, allG), Share(ownB, allB));
        return true;
    }

    static float Share(double own, double all) => all <= 0 ? 0f : (float)Math.Clamp(own / all, 0, 1);
}

public class LodTintRegistry
{
    /// <summary>Slot 0 is the identity tint, used by unfrostable blocks with no colour map.</summary>
    public const int SlotNone = 0;

    /// <summary>
    /// Slot 1 is reserved for frostable blocks with no colour map (crops, fruit wood/twigs,
    /// deciduous blossoms, mushrooms, bamboo). It keeps white fallback colour and NoPage,
    /// while setting the frostable and unmapped-frost flags so the shader applies vanilla's
    /// unmapped luminance frost in cold weather without climate-map sampling.
    /// </summary>
    public const int SlotFrostableUnmapped = 1;

    /// <summary>First dynamic slot available for live climate/season map combinations.</summary>
    public const int FirstDynamicSlot = 2;

    /// <summary>Page-row blue channel flag bits read by the terrain shaders.</summary>
    public const int FlagLeaves = 1;
    public const int FlagFrostable = 2;
    public const int FlagUnmappedFrost = 4;

    /// <summary>
    /// Kept small on purpose: the alpha byte carries the slot, and the shader holds one
    /// vec3 per slot. 64 covers every map pair in the base game with room to spare.
    /// </summary>
    public const int MaxSlots = 64;

    // MaxSlots is also hardcoded as `const int TINT_SLOTS` in lodterrain.vsh/.fsh, because
    // this game version offers no way to inject a #define. There used to be a second C#
    // constant mirroring that number by hand, compared against MaxSlots at shader load -
    // but comparing two constants in the same file cannot detect a shader being edited,
    // and the compiler said so, flagging the branch as unreachable. The real check reads
    // the shader files: see StaticAssetChecks in the fast tier of scripts/check.sh.

    // Frostable and seasonal leaf-noise scale are part of the identity. Two blocks may use
    // the same colour maps and untinted share while only one asks vanilla's shader for winter
    // frost or leaf-scale seasonal row noise; letting them share would make the representative's
    // flags leak onto the other material.
    readonly Dictionary<(string?, string?, int, bool, bool), int> slotByMaps = new();
    readonly List<Block?> representative = new();

    /// <summary>Per slot, the share of the colour the tint must leave alone. See LodUntintedShare.</summary>
    readonly List<LodUntintedShare> untintedShare = new();

    /// <summary>
    /// Everything the SHADER needs to finish a tint itself, one column per slot.
    ///
    /// The ramp above is a finished colour per slot per height, sampled where the player
    /// stands. This is the other way round: the pieces, so the shader can combine them with
    /// the climate of the ground it is actually drawing. Row 0 is the season colour with its
    /// alpha saying whether a season blend applies at all, row 1 the untinted share the tint
    /// must not touch, row 2 the climate map's page. Three RGBA8 rows rather than floats
    /// because every one of them is a colour or a small index.
    /// </summary>
    public const int SlotTableRows = 4;
    public const int SeasonRow = 0;
    public const int ShareRow = 1;
    public const int PageRow = 2;
    public const int FallbackRow = 3;
    readonly int[] slotTable = new int[MaxSlots * SlotTableRows];

    /// <summary>
    /// The FALLBACK and PAGE rows again, as flat vec4 arrays for `Uniforms4`.
    ///
    /// <para>
    /// These two rows are read for EVERY vertex - the fallback unconditionally, the page to
    /// decide whether the climate path runs at all - so reading them from a texture cost one
    /// scattered dependent fetch per vertex each, on millions of vertices per frame, where
    /// 0.3.127 read a uniform array and paid nothing. Measured at the seam viewpoint, the
    /// per-vertex table reads were the largest single part of the 0.3.127 -> 0.3.194
    /// regression that no feature switch could remove.
    /// </para>
    /// <para>
    /// DERIVED from <see cref="slotTable"/> rather than written beside it, because the other
    /// two rows still come from the texture and a slot whose uniform disagreed with its texel
    /// would draw one colour from the fallback and another from the season blend. One source,
    /// two shapes.
    /// </para>
    /// </summary>
    readonly float[] fallbackUniforms = new float[MaxSlots * 4];
    readonly float[] pageUniforms = new float[MaxSlots * 4];

    /// <summary>The fallback row as RGBA floats, `MaxSlots` vec4s. See <see cref="fallbackUniforms"/>.</summary>
    public float[] FallbackUniforms => fallbackUniforms;

    /// <summary>The page row as RGBA floats, `MaxSlots` vec4s. See <see cref="fallbackUniforms"/>.</summary>
    public float[] PageUniforms => pageUniforms;
    // Per-refresh scratch. Both are properties of the slot rather than of a position: the
    // season colour comes off the map at the calendar's own column, and the fallback is the
    // engine's own blended answer at the reference height.
    readonly float[] sampledSeason = new float[MaxSlots * 3];

    /// <summary>
    /// The engine's own blended RGBA answer at the reference height, per slot, published as the
    /// slot table's fourth row. Opaque terrain reads RGB; cached water also needs the alpha because
    /// vanilla's <c>getColorMapped</c> multiplies it into the liquid texture.
    ///
    /// This is what a slot draws when the shader cannot finish it - no paged climate map, the
    /// tropical season weight this mod does not reproduce, or no climate field at all. It is
    /// flat in height, which is exactly what every build before 0.3.174 drew and is honest about
    /// being a summary; the alternative was a 96-step height ramp kept alive purely for these
    /// few cases, and two parallel ways to compute one colour is a standing tax. See Session 76.
    /// </summary>
    readonly float[] sampledFallback = new float[MaxSlots * 4];
    readonly bool[] slotReferenceTaken = new bool[MaxSlots];
    readonly bool[] slotCorrectable = new bool[MaxSlots];

    /// <summary>
    /// Whether a slot's block blends a SEASON colour at all. Water does not: climateWaterTint
    /// has no season map, and the engine simply skips the blend for it. The ramp has to skip it
    /// too - blending toward a season colour that was never read would drag distant water down
    /// toward black by the weight. The shader path carries the same fact in the slot table's
    /// alpha.
    /// </summary>
    readonly bool[] slotHasSeason = new bool[MaxSlots];
    float pendingSeaLevel;

    // Slots are appended, never reordered, so one exclusive upper bound is the complete
    // readiness set. Slots 0 (identity) and 1 (frostable unmapped) are static and valid from
    // construction. A later palette load can append a climate/season slot after the current
    // table was published; that slot must not be used by a first-visible mesh until the next
    // incremental sample has atomically published it.
    int readySlotCount = FirstDynamicSlot;

    /// <summary>Bumped by Refresh; lets the renderer skip re-uploading unchanged tints.</summary>
    public int Version { get; private set; }

    /// <summary>The published slot table, ready for LoadOrUpdateTextureFromBgra.</summary>
    public int[] SlotTable => slotTable;
    public static int SlotTableWidth => MaxSlots;
    public static int SlotTableHeight => SlotTableRows;

    /// <summary>
    /// Where one (slot, row) lands in <see cref="SlotTable"/>. Slot across, row down, the same
    /// arrangement the ramp uses, and held to the shader's by a static check for the same
    /// reason: a disagreement misreads every slot at once and looks like a colour bug.
    /// </summary>
    public static int SlotTableTexel(int slot, int row) => row * MaxSlots + slot;

    public int SlotCount => representative.Count;
    public int ReadySlotCount => readySlotCount;
    public bool HasUnreadySlots => readySlotCount < representative.Count;

    /// <summary>
    /// Where the year is, as the terrain shader is being told. Not <c>Calendar.YearRel</c>:
    /// see <see cref="LodSeasonColor"/> for why those differ and what it costs.
    /// </summary>
    public float SeasonRel { get; private set; }

    /// <summary>Units of refresh work: one slot.</summary>
    public int RefreshUnitCount => representative.Count;

    public LodTintRegistry()
    {
        representative.Add(null);              // slot 0: identity tint, no frost
        untintedShare.Add(LodUntintedShare.None);
        slotByMaps[(null, null, 0, false, false)] = SlotNone;

        representative.Add(null);              // slot 1: reserved unmapped frost (resolved via UnmappedSlotFor)
        untintedShare.Add(LodUntintedShare.None);
        slotFrostable[SlotFrostableUnmapped] = true;
        slotUnmappedFrost[SlotFrostableUnmapped] = true;

        // Identity until the first refresh publishes: an unsampled slot must not tint at all.
        // The fallback colour has to start white for the same reason. BuildSlotTable runs over
        // every slot, so a slot registered but not yet sampled would otherwise publish whatever
        // zero dilutes to - black for a block with no untinted share, which is most of them.
        // This is the same mistake that made a skipped slot draw untinted in 0.3.175, in the
        // other direction: filling a gap with a value that looks like an answer.
        for (int i = 0; i < sampledFallback.Length; i++) sampledFallback[i] = 255f;
        for (int slot = 0; slot < MaxSlots; slot++)
        {
            slotTable[SlotTableTexel(slot, FallbackRow)] = unchecked((int)0xFFFFFFFF);
            int flags = slot == SlotFrostableUnmapped ? (FlagFrostable | FlagUnmappedFrost) : 0;
            slotTable[SlotTableTexel(slot, PageRow)] = unchecked((int)0xFF000000)
                | (LodClimateMapPages.NoPage << 16) | (LodSeasonMapPages.NoPage << 8) | flags;
        }

        // The uniform mirrors have to carry the seed too, for the same reason the seed exists.
        // BuildSlotTable is what normally fills them and it does not run until the first
        // refresh completes - so a shader reading them before then would take a fallback of
        // zero, which is black ground, and a climate page of zero, which is a real page it
        // would then finish a tint from. Both are values that look like answers.
        MirrorRow(FallbackRow, fallbackUniforms);
        MirrorRow(PageRow, pageUniforms);
    }

    /// <summary>
    /// A block carrying climatePlantTint, used for plants that declare no colour map of
    /// their own. Ferns are the case that forced this: their textures ship greyscale
    /// (stored colour is exactly RGB 148,148,148) and vanilla greens them from its block
    /// class rather than from JSON, so an untinted LOD cube came out grey.
    /// </summary>
    public Block? PlantTintFallback;

    /// <summary>
    /// Whether a plant naming no colour map borrows that tint. Full-colour plants whose models
    /// name no colour maps (crops, dead crops, mushrooms, mapless saplings like wild bamboo
    /// shoots, croton, and rafflesia) draw their own art with unmapped frost instead.
    /// </summary>
    bool TakesPlantFallback(Block block) => block.BlockMaterial == EnumBlockMaterial.Plant
        && PlantTintFallback != null && block is not Vintagestory.GameContent.BlockCrop
        && block is not Vintagestory.GameContent.BlockDeadCrop
        && block is not Vintagestory.GameContent.BlockMushroom
        && block is not Vintagestory.GameContent.BlockSapling
        && !IsFullColorPlant(block);

    static bool IsFullColorPlant(Block block) =>
        block.Code?.Path is string path
        && (path.StartsWith("flower-croton-", StringComparison.Ordinal)
            || path.StartsWith("flower-rafflesia-", StringComparison.Ordinal));

    /// <summary>
    /// Reserved slot for a block whose rendered faces carry no colour map (such as fruit tree
    /// wood, twigs, deciduous blossoms, crops, bamboo, or mushrooms): <see cref="SlotFrostableUnmapped"/>
    /// when the block opts into vanilla frost, otherwise <see cref="SlotNone"/>.
    /// </summary>
    public int UnmappedSlotFor(Block? block) =>
        block?.Frostable == true ? SlotFrostableUnmapped : SlotNone;

    /// <summary>
    /// Slot for this block, registering a new one if this (map pair, untinted share,
    /// frostable state, seasonal leaf scale) is unseen. The share is part of the key because
    /// two blocks on the same colour maps can still need different amounts of it - full,
    /// sparse and very sparse grass coverage share `climatePlantTint`/`seasonalGrass` and show
    /// quite different amounts of bare dirt through it. Frostability and leaf-noise scale are
    /// equally material: vanilla applies its cold-weather overlay only to blocks that opt in,
    /// and runs seasonal row noise at a finer scale on leaves than on plants or soil.
    /// </summary>
    public int SlotFor(Block? block, LodUntintedShare share)
    {
        if (block == null) return SlotNone;

        string? climate = block.ClimateColorMapResolved != null ? block.ClimateColorMap : null;
        string? season = block.SeasonColorMapResolved != null ? block.SeasonColorMap : null;

        if (climate == null && season == null)
        {
            return TakesPlantFallback(block)
                ? SlotFor(PlantTintFallback!, LodUntintedShare.None)
                : UnmappedSlotFor(block);
        }

        bool isLeaves = season != null && block.BlockMaterial == EnumBlockMaterial.Leaves;
        var key = (climate, season, share.Key, block.Frostable, isLeaves);
        if (slotByMaps.TryGetValue(key, out int slot)) return slot;

        // Out of slots: hand this block the registered slot on the SAME colour maps whose share
        // is closest. That is what a coarse key does eagerly for every block; doing it lazily
        // means shares are exact while slots last and only degrade once 64 are spoken for.
        // Untinted was the old answer and it is worse than a near neighbour by a wide margin -
        // a share is at most 0.7 and a missing tint is the whole colour.
        if (representative.Count >= MaxSlots)
            return NearestSlot(climate, season, share, block.Frostable, isLeaves);

        slot = representative.Count;
        representative.Add(block);
        untintedShare.Add(share);
        slotByMaps[key] = slot;
        return slot;
    }

    /// <summary>
    /// The slot this block would use if one is already registered, or <see cref="SlotNone"/>.
    /// Registers nothing: a diagnostic must not create a slot, because a new slot forces an
    /// off-cadence refresh and withholds every mesh that uses it until the table republishes.
    /// </summary>
    public int PeekSlot(Block? block, LodUntintedShare share)
    {
        if (block == null) return SlotNone;

        string? climate = block.ClimateColorMapResolved != null ? block.ClimateColorMap : null;
        string? season = block.SeasonColorMapResolved != null ? block.SeasonColorMap : null;

        if (climate == null && season == null)
        {
            return TakesPlantFallback(block)
                ? PeekSlot(PlantTintFallback!, LodUntintedShare.None)
                : UnmappedSlotFor(block);
        }

        bool isLeaves = season != null && block.BlockMaterial == EnumBlockMaterial.Leaves;
        if (slotByMaps.TryGetValue((climate, season, share.Key, block.Frostable, isLeaves), out int slot))
            return slot;

        // Only once the table is full does a block draw from a neighbour's slot, so only then
        // may this report one. Answering with a near neighbour before that would describe a slot
        // this block does not use and SlotFor would not give it - a diagnostic that agrees with
        // itself and not with the renderer is worse than one that says "not registered".
        return representative.Count >= MaxSlots
            ? NearestSlot(climate, season, share, block.Frostable, isLeaves)
            : SlotNone;
    }

    /// <summary>
    /// The registered slot on these colour maps whose untinted share is nearest, or
    /// <see cref="SlotNone"/> when none is registered at all. Only reached once every slot is
    /// spoken for, which the base game does not do on its own.
    /// </summary>
    int NearestSlot(string? climate, string? season, LodUntintedShare share, bool frostable, bool isLeaves)
    {
        int bestExact = SlotNone;
        int bestExactDistance = int.MaxValue;
        int bestFrost = SlotNone;
        int bestFrostDistance = int.MaxValue;
        int bestAny = SlotNone;
        int bestAnyDistance = int.MaxValue;
        foreach (((string? c, string? s, int _, bool frost, bool leaves), int slot) in slotByMaps)
        {
            if (c != climate || s != season) continue;
            if (slot < FirstDynamicSlot || slot >= untintedShare.Count) continue;
            int distance = share.DistanceTo(untintedShare[slot]);
            if (distance < bestAnyDistance)
            {
                bestAnyDistance = distance;
                bestAny = slot;
            }
            if (frost == frostable && distance < bestFrostDistance)
            {
                bestFrostDistance = distance;
                bestFrost = slot;
            }
            if (frost == frostable && leaves == isLeaves && distance < bestExactDistance)
            {
                bestExactDistance = distance;
                bestExact = slot;
            }
        }
        // At the hard 64-slot ceiling preserving the colour map is still better than
        // becoming untinted. Prefer matching both frost and leaf flags, then frost alone.
        if (bestExact != SlotNone) return bestExact;
        return bestFrost != SlotNone ? bestFrost : bestAny;
    }

    /// <summary>
    /// Recompute every slot's colour for the current season and climate, by applying the
    /// game's own maps to white at the given position.
    /// </summary>
    public void Refresh(IClientWorldAccessor world, int x, int z)
    {
        BeginRefresh(world);
        for (int slot = 0; slot < RefreshUnitCount; slot++) RefreshUnit(world, x, z, slot);
        CompleteRefresh();
    }

    /// <summary>Start an incremental refresh without changing the currently displayed table.</summary>
    public void BeginRefresh(IClientWorldAccessor world) => BeginRefresh(world, SeasonRel);

    /// <summary>
    /// Start a refresh at a known season position. The caller passes the engine's own
    /// `DefaultShaderUniforms.SeasonRel` - the very number it hands its terrain shaders - so
    /// the mod cannot disagree with the shader about what time of year it is.
    /// </summary>
    public void BeginRefresh(IClientWorldAccessor world, float seasonRel)
    {
        SeasonRel = seasonRel;
        pendingSeaLevel = world.SeaLevel;
        Array.Clear(slotReferenceTaken);

        // Nothing is cleared. A refresh writes only the slots it reaches and the table is
        // rebuilt from per-slot state at the end, so a slot that was skipped - registered after
        // the pass began, or unable to sample - keeps the colour it already had rather than
        // going out as the identity tint and drawing untinted until the next pass reaches it.
    }

    /// <summary>
    /// One unit of refresh work: one slot. The colour maps are no longer read per height -
    /// the shader applies the lapse rate at the vertex's own height - so a slot is one unit
    /// again, and the whole table republishes in as many frames as there are slots.
    /// </summary>
    public void RefreshUnit(IClientWorldAccessor world, int x, int z, int slot)
    {
        if (slot < FirstDynamicSlot || slot >= representative.Count) return;
        Block? block = representative[slot];
        if (block == null) return;
        if (!slotReferenceTaken[slot]) SampleReference(world, block, x, z, slot);
    }

    /// <summary>Atomically publish the completely refreshed ramp to the renderer.</summary>
    public void CompleteRefresh() => CompleteRefresh(representative.Count);

    /// <summary>
    /// Atomically publish the slot table and advance readiness strictly through
    /// <paramref name="sampledUpTo"/> so any slot registered after that cursor stays unready
    /// until it is sampled.
    /// </summary>
    public void CompleteRefresh(int sampledUpTo)
    {
        BuildSlotTable();
        int clamped = Math.Clamp(sampledUpTo, FirstDynamicSlot, representative.Count);
        if (clamped > readySlotCount) readySlotCount = clamped;
        Version++;
    }

    /// <summary>
    /// Which climate map page each slot reads, or NoPage where the shader cannot finish this
    /// slot's tint itself and the flat fallback has to. Set by the renderer once the pages are
    /// built,
    /// because paging is a GPU-side concern the registry has no other reason to know about.
    /// </summary>
    readonly int[] slotPage = new int[MaxSlots];

    /// <summary>
    /// Which SEASON map page each slot reads, and whether its block is leaves. Both go into the
    /// slot table's page row so the shader can pick a row from noise instead of drawing the
    /// averaged colour - see <see cref="LodSeasonMapPages"/>. Leaves matter because the engine
    /// runs that noise at a 2-to-6 block scale for them and 12-to-24 for everything else.
    /// </summary>
    readonly int[] slotSeasonPage = new int[MaxSlots];
    readonly bool[] slotIsLeaves = new bool[MaxSlots];
    readonly bool[] slotFrostable = new bool[MaxSlots];
    readonly bool[] slotUnmappedFrost = new bool[MaxSlots];

    /// <summary>
    /// Record the page each slot's climate map landed on. A slot with no paged map keeps
    /// <see cref="LodClimateMapPages.NoPage"/> and its terrain draws the engine's own answer
    /// flat, which is what every build before 0.3.174 did for every slot.
    /// </summary>
    /// <summary>
    /// Give the pages any climate map a slot uses, then record where each one landed. One call
    /// so the two can never be done in the wrong order: a page index recorded before the page
    /// exists would send a slot to a page of nothing.
    /// </summary>
    internal void AdoptPages(LodClimateMapPages pages, LodSeasonMapPages seasons)
    {
        ArgumentNullException.ThrowIfNull(pages);
        ArgumentNullException.ThrowIfNull(seasons);
        pages.Adopt(representative);
        seasons.Adopt(representative);
        AssignPages(pages, seasons);
    }

    internal void AssignPages(LodClimateMapPages pages, LodSeasonMapPages seasons)
    {
        ArgumentNullException.ThrowIfNull(pages);
        ArgumentNullException.ThrowIfNull(seasons);
        for (int slot = 0; slot < MaxSlots; slot++)
        {
            if (slot == SlotFrostableUnmapped)
            {
                slotPage[slot] = LodClimateMapPages.NoPage;
                slotSeasonPage[slot] = LodSeasonMapPages.NoPage;
                slotIsLeaves[slot] = false;
                slotFrostable[slot] = true;
                slotUnmappedFrost[slot] = true;
                continue;
            }
            Block? block = slot < representative.Count ? representative[slot] : null;
            slotPage[slot] = block != null && pages.TryPageOf(block.ClimateColorMapResolved,
                out int page) ? page : LodClimateMapPages.NoPage;
            slotSeasonPage[slot] = block != null
                && seasons.TryPageOf(block.SeasonColorMapResolved, out int seasonPage)
                ? seasonPage : LodSeasonMapPages.NoPage;
            slotIsLeaves[slot] = block != null
                && block.BlockMaterial == EnumBlockMaterial.Leaves;
            slotFrostable[slot] = block?.Frostable == true;
            slotUnmappedFrost[slot] = false;
        }
    }

    /// <summary>
    /// Pack the pieces the shader combines. Refusal is per slot and explicit: a slot whose
    /// season colour was never recovered this pass, or whose season map is the tropical one
    /// whose weight this mod does not reproduce, publishes NoPage and draws the engine's own
    /// answer flat. Half a correction applied confidently is worse than none.
    /// </summary>
    void BuildSlotTable()
    {
        for (int slot = 0; slot < MaxSlots; slot++)
        {
            LodUntintedShare share = slot < untintedShare.Count
                ? untintedShare[slot] : LodUntintedShare.None;
            int seasonAt = slot * 3;
            int fallbackAt = slot * 4;

            bool hasSeason = slot >= FirstDynamicSlot && slot < representative.Count
                && slotCorrectable[slot];
            int seasonR = hasSeason ? Byte(sampledSeason[seasonAt + 0]) : 0;
            int seasonG = hasSeason ? Byte(sampledSeason[seasonAt + 1]) : 0;
            int seasonB = hasSeason ? Byte(sampledSeason[seasonAt + 2]) : 0;
            slotTable[SlotTableTexel(slot, SeasonRow)] =
                (hasSeason ? unchecked((int)0xFF000000) : 0)
                | (seasonR << 16) | (seasonG << 8) | seasonB;

            slotTable[SlotTableTexel(slot, ShareRow)] = unchecked((int)0xFF000000)
                | (Byte(share.R * 255f) << 16) | (Byte(share.G * 255f) << 8)
                | Byte(share.B * 255f);

            // A slot the shader cannot finish is marked here rather than left to be inferred
            // from a colour, so the fallback is one explicit value in one place.
            bool usable = slot >= FirstDynamicSlot
                && slotPage[slot] != LodClimateMapPages.NoPage
                && (hasSeason || NoSeasonMap(slot));
            int page = usable ? slotPage[slot] : LodClimateMapPages.NoPage;

            // Green carries the SEASON page and blue the flags, so the shader can pick a row
            // from noise rather than take the averaged colour. Only offered where the slot is
            // usable and actually blends a season: without both, there is no row to pick.
            int seasonPage = usable && hasSeason
                ? slotSeasonPage[slot] : LodSeasonMapPages.NoPage;
            int flags = (slotIsLeaves[slot] ? FlagLeaves : 0)
                | (slotFrostable[slot] ? FlagFrostable : 0)
                | (slotUnmappedFrost[slot] ? FlagUnmappedFrost : 0);
            slotTable[SlotTableTexel(slot, PageRow)] = unchecked((int)0xFF000000)
                | (page << 16) | (seasonPage << 8) | flags;

            // What a slot draws when the shader cannot finish it: the engine's own blended
            // answer, diluted by the same share, flat in height. Slots 0 and 1 are reserved
            // identity slots with no sampled colour, so they stay white.
            if (slot < FirstDynamicSlot || slot >= representative.Count) continue;
            slotTable[SlotTableTexel(slot, FallbackRow)] =
                (Byte(sampledFallback[fallbackAt + 3]) << 24)
                | (Byte(255f * LodTopSoil.Dilute(
                    share.R, sampledFallback[fallbackAt + 0] / 255f)) << 16)
                | (Byte(255f * LodTopSoil.Dilute(
                    share.G, sampledFallback[fallbackAt + 1] / 255f)) << 8)
                | Byte(255f * LodTopSoil.Dilute(
                    share.B, sampledFallback[fallbackAt + 2] / 255f));
        }

        // After every row is final, never inside the loop: the `continue` above skips the
        // fallback for unusable slots, and a mirror written mid-loop would keep the previous
        // refresh's value for exactly those.
        MirrorRow(FallbackRow, fallbackUniforms);
        MirrorRow(PageRow, pageUniforms);
    }

    /// <summary>
    /// Copies one packed row into a flat RGBA float array, in the same channel order the
    /// texture upload produces, so the shader reads the same numbers whichever it asks.
    /// </summary>
    void MirrorRow(int row, float[] into)
    {
        for (int slot = 0; slot < MaxSlots; slot++)
        {
            int packed = slotTable[SlotTableTexel(slot, row)];
            int at = slot * 4;
            into[at + 0] = ((packed >> 16) & 0xFF) / 255f;
            into[at + 1] = ((packed >> 8) & 0xFF) / 255f;
            into[at + 2] = (packed & 0xFF) / 255f;
            into[at + 3] = ((packed >> 24) & 0xFF) / 255f;
        }
    }

    /// <summary>A slot whose block carries a climate map but no season map: nothing to blend.</summary>
    bool NoSeasonMap(int slot)
    {
        Block? block = slot < representative.Count ? representative[slot] : null;
        return block != null && block.SeasonColorMapResolved == null;
    }

    static int Byte(float value) => Math.Clamp((int)MathF.Round(value), 0, 255);

    /// <summary>
    /// The two things that do not vary with height: the lattice-averaged season pixel, and the
    /// raw temperature the weight is computed from. Taken at sea level, where the adjusted and raw
    /// temperatures are the same value so no reconstruction is needed.
    ///
    /// The season pixel is recovered rather than read. Asking the engine for the season map alone
    /// returns `white * (1 - w) + season * w`, and asking for both returns
    /// `climate * (1 - w) + season * w`; the difference between them is `(255 - climate) * (1 - w)`,
    /// which yields the engine's OWN weight with no temperature involved, and the season pixel
    /// follows. Recovering it this way rather than reproducing the season map's row hash keeps one
    /// more piece of engine arithmetic out of this mod - see G139 and G140 for why that matters.
    /// </summary>
    void SampleReference(IClientWorldAccessor world, Block block, int x, int z, int slot)
    {
        slotReferenceTaken[slot] = true;
        slotCorrectable[slot] = false;

        int y = (int)pendingSeaLevel;
        int maxX = world.BlockAccessor.MapSizeX - 1;
        int maxZ = world.BlockAccessor.MapSizeZ - 1;
        double temp = 0;
        double fr = 0, fg = 0, fb = 0, fa = 0;
        int tempSamples = 0, fullSamples = 0;
        var pos = new BlockPos(0, y, 0);

        for (int i = 0; i < SampleGridSide; i++)
        {
            int sx = GameMath.Clamp(x + (i - SampleGridSide / 2) * SampleGridStride, 0, maxX);
            for (int j = 0; j < SampleGridSide; j++)
            {
                int sz = GameMath.Clamp(z + (j - SampleGridSide / 2) * SampleGridStride, 0, maxZ);
                // This height IS sea level, so the adjusted temperature the climate read
                // returns is also the raw one and no reconstruction is involved.
                pos.Set(sx, y, sz);
                ClimateCondition? climate = world.BlockAccessor.GetClimateAt(
                    pos, EnumGetClimateMode.WorldGenValues);
                if (climate == null) continue;
                float rawHere = Climate.DescaleTemperature(climate.WorldGenTemperature);
                temp += rawHere;
                tempSamples++;

                int white = unchecked((int)0xFFFFFFFF);
                int full = world.ApplyColorMapOnRgba(
                    block.ClimateColorMapResolved, block.SeasonColorMapResolved, white, sx, y, sz);
                fr += (full >> 16) & 0xFF; fg += (full >> 8) & 0xFF; fb += full & 0xFF;
                fa += (full >> 24) & 0xFF;
                fullSamples++;
            }
        }

        int fallbackAt = slot * 4;
        if (fullSamples > 0)
        {
            sampledFallback[fallbackAt + 0] = (float)(fr / fullSamples);
            sampledFallback[fallbackAt + 1] = (float)(fg / fullSamples);
            sampledFallback[fallbackAt + 2] = (float)(fb / fullSamples);
            sampledFallback[fallbackAt + 3] = (float)(fa / fullSamples);
        }
        // The season colour comes off the map itself, at the column the SHADER reads rather
        // than the one the engine's CPU call reads. Those differ by up to 0.05 of a year, and
        // through the autumn turn that is worth about ten counts of red - which is exactly the
        // 5 to 6 percent excess red the owner measured against vanilla.
        ColorMap? season = block.SeasonColorMapResolved;
        int seasonAt = slot * 3;
        bool haveSeason = season == null || LodSeasonColor.TryAverage(
            season.Pixels, season.OuterSize?.Width ?? 0, season.OuterSize?.Height ?? 0,
            season.Padding, SeasonRel,
            out sampledSeason[seasonAt + 0], out sampledSeason[seasonAt + 1],
            out sampledSeason[seasonAt + 2]);
        if (season == null)
            sampledSeason[seasonAt + 0] = sampledSeason[seasonAt + 1]
                = sampledSeason[seasonAt + 2] = 0f;

        // Everything the shader needs from the CPU, or none of it. A slot that cannot answer
        // publishes NoPage and draws the engine's own answer flat, which is what every build
        // before the climate field drew for every slot.
        ColorMap? seasonMap = season;
        slotHasSeason[slot] = season != null;
        bool haveParts = haveSeason && tempSamples > 0 && fullSamples > 0;
        slotCorrectable[slot] = haveParts
            && seasonMap != null && seasonMap.ExtraFlags == 0
            && block.ClimateColorMapResolved != null;
    }

    /// <summary>
    /// True when every live tint used by this section has been sampled and published.
    /// Out-of-range slots are treated as identity because the mesher normalizes them to
    /// SlotNone; withholding such a section would disagree with what its mesh can encode.
    /// </summary>
    public bool SectionTintsReady(LodSection section) =>
        SectionTintsReady(section, readySlotCount);

    internal static bool SectionTintsReady(LodSection section, int readySlotCount)
    {
        for (int i = 0; i < section.Palette.Count; i++)
        {
            int slot = section.Palette[i].TintSlot;
            if (slot >= FirstDynamicSlot && slot < MaxSlots && slot >= readySlotCount) return false;
        }
        return true;
    }

    /// <summary>
    /// New slots are appearance work, not an ordinary seasonal update: they bypass the
    /// cadence immediately. Stable published tables retain the 30-second cadence.
    /// </summary>
    internal static bool RefreshDue(bool initialized, bool hasUnreadySlots,
        long elapsedMilliseconds, long intervalMilliseconds) =>
        !initialized || hasUnreadySlots || elapsedMilliseconds >= intervalMilliseconds;

    /// <summary>
    /// A new world must not briefly inherit the previous world's climate table. Existing
    /// slots stay registered, but tinted meshes wait until this world publishes them.
    /// </summary>
    public void InvalidateReadiness()
    {
        readySlotCount = FirstDynamicSlot;
        Array.Clear(slotReferenceTaken);
    }

    /// <summary>
    /// Positions each tint is averaged over, on a lattice of this many blocks. A seasonal
    /// map is not one colour: `seasonalGrass` is 128x16, and the engine picks the ROW from
    /// a hash of each block's own position, so what a field actually looks like is all
    /// sixteen rows mixed together. A single sample takes one row and paints every distant
    /// field with it - in midsummer the rows run #628100 to #97B825 around a true mean of
    /// #7B9C0D, so the green was off by up to a quarter in red, and it re-rolled every time
    /// the player moved far enough to change the hash.
    ///
    /// 64 positions eight blocks apart cover a 56-block square: wide enough for the hashes
    /// to decorrelate, narrow enough that the climate underneath them is still the player's
    /// own. The renderer updates one slot per frame and publishes the completed table at
    /// once, avoiding both a frame spike and a half-old/half-new seasonal palette.
    /// </summary>
    const int SampleGridSide = 8;
    const int SampleGridStride = 8;

    /// <summary>
    /// One lattice average, undiluted, with the range it collapsed. The renderer uses only
    /// the average; the range is what <see cref="Describe"/> reports, and it is carried here
    /// rather than measured separately so the diagnostic cannot describe a sampler the
    /// renderer is not using.
    /// </summary>
    public readonly record struct TintSpread(
        float R, float G, float B,
        float MinR, float MaxR, float MinG, float MaxG, float MinB, float MaxB);

    /// <summary>
    /// Correct the engine's blend of the two colour maps to the one the terrain shader draws.
    /// See <see cref="LodSeasonWeight"/> for why they differ; this is the application of it.
    ///
    /// The engine returns `climate * (1 - wEngine) + season * wEngine`, so the whole correction
    /// lives in the part that moved away from the climate colour, and neither the season pixel nor
    /// the season map's row has to be reproduced:
    /// <code>
    ///   corrected = climate + (engineAnswer - climate) * (wVanilla / wEngine)
    /// </code>
    /// The result stays a blend of the same two colours whenever `wVanilla` is in 0..1, which it
    /// is by construction, so it cannot leave the range the engine could have returned. It is
    /// clamped anyway; a byte that escaped would be a bright speck on distant ground.
    ///
    /// One extra colour-map call per sampled position. `RefreshSlot` skips this entirely for a
    /// slot it cannot correct, so the cost is only paid where it buys something.
    /// </summary>
    static int Corrected(IClientWorldAccessor world, Block block, int engineAnswer,
        int x, int y, int z, float scale)
    {
        int climateOnly = world.ApplyColorMapOnRgba(
            block.ClimateColorMapResolved, null, unchecked((int)0xFFFFFFFF), x, y, z);

        int result = unchecked((int)0xFF000000);
        for (int shift = 0; shift <= 16; shift += 8)
        {
            float climate = (climateOnly >> shift) & 0xFF;
            float engine = (engineAnswer >> shift) & 0xFF;
            int channel = (int)MathF.Round(climate + (engine - climate) * scale);
            result |= Math.Clamp(channel, 0, 255) << shift;
        }
        return result;
    }

    static TintSpread SampleGrid(IClientWorldAccessor world, Block block, int x, int y, int z)
    {
        // Clamped to the map: GetClimate answers 0 - freezing and bone dry - for a position
        // off the edge of the world, and one such sample drags the whole average with it.
        int maxX = world.BlockAccessor.MapSizeX - 1;
        int maxZ = world.BlockAccessor.MapSizeZ - 1;

        int r = 0, g = 0, b = 0;
        int minR = 255, maxR = 0, minG = 255, maxG = 0, minB = 255, maxB = 0;
        for (int i = 0; i < SampleGridSide; i++)
        {
            int sx = GameMath.Clamp(x + (i - SampleGridSide / 2) * SampleGridStride, 0, maxX);
            for (int j = 0; j < SampleGridSide; j++)
            {
                int sz = GameMath.Clamp(z + (j - SampleGridSide / 2) * SampleGridStride, 0, maxZ);

                int rgba = world.ApplyColorMapOnRgba(
                    block.ClimateColorMapResolved, block.SeasonColorMapResolved,
                    unchecked((int)0xFFFFFFFF), sx, y, sz);


                // Unpacked by hand rather than through ColorUtil.ToRGBAFloats, which
                // allocates a float[4] per call and this now calls it 64 times per slot
                // per height. The channel order is the one that function uses, and it is
                // the trap here: ApplyColorMapOnRgba flips red and blue by default, so red
                // arrives at bits 16-23. Reading red out of the low byte swapped R and B
                // and turned every grass tint teal.
                int pr = (rgba >> 16) & 0xFF, pg = (rgba >> 8) & 0xFF, pb = rgba & 0xFF;
                r += pr; g += pg; b += pb;
                if (pr < minR) minR = pr; if (pr > maxR) maxR = pr;
                if (pg < minG) minG = pg; if (pg > maxG) maxG = pg;
                if (pb < minB) minB = pb; if (pb > maxB) maxB = pb;
            }
        }

        const float scale = SampleGridSide * SampleGridSide * 255f;
        return new TintSpread(r / scale, g / scale, b / scale,
            minR / 255f, maxR / 255f, minG / 255f, maxG / 255f, minB / 255f, maxB / 255f);
    }

    /// <summary>
    /// The game's own colour-map answer for one exact block, with no averaging and no
    /// dilution. This is the reference the slot is supposed to reproduce.
    ///
    /// It is the CPU path, not the terrain shader: `colormap.vsh` derives the same two map
    /// coordinates itself and adds per-block value noise on both axes. The two agree on what
    /// the maps say at a position, so a gap between this and the slot is the mod's own doing,
    /// but a small difference against what a screenshot measures is expected and is not
    /// evidence on its own.
    /// </summary>
    static (float R, float G, float B) SamplePoint(
        IClientWorldAccessor world, Block block, int x, int y, int z)
    {
        int rgba = world.ApplyColorMapOnRgba(
            block.ClimateColorMapResolved, block.SeasonColorMapResolved,
            unchecked((int)0xFFFFFFFF), x, y, z);
        return (((rgba >> 16) & 0xFF) / 255f, ((rgba >> 8) & 0xFF) / 255f, (rgba & 0xFF) / 255f);
    }

    /// <summary>
    /// Take one slot apart, for `.dltint`.
    ///
    /// Three things separate the colour a cached surface is multiplied by from the colour the
    /// game would multiply the same block by, and each has its own line here so a reading can
    /// say which one is responsible rather than only that they disagree:
    ///
    /// - the slot's untinted share is whichever block claimed the 1/8 bucket first, and may
    ///   not be this block's own;
    /// - the tint is averaged over a 56-block lattice and all sixteen season-map rows, where
    ///   the game reads one exact position;
    /// - the table holds two heights and the shader interpolates between them linearly, where
    ///   the game's own seasonal weight falls off on a curve that is nothing like a line.
    ///
    /// Every value is reported undiluted unless the line says otherwise, because the stored
    /// table is already diluted and comparing a diluted number against the game's undiluted
    /// one would blame the sampler for the share.
    /// </summary>
    public IEnumerable<string> Describe(
        IClientWorldAccessor world, Block block, int slot, LodUntintedShare blockShare,
        int x, int y, int z)
    {
        if (slot == SlotFrostableUnmapped)
        {
            yield return $"{block.Code} at {x},{y},{z} | slot {slot} (frostable unmapped): "
                + "no colour map; drawn with its stored colour plus vanilla cold-weather luminance frost.";
            yield break;
        }
        if (slot < FirstDynamicSlot || slot >= representative.Count)
        {
            yield return $"{block.Code} has no live tint slot: it is drawn with its stored colour "
                + "exactly as captured. Nothing here applies to it.";
            yield break;
        }

        Block claimant = representative[slot] ?? block;
        LodUntintedShare slotShare = untintedShare[slot];

        yield return $"{block.Code} at {x},{y},{z} | sea level {world.SeaLevel} | "
            + $"slot {slot} of {representative.Count - 1} ({readySlotCount - 1} published)";
        yield return $"  maps: climate {block.ClimateColorMap ?? "none"}, "
            + $"season {block.SeasonColorMap ?? "none"}";
        yield return $"  slot claimed by {claimant.Code}"
            + (claimant.Code == block.Code ? " (this block)" : " (A DIFFERENT BLOCK)");
        yield return $"  untinted share: this block {Fmt(blockShare.R, blockShare.G, blockShare.B)}, "
            + $"slot carries {Fmt(slotShare.R, slotShare.G, slotShare.B)}";

        // What a slot draws when the SHADER cannot finish it - no paged climate map, or the
        // tropical season weight this mod does not reproduce. When it can, the D lines the
        // renderer adds are the ones that describe what reaches the screen; this is the floor
        // underneath them.
        int fallback = slotTable[SlotTableTexel(slot, FallbackRow)];
        (float dr, float dg, float db) = (((fallback >> 16) & 0xFF) / 255f,
            ((fallback >> 8) & 0xFF) / 255f, (fallback & 0xFF) / 255f);
        int page = (slotTable[SlotTableTexel(slot, PageRow)] >> 16) & 0xFF;

        // No angle brackets anywhere in this report. The client parses chat text as markup, so
        // a bare '>' reads as a closing tag with nothing open; it errors, and because the chat
        // scrollback is re-parsed on every redraw it keeps erroring until the message scrolls
        // away. An arrow written as '->' cost the whole panel.
        yield return $"  A flat fallback for this slot: diluted {Fmt(dr, dg, db)} "
            + $"| undiluted {Fmt(Undilute(slotShare.R, dr), Undilute(slotShare.G, dg), Undilute(slotShare.B, db))}"
            + (page == LodClimateMapPages.NoPage
                ? "   (THIS IS WHAT DRAWS: the shader cannot finish this slot)"
                : "   (not used: the shader finishes this slot, see the D lines)");

        // The lattice average and one single position, with the spread that separates them.
        TintSpread here = SampleGrid(world, block, x, y, z);
        (float pr, float pg, float pb) = SamplePoint(world, block, x, y, z);

        yield return $"  B lattice average at this height: {Fmt(here.R, here.G, here.B)}   "
            + "(64 positions, the average distant terrain is meant to be a summary of)";
        yield return $"  C game's own answer, this exact block: {Fmt(pr, pg, pb)}   "
            + "(ONE random season row: compare against B, never against a single draw. See G145)";
        yield return $"  lattice spread at this height: R {here.MinR:0.000}..{here.MaxR:0.000} "
            + $"G {here.MinG:0.000}..{here.MaxG:0.000} B {here.MinB:0.000}..{here.MaxB:0.000}";

        float dist = y - world.SeaLevel;
        ClimateCondition? climateHere = world.BlockAccessor.GetClimateAt(
            new BlockPos(x, y, z), EnumGetClimateMode.WorldGenValues);
        if (climateHere == null)
        {
            yield return "  climate here: unavailable";
            yield break;
        }

        float adjustedHere = Climate.DescaleTemperature(climateHere.WorldGenTemperature);
        yield return $"  climate here: temperature {climateHere.WorldGenTemperature:0.0}C, "
            + $"adjusted {adjustedHere:0.0}/255, {dist:0} blocks above sea level";
        yield return $"  season: read off the map at the shader's own column, SeasonRel "
            + $"{SeasonRel:0.0000}";
    }


    /// <summary>The tint a diluted table entry was built from. Guarded: a share of 1 keeps nothing.</summary>
    static float Undilute(float share, float diluted) =>
        share >= 0.999f ? 1f : (diluted - share) / (1f - share);

    static string Fmt(float r, float g, float b) => $"R{r:0.000} G{g:0.000} B{b:0.000}";
}

/// <summary>
/// Tracks one incremental seasonal tint + climate refresh pass with separate tint-slot and
/// climate-row cursors. Late tint slots never restart or wait on the 128-row climate pass once
/// the initial table is live, and blocking startup/unready passes share a 1 ms per-frame sampling
/// budget while non-blocking periodic refreshes stay at one unit per frame.
/// </summary>
internal struct LodSeasonalRefreshStepper
{
    public const double BlockingMaxMilliseconds = 1.0;

    public bool Active { get; private set; }
    public int TintSlot { get; private set; }
    public int ClimateRow { get; private set; }

    public void BeginFullPass()
    {
        Active = true;
        TintSlot = LodTintRegistry.FirstDynamicSlot;
        ClimateRow = 0;
    }

    public void Reset()
    {
        Active = false;
        TintSlot = 0;
        ClimateRow = 0;
    }

    /// <summary>
    /// Sample an unready suffix of newly registered tint slots while no full pass is running,
    /// without touching the climate field or resetting the periodic full-pass cadence.
    /// </summary>
    public static void StepIdleUnreadySlots(
        int readySlotCount,
        int totalTintSlots,
        Action<int> sampleTintSlot,
        Action<int> publishTintPrefix,
        double maxMilliseconds = BlockingMaxMilliseconds,
        Func<long>? timestamp = null,
        long? ticksPerSecond = null)
    {
        int slot = Math.Max(LodTintRegistry.FirstDynamicSlot, readySlotCount);
        if (slot >= totalTintSlots) return;

        Func<long> clock = timestamp ?? System.Diagnostics.Stopwatch.GetTimestamp;
        long freq = ticksPerSecond ?? System.Diagnostics.Stopwatch.Frequency;
        long started = clock();
        long budgetTicks = Math.Max(1L, (long)Math.Ceiling(maxMilliseconds * freq / 1000.0));
        int sampled = 0;
        while (slot < totalTintSlots)
        {
            if (sampled > 0 && clock() - started >= budgetTicks) break;
            sampleTintSlot(slot++);
            sampled++;
        }
        if (sampled > 0) publishTintPrefix(slot);
    }

    /// <summary>
    /// Advance an active full pass. When blocking (<paramref name="initialized"/> is false or
    /// <paramref name="hasUnreadySlots"/> returns true), samples multiple units up to
    /// <paramref name="blockingMaxMilliseconds"/> per frame (always at least one unit); otherwise
    /// advances exactly one unit per frame. Once tints catch up on an initialized world with
    /// unready slots, publishes the sampled tint prefix immediately and lets climate rows continue
    /// at one row per frame. Defers the final completion sweep to the next frame if sampling
    /// already consumed the blocking budget.
    /// </summary>
    public void StepActiveFullPass(
        bool initialized,
        Func<bool> hasUnreadySlots,
        Func<int> totalTintSlots,
        int totalClimateRows,
        Action<int> sampleTintSlot,
        Action<int> sampleClimateRow,
        Action<int> publishTintPrefix,
        Action<int> completeFullPass,
        double blockingMaxMilliseconds = BlockingMaxMilliseconds,
        Func<long>? timestamp = null,
        long? ticksPerSecond = null)
    {
        if (!Active) return;

        Func<long> clock = timestamp ?? System.Diagnostics.Stopwatch.GetTimestamp;
        long freq = ticksPerSecond ?? System.Diagnostics.Stopwatch.Frequency;
        long started = clock();
        long budgetTicks = Math.Max(1L, (long)Math.Ceiling(blockingMaxMilliseconds * freq / 1000.0));
        int unitsDone = 0;

        while (true)
        {
            bool blocking = !initialized || hasUnreadySlots();
            if (unitsDone > 0 && (!blocking || clock() - started >= budgetTicks)) return;

            int tintUnits = totalTintSlots();
            if (TintSlot < tintUnits)
            {
                sampleTintSlot(TintSlot++);
                unitsDone++;
                if (initialized && TintSlot >= totalTintSlots() && hasUnreadySlots())
                {
                    publishTintPrefix(TintSlot);
                }
                continue;
            }

            if (ClimateRow < totalClimateRows)
            {
                sampleClimateRow(ClimateRow++);
                unitsDone++;
                continue;
            }

            // Both phases are done: if we already spent the sampling budget on this frame,
            // leave the final sweep/publish for the next frame so sampling + sweep never stack.
            if (unitsDone > 0 && clock() - started >= budgetTicks) return;

            Active = false;
            completeFullPass(TintSlot);
            return;
        }
    }
}
