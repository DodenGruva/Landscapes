using System.Numerics;
using Vintagestory.API.MathTools;

namespace VintageHorizons;

/// <summary>
/// The twigs the game draws in a bare or dead fruit tree's crown (0.5.4-dev.38): every foliage
/// block of a fruit tree carries <c>sticks1.png</c> on two or three flat cards
/// (BlockEntityFruitTreeFoliage, <c>sticks/*</c> of <c>leaves-ver</c> or <c>leaves-hor</c>), drawn
/// in every season and hidden by the leaves until they fall. Before this a bare crown was nothing
/// at all, and the owner's paired shots (2026-12-04 19:18) showed vanilla's dense dark sprays
/// where ours stood empty; he asked for them "as identical as possible".
///
/// A crown cell is captured as the foliage block with a twig variant naming the way the crown
/// grows (<see cref="VariantOf"/>). Level 0 draws its cards, one packed record each, which the
/// vertex stage turns into vanilla's own corners (<see cref="Corner"/>, mirrored by
/// <c>vhTwigVertex</c> in <c>lodsubblock.vsh</c>); coarser levels draw nothing, and every other
/// reader takes the cell for air (FlagThin and FlagCrossed, <see cref="LodBlockPolicy.VariantFlags"/>).
/// </summary>
public static class LodFruitTwigs
{
    /// <summary>
    /// A crown's twig variant: "twigs:", the way it grows (u n e s w), ":" and its species, as
    /// "twigs:e:cherry" (0.5.4-dev.40). The species lets a crown the season makes bare
    /// (LodFruitSeason) leaf out again in spring; dev.38-39 wrote "twigs:e" alone, which is still
    /// read and stays twigs.
    /// </summary>
    public const string Prefix = "twigs:";

    /// <summary>The growth directions in the order this class numbers them.</summary>
    public const string Directions = "unesw";

    static readonly System.Collections.Concurrent.ConcurrentDictionary<(int, string), string> Variants = new();

    /// <summary>The twig variant of a crown of this species growing this way: up, or out to one side.</summary>
    public static string VariantOf(BlockFacing? growthDir, string treeType) =>
        VariantOf(DirectionOf(growthDir), treeType);

    static readonly string[] Bare = { "twigs:u", "twigs:n", "twigs:e", "twigs:s", "twigs:w" };

    /// <summary>
    /// A dead crown's twig variant: the direction alone, as dev.38-39 wrote every crown. With no
    /// species the season display (LodFruitSeasonView) cannot leaf it out, and a dead tree stays
    /// bare (Sol, round 14).
    /// </summary>
    public static string VariantOf(BlockFacing? growthDir) => Bare[DirectionOf(growthDir)];

    /// <summary>The twig variant for a direction number; the same instance every time.</summary>
    public static string VariantOf(int direction, string treeType) =>
        Variants.GetOrAdd((direction, treeType), key => Prefix + Directions[key.Item1] + ":" + key.Item2);

    /// <summary>
    /// The number of a growth direction. The game draws a crown that grows up or down with
    /// <c>foliage-ver</c>, and one growing sideways with <c>foliage-hor-n|e|s|w</c>.
    /// </summary>
    public static int DirectionOf(BlockFacing? growthDir) => growthDir?.Index switch
    {
        0 => 1, // north
        1 => 2, // east
        2 => 3, // south
        3 => 4, // west
        _ => 0, // up, down or unknown
    };

    public static bool IsTwigs(string? variant) =>
        variant != null && variant.StartsWith(Prefix, StringComparison.Ordinal)
        && variant.Length > Prefix.Length && Directions.Contains(variant[Prefix.Length])
        && (variant.Length == Prefix.Length + 1
            || (variant.Length > Prefix.Length + 2 && variant[Prefix.Length + 1] == ':'));

    /// <summary>A twig variant's direction number, or -1.</summary>
    public static int DirectionOf(string? variant) =>
        IsTwigs(variant) ? Directions.IndexOf(variant![Prefix.Length]) : -1;

    /// <summary>A twig variant's species, or null for one written before twigs carried it.</summary>
    public static string? SpeciesOf(string? variant) =>
        IsTwigs(variant) && variant!.Length > Prefix.Length + 2 ? variant.Substring(Prefix.Length + 2) : null;

    /// <summary>How many cards a crown growing this way has: two upright, three sideways.</summary>
    public static int CardCount(int direction) => direction == 0 ? 2 : 3;

    /// <summary>The first value of the packed field that names a card (LodPackedQuadFormat.TwigFieldBase).</summary>
    public static int CodeOf(int direction, int card) => direction * 3 + card;

    public const int CodeCount = 15;

    /// <summary>
    /// Each card's corners before the game's per-block jitter, in blocks from the cell's corner,
    /// with the picture's u and v: vanilla 1.22.7's ShapeTesselator over <c>sticks/*</c>, then the
    /// shape's rotateY for <c>foliage-hor-*</c> (the checks rebuild these from the game's own files
    /// and API). By <see cref="CodeOf"/>, then corner 0..3.
    /// </summary>
    static readonly float[,] Static =
    {
        // u card 0, card 1
        { 0.5f, 0f, 0.03125f, 1f, 1f, 0.5f, 1f, 0.03125f, 1f, 0f, 0.5f, 1f, 1.03125f, 0f, 0f, 0.5f, 0f, 1.03125f, 0f, 1f },
        { 0.03125f, 0f, 0.5f, 1f, 1f, 0.03125f, 1f, 0.5f, 1f, 0f, 1.03125f, 1f, 0.5f, 0f, 0f, 1.03125f, 0f, 0.5f, 0f, 1f },
        { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 },
        // n
        { 0f, 0.428347f, 0.977903f, 1f, 1f, 0f, 1.135454f, 0.270796f, 1f, 0f, 1f, 1.135454f, 0.270796f, 0f, 0f, 1f, 0.428347f, 0.977903f, 0f, 1f },
        { 0.46875f, 0.759803f, 1.309359f, 1f, 1f, 0.46875f, 1.46691f, 0.602252f, 1f, 0f, 0.46875f, 0.759803f, -0.104854f, 0f, 0f, 0.46875f, 0.052697f, 0.602252f, 0f, 1f },
        { 0f, 0.459597f, 0.996653f, 1f, 1f, 0f, 0.459597f, -0.003347f, 1f, 0f, 1f, 0.459597f, -0.003347f, 0f, 0f, 1f, 0.459597f, 0.996653f, 0f, 1f },
        // e
        { 0.022097f, 0.428347f, 0f, 1f, 1f, 0.729204f, 1.135454f, 0f, 1f, 0f, 0.729204f, 1.135454f, 1f, 0f, 0f, 0.022097f, 0.428347f, 1f, 0f, 1f },
        { -0.309359f, 0.759803f, 0.46875f, 1f, 1f, 0.397748f, 1.46691f, 0.46875f, 1f, 0f, 1.104854f, 0.759803f, 0.46875f, 0f, 0f, 0.397748f, 0.052697f, 0.46875f, 0f, 1f },
        { 0.003347f, 0.459597f, 0f, 1f, 1f, 1.003347f, 0.459597f, 0f, 1f, 0f, 1.003347f, 0.459597f, 1f, 0f, 0f, 0.003347f, 0.459597f, 1f, 0f, 1f },
        // s
        { 1f, 0.428347f, 0.022097f, 1f, 1f, 1f, 1.135454f, 0.729204f, 1f, 0f, 0f, 1.135454f, 0.729204f, 0f, 0f, 0f, 0.428347f, 0.022097f, 0f, 1f },
        { 0.53125f, 0.759803f, -0.309359f, 1f, 1f, 0.53125f, 1.46691f, 0.397748f, 1f, 0f, 0.53125f, 0.759803f, 1.104854f, 0f, 0f, 0.53125f, 0.052697f, 0.397748f, 0f, 1f },
        { 1f, 0.459597f, 0.003347f, 1f, 1f, 1f, 0.459597f, 1.003347f, 1f, 0f, 0f, 0.459597f, 1.003347f, 0f, 0f, 0f, 0.459597f, 0.003347f, 0f, 1f },
        // w
        { 0.977903f, 0.428347f, 1f, 1f, 1f, 0.270796f, 1.135454f, 1f, 1f, 0f, 0.270796f, 1.135454f, 0f, 0f, 0f, 0.977903f, 0.428347f, 0f, 0f, 1f },
        { 1.309359f, 0.759803f, 0.53125f, 1f, 1f, 0.602252f, 1.46691f, 0.53125f, 1f, 0f, -0.104854f, 0.759803f, 0.53125f, 0f, 0f, 0.602252f, 0.052697f, 0.53125f, 0f, 1f },
        { 0.996653f, 0.459597f, 1f, 1f, 1f, -0.003347f, 0.459597f, 1f, 1f, 0f, -0.003347f, 0.459597f, 0f, 0f, 0f, 0.996653f, 0.459597f, 0f, 0f, 1f },
    };

    /// <summary>A card's corner before jitter, in blocks from its cell's corner, and its u, v.</summary>
    public static (Vector3 Position, Vector2 Uv) StaticCorner(int code, int corner)
    {
        int at = corner * 5;
        return (new Vector3(Static[code, at], Static[code, at + 1], Static[code, at + 2]),
            new Vector2(Static[code, at + 3], Static[code, at + 4]));
    }

    /// <summary>
    /// A card's corner as the game draws it at world block (x, y, z), in blocks from that block's
    /// corner: <c>BlockEntityFruitTreeFoliage.CopyRndSticksMesh</c>, a shift of up to a tenth of a
    /// block on each axis and a tilt of up to a third of a radian about a point by the branch,
    /// both from <c>GameMath.MurmurHash3Mod</c> of the position.
    /// </summary>
    public static Vector3 Corner(int code, int corner, int x, int y, int z)
    {
        int direction = code / 3;
        Vector3 p = StaticCorner(code, corner).Position;
        float shiftX = (GameMath.MurmurHash3Mod(x, y, z, 100) - 50) / 500f;
        float shiftY = (GameMath.MurmurHash3Mod(x, -y, z, 100) - 50) / 500f;
        float shiftZ = (GameMath.MurmurHash3Mod(x, y, -z, 100) - 50) / 500f;
        float tiltA = (GameMath.MurmurHash3Mod(-x, -y, z, 100) - 50f) / 150f;
        float tiltB = (GameMath.MurmurHash3Mod(-x, -y, -z, 100) - 50f) / 150f;
        (Vector3 origin, float radX, float radZ) = direction switch
        {
            1 => (new Vector3(0.5f, 0.25f, 1.3125f), -tiltA, tiltB),   // north
            2 => (new Vector3(-0.3125f, 0.25f, 0.5f), tiltB, -tiltA),  // east
            3 => (new Vector3(0.5f, 0.25f, -0.3125f), tiltA, tiltB),   // south
            4 => (new Vector3(1.3125f, 0.25f, 0.5f), 0f, tiltA),       // west
            _ => (new Vector3(0.5f, 0f, 0.5f), tiltA, tiltB),          // up
        };
        if (direction == 0) shiftY = 0f;
        p += new Vector3(shiftX, shiftY, shiftZ);

        // Mat4f.RotateXYZ(radX, 0, radZ) about the origin (MeshData.Rotate).
        float sx = MathF.Sin(radX), cx = MathF.Cos(radX), sz = MathF.Sin(radZ), cz = MathF.Cos(radZ);
        Vector3 d = p - origin;
        return origin + new Vector3(
            cz * d.X - sz * d.Y,
            cx * sz * d.X + cx * cz * d.Y - sx * d.Z,
            sx * sz * d.X + sx * cz * d.Y + cx * d.Z);
    }

    /// <summary>
    /// How far a card can reach past its cell, in blocks, jitter included: the sideways cards lean
    /// out about a third of a block and stand half a block above it. Bounds for culling only.
    /// </summary>
    public const float Reach = 1.5f;
}
