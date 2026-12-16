using System.Buffers.Binary;
using System.Runtime.CompilerServices;

namespace VintageHorizons;

/// <summary>The six outward face orientations emitted by <see cref="LodMesher"/>.</summary>
internal enum LodPackedFace : byte
{
    Bottom,
    Top,
    West,
    East,
    North,
    South,

    /// <summary>A standing plane across one column, from its (x0, z0) corner to (x1, z1).</summary>
    DiagonalRising,

    /// <summary>A standing plane across one column, from its (x0, z1) corner to (x1, z0).</summary>
    DiagonalFalling,
}

/// <summary>
/// Exact twelve-byte representation of one axis-aligned greedy quad.
///
/// X/Z are section-column coordinates in [0, 64], so four endpoints need 28 bits.
/// Y uses quarter-block units because ordinary faces are integral and thin cover is the
/// sole quarter-block case; two endpoints need 32 bits and cover the complete 14-bit run
/// height range. Three face bits retain winding, and the final word is the unmodified
/// RGBA/tint payload. No established shader input is quantized or discarded.
/// </summary>
internal static class LodPackedQuadFormat
{
    public const int WordsPerQuad = 3;
    public const int StrideBytes = WordsPerQuad * sizeof(uint);
    /// <summary>Vertices in the established expanded two-triangle stream.</summary>
    public const int VerticesPerQuad = 6;
    /// <summary>Unique corners shaded by the indexed packed path.</summary>
    public const int PulledVerticesPerQuad = 4;
    public const int IndicesPerQuad = 6;
    public const int MaximumGridCoordinate = LodSection.GridSize;

    const int CoordinateBits = 7;
    const uint CoordinateMask = (1u << CoordinateBits) - 1u;
    const int X0Shift = 0;
    const int X1Shift = 7;
    const int Z0Shift = 14;
    const int Z1Shift = 21;
    const int FaceShift = 28;

    /// <summary>
    /// Word 0's last free bit. Set, it means word 2 carries a BLOCK TEXTURE SLOT rather than
    /// an RGB colour; the alpha byte keeps its tint slot and band either way.
    ///
    /// The two can share one field because at level 0 a quad's colour already IS its block's
    /// colour - greedy merging groups by palette entry, not by shade - so the slot recovers
    /// the same colour from the block table and adds the texture rectangle beside it. That is
    /// what lets real vanilla textures arrive at no memory cost. Coarse levels merge whole
    /// neighbourhoods into one colour with no single block behind it, so they never set this.
    /// </summary>
    const int TexturedShift = 31;
    const uint TexturedFlag = 1u << TexturedShift;

    /// <summary>Slot values live in the 24 bits the colour would otherwise occupy.</summary>
    public const int MaximumTextureSlot = 0x00FF_FFFF;

    /// <summary>
    /// A slot itself takes the low twelve bits of that field: the block table holds
    /// <see cref="LodBlockTextureRegistry.MaxSlots"/> = 4096 of them.
    /// </summary>
    public const int TextureSlotBits = 12;
    public const uint TextureSlotMask = (1u << TextureSlotBits) - 1u;

    /// <summary>
    /// How much the water above darkens a solid face, as 255 - 255 x the depth table's
    /// brightness, in the eight bits above the slot (0.5.3-dev.63). Before this a submerged face
    /// had to give its slot up to keep its darkened colour, so a lakebed inside the seam band
    /// drew flat where the game draws it textured. Zero is open air, so every quad written
    /// before this reads exactly as it did. Solid faces only; a leaf plane is never submerged.
    /// </summary>
    public const int DepthShadeShift = 12;
    public const int MaximumDepthShade = 255;

    /// <summary>Word 2's bit 12 marks a textured standing canopy diagonal as a 3D shadow caster.</summary>
    public const uint CanopyShadowFlag = 1u << 12;

    /// <summary>
    /// How buried a leaf plane is (<see cref="LodMesher"/>'s LeafBuried), in the top of that
    /// field. A slot is twelve bits, so a slot and this share it, and the vertex stage takes
    /// them apart. Comes with a texture only, which every leaf plane has.
    /// </summary>
    public const int LeafShadeShift = 20;
    public const int MaximumLeafShade = 15;

    /// <summary>
    /// A face drawn smaller than its cell (<see cref="LodSubBlockProfiles"/>, 0.5.4) carries its
    /// box's number in a field the face never reads for position: a West face's x1 (it lies at x0),
    /// an East face's x0, a North face's z1, a South face's z0, as 64 + the number (65..127, never a
    /// coordinate, which stops at 64); a Top or Bottom face's y1 (it lies at y0, so the two are
    /// equal on every other cap) as y0 XOR the number, which no height can be mistaken for (Sol).
    /// Every record without one is exactly as before.
    /// </summary>
    const int ProfileFieldBase = MaximumGridCoordinate;

    /// <summary>
    /// High bits of a Top cap's <c>qy0 ^ qy1</c> tag (0.5.4-dev.47):
    /// <list type="bullet">
    /// <item><see cref="SnowableCapBit"/> (bit 15): exposed solid top eligible for seasonal snow.</item>
    /// <item><see cref="ObservedCapBit"/> (bit 14): this column's snow state was observed (not a
    /// worldgen peek), so mixed observed/unobserved 64-block sections resolve accurately per quad.</item>
    /// </list>
    /// Keeping both in the XOR preserves the full 16-bit quarter-block height range (0..16,383.75)
    /// and 14-bit sub-block profile numbers (0..16,383).
    /// </summary>
    public const int SnowableCapBit = 0x8000;
    public const int ObservedCapBit = 0x4000;
    const int ProfileCapMask = 0x3FFF;

    /// <summary>True when this quad's word 2 is a block texture slot rather than a colour.</summary>
    public static bool IsTextured(uint geometry) => (geometry & TexturedFlag) != 0;

    /// <summary>True when this packed Top face is eligible for shader-driven seasonal snow.</summary>
    public static bool IsSnowable(uint geometry, uint heights) =>
        (LodPackedFace)((geometry >> FaceShift) & 7u) == LodPackedFace.Top
        && (((heights ^ (heights >> 16)) & SnowableCapBit) != 0);

    /// <summary>True when this packed Top face carries an observed snow state (not a worldgen peek).</summary>
    public static bool IsSnowObserved(uint geometry, uint heights) =>
        (LodPackedFace)((geometry >> FaceShift) & 7u) == LodPackedFace.Top
        && (((heights ^ (heights >> 16)) & ObservedCapBit) != 0);

    /// <summary>The block texture slot in a textured quad's colour word.</summary>
    public static int TextureSlot(uint colorWord) => (int)(colorWord & TextureSlotMask);

    /// <summary>The water-depth darkening in a textured solid face's colour word, 0..255.</summary>
    public static int DepthShade(uint colorWord) => (int)((colorWord >> DepthShadeShift) & 255u);

    /// <summary>The leaf shade in a textured quad's colour word.</summary>
    public static int LeafShade(uint colorWord) => (int)((colorWord >> LeafShadeShift) & 15u);

    public static long Bytes(int quadCount) => Math.Max(0, (long)quadCount) * StrideBytes;

    public static long ExpandedBytes(int quadCount) => Math.Max(0, (long)quadCount) * 88L;

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Append(
        List<uint> destination,
        LodPackedFace face,
        int x0,
        int x1,
        float y0,
        float y1,
        int z0,
        int z1,
        int color,
        byte alpha,
        int textureSlot = 0,
        int profile = 0,
        bool snowable = false,
        bool snowObserved = false)
    {
        Span<uint> words = stackalloc uint[WordsPerQuad];
        Encode(words, face, x0, x1, y0, y1, z0, z1, color, alpha, textureSlot, profile, snowable, snowObserved);
        destination.Add(words[0]);
        destination.Add(words[1]);
        destination.Add(words[2]);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void Encode(
        Span<uint> destination,
        LodPackedFace face,
        int x0,
        int x1,
        float y0,
        float y1,
        int z0,
        int z1,
        int color,
        byte alpha,
        int textureSlot = 0,
        int profile = 0,
        bool snowable = false,
        bool snowObserved = false)
    {
        if (textureSlot < 0 || textureSlot > MaximumTextureSlot)
            throw new ArgumentOutOfRangeException(nameof(textureSlot));
        if (destination.Length < WordsPerQuad)
            throw new ArgumentException("short packed-quad destination", nameof(destination));
        ValidateRange(x0, x1, nameof(x0));
        ValidateRange(z0, z1, nameof(z0));
        if ((uint)face > (uint)LodPackedFace.DiagonalFalling)
            throw new ArgumentOutOfRangeException(nameof(face));
        if ((snowable || snowObserved) && face != LodPackedFace.Top)
            throw new ArgumentException("only a packed top face can carry snow cap flags", nameof(snowable));

        ushort qy0 = Quarter(y0, nameof(y0));
        ushort qy1 = Quarter(y1, nameof(y1));
        if (qy1 < qy0) throw new ArgumentException("packed quad has an inverted Y range");
        // A cap is flat: its y1 is free to carry a sub-block number only because a cap's two
        // heights are always one (Sol: unequal heights 0 and 4 would read as box 4).
        if (face is LodPackedFace.Top or LodPackedFace.Bottom && qy0 != qy1)
            throw new ArgumentException("a packed top or bottom must lie at one height");

        if (profile != 0)
        {
            if (profile < 0 || profile >= LodSubBlockProfiles.Count)
                throw new ArgumentOutOfRangeException(nameof(profile));
            switch (face)
            {
                case LodPackedFace.West when x0 == x1: x1 = ProfileFieldBase + profile; break;
                case LodPackedFace.East when x0 == x1: x0 = ProfileFieldBase + profile; break;
                case LodPackedFace.North when z0 == z1: z1 = ProfileFieldBase + profile; break;
                case LodPackedFace.South when z0 == z1: z0 = ProfileFieldBase + profile; break;
                case LodPackedFace.Top or LodPackedFace.Bottom when qy0 == qy1:
                    qy1 = (ushort)(qy0 ^ profile);
                    break;
                default:
                    throw new ArgumentException($"a {face} face cannot carry a sub-block profile here", nameof(profile));
            }
        }
        if (snowable) qy1 = (ushort)(qy1 ^ SnowableCapBit);
        if (snowObserved) qy1 = (ushort)(qy1 ^ ObservedCapBit);

        destination[0] = (uint)x0 << X0Shift
            | (uint)x1 << X1Shift
            | (uint)z0 << Z0Shift
            | (uint)z1 << Z1Shift
            | (uint)face << FaceShift
            | (textureSlot > 0 ? TexturedFlag : 0u);
        destination[1] = qy0 | (uint)qy1 << 16;
        destination[2] = (uint)((textureSlot > 0 ? textureSlot : color) & 0x00FF_FFFF)
            | (uint)alpha << 24;
    }

    /// <summary>
    /// A fruit tree crown's twig card (LodFruitTwigs, 0.5.4-dev.38) is a crossed-plane record whose
    /// x1 holds this plus the card's code (100..114), never a coordinate, which stops at 64: x0, z0
    /// and y0 are its cell, and the vertex stage builds the game's own corners from the code and
    /// the cell's world position (<c>vhTwigVertex</c>, lodsubblock.vsh). Its y1 is a block above y0
    /// and its z1 equals z0, so no flat-plane, marker or distant-diagonal test takes it for theirs.
    /// </summary>
    public const int TwigFieldBase = 100;

    public static void EncodeTwig(Span<uint> destination, int x, int z, int y, int code, byte alpha, int textureSlot)
    {
        if ((uint)code >= LodFruitTwigs.CodeCount) throw new ArgumentOutOfRangeException(nameof(code));
        if (textureSlot <= 0 || textureSlot > MaximumTextureSlot) throw new ArgumentOutOfRangeException(nameof(textureSlot));
        ValidateRange(x, x, nameof(x));
        ValidateRange(z, z, nameof(z));
        ushort qy = Quarter(y, nameof(y));
        destination[0] = (uint)x << X0Shift
            | (uint)(TwigFieldBase + code) << X1Shift
            | (uint)z << Z0Shift
            | (uint)z << Z1Shift
            | (uint)LodPackedFace.DiagonalRising << FaceShift
            | TexturedFlag;
        destination[1] = qy | (uint)(qy + 4) << 16;
        destination[2] = (uint)(textureSlot & 0x00FF_FFFF) | (uint)alpha << 24;
    }

    public static void AppendTwig(List<uint> destination, int x, int z, int y, int code, byte alpha, int textureSlot)
    {
        Span<uint> words = stackalloc uint[WordsPerQuad];
        EncodeTwig(words, x, z, y, code, alpha, textureSlot);
        destination.Add(words[0]);
        destination.Add(words[1]);
        destination.Add(words[2]);
    }

    /// <summary>The twig card code a record carries (<see cref="TwigFieldBase"/>), or -1.</summary>
    public static int TwigCode(uint geometry)
    {
        if ((LodPackedFace)((geometry >> FaceShift) & 7u) is not (LodPackedFace.DiagonalRising or LodPackedFace.DiagonalFalling))
            return -1;
        int field = Field(geometry, X1Shift) - TwigFieldBase;
        return field >= 0 && field < LodFruitTwigs.CodeCount ? field : -1;
    }

    /// <summary>Writes packed words in the byte order GL and the deterministic checks share.</summary>
    public static void EncodeBytes(
        uint[] words, int quadCount, Span<byte> destination)
    {
        int wordCount = checked(quadCount * WordsPerQuad);
        if (quadCount < 0) throw new ArgumentOutOfRangeException(nameof(quadCount));
        if (words.Length < wordCount) throw new ArgumentException("short packed-quad array", nameof(words));
        if (destination.Length < wordCount * sizeof(uint))
            throw new ArgumentException("short packed-quad byte destination", nameof(destination));

        for (int i = 0; i < wordCount; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(destination[(i * sizeof(uint))..], words[i]);
    }

    public static void DecodeVertex(
        ReadOnlySpan<uint> source,
        int quad,
        int emittedVertex,
        int columnBlocks,
        out float x,
        out float y,
        out float z,
        out uint color)
    {
        if (quad < 0 || quad >= source.Length / WordsPerQuad)
            throw new ArgumentOutOfRangeException(nameof(quad));
        if ((uint)emittedVertex >= VerticesPerQuad)
            throw new ArgumentOutOfRangeException(nameof(emittedVertex));
        if (columnBlocks <= 0) throw new ArgumentOutOfRangeException(nameof(columnBlocks));

        int offset = quad * WordsPerQuad;
        uint geometry = source[offset];
        uint heights = source[offset + 1];
        color = source[offset + 2];

        LodPackedFace face = (LodPackedFace)((geometry >> FaceShift) & 7u);
        int twig = TwigCode(geometry);
        if (twig >= 0)
        {
            // Without the cell's world position the per-block jitter is unknown here: the card's
            // corner as the game places it before jitter (LodFruitTwigs.StaticCorner).
            int twigCorner = emittedVertex switch { 0 => 0, 1 => 1, 2 => 2, 3 => 0, 4 => 2, _ => 3 };
            var p = LodFruitTwigs.StaticCorner(twig, twigCorner).Position;
            x = (Field(geometry, X0Shift) + p.X) * columnBlocks;
            y = (heights & 0xFFFFu) * 0.25f + p.Y;
            z = (Field(geometry, Z0Shift) + p.Z) * columnBlocks;
            return;
        }
        int profile = Profile(geometry, heights);
        (int gx0, int gx1, int gz0, int gz1, uint qy0, uint qy1) = PlainFields(geometry, heights, profile);
        float x0 = gx0 * columnBlocks;
        float x1 = gx1 * columnBlocks;
        float z0 = gz0 * columnBlocks;
        float z1 = gz1 * columnBlocks;
        float y0 = qy0 * 0.25f;
        float y1 = qy1 * 0.25f;
        if (profile != 0) Inset(face, LodSubBlockProfiles.Get(profile), ref x0, ref x1, ref y0, ref y1, ref z0, ref z1);
        int corner = emittedVertex switch { 0 => 0, 1 => 1, 2 => 2, 3 => 0, 4 => 2, _ => 3 };

        (x, y, z) = face switch
        {
            LodPackedFace.Bottom => corner switch
            {
                0 => (x0, y0, z0), 1 => (x1, y0, z0),
                2 => (x1, y0, z1), _ => (x0, y0, z1),
            },
            LodPackedFace.Top => corner switch
            {
                0 => (x0, y0, z0), 1 => (x0, y0, z1),
                2 => (x1, y0, z1), _ => (x1, y0, z0),
            },
            LodPackedFace.West => corner switch
            {
                0 => (x0, y0, z0), 1 => (x0, y0, z1),
                2 => (x0, y1, z1), _ => (x0, y1, z0),
            },
            LodPackedFace.East => corner switch
            {
                0 => (x1, y0, z0), 1 => (x1, y1, z0),
                2 => (x1, y1, z1), _ => (x1, y0, z1),
            },
            LodPackedFace.North => corner switch
            {
                0 => (x0, y0, z0), 1 => (x0, y1, z0),
                2 => (x1, y1, z0), _ => (x1, y0, z0),
            },
            LodPackedFace.South => corner switch
            {
                0 => (x0, y0, z1), 1 => (x1, y0, z1),
                2 => (x1, y1, z1), _ => (x0, y1, z1),
            },
            LodPackedFace.DiagonalRising => corner switch
            {
                0 => (x0, y0, z0), 1 => (x1, y0, z1),
                2 => (x1, y1, z1), _ => (x0, y1, z0),
            },
            LodPackedFace.DiagonalFalling => corner switch
            {
                0 => (x0, y0, z1), 1 => (x1, y0, z0),
                2 => (x1, y1, z0), _ => (x0, y1, z1),
            },
            _ => throw new InvalidOperationException("packed quad has an unknown face"),
        };
    }

    /// <summary>The sub-block box number a face carries, or 0 (<see cref="ProfileFieldBase"/>).</summary>
    public static int Profile(uint geometry, uint heights)
    {
        int field = (LodPackedFace)((geometry >> FaceShift) & 7u) switch
        {
            LodPackedFace.West => Field(geometry, X1Shift),
            LodPackedFace.East => Field(geometry, X0Shift),
            LodPackedFace.North => Field(geometry, Z1Shift),
            LodPackedFace.South => Field(geometry, Z0Shift),
            LodPackedFace.Top or LodPackedFace.Bottom =>
                ProfileFieldBase + (int)((heights ^ (heights >> 16)) & ProfileCapMask),
            _ => 0,
        };
        return field > ProfileFieldBase && field - ProfileFieldBase < LodSubBlockProfiles.Count
            ? field - ProfileFieldBase : 0;
    }

    /// <summary>The record's coordinates with any profile or cap tag replaced by the value it stands in for.</summary>
    public static (int X0, int X1, int Z0, int Z1, uint Y0, uint Y1) PlainFields(
        uint geometry, uint heights, int profile)
    {
        int x0 = Field(geometry, X0Shift), x1 = Field(geometry, X1Shift);
        int z0 = Field(geometry, Z0Shift), z1 = Field(geometry, Z1Shift);
        uint y0 = heights & 0xFFFFu, y1 = heights >> 16;
        LodPackedFace face = (LodPackedFace)((geometry >> FaceShift) & 7u);
        if (face is LodPackedFace.Top or LodPackedFace.Bottom)
        {
            y1 = y0;
        }
        else if (profile != 0)
        {
            switch (face)
            {
                case LodPackedFace.West: x1 = x0; break;
                case LodPackedFace.East: x0 = x1; break;
                case LodPackedFace.North: z1 = z0; break;
                case LodPackedFace.South: z0 = z1; break;
            }
        }
        return (x0, x1, z0, z1, y0, y1);
    }

    /// <summary>
    /// Moves a whole-cell face in to its box, as <c>vhSubBlockInset</c> in
    /// <c>shaderincludes/lodsubblock.vsh</c> does on the GPU: X and Z ends by the box's margins (a
    /// merged span only ever runs along an axis the box fills); Y the same way when the box fills Y,
    /// otherwise clamped inside the face's own cell, since a wall the mesher cut short beside a slab
    /// starts part-way up it.
    /// </summary>
    public static void Inset(LodPackedFace face, LodSubBlockProfiles.Box box,
        ref float x0, ref float x1, ref float y0, ref float y1, ref float z0, ref float z1)
    {
        x0 += box.MinX / 16f;
        x1 -= (16 - box.MaxX) / 16f;
        z0 += box.MinZ / 16f;
        z1 -= (16 - box.MaxZ) / 16f;
        if (face == LodPackedFace.Top)
        {
            y0 -= (16 - box.MaxY) / 16f;
            y1 = y0;
        }
        else if (face == LodPackedFace.Bottom)
        {
            y0 += box.MinY / 16f;
            y1 = y0;
        }
        else if (!box.FullY)
        {
            float cell = MathF.Floor(y0);
            y0 = Math.Max(y0, cell + box.MinY / 16f);
            y1 = Math.Max(y0, Math.Min(y1, cell + box.MaxY / 16f));
        }
    }

    public static LodPackedFace FaceOf(ReadOnlySpan<uint> source, int quad) =>
        (LodPackedFace)((source[quad * WordsPerQuad] >> FaceShift) & 7u);

    static int Field(uint word, int shift) => (int)((word >> shift) & CoordinateMask);

    static void ValidateRange(int min, int max, string name)
    {
        if (min < 0 || max < min || max > MaximumGridCoordinate)
            throw new ArgumentOutOfRangeException(name, $"packed coordinate range {min}..{max}");
    }

    static ushort Quarter(float value, string name)
    {
        if (!float.IsFinite(value)) throw new ArgumentOutOfRangeException(name);
        float scaled = value * 4f;
        int rounded = (int)MathF.Round(scaled);
        if (rounded < 0 || rounded > ushort.MaxValue || MathF.Abs(scaled - rounded) > 0.0001f)
            throw new ArgumentOutOfRangeException(name, "packed height must be an exact quarter block");
        return (ushort)rounded;
    }
}
