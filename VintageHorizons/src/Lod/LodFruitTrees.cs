using System.Collections.Concurrent;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace VintageHorizons;

/// <summary>
/// What a fruit tree's foliage is showing, as a palette variant.
///
/// The game has one foliage block for every species. The species and the season's state live in
/// the block entity, which only the world holding the chunk can read, so a palette keyed by block
/// id drew every fruit tree as one thing: the type's own colour, which is its bark. Capture reads
/// the entity where the job is created, as it does for a chisel (LodChiselStandIn), and the runs
/// it builds carry a variant such as "cherry:flowering".
///
/// A variant says what was true when the column was last captured. The game cannot say what an
/// unloaded tree is doing, so a tree seen in blossom keeps its blossom until it is seen again.
///
/// The trunk and branches are one block for every species too, and their entity holds the same
/// species. Their variant (<see cref="WoodVariantOf"/>) names only the species and whether the
/// tree is dead: bark does not change with the season. Before 0.5.4-dev.34 every trunk drew one
/// colour, and that colour was the cut end's (<c>treetrunk.png</c>), not the bark the sides wear:
/// owner's paired shots 2026-12-03 19:52, a grey and a dark red-brown trunk in vanilla against
/// two pale ones here.
/// </summary>
public static class LodFruitTrees
{
    const int ChunkSize = GlobalConstants.ChunkSize;

    static readonly ConcurrentDictionary<(string, EnumFoliageState), string> Variants = new();

    /// <summary>A variant's text; the same instance every time, so a chunk full of one tree allocates once.</summary>
    public static string VariantOf(string treeType, EnumFoliageState state) =>
        Variants.GetOrAdd((treeType, state), key => key.Item1 + ":" + StateName(key.Item2));

    public static string StateName(EnumFoliageState state) => state switch
    {
        EnumFoliageState.DormantNoLeaves => "bare",
        EnumFoliageState.Flowering => "flowering",
        EnumFoliageState.Fruiting => "fruiting",
        EnumFoliageState.Ripe => "ripe",
        EnumFoliageState.Dead => "dead",
        _ => "plain",
    };

    /// <summary>
    /// A trunk's or branch's variant: its species, and dead or not. Every living state is "plain",
    /// so one tree's wood is one run however its leaves are doing.
    /// </summary>
    public static string WoodVariantOf(string treeType, EnumFoliageState state) =>
        VariantOf(treeType, state == EnumFoliageState.Dead ? EnumFoliageState.Dead : EnumFoliageState.Plain);

    static readonly ConcurrentDictionary<(string, char), string> WoodShapes = new();

    /// <summary>
    /// A trunk's or branch's variant with the way the game draws it (0.5.4-dev.37): "cherry:plain:x"
    /// for a sideways branch growing along X, ":z" along Z, ":y" for a stem or an upright branch
    /// (<see cref="WoodAxisOf"/>). The look is the same for every axis (<see cref="LookKey"/>); the
    /// axis picks the box level 0 draws (LodSubBlockProfiles.FruitBarX). Before it, every branch off
    /// the ground drew as a whole cube, which with the crown gone in winter stood as a chunky knot
    /// either side of the trunk where vanilla shows thin bars (owner's shots, 2026-12-04 19:18).
    /// </summary>
    public static string WoodVariantOf(string treeType, EnumFoliageState state, char axis) =>
        axis is not ('x' or 'y' or 'z')
            ? WoodVariantOf(treeType, state)
            : WoodShapes.GetOrAdd((WoodVariantOf(treeType, state), axis), key => key.Item1 + ":" + key.Item2);

    /// <summary>
    /// The axis the game draws a fruit tree part along, or '\0' where it is not one of its bars or
    /// poles: a cutting, or a part whose shape vanilla would not pick (BlockEntityFruitTreeBranch
    /// .GenMeshes: "stem", "branch-ud", "branch-n|e|s|w").
    /// </summary>
    public static char WoodAxisOf(EnumTreePartType partType, BlockFacing? growthDir) => partType switch
    {
        EnumTreePartType.Stem => 'y',
        EnumTreePartType.Branch when growthDir != null => growthDir.Axis switch
        {
            EnumAxis.X => 'x',
            EnumAxis.Z => 'z',
            _ => 'y',
        },
        _ => '\0',
    };

    /// <summary>
    /// The axis a wood variant carries (<see cref="WoodVariantOf(string, EnumFoliageState, char)"/>),
    /// or '\0'. Only a fruit tree's wood variant, "species:plain|dead:x|y|z", has one: a wet slab's
    /// "wet:domain:x" names a liquid, whose code may end the same way, even "wet:plain:x" (Sol, review of dev.37).
    /// </summary>
    public static char AxisOf(string? variant)
    {
        if (variant is not { Length: > 2 } || variant[^2] != ':' || variant[^1] is not ('x' or 'y' or 'z')
            || LodWetSlab.IsWet(variant)) return '\0';
        int stateColon = variant.LastIndexOf(':', variant.Length - 3);
        if (stateColon <= 0 || variant.IndexOf(':') != stateColon) return '\0';
        ReadOnlySpan<char> state = variant.AsSpan(stateColon + 1, variant.Length - 3 - stateColon);
        return state.SequenceEqual("plain") || state.SequenceEqual("dead") ? variant[^1] : '\0';
    }

    /// <summary>A variant without its axis: what its look is keyed and resolved by.</summary>
    public static string LookKey(string variant) =>
        AxisOf(variant) == '\0' ? variant : variant.Substring(0, variant.Length - 2);

    /// <summary>
    /// Whether a crown in this state shows no leaves: captured as its twigs (LodFruitTwigs) since
    /// 0.5.4-dev.38, and as nothing in dev.35-37. The game draws a bare or dead tree's
    /// foliage block as a few twigs, a quarter to a third of the block (sticks1-3.png), and the
    /// trunk and ground show through. Drawn as a crown it was a solid brown blob where vanilla
    /// shows a bare tree (owner, 2026-12-04). Recorded as air, nothing has to learn that it covers
    /// nothing: the mesher, the coarse levels' vote, cover and a server's sections all agree, and
    /// the wood the crown stopped (LodMesher.CanopyStart) draws again.
    /// </summary>
    public static bool ShowsNoCrown(EnumFoliageState state) =>
        state is EnumFoliageState.DormantNoLeaves or EnumFoliageState.Dead;

    /// <summary>
    /// The mean of vanilla 1.22.7's twelve <c>bark.png</c> files (<see cref="MeanBark"/>): what a
    /// trunk draws when the barks cannot be read, and what a server stores on a trunk's variant.
    /// </summary>
    public static readonly (float R, float G, float B) FallbackBark = (94f, 78f, 55f);

    /// <summary><see cref="FallbackBark"/> as a palette colour: opaque, red in the low byte.</summary>
    public static readonly int FallbackBarkColor = unchecked((int)0xFF000000) | 55 << 16 | 78 << 8 | 94;

    /// <summary>
    /// The colour of a trunk whose species is not known - captured before trunks carried one, or
    /// with Fruit Tree Colors off: the plain mean of every species' bark, so no one tree is favoured.
    /// Null when there is none to average.
    /// </summary>
    public static (float R, float G, float B)? MeanBark(IEnumerable<(float R, float G, float B)> barks)
    {
        float r = 0f, g = 0f, b = 0f;
        int n = 0;
        foreach (var bark in barks)
        {
            r += bark.R;
            g += bark.G;
            b += bark.B;
            n++;
        }
        return n == 0 ? null : (r / n, g / n, b / n);
    }

    /// <summary>The species and state a variant names; false for one this build cannot read.</summary>
    public static bool TryParse(string variant, out string treeType, out EnumFoliageState state)
    {
        treeType = "";
        state = EnumFoliageState.Plain;
        variant = LookKey(variant);
        int colon = variant.LastIndexOf(':');
        if (colon <= 0) return false;
        treeType = variant.Substring(0, colon);
        string name = variant.Substring(colon + 1);
        foreach (EnumFoliageState candidate in Enum.GetValues<EnumFoliageState>())
        {
            if (StateName(candidate) != name) continue;
            state = candidate;
            return true;
        }
        return false;
    }

    /// <summary>
    /// Every fruit tree foliage and wood block's variant in a column, by LodChiselStandIn.IndexOf;
    /// a crown with no leaves (<see cref="ShowsNoCrown"/>) is its twigs (LodFruitTwigs.VariantOf),
    /// which every reader but level 0's mesher takes for air (0.5.4-dev.38; dev.35 recorded air). The id is the block's solid layer: where water has spread into a crown's
    /// cell, capture reads the water there, the ids differ, and the water keeps its cell (Sol,
    /// review of dev.35). Call where
    /// the capture job is created, never on the worker: a chunk's block-entity dictionary belongs
    /// to the thread that owns the chunk. A dormant tree the game has not set up yet has no species
    /// and is left out, so it keeps the block's own look. Null when the column has none.
    /// </summary>
    /// <summary>The variant string for one fruit tree block entity, or null if not a fruit tree part.</summary>
    public static string? VariantOf(BlockEntity? entity)
    {
        if (entity is not BlockEntityFruitTreePart part) return null;
        bool foliage = part is BlockEntityFruitTreeFoliage;
        if (!foliage && part is not BlockEntityFruitTreeBranch) return null;
        return PartVariantOf(foliage, part.TreeType, part.FoliageState, part.PartType, part.GrowthDir);
    }

    /// <summary>
    /// <see cref="VariantOf(BlockEntity)"/> from a part's stored fields rather than a live entity:
    /// the direct savegame import reads the same four fields out of the saved attributes
    /// (LodSavegameColumnDecoder), and the two must never disagree. <paramref name="foliage"/> is a
    /// crown (<c>BlockEntityFruitTreeFoliage</c>); otherwise a trunk or branch.
    /// </summary>
    public static string? PartVariantOf(bool foliage, string? treeType, EnumFoliageState state,
        EnumTreePartType partType, BlockFacing? growthDir)
    {
        if (string.IsNullOrEmpty(treeType)) return null;
        if (foliage)
        {
            // A dead crown's twigs name no species, so no season leafs them out again.
            return state == EnumFoliageState.Dead
                ? LodFruitTwigs.VariantOf(growthDir)
                : ShowsNoCrown(state)
                    ? LodFruitTwigs.VariantOf(growthDir, treeType)
                    : VariantOf(treeType, state);
        }
        return WoodVariantOf(treeType, state, WoodAxisOf(partType, growthDir));
    }

    public static Dictionary<int, (int BlockId, string? Variant)>? Collect(
        IWorldChunk?[] chunks, int chunkX, int chunkZ)
    {
        Dictionary<int, (int, string?)>? found = null;
        int baseX = chunkX * ChunkSize;
        int baseZ = chunkZ * ChunkSize;

        for (int cy = 0; cy < chunks.Length; cy++)
        {
            IWorldChunk? chunk = chunks[cy];
            if (chunk == null || chunk.Disposed) continue;
            var entities = chunk.BlockEntities;
            if (entities == null || entities.Count == 0) continue;

            foreach (BlockEntity entity in entities.Values)
            {
                if (entity is not BlockEntityFruitTreePart part || part.Pos == null) continue;
                string? variant = VariantOf(entity);
                if (variant == null) continue;

                int lx = part.Pos.X - baseX;
                int lz = part.Pos.Z - baseZ;
                int y = part.Pos.Y;
                if (lx < 0 || lx >= ChunkSize || lz < 0 || lz >= ChunkSize || y / ChunkSize != cy) continue;

                // The id the worker will read here, so a block replaced since does not match.
                int blockId = chunk.UnpackAndReadBlock(
                    ((y % ChunkSize) * ChunkSize + lz) * ChunkSize + lx, BlockLayersAccess.Solid);
                if (blockId <= 0) continue;

                (found ??= new Dictionary<int, (int, string?)>())[LodChiselStandIn.IndexOf(lx, y, lz)] =
                    (blockId, variant);
            }
        }
        return found;
    }

    /// <summary>
    /// How much of a fruit-bearing tree's outline its fruit fills, and how much of a tree in bloom
    /// its bare branches do. Judged from the game's models, not measured: a tree in leaf is nearly
    /// all leaf, and a blossoming one shows no leaves unless it is evergreen.
    /// </summary>
    public const float FruitShare = 0.15f;
    public const float BranchShareInBloom = 0.2f;

    /// <summary>
    /// The parts a tree in this state shows. Leaves take the live tint and nothing else does,
    /// the same split the game makes: only leaf elements name a colour map. A tree with no leaves
    /// is untinted throughout, which <see cref="LodModelParts.TryCompose"/> answers with false.
    /// </summary>
    /// <param name="evergreenBloom">
    /// For an evergreen, how much of its block the blossom picture covers; null for a tree that
    /// drops its leaves. An evergreen flowers in leaf: the game draws its blossoms over tinted
    /// leaves, and they cover a few percent of the block for breadfruit and pomegranate, about a
    /// third for olive and orange (vanilla 1.22.7 largeblossom.png). Drawn like a deciduous tree's
    /// bloom it was pale where the game's is green.
    /// </param>
    public static IEnumerable<LodModelParts.Part> PartsOf(EnumFoliageState state,
        (float R, float G, float B) leaf, (float R, float G, float B) blossom,
        (float R, float G, float B) fruit, (float R, float G, float B) bark, float? evergreenBloom = null)
    {
        switch (state)
        {
            case EnumFoliageState.Flowering when evergreenBloom is { } bloom:
                float share = Math.Clamp(bloom, 0f, 1f);
                yield return new(leaf.R, leaf.G, leaf.B, 1f - share, true);
                yield return new(blossom.R, blossom.G, blossom.B, share, false);
                break;
            case EnumFoliageState.Flowering:
                yield return new(blossom.R, blossom.G, blossom.B, 1f - BranchShareInBloom, false);
                yield return new(bark.R, bark.G, bark.B, BranchShareInBloom, false);
                break;
            case EnumFoliageState.DormantNoLeaves:
            case EnumFoliageState.Dead:
                yield return new(bark.R, bark.G, bark.B, 1f, false);
                break;
            case EnumFoliageState.Fruiting:
            case EnumFoliageState.Ripe:
                yield return new(leaf.R, leaf.G, leaf.B, 1f - FruitShare, true);
                yield return new(fruit.R, fruit.G, fruit.B, FruitShare, false);
                break;
            default:
                yield return new(leaf.R, leaf.G, leaf.B, 1f, true);
                break;
        }
    }
}
