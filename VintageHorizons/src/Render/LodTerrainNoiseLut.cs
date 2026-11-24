namespace VintageHorizons;

/// <summary>
/// Precomputed 64x64x64 tileable 3D value-noise lattice uploaded once as an <c>R8</c>
/// <c>GL_TEXTURE_3D</c> with <c>GL_LINEAR</c> + <c>GL_REPEAT</c>.
///
/// The fragment shader evaluates cubic-Hermite smoothstep on the fractional cell coordinate
/// and issues one hardware trilinear lookup, producing smooth C1 3D value noise (mean 0.5,
/// uniform lattice variance) without paying four <c>cmod289</c> permutations per call.
/// </summary>
internal static class LodTerrainNoiseLut
{
    public const int Size = 64;
    public const int TexelCount = Size * Size * Size;

    static byte[]? cached;

    public static byte[] Texels => cached ??= BuildLattice();

    public static byte[] BuildLattice()
    {
        var data = new byte[TexelCount];
        int index = 0;
        for (int z = 0; z < Size; z++)
        {
            uint hz = unchecked((uint)z * 0x27D4EB2Du);
            for (int y = 0; y < Size; y++)
            {
                uint hyz = unchecked((uint)y * 0x85EBCA6Bu ^ hz);
                for (int x = 0; x < Size; x++)
                {
                    uint h = unchecked(((uint)x * 0x9E3779B1u) ^ hyz);
                    h ^= h >> 16;
                    h = unchecked(h * 0x7FEB352Du);
                    h ^= h >> 15;
                    h = unchecked(h * 0x846CA68Bu);
                    h ^= h >> 16;
                    data[index++] = (byte)(h >> 24);
                }
            }
        }
        return data;
    }
}
