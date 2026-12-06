using Vintagestory.API.Client;
using Vintagestory.API.Common;

namespace VintageHorizons;

/// <summary>
/// Maps each block to a TEXTURE SLOT, and holds where that block's texture actually lives
/// inside the game's own terrain atlas.
///
/// Distant cached ground is one averaged colour per block. Vanilla ground never is - every
/// block shows a texture tile - so the two meet as speckle against a flat sheet, and no
/// correction to the average closes a difference that was never in the average. Three
/// attempts to treat it as a colour problem each looked right on the terrain they were tuned
/// on and worse than nothing on the next one. The owner, who has played the game for about a
/// thousand hours, called it conclusively: the fix is the real texture, not another
/// approximation of it.
///
/// So this does not recreate anything. The engine will say exactly which rectangle of its own
/// block atlas a block's face occupies, and that atlas can be bound and sampled directly, so
/// cached ground near the seam is drawn with vanilla's own texels.
///
/// Slots are derived from the live Block and never persisted - the same rule the tint slots
/// already follow, and for the same reason: an existing cache gains textures with no
/// re-exploration, and the mapping stays right if a game update moves a block's texture.
/// </summary>
public sealed class LodBlockTextureRegistry
{
    /// <summary>Slot 0 is "no texture": the quad keeps the averaged colour it has today.</summary>
    public const int NoSlot = 0;

    /// <summary>
    /// Cap on distinct textured blocks. A world turned out to resolve about 1,150 of them -
    /// 1,024 filled the table and refused 120 outright - so this is four times what the first
    /// guess was. The table is one small GPU texture; the cap bounds it rather than saves
    /// anything meaningful.
    /// </summary>
    public const int MaxSlots = 4096;

    /// <summary>
    /// Floats per slot: the atlas rectangle, the averaged colour, then the texture's OWN mean.
    ///
    /// The mean is what keeps this honest. The texture is applied as variation AROUND the
    /// block's known colour, never as the colour itself - <c>colour * (texel / textureMean)</c>
    /// - so the average survives exactly and only the detail comes from the atlas. Sampling
    /// the texture directly instead drew grass-covered ground as bare soil, because in this
    /// game grass is an overlay composited on top of a soil texture and the base texture is
    /// brown. The composite colour is already computed correctly elsewhere; this preserves it.
    ///
    /// The fourth row is that overlay's own rectangle. Preserving the average was only half
    /// the answer: grass-covered ground still wore the soil texture's PATTERN, so close up it
    /// read as dirt. Vanilla draws it as soil under a grass texture composited by the grass's
    /// per-pixel alpha, and sampling both is the only way to get the real thing.
    /// </summary>
    public const int FloatsPerSlot = 48;

    /// <summary>
    /// Rows of four floats per slot: the top's rectangle, the averaged colour, the top's mean,
    /// the overlay's rectangle, then a rectangle and a mean for each wall axis - faces along X
    /// (east and west) in rows 4 and 5, faces along Z (north and south) in rows 6 and 7 - and
    /// last each wall axis's own colour, X in row 8 and Z in row 9.
    ///
    /// Walls have rows of their own because the engine draws a cube's sides from the textures
    /// named for those faces. A standing log names bark for its sides and the cut end for its
    /// top and bottom, and one texture per block put rings up the side of every distant trunk.
    /// A wall row with nothing different to say is a copy of the top's, so those walls draw
    /// exactly what they did before.
    ///
    /// The wall colour rows exist because the pattern alone was not enough. The averaged colour
    /// is the engine's block colour, which is the TOP's texture, so a log's sides wore bark's
    /// pattern at the cut end's colour - a redwood's rings average about twice as bright as its
    /// bark, and owner screenshots measured cached trunks 2.5 times as bright as vanilla's.
    ///
    /// Rows 10 and 11 say how the game varies this block from one position to the next (see
    /// <see cref="TextureVariation"/>): row 10 the flags and where each face's alternate pictures
    /// sit in the pool, row 11 a turned cube's choice count, shape count and quarter turns.
    /// </summary>
    public const int RowsPerSlot = FloatsPerSlot / 4;

    /// <summary>
    /// Rows under the slots holding the pool of alternate pictures, one atlas rectangle per texel,
    /// <see cref="MaxSlots"/> to a row. A world names a few hundred: rock four each, snow six,
    /// forest floor a handful.
    /// </summary>
    public const int PoolRows = 2;

    public const int PoolCapacity = PoolRows * MaxSlots;

    /// <summary>The uploaded table's height: every slot row, then the pool.</summary>
    public const int TableRows = RowsPerSlot + PoolRows;

    /// <summary>At most this many alternates per face: the count less one shares a float with the start.</summary>
    public const int MaxAlternates = 16;

    /// <summary>At most this many turned shapes: two bits each in one exact float.</summary>
    public const int MaxTurnedShapes = 11;

    /// <summary>Row 10 flag: the top is laid the way a JSON cube's is, not a plain cube's.</summary>
    public const int FlagJsonTop = 1;

    /// <summary>Row 10 flag: the grass overlay is mirrored per block, as TopsoilTesselator does.</summary>
    public const int FlagOverlayMirrors = 2;

    /// <summary>Row 10 flag: alternates are picked by the top-soil hash rather than the cube's.</summary>
    public const int FlagTopSoilHash = 4;

    /// <summary>Row 10 flag: a JSON block's choice hashes the height too (RandomizeAxes XYZ).</summary>
    public const int FlagHashHeight = 8;

    /// <summary>
    /// Row 10 flag: the pictures are tiles laid by position, not alternates picked by a hash
    /// (CubeTesselator with <c>BakedCompositeTexture.GetTiledTexturesSelector</c>): vanilla's
    /// wavy sea-floor sand is one ripple picture cut in sixteen, four blocks wide.
    /// </summary>
    public const int FlagTiled = 16;

    /// <summary>
    /// Where a block's colour texture is, and what that texture averages to. Supplied by the
    /// client, which already owns the atlas reading this needs.
    /// </summary>
    /// <param name="Overlay">
    /// The grass-style overlay composited over the base, when the block has one.
    /// </param>
    /// <param name="MeanColor">The base texture's own mean.</param>
    /// <param name="OverlayMeanColor">
    /// The mean of base and overlay composited together, used only if the overlay is actually
    /// accepted.
    ///
    /// Both are carried because the caller cannot know whether the overlay will be taken - it
    /// is refused if it sits on a different atlas page - and normalising by a mean that does
    /// not describe what the shader really samples shifts the colour badly. Dividing the soil
    /// texture by the grass composite's average inflated blue about threefold, because soil
    /// carries more blue than grass does, and turned grassy ground pale.
    /// </param>
    /// <param name="WallX">
    /// The texture the engine draws on faces along X, when it is not the top's. Null keeps the
    /// top's texture there.
    /// </param>
    /// <param name="WallZ">The same for faces along Z.</param>
    /// <param name="ClearPixelsHoldMean">
    /// A sheet whose see-through texels already store its mean. Mips cannot stir a foreign colour
    /// into it, so a crossed plane keeps its picture as far as the planes reach (G313).
    /// </param>
    /// <param name="Variation">How the game varies this block by position, when it does.</param>
    public readonly record struct BlockTexture(
        TextureAtlasPosition? Position, TextureAtlasPosition? Overlay,
        int MeanColor, int OverlayMeanColor,
        FaceTexture? WallX = null, FaceTexture? WallZ = null, bool ClearPixelsHoldMean = false,
        TextureAtlasPosition? DenseLeaves = null, int DenseLeavesMean = 0,
        TextureVariation? Variation = null);

    /// <summary>
    /// How vanilla makes one block look different from its neighbours, so the band can copy it
    /// block for block. The engine decides from the block's position with a fixed hash, so the
    /// shader works out the same answer and a block looks the same whichever side draws it.
    ///
    /// Plain cubes (rock, snow) pick an alternate picture by <c>GameMath.MurmurHash3</c>; top
    /// soil (forest floor) picks by <c>oaatHashU</c> and mirrors its grass overlay by
    /// <c>MurmurHash3Mod(x, y, z, 4)</c>; JSON cubes (sand, gravel) turn the whole cube a
    /// quarter at a time by <c>MurmurHash3Mod</c> over their shape alternates.
    /// </summary>
    /// <param name="Flags">The Flag* constants.</param>
    /// <param name="Top">The top's alternate pictures in the engine's order, or null.</param>
    /// <param name="WallX">Faces along X.</param>
    /// <param name="WallZ">Faces along Z.</param>
    /// <param name="Choices">A JSON block's count of variants the hash chooses among.</param>
    /// <param name="Quarters">Quarter turns of each of a JSON cube's shapes, in order, or null.</param>
    /// <param name="TileWidth">With <see cref="FlagTiled"/>, how many tiles the picture is wide.</param>
    /// <param name="TileTurn">With <see cref="FlagTiled"/>, the texture's own turn in quarters (its "@90").</param>
    public readonly record struct TextureVariation(
        int Flags,
        TextureAtlasPosition[]? Top = null, TextureAtlasPosition[]? WallX = null,
        TextureAtlasPosition[]? WallZ = null, int Choices = 0, int[]? Quarters = null,
        int TileWidth = 0, int TileTurn = 0);

    /// <summary>
    /// Row 9's alpha: above one, a crossed plane tiles this sheet once per block. Nothing reads
    /// that alpha as alpha. Leaves are the only sheets that tile; a plant's is one picture.
    /// </summary>
    public const float TilesOnPlanes = 2f;

    /// <summary>One face's atlas rectangle and that texture's own mean.</summary>
    public readonly record struct FaceTexture(TextureAtlasPosition Position, int MeanColor);

    public delegate BlockTexture TextureResolver(Block block);

    readonly TextureResolver resolve;
    readonly Dictionary<int, int> slotByBlockId = new();
    readonly Dictionary<int, BlockTexture> resolvedByBlockId = new();
    readonly Dictionary<int, (int X, int Z)> wallColorsByBlockId = new();
    readonly Dictionary<(int BlockId, string Variant), int> slotByVariant = new();
    readonly Dictionary<int, float[]?> bushSlotRectangles = new();
    bool bushTexturesVisible = true;
    readonly Dictionary<int, (float[] Game, float[] Dense)> denseLeafRows = new();
    bool denseLeavesShown = true;
    readonly float[] table = new float[MaxSlots * FloatsPerSlot];
    readonly float[] pool = new float[PoolCapacity * 4];
    int nextPool;

    int nextSlot = 1;
    int atlasTextureId;
    int atlasNumber = -1;

    public LodBlockTextureRegistry(TextureResolver resolver)
    {
        resolve = resolver ?? throw new ArgumentNullException(nameof(resolver));
    }

    /// <summary>Bumped whenever a slot is added, so the GPU table is re-uploaded once.</summary>
    public int Version { get; private set; }

    /// <summary>Slots handed out so far, slot 0 excluded.</summary>
    public int SlotCount => nextSlot - 1;

    /// <summary>The atlas page every accepted slot lives on. Zero until the first one.</summary>
    public int AtlasTextureId => atlasTextureId;

    public IReadOnlyList<float> Table => table;

    /// <summary>Direct span access for zero-interface-dispatch GPU table staging.</summary>
    internal ReadOnlySpan<float> TableSpan => table;

    /// <summary>The alternate pictures, four floats each, uploaded under the slot rows.</summary>
    public IReadOnlyList<float> Pool => pool;

    /// <summary>Direct span access for zero-interface-dispatch GPU pool staging.</summary>
    internal ReadOnlySpan<float> PoolSpan => pool;

    /// <summary>
    /// Reads the exact row-2 top-texture normalization mean stored for <paramref name="slot"/>.
    /// Returns false if the slot is out of range or has no top rectangle.
    /// </summary>
    public bool TryGetTopMeanRgb(int slot, out float r, out float g, out float b)
    {
        if (slot <= 0 || slot >= nextSlot)
        {
            r = g = b = 0f;
            return false;
        }
        int at = slot * FloatsPerSlot;
        if (table[at + 2] <= table[at + 0])
        {
            r = g = b = 0f;
            return false;
        }
        r = table[at + 8];
        g = table[at + 9];
        b = table[at + 10];
        return true;
    }

    /// <summary>
    /// Number of top-face texture pictures registered for <paramref name="slot"/> (1 when only the
    /// base rectangle is present, 2..MaxAlternates when an alternate run was accepted into the pool,
    /// 0 for an invalid or empty slot).
    /// </summary>
    public int TopAlternateCount(int slot)
    {
        if (slot <= 0 || slot >= nextSlot) return 0;
        int at = slot * FloatsPerSlot;
        if (table[at + 2] <= table[at + 0]) return 0;
        int run = (int)(table[at + 41] + 0.5f);
        return run > 0 ? (run & 15) + 1 : 1;
    }

    /// <summary>Alternate pictures taken, and faces whose alternates were left out.</summary>
    public int AlternatesAccepted => nextPool;
    public int AlternatesRefused { get; private set; }

    /// <summary>Blocks refused a slot, by reason, for the status line.</summary>
    public int RefusedNoTexture { get; private set; }
    public int RefusedOtherAtlasPage { get; private set; }
    public int RefusedPerPositionColour { get; private set; }
    public int RefusedTableFull { get; private set; }

    /// <summary>Overlays taken, and overlays refused for sitting on another atlas page.</summary>
    public int OverlaysAccepted { get; private set; }
    public int OverlaysOtherPage { get; private set; }

    /// <summary>Wall textures taken, and wall textures refused for another atlas page.</summary>
    public int WallsAccepted { get; private set; }
    public int WallsOtherPage { get; private set; }

    /// <summary>
    /// Blocks with a face texture refused because it is the game's missing-texture image. The
    /// resolver finds those, so it keeps the count; this only reports it.
    /// </summary>
    public int RefusedMissingImageBlocks { get; set; }

    /// <summary>
    /// The slot for this block, assigning one on first sight. Main thread only: it reads the
    /// block registry and the texture atlas, neither of which a worker may touch.
    ///
    /// <paramref name="stableColor"/> is the same per-block colour the palette already stores.
    /// It travels with the slot because a textured quad carries the slot INSTEAD of its
    /// colour - the two share one 24-bit field - so the table has to be able to hand the
    /// colour back for everything outside the textured band.
    /// </summary>
    public int SlotFor(Block? block, int stableColor)
    {
        if (block == null || block.BlockId <= 0) return NoSlot;
        if (slotByBlockId.TryGetValue(block.BlockId, out int existing)) return existing;

        // A chiselled block averages the materials of its own block entity at that position,
        // so its colour is genuinely per-position and cannot be recovered from a table keyed
        // by block id (G46). Those keep the colour form, which is exactly today's behaviour.
        // A berry bush's entity only tracks its growth, so a bush is not one of them.
        if (block.EntityClass != null && !LodBlockPolicy.IsBerryBush(block))
        {
            RefusedPerPositionColour++;
            slotByBlockId[block.BlockId] = NoSlot;
            return NoSlot;
        }

        BlockTexture resolved = Resolve(block);
        int slot = Allocate(block, resolved, stableColor);
        slotByBlockId[block.BlockId] = slot;
        if (slot != NoSlot && resolved.DenseLeaves is { } dense && dense.atlasNumber == atlasNumber)
            KeepDenseLeaves(slot, dense, resolved.DenseLeavesMean);
        if (slot != NoSlot && LodBlockPolicy.IsBerryBush(block))
        {
            bushSlotRectangles[slot] = null;
            if (!bushTexturesVisible) HideRectangles(slot);
        }
        return slot;
    }

    /// <summary>
    /// The slot for what one block id is showing when it can show several (LodPaletteEntry.Variant).
    /// Asked once per variant, the caller holding the texture this block's own resolver cannot name.
    /// </summary>
    /// <param name="onePicture">
    /// Whether a crossed plane wears the picture once, as a plant does, even though the block is
    /// leaves: a bare fruit tree crown's twigs (LodFruitTwigs) are the game's one card each.
    /// </param>
    public int SlotForVariant(Block block, string variant, int stableColor, BlockTexture texture,
        bool onePicture = false)
    {
        if (slotByVariant.TryGetValue((block.BlockId, variant), out int existing)) return existing;
        int slot = Allocate(block, texture, stableColor, onePicture);
        slotByVariant[(block.BlockId, variant)] = slot;
        return slot;
    }

    /// <summary>
    /// Whether berry bushes show their tiles. Off clears each one's rectangles, which the shader
    /// reads as "no texture here": its quads keep their colour, and nothing is remeshed.
    /// </summary>
    public bool BushTexturesVisible
    {
        get => bushTexturesVisible;
        set
        {
            if (bushTexturesVisible == value) return;
            bushTexturesVisible = value;
            foreach (int slot in bushSlotRectangles.Keys.ToArray())
            {
                if (value) ShowRectangles(slot);
                else HideRectangles(slot);
            }
            Version++;
        }
    }

    /// <summary>
    /// Whether leaves wear their dense picture (LodBushTile.ComposeDenseLeaves) or the game's own
    /// sheet. Each leaf slot keeps both sets of rows and the table holds the chosen one, so a change
    /// is a table upload: nothing is remeshed.
    /// </summary>
    public bool DenseLeavesShown
    {
        get => denseLeavesShown;
        set
        {
            if (denseLeavesShown == value) return;
            denseLeavesShown = value;
            foreach ((int slot, (float[] game, float[] dense)) in denseLeafRows)
                Array.Copy(value ? dense : game, 0, table, slot * FloatsPerSlot, FloatsPerSlot);
            Version++;
        }
    }

    /// <summary>
    /// A leaf slot's rows both ways. The dense picture takes the top's rectangle and mean, and each
    /// wall's where the wall was the top's copy, which for leaves is every wall.
    /// </summary>
    void KeepDenseLeaves(int slot, TextureAtlasPosition dense, int denseMean)
    {
        int at = slot * FloatsPerSlot;
        var game = new float[FloatsPerSlot];
        Array.Copy(table, at, game, 0, FloatsPerSlot);
        var thick = (float[])game.Clone();
        (float red, float green, float blue) = Channels(denseMean);
        foreach ((int rectangle, int mean) in new[] { (0, 8), (16, 20), (24, 28) })
        {
            if (rectangle != 0 && !game.AsSpan(rectangle, 4).SequenceEqual(game.AsSpan(0, 4))) continue;
            thick[rectangle + 0] = dense.x1;
            thick[rectangle + 1] = dense.y1;
            thick[rectangle + 2] = dense.x2;
            thick[rectangle + 3] = dense.y2;
            thick[mean + 0] = Math.Max(red, 0.02f);
            thick[mean + 1] = Math.Max(green, 0.02f);
            thick[mean + 2] = Math.Max(blue, 0.02f);
        }
        denseLeafRows[slot] = (game, thick);
        if (denseLeavesShown) Array.Copy(thick, 0, table, at, FloatsPerSlot);
        Version++;
    }

    // Rows 0, 4 and 6: the top's rectangle and each wall axis's.
    static readonly int[] RectangleRows = { 0, 4, 6 };

    void HideRectangles(int slot)
    {
        var saved = new float[RectangleRows.Length * 4];
        for (int i = 0; i < RectangleRows.Length; i++)
        {
            int at = slot * FloatsPerSlot + RectangleRows[i] * 4;
            Array.Copy(table, at, saved, i * 4, 4);
            Array.Clear(table, at, 4);
        }
        bushSlotRectangles[slot] = saved;
    }

    void ShowRectangles(int slot)
    {
        if (bushSlotRectangles[slot] is not { } saved) return;
        for (int i = 0; i < RectangleRows.Length; i++)
            Array.Copy(saved, i * 4, table, slot * FloatsPerSlot + RectangleRows[i] * 4, 4);
        bushSlotRectangles[slot] = null;
    }

    /// <summary>A new slot's rows, or <see cref="NoSlot"/> with the reason counted.</summary>
    int Allocate(Block block, BlockTexture resolved, int stableColor, bool onePicture = false)
    {
        TextureAtlasPosition? position = resolved.Position;
        if (position == null)
        {
            RefusedNoTexture++;
            return NoSlot;
        }

        // One atlas page for now. A second page would need a second sampler and a per-quad
        // bit to choose between them; blocks that land elsewhere keep their averaged colour,
        // which is a missing texture rather than a wrong one.
        if (atlasNumber < 0)
        {
            atlasNumber = position.atlasNumber;
            atlasTextureId = position.atlasTextureId;
        }
        else if (position.atlasNumber != atlasNumber)
        {
            RefusedOtherAtlasPage++;
            return NoSlot;
        }

        if (nextSlot >= MaxSlots)
        {
            RefusedTableFull++;
            return NoSlot;
        }

        int slot = nextSlot++;
        int at = slot * FloatsPerSlot;
        table[at + 0] = position.x1;
        table[at + 1] = position.y1;
        table[at + 2] = position.x2;
        table[at + 3] = position.y2;
        (float red, float green, float blue) = Channels(stableColor);
        table[at + 4] = red;
        table[at + 5] = green;
        table[at + 6] = blue;
        // Row 1's alpha: nothing reads it as alpha, so above one it marks ClearPixelsHoldMean.
        table[at + 7] = resolved.ClearPixelsHoldMean ? 2f : 1f;
        TextureAtlasPosition? overlay = resolved.Overlay;
        bool useOverlay = overlay != null && overlay.atlasNumber == atlasNumber;
        if (overlay != null)
        {
            if (useOverlay) OverlaysAccepted++;
            else OverlaysOtherPage++;
        }

        // The mean must describe what the shader will ACTUALLY sample. Taking the composite
        // mean while the overlay is refused divides soil by grass, and soil carries more blue
        // than grass does, so blue inflated about threefold and grassy ground went pale.
        (float meanRed, float meanGreen, float meanBlue) =
            Channels(useOverlay ? resolved.OverlayMeanColor : resolved.MeanColor);
        // Floored: a texture that averages to nothing in a channel would divide the block's
        // colour by zero and blow that channel out to white.
        table[at + 8] = Math.Max(meanRed, 0.02f);
        table[at + 9] = Math.Max(meanGreen, 0.02f);
        table[at + 10] = Math.Max(meanBlue, 0.02f);

        table[at + 11] = useOverlay ? 1f : 0f;
        table[at + 12] = useOverlay ? overlay!.x1 : 0f;
        table[at + 13] = useOverlay ? overlay!.y1 : 0f;
        table[at + 14] = useOverlay ? overlay!.x2 : 0f;
        table[at + 15] = useOverlay ? overlay!.y2 : 0f;

        WriteWall(at + 16, at, resolved.WallX);
        WriteWall(at + 24, at, resolved.WallZ);
        WriteWallColor(at + 32, resolved.WallX, stableColor);
        WriteWallColor(at + 36, resolved.WallZ, stableColor);
        if (!onePicture && (block.BlockMaterial == EnumBlockMaterial.Leaves || block is Vintagestory.GameContent.BlockVines
            || LodBlockPolicy.IsBerryBush(block)))
        {
            table[at + 39] = TilesOnPlanes;
        }
        if (resolved.Variation is { } variation) WriteVariation(at + 40, variation);

        Version++;
        return slot;
    }

    /// <summary>
    /// Rows 10 and 11. Row 10: the flags, then for the top, X walls and Z walls each a pool start
    /// times 16 plus the count less one, zero for a face that never varies. Row 11: how many
    /// variants a JSON block's hash chooses among, how many shapes it has, two bits of quarter
    /// turns per shape, and for tiles the tile width times four plus the texture's turn.
    /// Every value is a whole number well under 2^24, so a float carries it exactly.
    /// </summary>
    void WriteVariation(int rowAt, TextureVariation variation)
    {
        int[] quarters = variation.Quarters ?? Array.Empty<int>();
        if (quarters.Length > MaxTurnedShapes) quarters = Array.Empty<int>();
        int packedQuarters = 0;
        for (int i = 0; i < quarters.Length; i++) packedQuarters |= (quarters[i] & 3) << (2 * i);

        table[rowAt + 0] = variation.Flags;
        // Faces sharing one set of pictures share one run: a tiled cube's sixteen are stored
        // once, and so are walls that fall back to the top's alternates.
        float top = PoolRun(variation.Top);
        float wallX = ReferenceEquals(variation.WallX, variation.Top) ? top : PoolRun(variation.WallX);
        float wallZ = ReferenceEquals(variation.WallZ, variation.Top) ? top
            : ReferenceEquals(variation.WallZ, variation.WallX) ? wallX : PoolRun(variation.WallZ);
        table[rowAt + 1] = top;
        table[rowAt + 2] = wallX;
        table[rowAt + 3] = wallZ;
        table[rowAt + 4] = Math.Max(variation.Choices, 0);
        table[rowAt + 5] = quarters.Length;
        table[rowAt + 6] = packedQuarters;
        table[rowAt + 7] = (variation.Flags & FlagTiled) != 0
            ? Math.Max(variation.TileWidth, 1) * 4 + (variation.TileTurn & 3)
            : 0f;
    }

    /// <summary>
    /// One face's alternates into the pool, as start * 16 + count - 1; zero when there are none to
    /// take. All or nothing: a face with a picture on another atlas page, too many pictures or no
    /// room left keeps its one texture, which is how it drew before.
    /// </summary>
    float PoolRun(TextureAtlasPosition[]? alternates)
    {
        if (alternates == null || alternates.Length < 2) return 0f;
        if (alternates.Length > MaxAlternates || nextPool + alternates.Length > PoolCapacity
            || alternates.Any(a => a == null || a.atlasNumber != atlasNumber))
        {
            AlternatesRefused++;
            return 0f;
        }
        int start = nextPool;
        foreach (TextureAtlasPosition picture in alternates)
        {
            int at = nextPool++ * 4;
            pool[at + 0] = picture.x1;
            pool[at + 1] = picture.y1;
            pool[at + 2] = picture.x2;
            pool[at + 3] = picture.y2;
        }
        return start * 16 + alternates.Length - 1;
    }

    /// <summary>
    /// One wall axis's rectangle and mean. Without a texture of its own on this atlas page the
    /// wall copies the top's rectangle, mean and overlay flag, which is exactly what every wall
    /// drew before walls had rows. With one, the overlay stays off: a grass-style overlay is
    /// the top's.
    /// </summary>
    void WriteWall(int wallAt, int topAt, FaceTexture? wall)
    {
        if (wall is not { } face || face.Position.atlasNumber != atlasNumber)
        {
            if (wall != null) WallsOtherPage++;
            Array.Copy(table, topAt + 0, table, wallAt + 0, 4);
            Array.Copy(table, topAt + 8, table, wallAt + 4, 4);
            return;
        }

        WallsAccepted++;
        table[wallAt + 0] = face.Position.x1;
        table[wallAt + 1] = face.Position.y1;
        table[wallAt + 2] = face.Position.x2;
        table[wallAt + 3] = face.Position.y2;
        (float red, float green, float blue) = Channels(face.MeanColor);
        // Floored for the same reason as the top's mean.
        table[wallAt + 4] = Math.Max(red, 0.02f);
        table[wallAt + 5] = Math.Max(green, 0.02f);
        table[wallAt + 6] = Math.Max(blue, 0.02f);
        table[wallAt + 7] = 0f;
    }

    /// <summary>
    /// One wall axis's colour: its own texture's mean, or the block's colour when it names
    /// nothing different. Taken even when that texture sits on another atlas page and the
    /// wall keeps the top's pattern, because the colour is right whichever pattern it wears.
    /// </summary>
    void WriteWallColor(int colorAt, FaceTexture? wall, int stableColor)
    {
        (float red, float green, float blue) = Channels(WallColor(wall, stableColor));
        table[colorAt + 0] = red;
        table[colorAt + 1] = green;
        table[colorAt + 2] = blue;
        table[colorAt + 3] = 1f;
    }

    static int WallColor(FaceTexture? wall, int blockColor) =>
        wall is { } face ? face.MeanColor : blockColor;

    /// <summary>
    /// The colours a block's walls draw at, along X and along Z, for quads that carry a colour
    /// rather than a slot - every level past the first, and level 0 with textures off. Zero for
    /// an axis means "the block's own colour"; nothing is resolved twice, because the answer
    /// is the same one a slot's rows are written from. Main thread only, like
    /// <see cref="SlotFor"/>.
    /// </summary>
    public (int X, int Z) WallColorsFor(Block? block)
    {
        if (block == null || block.BlockId <= 0) return default;
        if (wallColorsByBlockId.TryGetValue(block.BlockId, out (int X, int Z) known)) return known;

        // A chiselled block's colour is per position (G46): no table keyed by block id can
        // hold a wall colour for it either.
        (int X, int Z) colors = default;
        if (block.EntityClass == null)
        {
            BlockTexture resolved = Resolve(block);
            colors = (WallColor(resolved.WallX, 0), WallColor(resolved.WallZ, 0));
        }
        wallColorsByBlockId[block.BlockId] = colors;
        return colors;
    }

    /// <summary>
    /// The resolver's answer, asked once per block. The slot and the wall colours both read
    /// it, and resolving counts and logs faces it passes over, so asking twice would count
    /// every one of them twice.
    /// </summary>
    BlockTexture Resolve(Block block)
    {
        if (resolvedByBlockId.TryGetValue(block.BlockId, out BlockTexture known)) return known;
        BlockTexture resolved = resolve(block);
        resolvedByBlockId[block.BlockId] = resolved;
        return resolved;
    }

    /// <summary>
    /// A stored palette colour split into the channels the shader reads back.
    ///
    /// **The low byte is RED.** That is not the usual convention and it is the whole reason
    /// this method exists: the mesher writes <c>color &amp; 0xFF</c> as the red vertex byte,
    /// and the vertex shader reads it the same way. A textured quad takes its colour from
    /// this table instead of from the vertex, so a table that assumed 0xRRGGBB swapped red
    /// and blue on every textured surface - which turned tan sand and brown soil blue across
    /// the whole of level 0 in 0.3.131.
    /// </summary>
    public static (float R, float G, float B) Channels(int storedColor) => (
        (storedColor & 0xFF) / 255f,
        ((storedColor >> 8) & 0xFF) / 255f,
        ((storedColor >> 16) & 0xFF) / 255f);

    /// <summary>
    /// The top tile inside Vintage Story's two-wide TopSoil overlay rectangle.
    ///
    /// The engine maps sides through the left half and moves one tile right for an upward
    /// normal. Return a copy because atlas positions belong to the engine and are shared by
    /// every renderer that uses that texture.
    /// </summary>
    public static TextureAtlasPosition RightHalf(TextureAtlasPosition position)
    {
        ArgumentNullException.ThrowIfNull(position);
        TextureAtlasPosition half = position.Clone();
        half.x1 = (position.x1 + position.x2) * 0.5f;
        return half;
    }

    public string Describe() =>
        $"{SlotCount}/{MaxSlots} textured blocks on atlas {atlasTextureId}, "
        + $"{OverlaysAccepted} grass overlays ({OverlaysOtherPage} on another page), refused "
        + $"{RefusedNoTexture} no-texture/{RefusedOtherAtlasPage} other-page/"
        + $"{RefusedPerPositionColour} per-position/{RefusedTableFull} table-full, "
        + $"{WallsAccepted} wall textures ({WallsOtherPage} on another page), "
        + $"{AlternatesAccepted} alternate pictures ({AlternatesRefused} faces left plain), "
        + $"{denseLeafRows.Count} leaf sheets with a dense picture "
        + $"({(denseLeavesShown ? "shown" : "hidden")}), "
        + $"{RefusedMissingImageBlocks} blocks with a missing-texture face passed over";

    /// <summary>
    /// Drops every slot. A world change invalidates block ids and atlas positions together,
    /// and a stale slot would texture ground with another world's block.
    /// </summary>
    public void Clear()
    {
        slotByBlockId.Clear();
        resolvedByBlockId.Clear();
        wallColorsByBlockId.Clear();
        slotByVariant.Clear();
        bushSlotRectangles.Clear();
        denseLeafRows.Clear();
        Array.Clear(table);
        Array.Clear(pool);
        nextPool = 0;
        AlternatesRefused = 0;
        nextSlot = 1;
        atlasTextureId = 0;
        atlasNumber = -1;
        RefusedNoTexture = RefusedOtherAtlasPage = RefusedPerPositionColour = RefusedTableFull = 0;
        OverlaysAccepted = OverlaysOtherPage = 0;
        WallsAccepted = WallsOtherPage = 0;
        Version++;
    }
}
