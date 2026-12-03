using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace VintageHorizons.Checks;

/// <summary>
/// What the glacier seam faces cost (LodMesher.SeeThroughAtSeam), measured against a real cache
/// with no game process. Every level-0 section holding glacier ice or bordering one that does
/// (up to --samples) is meshed twice by the shipping mesher, with and without the see-through
/// marks on itself and its four neighbours, with the renderer's default cave reach and
/// half-block settings. The difference is the whole cost; the benefit, closing the view into
/// hollow cached ground beside vanilla's ice, is not in it at all.
///
/// The game decides glacier ice from the live block (LodBlockPolicy.IsSeeThroughGlacierIce).
/// There is no block registry here, so stored palette codes stand in: the two vanilla codes
/// and Terrain Slabs' half block.
/// </summary>
public static class GlacierSeamField
{
    static readonly string[] GlacierCodes =
        { "game:glacierice", "game:ice-glacier", "terrainslabs:glacierice-game" };

    public static int Run(string[] args)
    {
        string? cache = null;
        int samples = int.MaxValue, cull = LodCaveCull.DefaultReach;
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == "--cache" && i + 1 < args.Length) cache = args[++i];
            else if (args[i] == "--samples" && i + 1 < args.Length) samples = int.Parse(args[++i]);
            else if (args[i] == "--cull" && i + 1 < args.Length) cull = int.Parse(args[++i]);
        }
        cache ??= SlabField.NewestClientCache();
        if (cache == null || !File.Exists(cache))
        {
            Console.Error.WriteLine("  no cache database found - pass one with --cache <path>");
            return 2;
        }

        string copy = SlabField.CopyForReading(cache);
        try
        {
            using var conn = new SqliteConnection($"Data Source={copy};Mode=ReadOnly");
            conn.Open();
            return Measure(conn, cache, samples, cull);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(copy)!, true); } catch { }
        }
    }

    static int Measure(SqliteConnection conn, string cache, int samples, int cull)
    {
        long[] keys = SlabField.KeysAtLevel(conn, 0);
        var sections = new SlabField.CacheSections(conn);
        long scanned = 0, glacierSections = 0, glacierColumns = 0, bordering = 0;
        long beforeQuads = 0, afterQuads = 0, beforeClusterQuads = 0, afterClusterQuads = 0;
        long beforeClusters = 0, afterClusters = 0, beforeTicks = 0, afterTicks = 0;
        long beforeWater = 0, afterWater = 0;

        foreach (long key in keys)
        {
            if (glacierSections + bordering >= samples) break;
            LodSection? self = sections.Get(key);
            scanned++;
            if (self == null)
            {
                sections.Forget(key);
                continue;
            }
            bool holds = Holds(self, out long columns);

            // Eight, as the renderer passes them: corners only feed cave culling's light, and
            // carry no marks (the renderer gives them none), so they are the same both times.
            var plain = new SectionSnapshot?[8];
            var marked = new SectionSnapshot?[8];
            bool beside = false;
            for (int side = 0; side < 8; side++)
            {
                LodSection? nb = sections.Get(side < 4 ? SlabField.Neighbour(key, side) : Corner(key, side));
                if (nb == null) continue;
                plain[side] = SectionSnapshot.Of(nb);
                if (side >= 4)
                {
                    marked[side] = plain[side];
                    continue;
                }
                marked[side] = Marked(nb);
                beside |= Holds(nb, out _);
            }
            if (!holds && !beside)
            {
                sections.Forget(key);
                continue;
            }
            if (holds) { glacierSections++; glacierColumns += columns; }
            else bordering++;

            // Once to warm, then timed: the first mesh on a thread pays for its pools.
            Mesh(key, SectionSnapshot.Of(self), plain, cull, out _);
            MeshResult before = Mesh(key, SectionSnapshot.Of(self), plain, cull, out long t0);
            MeshResult after = Mesh(key, Marked(self), marked, cull, out long t1);
            beforeTicks += t0;
            afterTicks += t1;
            beforeQuads += before.VertexCount / 4;
            afterQuads += after.VertexCount / 4;
            beforeClusterQuads += before.ClusteredPackedOpaqueQuads.Length / LodPackedQuadFormat.WordsPerQuad;
            afterClusterQuads += after.ClusteredPackedOpaqueQuads.Length / LodPackedQuadFormat.WordsPerQuad;
            beforeClusters += before.PackedOpaqueClusters.Length;
            afterClusters += after.PackedOpaqueClusters.Length;
            beforeWater += before.WaterVertexCount;
            afterWater += after.WaterVertexCount;
            sections.Forget(key);
        }

        Console.WriteLine();
        Console.WriteLine("  glacier seam faces, measured against a real cache");
        Console.WriteLine("  cache:   " + cache);
        Console.WriteLine($"  scanned {scanned:n0} of {keys.Length:n0} level-0 sections; "
            + $"{glacierSections:n0} hold glacier ice ({glacierColumns:n0} columns with it), "
            + $"{bordering:n0} more border one; cave reach {cull}, renderer's half-block settings");
        if (glacierSections == 0)
        {
            Console.WriteLine("  no glacier ice in this cache: nothing to measure");
            Console.WriteLine();
            return 0;
        }
        Console.WriteLine();
        Console.WriteLine($"  opaque quads     {beforeQuads,12:n0} -> {afterQuads,12:n0}   {SlabField.Delta(beforeQuads, afterQuads)}");
        Console.WriteLine($"  clustered quads  {beforeClusterQuads,12:n0} -> {afterClusterQuads,12:n0}   {SlabField.Delta(beforeClusterQuads, afterClusterQuads)}");
        Console.WriteLine($"  draw clusters    {beforeClusters,12:n0} -> {afterClusters,12:n0}   {SlabField.Delta(beforeClusters, afterClusters)}");
        Console.WriteLine($"  water vertices   {beforeWater,12:n0} -> {afterWater,12:n0}   {SlabField.Delta(beforeWater, afterWater)}");
        double ms0 = beforeTicks * 1000.0 / Stopwatch.Frequency, ms1 = afterTicks * 1000.0 / Stopwatch.Frequency;
        Console.WriteLine($"  mesh time        {ms0,10:0.0} ms -> {ms1,10:0.0} ms   ({ms0 / (glacierSections + bordering):0.00} -> {ms1 / (glacierSections + bordering):0.00} ms a section)");
        Console.WriteLine();
        return 0;
    }

    /// <summary>Corner 4..7 in the renderer's order: (-1,-1), (1,-1), (-1,1), (1,1).</summary>
    static long Corner(long key, int d) => LodWorld.SectionKey(LodWorld.KeyLevel(key),
        LodWorld.KeySx(key) + ((d == 4 || d == 6) ? -1 : 1), LodWorld.KeySz(key) + (d < 6 ? -1 : 1));

    static MeshResult Mesh(long key, SectionSnapshot self, SectionSnapshot?[] neighbours, int cull, out long ticks)
    {
        long start = Stopwatch.GetTimestamp();
        MeshResult result = LodMesher.BuildMesh(new MeshJob
        {
            Key = key,
            Self = self,
            Neighbors = neighbours,
            CaveCullReach = cull,
            HalfBlockLevels = LodTerrainRenderer.NearHalfBlockLevels,
            SurfaceHalfBlocksOnly = true,
        });
        ticks = Stopwatch.GetTimestamp() - start;
        return result;
    }

    static bool IsGlacier(string? code) => code != null && Array.IndexOf(GlacierCodes, code) >= 0;

    static SectionSnapshot Marked(LodSection section)
    {
        SectionSnapshot snap = SectionSnapshot.Of(section);
        string[]? codes = section.PendingPaletteCodes;
        if (codes == null) return snap;
        var marks = new bool[snap.PaletteFlags.Length];
        bool any = false;
        for (int i = 0; i < marks.Length && i < codes.Length; i++)
        {
            marks[i] = IsGlacier(codes[i]);
            any |= marks[i];
        }
        if (any) snap.PaletteSeeThroughInVanilla = marks;
        return snap;
    }

    static bool Holds(LodSection section, out long columns)
    {
        columns = 0;
        string[]? codes = section.PendingPaletteCodes;
        if (codes == null || !codes.Any(IsGlacier)) return false;
        int total = LodSection.GridSize * LodSection.GridSize;
        for (int col = 0; col < total; col++)
        {
            foreach (ulong run in section.ColumnRuns(col))
            {
                int pid = LodSection.RunPaletteId(run);
                if (pid < codes.Length && IsGlacier(codes[pid])) { columns++; break; }
            }
        }
        return true;
    }
}
