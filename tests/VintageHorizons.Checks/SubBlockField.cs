using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace VintageHorizons.Checks;

/// <summary>
/// What sub-blocks cost (0.5.4: fruit-tree trunks, boulders, palisades, upper and sideways slabs
/// drawn at their real size at level 0), measured against a real cache with no game process.
/// Level-0 sections holding one, or bordering one (up to --samples), are meshed twice by the
/// shipping mesher, with and without the sub-block table on themselves and their four
/// neighbours, at the renderer's cave reach and half-block settings.
///
/// The game reads each block's boxes from the live block (LodBlockPolicy.SubBlockOf). There is no
/// block registry here, so each stored palette code is turned into a stand-in block carrying the
/// collision boxes the game's own block files give that code - the same rotations - and handed
/// to the shipping rule.
/// </summary>
public static class SubBlockField
{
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

    static readonly Dictionary<string, ushort> resolved = new(StringComparer.Ordinal);

    static int Measure(SqliteConnection conn, string cache, int samples, int cull)
    {
        long[] keys = SlabField.KeysAtLevel(conn, 0);
        var sections = new SlabField.CacheSections(conn);
        long scanned = 0, holding = 0, bordering = 0;
        long beforeQuads = 0, afterQuads = 0, beforeClusterQuads = 0, afterClusterQuads = 0;
        long beforeClusters = 0, afterClusters = 0, beforeTicks = 0, afterTicks = 0;
        var runsByKind = new SortedDictionary<string, long>(StringComparer.Ordinal);

        // One decode of every section to find the ones holding a sub-block; only those and their
        // four neighbours are meshed (a neighbour's wall can open beside a slimmer block).
        var holders = new HashSet<long>();
        foreach (long key in keys)
        {
            LodSection? section = sections.Get(key);
            scanned++;
            if (section != null && Holds(section, runsByKind)) holders.Add(key);
            sections.Forget(key);
        }
        var measured = new List<long>();
        var seen = new HashSet<long>();
        foreach (long key in holders)
        {
            if (seen.Add(key)) measured.Add(key);
            for (int side = 0; side < 4; side++)
            {
                long nb = SlabField.Neighbour(key, side);
                if (seen.Add(nb)) measured.Add(nb);
            }
        }

        foreach (long key in measured)
        {
            if (holding + bordering >= samples) break;
            LodSection? self = sections.Get(key);
            if (self == null) continue;
            bool holds = holders.Contains(key);
            var plain = new SectionSnapshot?[8];
            var tagged = new SectionSnapshot?[8];
            for (int side = 0; side < 8; side++)
            {
                LodSection? nb = sections.Get(side < 4 ? SlabField.Neighbour(key, side) : Corner(key, side));
                if (nb == null) continue;
                plain[side] = SectionSnapshot.Of(nb);
                // The renderer hands the table to every neighbour it meshes against at level 0.
                tagged[side] = Tagged(nb);
            }
            if (holds) holding++; else bordering++;

            Mesh(key, SectionSnapshot.Of(self), plain, cull, out _);
            MeshResult before = Mesh(key, SectionSnapshot.Of(self), plain, cull, out long t0);
            MeshResult after = Mesh(key, Tagged(self), tagged, cull, out long t1);
            beforeTicks += t0;
            afterTicks += t1;
            beforeQuads += before.VertexCount / 4;
            afterQuads += after.VertexCount / 4;
            beforeClusterQuads += before.ClusteredPackedOpaqueQuads.Length / LodPackedQuadFormat.WordsPerQuad;
            afterClusterQuads += after.ClusteredPackedOpaqueQuads.Length / LodPackedQuadFormat.WordsPerQuad;
            beforeClusters += before.PackedOpaqueClusters.Length;
            afterClusters += after.PackedOpaqueClusters.Length;
            if (sections.Count > 4096) sections.Clear();
        }

        Console.WriteLine();
        Console.WriteLine("  sub-blocks, measured against a real cache");
        Console.WriteLine("  cache:   " + cache);
        Console.WriteLine($"  scanned {scanned:n0} of {keys.Length:n0} level-0 sections; "
            + $"{holding:n0} hold a sub-block, {bordering:n0} more border one; cave reach {cull}");
        foreach (var (kind, count) in runsByKind)
            Console.WriteLine($"    {kind,-28} {count,10:n0} runs");
        if (holding == 0)
        {
            Console.WriteLine("  no sub-blocks in this cache: nothing to measure");
            Console.WriteLine();
            return 0;
        }
        long bytes0 = beforeClusterQuads * LodPackedQuadFormat.WordsPerQuad * 4;
        long bytes1 = afterClusterQuads * LodPackedQuadFormat.WordsPerQuad * 4;
        Console.WriteLine();
        Console.WriteLine($"  opaque quads     {beforeQuads,12:n0} -> {afterQuads,12:n0}   {SlabField.Delta(beforeQuads, afterQuads)}");
        Console.WriteLine($"  clustered quads  {beforeClusterQuads,12:n0} -> {afterClusterQuads,12:n0}   {SlabField.Delta(beforeClusterQuads, afterClusterQuads)}");
        Console.WriteLine($"  packed bytes     {bytes0,12:n0} -> {bytes1,12:n0}   {SlabField.Delta(bytes0, bytes1)}");
        Console.WriteLine($"  draw clusters    {beforeClusters,12:n0} -> {afterClusters,12:n0}   {SlabField.Delta(beforeClusters, afterClusters)}");
        double ms0 = beforeTicks * 1000.0 / Stopwatch.Frequency, ms1 = afterTicks * 1000.0 / Stopwatch.Frequency;
        Console.WriteLine($"  mesh time        {ms0,10:0.0} ms -> {ms1,10:0.0} ms   ({ms0 / (holding + bordering):0.00} -> {ms1 / (holding + bordering):0.00} ms a section)");
        Console.WriteLine();
        return 0;
    }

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

    static SectionSnapshot Tagged(LodSection section)
    {
        SectionSnapshot snap = SectionSnapshot.Of(section);
        string[]? codes = section.PendingPaletteCodes;
        if (codes == null) return snap;
        ushort[]? table = null;
        for (int i = 0; i < snap.PaletteFlags.Length && i < codes.Length; i++)
        {
            ushort packed = Resolve(codes[i]);
            if (packed == 0) continue;
            table ??= new ushort[snap.PaletteFlags.Length];
            table[i] = packed;
        }
        if (table != null) snap.PaletteSubBlock = table;
        return snap;
    }

    static bool Holds(LodSection section, SortedDictionary<string, long>? runsByKind)
    {
        string[]? codes = section.PendingPaletteCodes;
        if (codes == null || !codes.Any(c => Resolve(c) != 0)) return false;
        if (runsByKind == null) return true;
        int total = LodSection.GridSize * LodSection.GridSize;
        for (int col = 0; col < total; col++)
        {
            foreach (ulong run in section.ColumnRuns(col))
            {
                int pid = LodSection.RunPaletteId(run);
                if (pid >= codes.Length) continue;
                ushort packed = Resolve(codes[pid]);
                if (packed == 0) continue;
                string kind = Kind(codes[pid]!, packed);
                runsByKind[kind] = runsByKind.GetValueOrDefault(kind) + 1;
            }
        }
        return true;
    }

    static string Kind(string code, ushort packed)
    {
        string path = code[(code.IndexOf(':') + 1)..];
        int dash = path.IndexOf('-');
        string family = dash > 0 ? path[..dash] : path;
        return $"{family} box {LodSubBlockProfiles.First(packed)}"
            + (LodSubBlockProfiles.Second(packed) != 0 ? $"+{LodSubBlockProfiles.Second(packed)}" : "");
    }

    /// <summary>A stored code's sub-block entry, through the shipping rule on a stand-in block.</summary>
    static ushort Resolve(string? code)
    {
        if (code == null) return 0;
        if (resolved.TryGetValue(code, out ushort cached)) return cached;
        ushort packed = 0;
        Block? block = StandIn(code);
        if (block != null) packed = LodBlockPolicy.SubBlockOf(block);
        resolved[code] = packed;
        return packed;
    }

    static readonly Vec3d Centre = new(0.5, 0.5, 0.5);

    /// <summary>
    /// A block with the code and the collision boxes the game's block files give it
    /// (fruittreebranch.json, looseboulders.json, palisadewall.json and the four slab files), or
    /// null for any other code.
    /// </summary>
    static Block? StandIn(string code)
    {
        var location = new AssetLocation(code);
        if (location.Domain != "game") return null;
        string path = location.Path;
        string[] parts = path.Split('-');

        if (path.StartsWith("fruittree-stem", StringComparison.Ordinal)
            || path.StartsWith("fruittree-branch", StringComparison.Ordinal))
            return new BlockFruitTreeBranch { Code = location };
        if (path.StartsWith("looseboulders-", StringComparison.Ordinal))
            return new Block { Code = location };

        if (path.StartsWith("palisadewall-", StringComparison.Ordinal) && parts.Length >= 5)
        {
            // palisadewall-{logs}-{type}-{layout}-{side}
            string type = parts[2], layout = parts[3], side = parts[4];
            float rotate = side switch { "south" => 90, "east" => 180, "north" => 270, _ => 0 };
            var raw = new List<Cuboidf>();
            if (type == "lowerspiked")
            {
                raw.Add(new Cuboidf(0, 0, 0, 0.25f, 1, 1));
                raw.Add(new Cuboidf(0.25f, 0, 0, 1, 0.75f, 1));
            }
            else if (layout == "cornerin") raw.Add(new Cuboidf(0, 0, 0, 0.25f, 1, 0.25f));
            else if (layout == "cornerout")
            {
                raw.Add(new Cuboidf(0, 0, 0, 0.25f, 1, 1));
                raw.Add(new Cuboidf(0.25f, 0, 0, 1, 1, 0.25f));
            }
            else raw.Add(new Cuboidf(0, 0, 0, 0.25f, 1, 1));
            return new Block
            {
                Code = location,
                CollisionBoxes = raw.Select(b => b.RotatedCopy(0, rotate, 0, Centre)).ToArray(),
            };
        }

        string[] slabFamilies = { "cobblestoneslab", "plankslab", "stonebrickslab", "brickslabs" };
        if (Array.IndexOf(slabFamilies, parts[0]) >= 0)
        {
            string? rot = parts.FirstOrDefault(p => p is "north" or "east" or "south" or "west" or "up" or "down");
            if (rot == null) return null;
            float rx = rot switch { "north" => 90, "south" => 270, "up" => 180, _ => 0 };
            float rz = rot switch { "east" => 90, "west" => 270, _ => 0 };
            return new Block
            {
                Code = location,
                CollisionBoxes = new[] { new Cuboidf(0, 0, 0, 1, 0.5f, 1).RotatedCopy(rx, 0, rz, Centre) },
            };
        }
        return null;
    }
}
