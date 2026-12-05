namespace VintageHorizons;

/// <summary>
/// The box a level-0 cell draws when the game's block is visibly smaller than its cell (0.5.4,
/// sub-blocks): a fruit tree's slim trunk, a low boulder, a palisade's stakes along one edge, a
/// slab in the top or one side half. Each is one box in sixteenths of a block, numbered 1..63;
/// 0 is a whole cell.
///
/// <para>The mesher keeps its ordinary whole-cell faces and grid coordinates, so greedy merging and
/// cluster splitting work as before, and tags each face with its box's number
/// (<see cref="LodPackedQuadFormat"/>). The vertex stage moves the face inward to the box. Faces
/// merge only along an axis the box fills, so a palisade wall merges along its length and a trunk
/// up its height, while two trunks side by side stay two.</para>
///
/// <para>The same table is written as a GLSL constant in <c>shaderincludes/lodsubblock.vsh</c>; a
/// check compares the two entry by entry, so the numbers must only ever be appended to.</para>
/// </summary>
internal static class LodSubBlockProfiles
{
    /// <summary>One box: min and max on each axis, in sixteenths of a block.</summary>
    internal readonly record struct Box(byte MinX, byte MinY, byte MinZ, byte MaxX, byte MaxY, byte MaxZ)
    {
        public bool FullX => MinX == 0 && MaxX == 16;
        public bool FullY => MinY == 0 && MaxY == 16;
        public bool FullZ => MinZ == 0 && MaxZ == 16;
        public bool TouchesWest => MinX == 0;
        public bool TouchesEast => MaxX == 16;
        public bool TouchesNorth => MinZ == 0;
        public bool TouchesSouth => MaxZ == 16;
        public bool TouchesBottom => MinY == 0;
        public bool TouchesTop => MaxY == 16;
    }

    public const int None = 0;
    public const int FruitPole = 1;
    public const int Boulder = 2;
    public const int StripWest = 3;
    public const int StripEast = 4;
    public const int StripNorth = 5;
    public const int StripSouth = 6;
    public const int PostNorthWest = 7;
    public const int PostNorthEast = 8;
    public const int PostSouthWest = 9;
    public const int PostSouthEast = 10;
    public const int LegNorthFromWest = 11;
    public const int LegNorthFromEast = 12;
    public const int LegSouthFromWest = 13;
    public const int LegSouthFromEast = 14;
    public const int LegWestFromNorth = 15;
    public const int LegWestFromSouth = 16;
    public const int LegEastFromNorth = 17;
    public const int LegEastFromSouth = 18;
    public const int StripWestHalfTop = 19;
    public const int StripEastHalfTop = 20;
    public const int StripNorthHalfTop = 21;
    public const int StripSouthHalfTop = 22;
    public const int PostNorthWestHalfTop = 23;
    public const int PostNorthEastHalfTop = 24;
    public const int PostSouthWestHalfTop = 25;
    public const int PostSouthEastHalfTop = 26;
    public const int LegNorthFromWestHalfTop = 27;
    public const int LegNorthFromEastHalfTop = 28;
    public const int LegSouthFromWestHalfTop = 29;
    public const int LegSouthFromEastHalfTop = 30;
    public const int LegWestFromNorthHalfTop = 31;
    public const int LegWestFromSouthHalfTop = 32;
    public const int LegEastFromNorthHalfTop = 33;
    public const int LegEastFromSouthHalfTop = 34;
    public const int UpperSlab = 35;
    public const int SlabWest = 36;
    public const int SlabEast = 37;
    public const int SlabNorth = 38;
    public const int SlabSouth = 39;

    /// <summary>
    /// A fruit tree's wood by the shape the game gives it (0.5.4-dev.37, LodFruitTrees.WoodAxisOf):
    /// a sideways branch is <c>branch-hor</c>'s 4/16 bar along the way it grows, at 4..8 sixteenths
    /// up its cell; a stem or an upright branch is <c>branch-ver</c>'s 6/16 pole, wherever it stands.
    /// <see cref="FruitPole"/> stays for wood captured before its shape was known, which is a pole
    /// only from the ground up.
    /// </summary>
    public const int FruitBarX = 40;
    public const int FruitBarZ = 41;
    public const int FruitStem = 42;

    /// <summary>
    /// The stub the game draws on a pole toward a branch growing out of it (<c>branch-ver</c>'s
    /// branch-w/e/n/s at its rotations): from the pole's side to the cell's edge, at the bar's
    /// height, so a bar meets the pole instead of stopping 5/16 short of it (Sol).
    /// </summary>
    public const int FruitJoinWest = 43;
    public const int FruitJoinEast = 44;
    public const int FruitJoinNorth = 45;
    public const int FruitJoinSouth = 46;

    /// <summary>Any box a fruit tree's wood is drawn with, the legacy pole included.</summary>
    public static bool IsFruitWood(int id) => id == FruitPole || id is >= FruitBarX and <= FruitJoinSouth;

    /// <summary>The first half-top palisade box: each is its full-height twin plus this.</summary>
    public const int HalfTopOffset = StripWestHalfTop - StripWest;

    /// <summary>The highest number a packed face can carry.</summary>
    public const int MaximumId = 63;

    static readonly Box[] boxes =
    {
        default,
        new(5, 0, 5, 11, 16, 11),       // 1 fruit tree trunk, branch-ver's 6/16 stem
        new(1, 0, 1, 15, 6, 15),        // 2 loose boulder, 14/16 square and 6/16 tall
        new(0, 0, 0, 4, 16, 16),        // 3 palisade stakes along the west edge
        new(12, 0, 0, 16, 16, 16),      // 4 ... east edge
        new(0, 0, 0, 16, 16, 4),        // 5 ... north edge
        new(0, 0, 12, 16, 16, 16),      // 6 ... south edge
        new(0, 0, 0, 4, 16, 4),         // 7 palisade inside-corner post, north-west
        new(12, 0, 0, 16, 16, 4),       // 8 ... north-east
        new(0, 0, 12, 4, 16, 16),       // 9 ... south-west
        new(12, 0, 12, 16, 16, 16),     // 10 ... south-east
        new(4, 0, 0, 16, 16, 4),        // 11 outside corner's second leg: north edge, clear of a west strip
        new(0, 0, 0, 12, 16, 4),        // 12 ... north edge, clear of an east strip
        new(4, 0, 12, 16, 16, 16),      // 13 ... south edge, clear of a west strip
        new(0, 0, 12, 12, 16, 16),      // 14 ... south edge, clear of an east strip
        new(0, 0, 4, 4, 16, 16),        // 15 ... west edge, clear of a north strip
        new(0, 0, 0, 4, 16, 12),        // 16 ... west edge, clear of a south strip
        new(12, 0, 4, 16, 16, 16),      // 17 ... east edge, clear of a north strip
        new(12, 0, 0, 16, 16, 12),      // 18 ... east edge, clear of a south strip
        new(0, 0, 0, 4, 10, 16),        // 19 the same, half-top: stakes to 10/16
        new(12, 0, 0, 16, 10, 16),      // 20 ...
        new(0, 0, 0, 16, 10, 4),        // 21 ...
        new(0, 0, 12, 16, 10, 16),      // 22 ...
        new(0, 0, 0, 4, 10, 4),         // 23 ...
        new(12, 0, 0, 16, 10, 4),       // 24 ...
        new(0, 0, 12, 4, 10, 16),       // 25 ...
        new(12, 0, 12, 16, 10, 16),     // 26 ...
        new(4, 0, 0, 16, 10, 4),        // 27 ...
        new(0, 0, 0, 12, 10, 4),        // 28 ...
        new(4, 0, 12, 16, 10, 16),      // 29 ...
        new(0, 0, 12, 12, 10, 16),      // 30 ...
        new(0, 0, 4, 4, 10, 16),        // 31 ...
        new(0, 0, 0, 4, 10, 12),        // 32 ...
        new(12, 0, 4, 16, 10, 16),      // 33 ...
        new(12, 0, 0, 16, 10, 12),      // 34 ...
        new(0, 8, 0, 16, 16, 16),       // 35 slab in the top half
        new(0, 0, 0, 8, 16, 16),        // 36 slab against the west side
        new(8, 0, 0, 16, 16, 16),       // 37 ... east side
        new(0, 0, 0, 16, 16, 8),        // 38 ... north side
        new(0, 0, 8, 16, 16, 16),       // 39 ... south side
        new(0, 4, 6, 16, 8, 10),        // 40 fruit tree branch along X, branch-hor's 4/16 bar
        new(6, 4, 0, 10, 8, 16),        // 41 ... along Z
        new(5, 0, 5, 11, 16, 11),       // 42 fruit tree stem or upright branch, wherever it stands
        new(0, 4, 6, 5, 8, 10),         // 43 the pole's stub toward a branch to the west
        new(11, 4, 6, 16, 8, 10),       // 44 ... east
        new(6, 4, 0, 10, 8, 5),         // 45 ... north
        new(6, 4, 11, 10, 8, 16),       // 46 ... south
    };

    public static int Count => boxes.Length;

    public static Box Get(int id) => (uint)id < (uint)boxes.Length ? boxes[id] : default;

    /// <summary>
    /// One block's entry in <see cref="LodBlockPolicy.SubBlockTable"/> and a snapshot's palette: the
    /// first box in bits 0-5 and an optional second in 6-11 (a palisade's outside corner is a strip
    /// and a leg). Level 0 only: coarser levels draw these blocks as whole cells, as before (Sol: a
    /// coarse cell voted a boulder may stand for rock as well).
    /// </summary>
    public static ushort Pack(int first, int second = None)
    {
        if (first <= None || first >= Count || second < None || second >= Count)
            throw new ArgumentOutOfRangeException(nameof(first));
        return (ushort)(first | second << 6);
    }

    public static int First(ushort packed) => packed & 63;
    public static int Second(ushort packed) => packed >> 6 & 63;

    /// <summary>
    /// The part of a face's own cell that a neighbouring box hides, in half blocks from the cell's
    /// floor (0..2), for a face looking in direction <paramref name="dir"/> (the mesher's W/E/N/S)
    /// whose width runs <paramref name="along0"/>..<paramref name="along1"/> sixteenths: a box
    /// touching the shared plane and as wide as the face. Rounded inward, so a box hides no more than
    /// it fills, except that cover reaching the face's own box bottom or top
    /// (<paramref name="ownMinY"/>..<paramref name="ownMaxY"/> sixteenths) counts to the cell's floor or
    /// top, since the face never reaches past its box (Sol: two 10/16 stakes side by side hide each
    /// other's ends). (0, 0) when none of the entry's boxes hides any of it.
    /// </summary>
    public static (int Lo, int Hi) SideCover(ushort packed, int dir, int along0, int along1,
        int ownMinY = 0, int ownMaxY = 16)
    {
        (int lo, int hi) best = (0, 0);
        for (int k = 0; k < 2; k++)
        {
            int id = k == 0 ? First(packed) : Second(packed);
            if (id == None) continue;
            Box b = Get(id);
            // dir is the face's own direction: 0 W, 1 E, 2 N, 3 S (LodMesher's). The neighbour
            // beyond a west face touches its own east plane.
            bool touches = dir switch { 0 => b.TouchesEast, 1 => b.TouchesWest, 2 => b.TouchesSouth, _ => b.TouchesNorth };
            (int b0, int b1) = dir <= 1 ? (b.MinZ, b.MaxZ) : (b.MinX, b.MaxX);
            if (!touches || b0 > along0 || b1 < along1) continue;
            int lo = b.MinY <= ownMinY ? 0 : b.MinY <= 8 ? 1 : 2;
            int hi = b.MaxY >= ownMaxY ? 2 : b.MaxY >= 8 ? 1 : 0;
            if (hi - lo > best.hi - best.lo) best = (lo, hi);
        }
        return best;
    }

    /// <summary>
    /// Whether one of the entry's boxes fills the whole plane of its top (<paramref name="top"/>) or
    /// floor within the footprint <paramref name="x0"/>..<paramref name="x1"/> x
    /// <paramref name="z0"/>..<paramref name="z1"/> sixteenths: a cap beyond it is hidden.
    /// </summary>
    public static bool CapCover(ushort packed, bool top, int x0, int x1, int z0, int z1)
    {
        for (int k = 0; k < 2; k++)
        {
            int id = k == 0 ? First(packed) : Second(packed);
            if (id == None) continue;
            Box b = Get(id);
            if ((top ? b.TouchesTop : b.TouchesBottom)
                && b.MinX <= x0 && b.MaxX >= x1 && b.MinZ <= z0 && b.MaxZ >= z1)
                return true;
        }
        return false;
    }

    /// <summary>A palisade box, full height or half-top: stakes the game draws with gaps between them.</summary>
    public static bool IsPalisade(int id) => id is >= StripWest and <= LegEastFromSouthHalfTop;

    /// <summary>The number of this exact box, or 0.</summary>
    public static int Find(Box box)
    {
        for (int i = 1; i < boxes.Length; i++)
            if (boxes[i] == box) return i;
        return None;
    }
}
