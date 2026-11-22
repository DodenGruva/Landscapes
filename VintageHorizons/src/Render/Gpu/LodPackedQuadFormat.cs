using System.Buffers.Binary;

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

    /// <summary>
    /// How buried a leaf plane is (<see cref="LodMesher"/>'s LeafBuried), in the top of that
    /// field. A slot is twelve bits, so a slot and this share it, and the vertex stage takes
    /// them apart. Comes with a texture only, which every leaf plane has.
    /// </summary>
    public const int LeafShadeShift = 20;
    public const int MaximumLeafShade = 15;

    /// <summary>True when this quad's word 2 is a block texture slot rather than a colour.</summary>
    public static bool IsTextured(uint geometry) => (geometry & TexturedFlag) != 0;

    /// <summary>The block texture slot in a textured quad's colour word.</summary>
    public static int TextureSlot(uint colorWord) => (int)(colorWord & TextureSlotMask);

    /// <summary>The water-depth darkening in a textured solid face's colour word, 0..255.</summary>
    public static int DepthShade(uint colorWord) => (int)((colorWord >> DepthShadeShift) & 255u);

    /// <summary>The leaf shade in a textured quad's colour word.</summary>
    public static int LeafShade(uint colorWord) => (int)((colorWord >> LeafShadeShift) & 15u);

    public static long Bytes(int quadCount) => Math.Max(0, (long)quadCount) * StrideBytes;

    public static long ExpandedBytes(int quadCount) => Math.Max(0, (long)quadCount) * 88L;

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
        int textureSlot = 0)
    {
        Span<uint> words = stackalloc uint[WordsPerQuad];
        Encode(words, face, x0, x1, y0, y1, z0, z1, color, alpha, textureSlot);
        destination.Add(words[0]);
        destination.Add(words[1]);
        destination.Add(words[2]);
    }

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
        int textureSlot = 0)
    {
        if (textureSlot < 0 || textureSlot > MaximumTextureSlot)
            throw new ArgumentOutOfRangeException(nameof(textureSlot));
        if (destination.Length < WordsPerQuad)
            throw new ArgumentException("short packed-quad destination", nameof(destination));
        ValidateRange(x0, x1, nameof(x0));
        ValidateRange(z0, z1, nameof(z0));
        if ((uint)face > (uint)LodPackedFace.DiagonalFalling)
            throw new ArgumentOutOfRangeException(nameof(face));

        ushort qy0 = Quarter(y0, nameof(y0));
        ushort qy1 = Quarter(y1, nameof(y1));
        if (qy1 < qy0) throw new ArgumentException("packed quad has an inverted Y range");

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

        float x0 = Field(geometry, X0Shift) * columnBlocks;
        float x1 = Field(geometry, X1Shift) * columnBlocks;
        float z0 = Field(geometry, Z0Shift) * columnBlocks;
        float z1 = Field(geometry, Z1Shift) * columnBlocks;
        float y0 = (heights & 0xFFFFu) * 0.25f;
        float y1 = (heights >> 16) * 0.25f;
        LodPackedFace face = (LodPackedFace)((geometry >> FaceShift) & 7u);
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
