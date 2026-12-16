using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace VintageHorizons.Checks;

/// <summary>
/// Offline differential comparator and deterministic multi-level corpus for
/// <see cref="LodCaveCull.Prepare"/> and <see cref="LodMesher.BuildMesh"/>.
///
/// WHY THIS EXISTS. Step 3 rewrites the hot loops inside cave culling and ordinary-side
/// collection for a ~3.5x construction speedup. Visibility bugs in cave culling or subtle
/// geometry drift on section borders, slabs, water or glacier seams fail acceptance even if
/// they remove more geometry (G106-G115).
///
/// Every shortcut in Step 3 is gated by two orthogonal guarantees here:
///  1. Direct in-process comparison against a reference path over the exact mesher-visible
///     66x66xH cave fill mask (<see cref="LodCaveCull.Prepared.Fills"/>), rebuilt section runs,
///     and every valid mesh output stream (expanded, flat packed, clustered packed, clusters,
///     water, heights, ground coverage, shadow tops, and flags).
///  2. Frozen SHA-256 digests captured from the 0.5.5-dev.9 shipping baseline across the
///     deterministic corpus below, so drift cannot slip into both sides at once.
/// </summary>
public static class LoadingDifferentialChecks
{
    const int Grid = LodSection.GridSize;
    const int BorderSpan = Grid + 2; // cx, cz in [-1, Grid]

    /// <summary>
    /// Owned, thread-safe snapshot of everything <see cref="LodMesher"/> can observe from
    /// <see cref="LodCaveCull.Prepare"/>. Copied immediately before any second run can reuse
    /// the thread-local workspace arrays.
    /// </summary>
    internal sealed class CaveOutcome
    {
        public required int WorldHeight;
        public required ulong[] FillMask; // bitset over (cz + 1) * 66 + (cx + 1), y in [0, WorldHeight)
        public required bool[] Captured;
        public required int[] ColumnStart;
        public required ulong[] Runs;
    }

    internal readonly record struct CorpusCase(
        string Name,
        int Level,
        int Reach,
        bool SurfaceSight,
        bool FourNeighborsOnly,
        LodGpuGeometryRetention OpaqueOutput,
        Func<MeshJob> BuildJob);

    // Golden SHA-256 digests recorded from the 0.5.5-dev.9 shipping baseline (commit 97a334a).
    // Any unintended visibility, run, quad, cluster, water, coverage or shadow-top change
    // breaks these immediately.
    static readonly Dictionary<string, string> GoldenDigests = new(StringComparer.Ordinal)
    {
        ["ReachZero"] = "17A956983C4933E352225E305175526C7E0B7859E92EBF7CA3CDDB995BCC559D",
        ["OverhangAndDeepCave_SightOn"] = "835060CF4E407FC983A1B61200D8A03553D5BD20E172728999D560A9BB34EBF8",
        ["OverhangAndDeepCave_SightOff"] = "835060CF4E407FC983A1B61200D8A03553D5BD20E172728999D560A9BB34EBF8",
        ["ThroughTunnel63_64_65"] = "C7FEDAB016132C93C0B35828BBB70FE1F57C3F36E6EF9BF20660DAB2232C4624",
        ["ThroughTunnel63_64_65_SightOff"] = "E4CFB8A5969E35B84A3E5348A6C6B4B68FAB9E4936DEE8699549E5E64147CA4B",
        ["BentPassageAndBorderHole_MissingDiag"] = "0EF544F9BDEB43D7EF87F19E4A008638427AAA03B0D3B6B4B367D461717CE720",
        ["FourNeighbors_UncapturedVsEmpty"] = "C51844BB39EDBCD9AFCB2DE6AB4EA018DF72CB15716A0F35670DF7CE4DE0A637",
        ["WaterSlabsGlacierSubBlocks_All"] = "7A05C5F015D45D21E89EB6B11B7A64D16D9BFF97B43AA535A8AEF90B57AB664A",
        ["WaterSlabsGlacierSubBlocks_Clustered"] = "520DC140A17670D19AD3F199C4173BF675411E4CD26674DC4A6E54B173DEC323",
        ["CoarseLevel1"] = "AEBFD8D180A5DAE284A70582C5D1831D55FCEFCF944D1B7DC7B6EAD845D57198",
        ["CoarseLevel2"] = "5DC489D5EC6954FC3418F683884C3F65666D4ABA26C5D1FFF0AAB31C76512117",
    };

    public static void Run(Check c)
    {
        BorderMismatchDetected(c);
        MeshMismatchDetected(c);
        CorpusParityAndDigests(c);
        CorpusKeySetMatchesGoldens(c);
        PackedEncodeAndClusterParity(c);
        AggressiveOptimizationSitesPinned(c);
        RawDaylightParityAndEdgeCases(c);
        SlopedThroughWindowRays(c);
        ZeroHeightSlabSideBounds(c);
        LateDiagonalArrivalIsCullingOnly(c);
        TallToShortWorkspaceReuse(c);
        MeshFieldDigestVerification(c);
        MeshFieldStartupProbe(c);
    }

    /// <summary>
    /// Runs <see cref="LodCaveCull.Prepare"/> and copies the exact 66x66xH fill mask and rebuilt
    /// section arrays immediately so subsequent runs on the same thread cannot overwrite them.
    /// </summary>
    internal static CaveOutcome CaptureCaveOutcome(
        SectionSnapshot self, SectionSnapshot?[] neighbors, int level, int reach,
        bool preserveSurfaceSight, bool borrowRebuild = false)
    {
        LodCaveCull.Prepared prepared = LodCaveCull.Prepare(
            self, neighbors, level, reach, preserveSurfaceSight, borrowRebuild);

        int height = prepared.WorldHeight;
        int totalBits = BorderSpan * BorderSpan * height;
        var mask = new ulong[(totalBits + 63) >> 6];
        if (height > 0)
        {
            for (int cz = -1; cz <= Grid; cz++)
            {
                int rowBase = (cz + 1) * BorderSpan;
                for (int cx = -1; cx <= Grid; cx++)
                {
                    int colBase = (rowBase + (cx + 1)) * height;
                    for (int y = 0; y < height; y++)
                    {
                        if (prepared.Fills(cx, cz, y))
                        {
                            int bit = colBase + y;
                            mask[bit >> 6] |= 1UL << (bit & 63);
                        }
                    }
                }
            }
        }

        SectionSnapshot rebuilt = prepared.Self;
        int runCount = rebuilt.ColumnStart.Length > 0
            ? rebuilt.ColumnStart[^1]
            : rebuilt.Runs.Length;
        var runsCopy = new ulong[runCount];
        Array.Copy(rebuilt.Runs, 0, runsCopy, 0, runCount);

        return new CaveOutcome
        {
            WorldHeight = height,
            FillMask = mask,
            Captured = (bool[])rebuilt.Captured.Clone(),
            ColumnStart = (int[])rebuilt.ColumnStart.Clone(),
            Runs = runsCopy,
        };
    }

    internal static bool CompareCaveOutcomes(CaveOutcome expected, CaveOutcome actual, out string? mismatch)
    {
        if (expected.WorldHeight != actual.WorldHeight)
        {
            mismatch = $"WorldHeight {expected.WorldHeight} != {actual.WorldHeight}";
            return false;
        }
        if (expected.FillMask.Length != actual.FillMask.Length)
        {
            mismatch = $"FillMask length {expected.FillMask.Length} != {actual.FillMask.Length}";
            return false;
        }
        for (int w = 0; w < expected.FillMask.Length; w++)
        {
            ulong diff = expected.FillMask[w] ^ actual.FillMask[w];
            if (diff == 0) continue;
            int bit = (w << 6) + System.Numerics.BitOperations.TrailingZeroCount(diff);
            int y = expected.WorldHeight > 0 ? bit % expected.WorldHeight : 0;
            int col = expected.WorldHeight > 0 ? bit / expected.WorldHeight : 0;
            int cx = (col % BorderSpan) - 1;
            int cz = (col / BorderSpan) - 1;
            bool exp = (expected.FillMask[w] & (1UL << (bit & 63))) != 0;
            mismatch = $"FillMask mismatch at (cx={cx}, cz={cz}, y={y}): expected={exp}, actual={!exp}";
            return false;
        }
        if (!expected.Captured.AsSpan().SequenceEqual(actual.Captured))
        {
            mismatch = "Rebuilt Self.Captured mismatch";
            return false;
        }
        if (!expected.ColumnStart.AsSpan().SequenceEqual(actual.ColumnStart))
        {
            mismatch = "Rebuilt Self.ColumnStart mismatch";
            return false;
        }
        if (!expected.Runs.AsSpan().SequenceEqual(actual.Runs))
        {
            for (int i = 0; i < Math.Min(expected.Runs.Length, actual.Runs.Length); i++)
            {
                if (expected.Runs[i] != actual.Runs[i])
                {
                    mismatch = $"Rebuilt Self.Runs[{i}] 0x{expected.Runs[i]:X16} != 0x{actual.Runs[i]:X16}";
                    return false;
                }
            }
            mismatch = $"Rebuilt Self.Runs length {expected.Runs.Length} != {actual.Runs.Length}";
            return false;
        }
        mismatch = null;
        return true;
    }

    internal static bool CompareMeshResults(MeshResult expected, MeshResult actual, out string? mismatch)
    {
        if (expected.VertexCount != actual.VertexCount)
        {
            mismatch = $"VertexCount {expected.VertexCount} != {actual.VertexCount}";
            return false;
        }
        if (expected.IndexCount != actual.IndexCount)
        {
            mismatch = $"IndexCount {expected.IndexCount} != {actual.IndexCount}";
            return false;
        }
        if (expected.VertexCount > 0)
        {
            if (expected.Xyz.Length > 0 || actual.Xyz.Length > 0)
            {
                int xyzLen = expected.VertexCount * 3;
                if (expected.Xyz.Length < xyzLen || actual.Xyz.Length < xyzLen
                    || !FloatBitsEqual(expected.Xyz.AsSpan(0, xyzLen), actual.Xyz.AsSpan(0, xyzLen)))
                {
                    mismatch = "Expanded Xyz mismatch";
                    return false;
                }
                int rgbaLen = expected.VertexCount * 4;
                if (expected.Rgba.Length < rgbaLen || actual.Rgba.Length < rgbaLen
                    || !expected.Rgba.AsSpan(0, rgbaLen).SequenceEqual(actual.Rgba.AsSpan(0, rgbaLen)))
                {
                    mismatch = "Expanded Rgba mismatch";
                    return false;
                }
            }
        }
        if (expected.IndexCount > 0 && (expected.Indices.Length > 0 || actual.Indices.Length > 0))
        {
            if (expected.Indices.Length < expected.IndexCount || actual.Indices.Length < actual.IndexCount
                || !expected.Indices.AsSpan(0, expected.IndexCount).SequenceEqual(actual.Indices.AsSpan(0, actual.IndexCount)))
            {
                mismatch = "Expanded Indices mismatch";
                return false;
            }
        }

        if (expected.PackedOpaqueQuadCount != actual.PackedOpaqueQuadCount)
        {
            mismatch = $"PackedOpaqueQuadCount {expected.PackedOpaqueQuadCount} != {actual.PackedOpaqueQuadCount}";
            return false;
        }
        int packedWords = expected.PackedOpaqueQuadCount * LodPackedQuadFormat.WordsPerQuad;
        if (packedWords > 0
            && (expected.PackedOpaqueQuads.Length < packedWords || actual.PackedOpaqueQuads.Length < packedWords
                || !expected.PackedOpaqueQuads.AsSpan(0, packedWords)
                    .SequenceEqual(actual.PackedOpaqueQuads.AsSpan(0, packedWords))))
        {
            mismatch = "PackedOpaqueQuads mismatch";
            return false;
        }

        if (expected.ClusteredPackedOpaqueQuadCount != actual.ClusteredPackedOpaqueQuadCount)
        {
            mismatch = $"ClusteredPackedOpaqueQuadCount {expected.ClusteredPackedOpaqueQuadCount} != {actual.ClusteredPackedOpaqueQuadCount}";
            return false;
        }
        int clusteredWords = expected.ClusteredPackedOpaqueQuadCount * LodPackedQuadFormat.WordsPerQuad;
        if (clusteredWords > 0
            && (expected.ClusteredPackedOpaqueQuads.Length < clusteredWords
                || actual.ClusteredPackedOpaqueQuads.Length < clusteredWords
                || !expected.ClusteredPackedOpaqueQuads.AsSpan(0, clusteredWords)
                    .SequenceEqual(actual.ClusteredPackedOpaqueQuads.AsSpan(0, clusteredWords))))
        {
            mismatch = "ClusteredPackedOpaqueQuads mismatch";
            return false;
        }

        if (expected.PackedOpaqueClusters.Length != actual.PackedOpaqueClusters.Length)
        {
            mismatch = $"PackedOpaqueClusters length {expected.PackedOpaqueClusters.Length} != {actual.PackedOpaqueClusters.Length}";
            return false;
        }
        for (int i = 0; i < expected.PackedOpaqueClusters.Length; i++)
        {
            if (expected.PackedOpaqueClusters[i] != actual.PackedOpaqueClusters[i])
            {
                mismatch = $"PackedOpaqueClusters[{i}] {expected.PackedOpaqueClusters[i]} != {actual.PackedOpaqueClusters[i]}";
                return false;
            }
        }

        if (expected.WaterVertexCount != actual.WaterVertexCount
            || expected.WaterIndexCount != actual.WaterIndexCount)
        {
            mismatch = $"Water counts ({expected.WaterVertexCount},{expected.WaterIndexCount}) != ({actual.WaterVertexCount},{actual.WaterIndexCount})";
            return false;
        }
        if (expected.WaterVertexCount > 0)
        {
            int wXyz = expected.WaterVertexCount * 3;
            int wRgba = expected.WaterVertexCount * 4;
            if (expected.WaterXyz == null || actual.WaterXyz == null
                || !FloatBitsEqual(expected.WaterXyz.AsSpan(0, wXyz), actual.WaterXyz.AsSpan(0, wXyz)))
            {
                mismatch = "WaterXyz mismatch";
                return false;
            }
            if (expected.WaterRgba == null || actual.WaterRgba == null
                || !expected.WaterRgba.AsSpan(0, wRgba).SequenceEqual(actual.WaterRgba.AsSpan(0, wRgba)))
            {
                mismatch = "WaterRgba mismatch";
                return false;
            }
        }
        if (expected.WaterIndexCount > 0)
        {
            if (expected.WaterIndices == null || actual.WaterIndices == null
                || !expected.WaterIndices.AsSpan(0, expected.WaterIndexCount)
                    .SequenceEqual(actual.WaterIndices.AsSpan(0, actual.WaterIndexCount)))
            {
                mismatch = "WaterIndices mismatch";
                return false;
            }
        }

        if (expected.Heights != actual.Heights)
        {
            mismatch = $"Heights {expected.Heights} != {actual.Heights}";
            return false;
        }
        if (!GroundCoverageEqual(expected.OpaqueGroundCoverage, actual.OpaqueGroundCoverage))
        {
            mismatch = "OpaqueGroundCoverage mismatch";
            return false;
        }
        if (expected.ShadowTopsSide != actual.ShadowTopsSide
            || !NullableUShortEqual(expected.ShadowTops, actual.ShadowTops))
        {
            mismatch = "ShadowTops mismatch";
            return false;
        }
        if (expected.FineShadowTopsSide != actual.FineShadowTopsSide
            || !NullableUShortEqual(expected.FineShadowTops, actual.FineShadowTops))
        {
            mismatch = "FineShadowTops mismatch";
            return false;
        }
        if (expected.HasTextureSlots != actual.HasTextureSlots)
        {
            mismatch = $"HasTextureSlots {expected.HasTextureSlots} != {actual.HasTextureSlots}";
            return false;
        }
        if (expected.AssumedCoveredSides != actual.AssumedCoveredSides)
        {
            mismatch = $"AssumedCoveredSides 0x{expected.AssumedCoveredSides:X2} != 0x{actual.AssumedCoveredSides:X2}";
            return false;
        }

        mismatch = null;
        return true;
    }

    internal static string ComputeDigest(CaveOutcome cave, MeshResult mesh)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf = new byte[8];

        void PutInt(int v)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buf, v);
            hash.AppendData(buf, 0, 4);
        }
        void PutUInt(uint v)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buf, v);
            hash.AppendData(buf, 0, 4);
        }
        void PutULong(ulong v)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buf, v);
            hash.AppendData(buf, 0, 8);
        }
        void PutFloat(float v) => PutInt(BitConverter.SingleToInt32Bits(v));
        void PutByte(byte v)
        {
            buf[0] = v;
            hash.AppendData(buf, 0, 1);
        }

        // Cave outcome: 66x66xH fill mask + rebuilt runs
        PutInt(cave.WorldHeight);
        PutInt(cave.FillMask.Length);
        foreach (ulong w in cave.FillMask) PutULong(w);
        PutInt(cave.Captured.Length);
        foreach (bool b in cave.Captured) PutByte(b ? (byte)1 : (byte)0);
        PutInt(cave.ColumnStart.Length);
        foreach (int s in cave.ColumnStart) PutInt(s);
        PutInt(cave.Runs.Length);
        foreach (ulong r in cave.Runs) PutULong(r);

        // Mesh outputs up to valid counts
        PutInt(mesh.VertexCount);
        PutInt(mesh.IndexCount);
        if (mesh.VertexCount > 0 && mesh.Xyz.Length >= mesh.VertexCount * 3)
        {
            for (int i = 0; i < mesh.VertexCount * 3; i++) PutFloat(mesh.Xyz[i]);
            for (int i = 0; i < mesh.VertexCount * 4; i++) PutByte(mesh.Rgba[i]);
        }
        if (mesh.IndexCount > 0 && mesh.Indices.Length >= mesh.IndexCount)
        {
            for (int i = 0; i < mesh.IndexCount; i++) PutInt(mesh.Indices[i]);
        }

        PutInt(mesh.PackedOpaqueQuadCount);
        int packedWords = mesh.PackedOpaqueQuadCount * LodPackedQuadFormat.WordsPerQuad;
        for (int i = 0; i < packedWords; i++) PutUInt(mesh.PackedOpaqueQuads[i]);

        PutInt(mesh.ClusteredPackedOpaqueQuadCount);
        int clusteredWords = mesh.ClusteredPackedOpaqueQuadCount * LodPackedQuadFormat.WordsPerQuad;
        for (int i = 0; i < clusteredWords; i++) PutUInt(mesh.ClusteredPackedOpaqueQuads[i]);

        PutInt(mesh.PackedOpaqueClusters.Length);
        foreach (LodPackedCluster cl in mesh.PackedOpaqueClusters)
        {
            PutInt(cl.Cell);
            PutInt(cl.FirstQuad);
            PutInt(cl.QuadCount);
            PutFloat(cl.MinX);
            PutFloat(cl.MinY);
            PutFloat(cl.MinZ);
            PutFloat(cl.MaxX);
            PutFloat(cl.MaxY);
            PutFloat(cl.MaxZ);
        }

        PutInt(mesh.WaterVertexCount);
        PutInt(mesh.WaterIndexCount);
        if (mesh.WaterVertexCount > 0 && mesh.WaterXyz != null && mesh.WaterRgba != null)
        {
            for (int i = 0; i < mesh.WaterVertexCount * 3; i++) PutFloat(mesh.WaterXyz[i]);
            for (int i = 0; i < mesh.WaterVertexCount * 4; i++) PutByte(mesh.WaterRgba[i]);
        }
        if (mesh.WaterIndexCount > 0 && mesh.WaterIndices != null)
        {
            for (int i = 0; i < mesh.WaterIndexCount; i++) PutInt(mesh.WaterIndices[i]);
        }

        PutByte(mesh.Heights.Opaque.HasGeometry ? (byte)1 : (byte)0);
        PutFloat(mesh.Heights.Opaque.MinY);
        PutFloat(mesh.Heights.Opaque.MaxY);
        PutByte(mesh.Heights.Water.HasGeometry ? (byte)1 : (byte)0);
        PutFloat(mesh.Heights.Water.MinY);
        PutFloat(mesh.Heights.Water.MaxY);

        PutInt(mesh.OpaqueGroundCoverage.CellsPerEdge);
        for (int cz = 0; cz < mesh.OpaqueGroundCoverage.CellsPerEdge; cz++)
        {
            for (int cx = 0; cx < mesh.OpaqueGroundCoverage.CellsPerEdge; cx++)
                PutByte(mesh.OpaqueGroundCoverage.Covered(cx, cz) ? (byte)1 : (byte)0);
        }

        PutInt(mesh.ShadowTopsSide);
        if (mesh.ShadowTops != null)
        {
            PutInt(mesh.ShadowTops.Length);
            foreach (ushort v in mesh.ShadowTops) PutInt(v);
        }
        else PutInt(-1);

        PutInt(mesh.FineShadowTopsSide);
        if (mesh.FineShadowTops != null)
        {
            PutInt(mesh.FineShadowTops.Length);
            foreach (ushort v in mesh.FineShadowTops) PutInt(v);
        }
        else PutInt(-1);

        PutByte(mesh.HasTextureSlots ? (byte)1 : (byte)0);
        PutByte(mesh.AssumedCoveredSides);

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    static bool FloatBitsEqual(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (BitConverter.SingleToInt32Bits(a[i]) != BitConverter.SingleToInt32Bits(b[i]))
                return false;
        }
        return true;
    }

    static bool NullableUShortEqual(ushort[]? a, ushort[]? b)
    {
        if (a == null && b == null) return true;
        if (a == null || b == null) return false;
        return a.AsSpan().SequenceEqual(b);
    }

    static bool GroundCoverageEqual(LodMeshGroundCoverage a, LodMeshGroundCoverage b)
    {
        if (a.CellsPerEdge != b.CellsPerEdge) return false;
        for (int cz = 0; cz < a.CellsPerEdge; cz++)
        {
            for (int cx = 0; cx < a.CellsPerEdge; cx++)
            {
                if (a.Covered(cx, cz) != b.Covered(cx, cz)) return false;
            }
        }
        return true;
    }

    // ------------------------------------------------------------------ self-tests

    static void BorderMismatchDetected(Check c)
    {
        MeshJob job = BuildOverhangAndCaveJob();
        CaveOutcome baseline = CaptureCaveOutcome(
            job.Self, job.Neighbors, level: 0, reach: LodCaveCull.DefaultReach, preserveSurfaceSight: true);
        CaveOutcome identical = CaptureCaveOutcome(
            job.Self, job.Neighbors, level: 0, reach: LodCaveCull.DefaultReach, preserveSurfaceSight: true);
        c.True(CompareCaveOutcomes(baseline, identical, out string? ok) && ok == null,
            "identical cave outcomes compare equal");

        // Flip a single fill bit on the west one-cell border (cx = -1) and south border (cz = 64).
        FlipBorderBit(baseline, cx: -1, cz: 10, y: 12, out CaveOutcome westDiff);
        c.False(CompareCaveOutcomes(baseline, westDiff, out string? westMsg),
            "comparator catches a single fill-bit mismatch on the west border (cx=-1)");
        c.True(westMsg != null && westMsg.Contains("cx=-1", StringComparison.Ordinal),
            "mismatch names the exact border coordinate (cx=-1)");

        FlipBorderBit(baseline, cx: 20, cz: Grid, y: 12, out CaveOutcome southDiff);
        c.False(CompareCaveOutcomes(baseline, southDiff, out string? southMsg),
            "comparator catches a single fill-bit mismatch on the south border (cz=64)");
        c.True(southMsg != null && southMsg.Contains($"cz={Grid}", StringComparison.Ordinal),
            "mismatch names the exact border coordinate (cz=64)");
    }

    static void FlipBorderBit(CaveOutcome source, int cx, int cz, int y, out CaveOutcome mutated)
    {
        var copy = (ulong[])source.FillMask.Clone();
        int bit = ((cz + 1) * BorderSpan + (cx + 1)) * source.WorldHeight + y;
        copy[bit >> 6] ^= 1UL << (bit & 63);
        mutated = new CaveOutcome
        {
            WorldHeight = source.WorldHeight,
            FillMask = copy,
            Captured = source.Captured,
            ColumnStart = source.ColumnStart,
            Runs = source.Runs,
        };
    }

    static void MeshMismatchDetected(Check c)
    {
        MeshResult a = LodMesher.BuildMesh(BuildRichFeatureJob(LodGpuGeometryRetention.All), pooledOutput: false);
        MeshResult b = LodMesher.BuildMesh(BuildRichFeatureJob(LodGpuGeometryRetention.All), pooledOutput: false);
        c.True(CompareMeshResults(a, b, out string? none) && none == null,
            "identical mesh builds compare equal");

        // Mutate a single clustered packed quad word.
        if (b.ClusteredPackedOpaqueQuadCount > 0)
        {
            b.ClusteredPackedOpaqueQuads[0] ^= 1u;
            c.False(CompareMeshResults(a, b, out string? quadMsg) && quadMsg == null,
                "comparator catches a single clustered packed quad word flip");
            b.ClusteredPackedOpaqueQuads[0] ^= 1u;
        }

        // Mutate a cluster bound.
        if (b.PackedOpaqueClusters.Length > 0)
        {
            LodPackedCluster orig = b.PackedOpaqueClusters[0];
            b.PackedOpaqueClusters[0] = orig with { MaxY = orig.MaxY + 1f };
            c.False(CompareMeshResults(a, b, out _),
                "comparator catches a cluster bound difference");
            b.PackedOpaqueClusters[0] = orig;
        }

        // Mutate water index.
        if (b.WaterIndexCount > 0 && b.WaterIndices != null)
        {
            b.WaterIndices[0] ^= 1;
            c.False(CompareMeshResults(a, b, out _),
                "comparator catches a water index difference");
            b.WaterIndices[0] ^= 1;
        }

        // Mutate shadow top.
        if (b.ShadowTops != null && b.ShadowTops.Length > 0)
        {
            b.ShadowTops[0] ^= 1;
            c.False(CompareMeshResults(a, b, out _),
                "comparator catches a shadow top difference");
            b.ShadowTops[0] ^= 1;
        }
    }

    // ------------------------------------------------------------------ deterministic corpus

    static CorpusCase[] BuildCorpus() => new[]
    {
        new CorpusCase("ReachZero", 0, 0, true, false, LodGpuGeometryRetention.All, BuildReachZeroJob),
        new CorpusCase("OverhangAndDeepCave_SightOn", 0, LodCaveCull.DefaultReach, true, false,
            LodGpuGeometryRetention.All, BuildOverhangAndCaveJob),
        new CorpusCase("OverhangAndDeepCave_SightOff", 0, LodCaveCull.DefaultReach, false, false,
            LodGpuGeometryRetention.All, BuildOverhangAndCaveJob),
        new CorpusCase("ThroughTunnel63_64_65", 0, LodCaveCull.DefaultReach, true, false,
            LodGpuGeometryRetention.ClusteredPacked, BuildThroughTunnel63_64_65Job),
        new CorpusCase("ThroughTunnel63_64_65_SightOff", 0, LodCaveCull.DefaultReach, false, false,
            LodGpuGeometryRetention.ClusteredPacked, BuildThroughTunnel63_64_65Job),
        new CorpusCase("BentPassageAndBorderHole_MissingDiag", 0, LodCaveCull.DefaultReach, true, false,
            LodGpuGeometryRetention.ClusteredPacked, BuildBentPassageAndBorderHoleJob),
        new CorpusCase("FourNeighbors_UncapturedVsEmpty", 0, LodCaveCull.DefaultReach, true, true,
            LodGpuGeometryRetention.All, BuildFourNeighborsUncapturedVsEmptyJob),
        new CorpusCase("WaterSlabsGlacierSubBlocks_All", 0, LodCaveCull.DefaultReach, true, false,
            LodGpuGeometryRetention.All, () => BuildRichFeatureJob(LodGpuGeometryRetention.All)),
        new CorpusCase("WaterSlabsGlacierSubBlocks_Clustered", 0, LodCaveCull.DefaultReach, true, false,
            LodGpuGeometryRetention.ClusteredPacked, () => BuildRichFeatureJob(LodGpuGeometryRetention.ClusteredPacked)),
        new CorpusCase("CoarseLevel1", 1, LodCaveCull.DefaultReach, true, false,
            LodGpuGeometryRetention.ClusteredPacked, () => BuildCoarseLevelJob(1)),
        new CorpusCase("CoarseLevel2", 2, LodCaveCull.DefaultReach, true, false,
            LodGpuGeometryRetention.ClusteredPacked, () => BuildCoarseLevelJob(2)),
    };

    static void CorpusParityAndDigests(Check c)
    {
        foreach (CorpusCase item in BuildCorpus())
        {
            MeshJob jobUnpooled = item.BuildJob();
            jobUnpooled.CaveCullReach = item.Reach;
            jobUnpooled.OpaqueOutput = item.OpaqueOutput;

            CaveOutcome caveA = CaptureCaveOutcome(
                jobUnpooled.Self, jobUnpooled.Neighbors, item.Level, item.Reach, item.SurfaceSight, borrowRebuild: false);
            CaveOutcome caveB = CaptureCaveOutcome(
                jobUnpooled.Self, jobUnpooled.Neighbors, item.Level, item.Reach, item.SurfaceSight, borrowRebuild: true);
            c.True(CompareCaveOutcomes(caveA, caveB, out string? caveDiff),
                $"{item.Name}: borrowRebuild=false vs true cave outcome matches ({caveDiff ?? "ok"})");

            MeshResult unpooled = LodMesher.BuildMesh(jobUnpooled, pooledOutput: false);

            MeshJob jobPooled = item.BuildJob();
            jobPooled.CaveCullReach = item.Reach;
            jobPooled.OpaqueOutput = item.OpaqueOutput;
            MeshResult pooled = LodMesher.BuildMesh(jobPooled, pooledOutput: true);
            try
            {
                c.True(CompareMeshResults(unpooled, pooled, out string? meshDiff),
                    $"{item.Name}: pooled vs unpooled mesh matches ({meshDiff ?? "ok"})");

                string digest1 = ComputeDigest(caveA, unpooled);
                string digest2 = ComputeDigest(caveB, pooled);
                c.Eq(digest1, digest2, $"{item.Name}: canonical SHA-256 digest is identical across pooled/borrowed runs");

                c.True(GoldenDigests.TryGetValue(item.Name, out string? pinned),
                    $"{item.Name}: has a pinned 0.5.5-dev.9 baseline golden digest");
                if (pinned != null)
                {
                    c.Eq(pinned, digest1, $"{item.Name}: matches 0.5.5-dev.9 baseline golden digest");
                }
            }
            finally
            {
                pooled.ReturnPooledArrays();
            }
        }
    }

    /// <summary>
    /// The golden digests are the control side of Checkpoint B's comparison (the attribute is
    /// decided at compile time, so a candidate build is compared against the pinned control
    /// outputs). The corpus and the pinned table must hold exactly the same keys, so a case
    /// can be neither dropped nor left unpinned.
    /// </summary>
    static void CorpusKeySetMatchesGoldens(Check c)
    {
        var corpusKeys = new SortedSet<string>(BuildCorpus().Select(x => x.Name), StringComparer.Ordinal);
        var goldenKeys = new SortedSet<string>(GoldenDigests.Keys, StringComparer.Ordinal);
        c.Eq(BuildCorpus().Length, corpusKeys.Count, "corpus case names are unique");
        c.True(corpusKeys.SetEquals(goldenKeys),
            $"corpus key set equals golden digest key set (corpus: {string.Join(",", corpusKeys)}; golden: {string.Join(",", goldenKeys)})");
    }

    /// <summary>
    /// Direct parity for the packed-quad and cluster sites (LodPackedQuadFormat.Append/Encode,
    /// LodPackedClusterBuilder.Append/Bounds.Include): Append must store exactly Encode's words,
    /// pooled and unpooled Finish must agree, and cluster bounds must be the exact union of
    /// the split pieces, including a sub-block face's cell-ward extension.
    /// </summary>
    static void PackedEncodeAndClusterParity(Check c)
    {
        Span<uint> encoded = stackalloc uint[LodPackedQuadFormat.WordsPerQuad];
        var appended = new List<uint>();
        LodPackedQuadFormat.Encode(encoded, LodPackedFace.Top, 3, 9, 4.5f, 4.5f, 7, 12,
            0x00336699, 200, textureSlot: 5, profile: 1, snowable: true, snowObserved: true);
        LodPackedQuadFormat.Append(appended, LodPackedFace.Top, 3, 9, 4.5f, 4.5f, 7, 12,
            0x00336699, 200, textureSlot: 5, profile: 1, snowable: true, snowObserved: true);
        c.Eq(LodPackedQuadFormat.WordsPerQuad, appended.Count, "packed Append stores one quad's words");
        bool same = appended.Count == encoded.Length;
        for (int i = 0; same && i < encoded.Length; i++) same = appended[i] == encoded[i];
        c.True(same, "packed Append stores exactly the words Encode writes");

        const int cpc = LodPackedClusterBuilder.ColumnsPerCell;
        static void Fill(LodPackedClusterBuilder b)
        {
            // A top face spanning cells 0 and 1, then a West sub-block face inside cell 0.
            b.Append(LodPackedFace.Top, 0, cpc + 2, 5f, 5f, 0, 1, 1, 0x00112233, 255);
            b.Append(LodPackedFace.West, 3, 3, 2f, 3f, 0, 1, 1, 0x00445566, 255, profile: 1);
        }

        var plain = new LodPackedClusterBuilder();
        Fill(plain);
        plain.Finish(out uint[] plainWords, out LodPackedCluster[] plainClusters);

        var pooledBuilder = new LodPackedClusterBuilder();
        Fill(pooledBuilder);
        pooledBuilder.Finish(out uint[] pooledWords, out int pooledQuads, out LodPackedCluster[] pooledClusters, pooled: true);
        try
        {
            int wordCount = pooledQuads * LodPackedQuadFormat.WordsPerQuad;
            c.Eq(plainWords.Length, wordCount, "pooled cluster Finish reports the unpooled word count");
            bool wordsSame = plainWords.Length == wordCount;
            for (int i = 0; wordsSame && i < wordCount; i++) wordsSame = plainWords[i] == pooledWords[i];
            c.True(wordsSame, "pooled and unpooled cluster words are identical");
            c.True(plainClusters.AsSpan().SequenceEqual(pooledClusters),
                "pooled and unpooled cluster tables are identical");
        }
        finally
        {
            System.Buffers.ArrayPool<uint>.Shared.Return(pooledWords);
        }

        LodPackedCluster? cell0 = null, cell1 = null;
        foreach (LodPackedCluster cl in plainClusters)
        {
            if (cl.Cell == 0) cell0 = cl;
            else if (cl.Cell == 1) cell1 = cl;
        }
        c.Eq(2, plainClusters.Length, "split top face plus sub-block face fill exactly two cluster cells");
        c.True(cell0 is { QuadCount: 2, MinX: 0f, MinY: 2f, MinZ: 0f, MaxX: cpc, MaxY: 5f, MaxZ: 1f },
            $"cell 0 bounds are the exact union of its pieces ({cell0})");
        c.True(cell1 is { QuadCount: 1, MinX: cpc, MinY: 5f, MinZ: 0f, MaxX: cpc + 2, MaxY: 5f, MaxZ: 1f },
            $"cell 1 bounds hold only the split remainder ({cell1})");
    }

    /// <summary>
    /// Checkpoint B (PLAN_FASTER_CACHED_JOINS section 3.2) pins MethodImplOptions.AggressiveOptimization
    /// to an exact set of meshing and cave-cull methods. The attribute is read from compiled
    /// metadata, so local functions and any compiler-generated closure class are covered too.
    /// Anything outside the set (occupancy, daylight, KeepNearby) must stay unannotated: an
    /// earlier blanket variant made those phases slower.
    /// </summary>
    static void AggressiveOptimizationSitesPinned(Check c)
    {
        var expected = new SortedSet<string>(StringComparer.Ordinal)
        {
            "LodCaveCull.ScanLine", "LodCaveCull.Sweep", "LodCaveCull.SweepThroughWindow",
            "LodCaveCull.RebuildColumn",
            "LodMesher.EmitHorizontalGreedy", "LodMesher.EmitVerticalMerged",
            "LodMesher.CompareHorizontalFaces", "LodMesher.CompareVerticalFaces",
            "LodMesher.UnderWater", "LodMesher.WetTop", "LodMesher.HoldsHalf",
            "LodMesher.HoldsSeeThrough", "LodMesher.TopHalf", "LodMesher.IsSurfaceHalfRun",
            "LodMesher.CollectSide", "LodMesher.CollectSideWithCaveCoverage", "LodMesher.FillCovers",
            "LodMesher.CoversWall", "LodMesher.HoldsSubBlock",
            "LodMesher.AddQuad", "LodMesher.TextureSlotFor", "LodMesher.AddVert",
            "LodPackedClusterBuilder.Bounds.Include", "LodPackedClusterBuilder.Append",
            "LodPackedQuadFormat.Append", "LodPackedQuadFormat.Encode",
            "LodStore.DeserializeV5Core",
        };

        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic
            | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

        // Local functions compile to "<Outer>g__Name|a_b"; report them by their source name.
        static string SourceName(string name)
        {
            int g = name.IndexOf(">g__", StringComparison.Ordinal);
            if (g < 0) return name;
            int start = g + 4;
            int bar = name.IndexOf('|', start);
            return bar < 0 ? name[start..] : name[start..bar];
        }

        var found = new List<string>();
        var seen = new SortedSet<string>(StringComparer.Ordinal);
        void Scan(Type type, string label)
        {
            foreach (MethodInfo m in type.GetMethods(all))
            {
                string key = label + "." + SourceName(m.Name);
                seen.Add(key);
                if ((m.MethodImplementationFlags & MethodImplAttributes.AggressiveOptimization) != 0)
                    found.Add(key);
            }
            foreach (Type nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
            {
                // Compiler-generated closure classes keep their user type's label.
                bool generated = nested.Name.StartsWith('<');
                Scan(nested, generated ? label : label + "." + nested.Name);
            }
        }
        // Scan every type in the mod assembly so stray annotations outside the 4 target types are caught too.
        foreach (Type topLevel in typeof(LodMesher).Assembly.GetTypes())
        {
            if (topLevel.IsNested) continue;
            Scan(topLevel, topLevel.Name);
        }

        c.True(typeof(LodPackedClusterBuilder).GetNestedType("Bounds", BindingFlags.NonPublic) != null,
            "LodPackedClusterBuilder.Bounds is found by reflection");
        foreach (string site in expected)
            c.True(seen.Contains(site), $"AggressiveOptimization site {site} exists in compiled metadata");

        var foundSet = new SortedSet<string>(found, StringComparer.Ordinal);
        c.Eq(expected.Count, found.Count,
            $"exactly {expected.Count} compiled methods carry AggressiveOptimization (found: {string.Join(",", found)})");
        foreach (string site in expected)
            c.True(foundSet.Contains(site), $"{site} carries AggressiveOptimization");
        foreach (string extra in foundSet.Except(expected))
            c.True(false, $"{extra} carries AggressiveOptimization but is not a section 3.2 site");
        foreach (string untouched in new[]
            { "LodCaveCull.BuildOccupancy", "LodCaveCull.SpreadDaylight", "LodCaveCull.KeepNearby",
              "LodCaveCull.KeepSurfaceSightlines", "LodCaveCull.Rebuild" })
        {
            c.True(seen.Contains(untouched), $"{untouched} exists in compiled metadata");
            c.False(foundSet.Contains(untouched), $"{untouched} stays without AggressiveOptimization");
        }
    }

    static void TallToShortWorkspaceReuse(Check c)
    {
        // Run a tall (worldHeight > 220) section on this thread immediately before a short (worldHeight ~ 40)
        // section, and confirm the short result matches a fresh short run on the same thread.
        MeshJob tall = BuildTallJob(topY: 224);
        _ = CaptureCaveOutcome(tall.Self, tall.Neighbors, 0, LodCaveCull.DefaultReach, preserveSurfaceSight: true);

        MeshJob shortAfterTall = BuildShortJob(topY: 36);
        CaveOutcome afterTall = CaptureCaveOutcome(
            shortAfterTall.Self, shortAfterTall.Neighbors, 0, LodCaveCull.DefaultReach, preserveSurfaceSight: true);
        MeshResult meshAfterTall = LodMesher.BuildMesh(BuildShortJob(topY: 36), pooledOutput: false);

        MeshJob shortAgain = BuildShortJob(topY: 36);
        CaveOutcome secondShort = CaptureCaveOutcome(
            shortAgain.Self, shortAgain.Neighbors, 0, LodCaveCull.DefaultReach, preserveSurfaceSight: true);
        MeshResult meshSecondShort = LodMesher.BuildMesh(BuildShortJob(topY: 36), pooledOutput: false);

        c.True(CompareCaveOutcomes(afterTall, secondShort, out string? caveDiff),
            $"tall-to-short workspace reuse leaves no stale cave cells ({caveDiff ?? "ok"})");
        c.True(CompareMeshResults(meshAfterTall, meshSecondShort, out string? meshDiff),
            $"tall-to-short workspace reuse leaves no stale mesh output ({meshDiff ?? "ok"})");
    }

    static void MeshFieldDigestVerification(Check c)
    {
        c.False(MeshField.TryParseDigestLines(Array.Empty<string>(), out _, out _),
            "empty digest file is rejected");
        c.False(MeshField.TryParseDigestLines(new[] { "not-a-tab-line" }, out _, out _),
            "malformed digest line is rejected");
        c.False(MeshField.TryParseDigestLines(new[] { "1\tAAA", "1\tBBB" }, out _, out _),
            "duplicate key in digest file is rejected");
        c.True(MeshField.TryParseDigestLines(new[] { "1\tAAA", "2\tBBB" }, out var expected, out _),
            "valid digest lines parse cleanly");

        var empty = new Dictionary<long, string>();
        c.False(MeshField.VerifyDigestSet(expected, empty, out _),
            "zero-row actual set cannot silently pass digest verification");

        var missingKey = new Dictionary<long, string> { [1] = "AAA" };
        c.False(MeshField.VerifyDigestSet(expected, missingKey, out _),
            "missing key fails digest verification");

        var extraKey = new Dictionary<long, string> { [1] = "AAA", [2] = "BBB", [3] = "CCC" };
        c.False(MeshField.VerifyDigestSet(expected, extraKey, out _),
            "unexpected extra key fails digest verification");

        var wrongHash = new Dictionary<long, string> { [1] = "AAA", [2] = "XXX" };
        c.False(MeshField.VerifyDigestSet(expected, wrongHash, out _),
            "digest mismatch fails verification");

        var exact = new Dictionary<long, string> { [1] = "AAA", [2] = "BBB" };
        c.True(MeshField.VerifyDigestSet(expected, exact, out string? err) && err == null,
            "exact non-empty matching key set passes digest verification");

        // CLI-level check: an empty cache (or filter matching zero rows) must fail --check-digests,
        // and --write-digests must refuse to overwrite an existing file.
        string dir = Path.Combine(Path.GetTempPath(), "vh-meshfield-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string dbPath = Path.Combine(dir, "empty.db");
            string digestPath = Path.Combine(dir, "digests.txt");
            using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "CREATE TABLE Section (Detail INTEGER, SX INTEGER, SZ INTEGER, Data BLOB)";
                cmd.ExecuteNonQuery();
            }
            File.WriteAllText(digestPath, "1\tAAA\n");
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

            int checkEmpty = MeshField.Run(new[] { "meshfield", "--cache", dbPath, "--check-digests", digestPath });
            c.True(checkEmpty != 0, "CLI --check-digests fails non-zero when cache has zero matching rows");

            int writeExisting = MeshField.Run(new[] { "meshfield", "--cache", dbPath, "--write-digests", digestPath });
            c.True(writeExisting != 0, "CLI --write-digests refuses to overwrite an existing file");

            int writeOverCache = MeshField.Run(new[] { "meshfield", "--cache", dbPath, "--write-digests", dbPath });
            c.True(writeOverCache != 0, "CLI --write-digests refuses to overwrite the input cache");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    static void MeshFieldStartupProbe(Check c)
    {
        string dir = Directory.CreateTempSubdirectory("vh-meshfield-startup-check-").FullName;
        try
        {
            string dbPath = Path.Combine(dir, "startup.db");
            var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false };
            using (var conn = new SqliteConnection(connectionString.ConnectionString))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE Section (Detail INTEGER, SX INTEGER, SZ INTEGER, Data BLOB, PRIMARY KEY (Detail, SX, SZ))";
                cmd.ExecuteNonQuery();
                cmd.CommandText = "INSERT INTO Section VALUES (@d, @x, @z, @blob)";
                var detail = cmd.Parameters.Add("@d", SqliteType.Integer);
                var sx = cmd.Parameters.Add("@x", SqliteType.Integer);
                var sz = cmd.Parameters.Add("@z", SqliteType.Integer);
                var blob = cmd.Parameters.Add("@blob", SqliteType.Blob);
                // Four near L0s include a diagonal and tied distances. L0 (5,0) is
                // inside the radius but too fine, and L1 (5,0) is outside the radius.
                (int Level, int X, int Z)[] rows = [(1, 5, 0), (0, 1, 1), (0, 5, 0),
                    (0, 1, 0), (2, 0, 0), (0, 0, 1), (1, 4, 0), (0, 0, 0)];
                foreach (var (level, x, z) in rows)
                {
                    detail.Value = level;
                    sx.Value = x;
                    sz.Value = z;
                    blob.Value = LodStore.SerializeV4(Fixtures.Snapshot(MakeSolidSection(8 + x + z), level, x, z));
                    cmd.ExecuteNonQuery();
                }
            }

            File.SetLastWriteTimeUtc(dbPath, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            DateTime sourceTimestamp = File.GetLastWriteTimeUtc(dbPath);
            byte[] sourceBytes = File.ReadAllBytes(dbPath);
            string[] probeArgs = ["meshfield", "--cache", dbPath, "--pose", "0.5,0.5",
                "--range", "600", "--thresholds", "256,768,2048,4096,8192,16384", "--workers", "2", "--copy-cache"];
            string quiet = RunMeshFieldProcess(c, probeArgs);
            CheckSource();
            string simulated = RunMeshFieldProcess(c, [.. probeArgs, "--startup-sim"]);
            CheckSource();

            long[] expectedKeys = [LodWorld.SectionKey(0, 0, 0), LodWorld.SectionKey(0, 0, 1),
                LodWorld.SectionKey(0, 1, 0), LodWorld.SectionKey(0, 1, 1),
                LodWorld.SectionKey(1, 4, 0), LodWorld.SectionKey(2, 0, 0)];
            string expected = string.Join(',', expectedKeys.Order().Select(key => key.ToString(CultureInfo.InvariantCulture)));
            const string keyPrefix = "meshfield startup keys: ";
            c.Eq(expected, OutputValue(quiet, keyPrefix), "quiet startup selects the expected keys in ascending order");
            c.Eq(expected, OutputValue(simulated, keyPrefix), "simulated startup selects the same sorted keys");
            c.True(quiet.Contains("workers=2, sections=6, startupSim=False", StringComparison.Ordinal),
                "quiet startup uses two workers and reports the selected count");
            c.True(simulated.Contains("workers=2, sections=6, startupSim=True", StringComparison.Ordinal),
                "--startup-sim is enabled on the second run");

            const string digestPrefix = "meshfield startup SHA-256: ";
            string digest = OutputValue(quiet, digestPrefix);
            c.True(digest.Length == 64 && digest.All(Uri.IsHexDigit), "quiet startup reports a SHA-256 digest");
            c.Eq(digest, OutputValue(simulated, digestPrefix), "combined cave and mesh digest agrees across fresh processes");

            CheckExcludedNeighbor(replacementHeight: 1, "shortening");
            CheckExcludedNeighbor(replacementHeight: null, "removing");

            foreach (var (option, value) in new[] { ("--warmup", "16"), ("--level", "1"), ("--limit", "256") })
                RunMeshFieldProcess(c, [.. probeArgs, option, value], rejectedOption: option);

            string digestPath = Path.Combine(dir, "legacy-digests.txt");
            string[] legacyArgs = ["meshfield", "--cache", dbPath, "--level", "0", "--limit", "2", "--warmup", "0", "--workers", "2"];
            c.Eq(0, MeshField.Run([.. legacyArgs, "--diff", "--write-digests", digestPath]),
                "legacy differential and digest writing modes accept the ordered row limit");
            if (File.Exists(digestPath))
            {
                string[] orderedKeys = File.ReadAllLines(digestPath).Select(line => line.Split('\t')[0]).ToArray();
                c.SeqEq(expectedKeys.Take(2).Select(key => key.ToString(CultureInfo.InvariantCulture)).ToArray(), orderedKeys,
                    "legacy digest rows are limited in level, SX, SZ order");
                c.Eq(0, MeshField.Run([.. legacyArgs, "--check-digests", digestPath]),
                    "legacy digest verification accepts the digest file it wrote");
            }

            void CheckExcludedNeighbor(int? replacementHeight, string change)
            {
                using (var conn = new SqliteConnection(connectionString.ConnectionString))
                {
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    const string excludedRow = " WHERE Detail=1 AND SX=5 AND SZ=0";
                    if (replacementHeight is int height)
                    {
                        cmd.CommandText = "UPDATE Section SET Data=@blob" + excludedRow;
                        cmd.Parameters.AddWithValue("@blob", LodStore.SerializeV4(Fixtures.Snapshot(MakeSolidSection(height), 1, 5, 0)));
                    }
                    else
                    {
                        cmd.CommandText = "DELETE FROM Section" + excludedRow;
                    }
                    c.Eq(1, cmd.ExecuteNonQuery(), $"fixture changes one row when {change} L1 (5,0)");
                }

                string output = RunMeshFieldProcess(c, probeArgs);
                c.Eq(expected, OutputValue(output, keyPrefix), $"startup selects the same keys after {change} excluded L1 (5,0)");
                // L1 (4,0) is the only selected row bordering the changed L1 row.
                c.Eq(digest, OutputValue(output, digestPrefix),
                    $"selected L1 (4,0) contributes the same cave and mesh digest after {change} excluded L1 (5,0)");
            }

            void CheckSource()
            {
                c.SeqEq(sourceBytes, File.ReadAllBytes(dbPath), "startup preserves the source DB bytes");
                c.Eq(sourceTimestamp, File.GetLastWriteTimeUtc(dbPath), "startup preserves the source DB write time");
                c.SeqEq(new[] { dbPath }, Directory.GetFileSystemEntries(dir), "startup leaves no SQLite sidecars beside the source DB");
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    static string RunMeshFieldProcess(Check c, string[] args, string? rejectedOption = null)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(start.FileName), "dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
        foreach (string arg in args) start.ArgumentList.Add(arg);

        using Process child = Process.Start(start)!;
        Task<string> stdout = child.StandardOutput.ReadToEndAsync();
        Task<string> stderr = child.StandardError.ReadToEndAsync();
        if (!child.WaitForExit(30000))
        {
            child.Kill();
            child.WaitForExit();
            c.True(false, "MeshField startup probe exceeded 30 seconds");
            return "";
        }
        string error = stderr.GetAwaiter().GetResult().Trim();
        if (rejectedOption == null)
        {
            c.Eq(0, child.ExitCode, $"MeshField startup probe exits successfully ({error})");
        }
        else
        {
            c.Eq(2, child.ExitCode, $"MeshField rejects --pose with {rejectedOption} ({error})");
            c.True(error.Contains("--pose cannot be combined", StringComparison.Ordinal) &&
                error.Contains(rejectedOption, StringComparison.Ordinal), $"MeshField explains why {rejectedOption} was rejected");
        }
        return stdout.GetAwaiter().GetResult();
    }

    static string OutputValue(string output, string prefix)
    {
        using var reader = new StringReader(output);
        while (reader.ReadLine() is { } line)
            if (line.StartsWith(prefix, StringComparison.Ordinal)) return line[prefix.Length..];
        return "";
    }

    /// <summary>Prints the golden SHA-256 digest table for the current corpus (invoked via CLI if needed).</summary>
    internal static void PrintCorpusDigests()
    {
        foreach (CorpusCase item in BuildCorpus())
        {
            MeshJob job = item.BuildJob();
            job.CaveCullReach = item.Reach;
            job.OpaqueOutput = item.OpaqueOutput;
            CaveOutcome cave = CaptureCaveOutcome(job.Self, job.Neighbors, item.Level, item.Reach, item.SurfaceSight);
            MeshResult mesh = LodMesher.BuildMesh(job, pooledOutput: false);
            Console.WriteLine($"        [\"{item.Name}\"] = \"{ComputeDigest(cave, mesh)}\",");
        }
    }

    // ------------------------------------------------------------------ corpus builders

    static LodSection MakeSolidSection(int yTop, int color = 0x007A6A58)
    {
        var s = new LodSection();
        int rock = s.FindOrAddPaletteEntry(blockId: 1, color: color, flags: 0);
        ulong[] run = { LodSection.PackRun(rock, yTop, 0) };
        for (int col = 0; col < Fixtures.Total; col++) s.SetColumn(col, run);
        return s;
    }

    static SectionSnapshot?[] SolidEightNeighbors(int yTop)
    {
        var list = new SectionSnapshot?[8];
        for (int i = 0; i < 8; i++) list[i] = Fixtures.Snap(MakeSolidSection(yTop));
        return list;
    }

    static MeshJob BuildReachZeroJob()
    {
        LodSection s = MakeSolidSection(48);
        int rock = 0;
        // Deep sealed cavity that reach=0 must NOT fill.
        for (int z = 20; z < 44; z++)
        {
            for (int x = 20; x < 44; x++)
            {
                s.SetColumn(LodSection.ColumnIndex(x, z), new[]
                {
                    LodSection.PackRun(rock, 48, 30),
                    LodSection.PackRun(rock, 12, 0),
                });
            }
        }
        return Fixtures.Job(s, key: LodWorld.SectionKey(0, 0, 0), neighbors: SolidEightNeighbors(48));
    }

    static MeshJob BuildOverhangAndCaveJob()
    {
        LodSection s = MakeSolidSection(64);
        int rock = 0;
        // Surface overhang on west half + sealed deep cavern on east half.
        for (int z = 8; z < 56; z++)
        {
            for (int x = 4; x < 24; x++)
            {
                // Open cliff face at x=4 with overhang roof from y=48..64 above y=24..48 air.
                s.SetColumn(LodSection.ColumnIndex(x, z), x < 10
                    ? new[] { LodSection.PackRun(rock, 24, 0) }
                    : new[] { LodSection.PackRun(rock, 64, 48), LodSection.PackRun(rock, 24, 0) });
            }
            for (int x = 36; x < 54; x++)
            {
                // Buried dark cave well inside solid rock.
                s.SetColumn(LodSection.ColumnIndex(x, z), new[]
                {
                    LodSection.PackRun(rock, 64, 24),
                    LodSection.PackRun(rock, 10, 0),
                });
            }
        }
        var job = Fixtures.Job(s, key: LodWorld.SectionKey(0, 1, 2), neighbors: SolidEightNeighbors(64));
        job.CaveCullReach = LodCaveCull.DefaultReach;
        return job;
    }

    static MeshJob BuildThroughTunnel63_64_65Job()
    {
        const int height = 140;
        LodSection self = MakeSolidSection(height);
        LodSection west = MakeSolidSection(height);
        LodSection east = MakeSolidSection(height);
        const int rock = 0;

        // Straight level tunnel spanning all 3 sections at y=62..67 (crossing 63/64/65 bit boundary)
        // plus a sloped rising tunnel crossing y=50..85 across the center section.
        void CarveHorizontal(LodSection sec)
        {
            for (int z = 28; z <= 32; z++)
            {
                for (int x = 0; x < Grid; x++)
                {
                    sec.SetColumn(LodSection.ColumnIndex(x, z), new[]
                    {
                        LodSection.PackRun(rock, height, 67),
                        LodSection.PackRun(rock, 62, 0),
                    });
                }
            }
        }
        CarveHorizontal(west);
        CarveHorizontal(self);
        CarveHorizontal(east);

        for (int x = 0; x < Grid; x++)
        {
            int floorY = 44 + (x / 2); // rises across y=63, 64, 65
            int ceilY = floorY + 5;
            for (int z = 10; z <= 13; z++)
            {
                self.SetColumn(LodSection.ColumnIndex(x, z), new[]
                {
                    LodSection.PackRun(rock, height, ceilY),
                    LodSection.PackRun(rock, floorY, 0),
                });
            }
        }

        SectionSnapshot?[] nb = SolidEightNeighbors(height);
        nb[0] = Fixtures.Snap(west);
        nb[1] = Fixtures.Snap(east);
        var job = Fixtures.Job(self, key: LodWorld.SectionKey(0, 3, 3), neighbors: nb);
        job.CaveCullReach = LodCaveCull.DefaultReach;
        return job;
    }

    static MeshJob BuildBentPassageAndBorderHoleJob()
    {
        LodSection self = MakeSolidSection(72);
        const int rock = 0;
        // Bent L-shaped passage starting at surface hole beside cx=0 border, turning deep inside.
        for (int x = 0; x < 34; x++)
        {
            for (int z = 2; z <= 5; z++)
            {
                self.SetColumn(LodSection.ColumnIndex(x, z), x < 2
                    ? new[] { LodSection.PackRun(rock, 24, 0) }
                    : new[] { LodSection.PackRun(rock, 72, 34), LodSection.PackRun(rock, 24, 0) });
            }
        }
        for (int z = 5; z < 56; z++)
        {
            for (int x = 30; x <= 33; x++)
            {
                self.SetColumn(LodSection.ColumnIndex(x, z), new[]
                {
                    LodSection.PackRun(rock, 72, 34),
                    LodSection.PackRun(rock, 24, 0),
                });
            }
        }
        // Hole right beside cx=63 edge.
        for (int z = 40; z <= 45; z++)
        {
            self.SetColumn(LodSection.ColumnIndex(63, z), new[]
            {
                LodSection.PackRun(rock, 72, 48),
                LodSection.PackRun(rock, 18, 0),
            });
        }

        SectionSnapshot?[] nb = SolidEightNeighbors(72);
        nb[4] = null; // missing NW diagonal
        nb[7] = null; // missing SE diagonal
        var job = Fixtures.Job(self, key: LodWorld.SectionKey(0, -2, 5), neighbors: nb);
        job.CaveCullReach = LodCaveCull.DefaultReach;
        return job;
    }

    static MeshJob BuildFourNeighborsUncapturedVsEmptyJob()
    {
        var self = new LodSection();
        int rock = self.FindOrAddPaletteEntry(blockId: 1, color: 0x00656055, flags: 0);
        for (int z = 0; z < Grid; z++)
        {
            for (int x = 0; x < Grid; x++)
            {
                int col = LodSection.ColumnIndex(x, z);
                if (x < 8 && z < 8)
                {
                    // Captured empty column (open sky all the way to y=0).
                    self.SetColumn(col, Array.Empty<ulong>());
                }
                else if (x >= 8 && x < 16 && z < 8)
                {
                    // Uncaptured column (Captured[col] stays false).
                    continue;
                }
                else
                {
                    self.SetColumn(col, new[]
                    {
                        LodSection.PackRun(rock, 40, 26),
                        LodSection.PackRun(rock, 10, 0),
                    });
                }
            }
        }

        // Only 4 cardinal neighbors (tests neighbors.Length == 4 path in Locate).
        var nb = new SectionSnapshot?[4];
        nb[0] = Fixtures.Snap(MakeSolidSection(40));
        nb[1] = null;
        nb[2] = Fixtures.Snap(MakeSolidSection(40));
        nb[3] = Fixtures.Snap(MakeSolidSection(40));
        var job = Fixtures.Job(self, key: LodWorld.SectionKey(0, 4, -1), neighbors: nb, assumedCoveredSides: 0b0010);
        job.CaveCullReach = LodCaveCull.DefaultReach;
        return job;
    }

    static MeshJob BuildRichFeatureJob(LodGpuGeometryRetention retention)
    {
        var s = new LodSection();
        int stone = s.FindOrAddPaletteEntry(blockId: 1, color: 0x00777777, flags: 0, tintSlot: 0, textureSlot: 11);
        int grass = s.FindOrAddPaletteEntry(blockId: 2, color: 0x005A8A3C, flags: 0, tintSlot: 1, textureSlot: 12);
        int water = s.FindOrAddPaletteEntry(blockId: 3, color: 0x002A5899, flags: LodPaletteEntry.FlagWater);
        int slab = s.FindOrAddPaletteEntry(blockId: 4, color: 0x008A7B64, flags: LodPaletteEntry.FlagHalf, textureSlot: 14);
        int glacier = s.FindOrAddPaletteEntry(blockId: 5, color: 0x00A6D8F0, flags: 0, textureSlot: 15);
        int sub = s.FindOrAddPaletteEntry(blockId: 6, color: 0x006C4A2E, flags: 0, textureSlot: 16);

        for (int z = 0; z < Grid; z++)
        {
            for (int x = 0; x < Grid; x++)
            {
                int col = LodSection.ColumnIndex(x, z);
                if (x < 20)
                {
                    // Lake + submerged stone bed
                    s.SetColumn(col, new[]
                    {
                        LodSection.PackRun(water, 34, 24),
                        LodSection.PackRun(stone, 24, 0),
                    });
                }
                else if (x < 32)
                {
                    // Surface half-block slab terrace with buried cavity below
                    s.SetColumn(col, new[]
                    {
                        LodSection.PackRun(slab, 36, 35),
                        LodSection.PackRun(stone, 35, 20),
                        LodSection.PackRun(stone, 10, 0),
                    });
                }
                else if (x < 44)
                {
                    // Glacier chunk seam band around x=32
                    s.SetColumn(col, new[]
                    {
                        LodSection.PackRun(glacier, 42, 34),
                        LodSection.PackRun(stone, 34, 0),
                    });
                }
                else if (x == 48 && (z & 3) == 0)
                {
                    // Sub-block fence/post row
                    s.SetColumn(col, new[]
                    {
                        LodSection.PackRun(sub, 38, 37),
                        LodSection.PackRun(grass, 37, 36),
                        LodSection.PackRun(stone, 36, 0),
                    });
                }
                else
                {
                    s.SetColumn(col, new[]
                    {
                        LodSection.PackRun(grass, 38, 37),
                        LodSection.PackRun(stone, 37, 0),
                    });
                }
            }
        }

        SectionSnapshot selfSnap = Fixtures.Snap(s);
        selfSnap.PaletteSeeThroughInVanilla = new[] { false, false, false, false, true, false };
        selfSnap.PaletteSubBlock = new ushort[]
        {
            0, 0, 0, 0, 0, LodSubBlockProfiles.Pack(LodSubBlockProfiles.FruitPole),
        };

        SectionSnapshot?[] nb = SolidEightNeighbors(36);
        nb[1] = null; // East assumed covered
        return new MeshJob
        {
            Key = LodWorld.SectionKey(0, 7, 8),
            Self = selfSnap,
            Neighbors = nb,
            AssumedCoveredSides = 0b0010,
            CaveCullReach = LodCaveCull.DefaultReach,
            HalfBlockLevels = 1,
            SurfaceHalfBlocksOnly = true,
            EmitTextureSlots = true,
            OpaqueOutput = retention,
        };
    }

    static MeshJob BuildCoarseLevelJob(int level)
    {
        LodSection self = MakeSolidSection(96);
        const int rock = 0;
        for (int z = 16; z < 48; z++)
        {
            for (int x = 16; x < 48; x++)
            {
                self.SetColumn(LodSection.ColumnIndex(x, z), new[]
                {
                    LodSection.PackRun(rock, 96, 40),
                    LodSection.PackRun(rock, 18, 0),
                });
            }
        }
        var job = Fixtures.Job(self, key: LodWorld.SectionKey(level, 2, 3), neighbors: SolidEightNeighbors(96));
        job.CaveCullReach = LodCaveCull.DefaultReach;
        job.OpaqueOutput = LodGpuGeometryRetention.ClusteredPacked;
        return job;
    }

    static MeshJob BuildTallJob(int topY)
    {
        LodSection s = MakeSolidSection(topY);
        const int rock = 0;
        for (int z = 10; z < 54; z++)
        {
            for (int x = 10; x < 54; x++)
            {
                s.SetColumn(LodSection.ColumnIndex(x, z), new[]
                {
                    LodSection.PackRun(rock, topY, topY - 40),
                    LodSection.PackRun(rock, 20, 0),
                });
            }
        }
        var job = Fixtures.Job(s, key: LodWorld.SectionKey(0, 0, 0), neighbors: SolidEightNeighbors(topY));
        job.CaveCullReach = LodCaveCull.DefaultReach;
        return job;
    }

    static MeshJob BuildShortJob(int topY)
    {
        LodSection s = MakeSolidSection(topY);
        const int rock = 0;
        for (int z = 16; z < 48; z++)
        {
            for (int x = 16; x < 48; x++)
            {
                s.SetColumn(LodSection.ColumnIndex(x, z), new[]
                {
                    LodSection.PackRun(rock, topY, 22),
                    LodSection.PackRun(rock, 8, 0),
                });
            }
        }
        var job = Fixtures.Job(s, key: LodWorld.SectionKey(0, 1, 1), neighbors: SolidEightNeighbors(topY));
        job.CaveCullReach = LodCaveCull.DefaultReach;
        return job;
    }

    /// <summary>
    /// Verifies exact raw-byte 3x3xH cell equality between the bulk-sky daylight path and the
    /// original wall+top seeding path across every corpus case, plus explicit edge cases:
    /// 63/64/65 solid-bitset boundaries, exterior-wall subterranean caves, taller-neighbour
    /// overhangs, coarse step > 1, reach <= step, sight-off after a dirty sight-on workspace,
    /// and zero-height / inverted first runs falling back safely.
    /// </summary>
    static void RawDaylightParityAndEdgeCases(Check c)
    {
        static void AssertRawDaylightParity(Check c, string label, SectionSnapshot self,
            SectionSnapshot?[] neighbors, int level, int reach, bool sight)
        {
            byte[] fast;
            byte[] legacy;
            CaveOutcome fastOut;
            CaveOutcome legacyOut;
            try
            {
                LodCaveCull.ForceLegacyDaylightForChecks = false;
                LodCaveCull.Prepared pFast = LodCaveCull.Prepare(self, neighbors, level, reach, sight, borrowRebuild: false);
                fast = pFast.CellsSpan.ToArray();
                fastOut = CaptureCaveOutcome(self, neighbors, level, reach, sight, borrowRebuild: false);

                LodCaveCull.ForceLegacyDaylightForChecks = true;
                LodCaveCull.Prepared pLegacy = LodCaveCull.Prepare(self, neighbors, level, reach, sight, borrowRebuild: false);
                legacy = pLegacy.CellsSpan.ToArray();
                legacyOut = CaptureCaveOutcome(self, neighbors, level, reach, sight, borrowRebuild: false);
            }
            finally
            {
                LodCaveCull.ForceLegacyDaylightForChecks = false;
            }

            c.True(fast.AsSpan().SequenceEqual(legacy),
                $"{label}: raw 3x3xH cave cells match legacy daylight byte-for-byte");
            c.True(CompareCaveOutcomes(legacyOut, fastOut, out string? diff),
                $"{label}: rebuilt runs and border fill mask match legacy ({diff ?? "ok"})");
        }

        // 1. Every deterministic corpus case (L0, L1, L2, sight on/off, missing diagonals, 4-neighbor)
        foreach (CorpusCase item in BuildCorpus())
        {
            MeshJob job = item.BuildJob();
            AssertRawDaylightParity(c, item.Name, job.Self, job.Neighbors, item.Level, item.Reach, item.SurfaceSight);
        }

        // 2. Dirty-workspace sight-off immediately after a tall sight-on run (must not read stale SurfaceTop)
        MeshJob tallSight = BuildTallJob(210);
        _ = LodCaveCull.Prepare(tallSight.Self, tallSight.Neighbors, 0, LodCaveCull.DefaultReach,
            preserveSurfaceSight: true, borrowRebuild: true);
        MeshJob shortNoSight = BuildShortJob(70);
        AssertRawDaylightParity(c, "DirtyWorkspace_SightOff", shortNoSight.Self, shortNoSight.Neighbors,
            0, LodCaveCull.DefaultReach, sight: false);

        // 3. Solid-bitset boundaries (0..64, 63..65, 64..128, 0..130, empty column) + exterior wall cave + overhang
        LodSection boundary = MakeSolidSection(130);
        const int rock = 0;
        // Single-word aligned [0, 64), cross-word [63, 65), second-word [64, 128), empty column, exterior-wall cave
        boundary.SetColumn(LodSection.ColumnIndex(0, 0), new[] { LodSection.PackRun(rock, 64, 0) });
        boundary.SetColumn(LodSection.ColumnIndex(1, 0), new[] { LodSection.PackRun(rock, 65, 63) });
        boundary.SetColumn(LodSection.ColumnIndex(2, 0), new[] { LodSection.PackRun(rock, 128, 64) });
        boundary.SetColumn(LodSection.ColumnIndex(3, 0), Array.Empty<ulong>());
        boundary.SetColumn(LodSection.ColumnIndex(4, 0), new[]
        {
            LodSection.PackRun(rock, 130, 80),
            LodSection.PackRun(rock, 20, 0),
        });
        // Subterranean cavity on west neighbor's outer wall (wx == 0) + overhang cliff step
        LodSection westNb = MakeSolidSection(130);
        for (int z = 8; z < 24; z++)
        {
            westNb.SetColumn(LodSection.ColumnIndex(0, z), new[]
            {
                LodSection.PackRun(rock, 130, 70),
                LodSection.PackRun(rock, 30, 0),
            });
            westNb.SetColumn(LodSection.ColumnIndex(1, z), new[]
            {
                LodSection.PackRun(rock, 130, 70),
                LodSection.PackRun(rock, 30, 0),
            });
            westNb.SetColumn(LodSection.ColumnIndex(63, z), new[] { LodSection.PackRun(rock, 40, 0) });
        }
        SectionSnapshot?[] boundaryNb = SolidEightNeighbors(130);
        boundaryNb[0] = Fixtures.Snap(westNb);
        AssertRawDaylightParity(c, "BitsetBoundariesAndWallCave", Fixtures.Snap(boundary), boundaryNb,
            0, LodCaveCull.DefaultReach, sight: true);
        // Coarse level with reach <= step clamped by MinimumColumnReach*step and small explicit reach
        AssertRawDaylightParity(c, "CoarseStepL6Reach1", Fixtures.Snap(boundary), boundaryNb,
            6, reach: 1, sight: true);

        // 4. Zero-height first run and out-of-order runs must not throw or overwrite solid; fallback matches legacy
        LodSection malformed = MakeSolidSection(80);
        malformed.SetColumn(LodSection.ColumnIndex(10, 10), new[]
        {
            LodSection.PackRun(rock, 75, 75), // zero-height first run above actual solid
            LodSection.PackRun(rock, 50, 0),
        });
        malformed.SetColumn(LodSection.ColumnIndex(12, 10), new[]
        {
            LodSection.PackRun(rock, 30, 0),
            LodSection.PackRun(rock, 70, 50), // out-of-order higher run after lower run
        });
        AssertRawDaylightParity(c, "MalformedRunsFallback", Fixtures.Snap(malformed), SolidEightNeighbors(80),
            0, LodCaveCull.DefaultReach, sight: true);
    }

    /// <summary>
    /// Verifies through-window rays for dy = -1, 0, +1 across 64-bit word boundaries (63/64),
    /// for count > worldHeight (sloped rays impossible, horizontal tunnel kept), count == worldHeight
    /// (single sloped candidate), and count < worldHeight (multi-word sloped rays + outside-target blocker).
    /// </summary>
    static void SlopedThroughWindowRays(Check c)
    {
        const int rock = 0;

        // Case A: count = 192 > worldHeight = 98 -> horizontal through-tunnel at y=63..65 survives,
        // while an outside-target blocker at wx=10 blocks an otherwise identical tunnel.
        LodSection MakeHorizontalTunnel(int topY, bool blockWestMargin)
        {
            LodSection s = MakeSolidSection(topY);
            for (int x = 0; x < Grid; x++)
            {
                if (blockWestMargin && x == 10) continue;
                s.SetColumn(LodSection.ColumnIndex(x, 20), new[]
                {
                    LodSection.PackRun(rock, topY, 66),
                    LodSection.PackRun(rock, 62, 0),
                });
            }
            return s;
        }

        SectionSnapshot tunnelCenter = Fixtures.Snap(MakeHorizontalTunnel(96, blockWestMargin: false));
        SectionSnapshot tunnelOpenNb = Fixtures.Snap(MakeHorizontalTunnel(96, blockWestMargin: false));
        SectionSnapshot tunnelBlockedNb = Fixtures.Snap(MakeHorizontalTunnel(96, blockWestMargin: true));
        SectionSnapshot?[] openNb = SolidEightNeighbors(96);
        openNb[0] = tunnelOpenNb;
        openNb[1] = tunnelOpenNb;
        LodCaveCull.Prepared openPrep = LodCaveCull.Prepare(tunnelCenter, openNb, 0, LodCaveCull.DefaultReach,
            preserveSurfaceSight: true, borrowRebuild: false);
        c.False(openPrep.Fills(32, 20, 63), "horizontal through-tunnel at y=63 survives when count > worldHeight");
        c.False(openPrep.Fills(32, 20, 64), "horizontal through-tunnel at y=64 (word boundary) survives");

        SectionSnapshot?[] blockedNb = SolidEightNeighbors(96);
        blockedNb[0] = tunnelBlockedNb;
        blockedNb[1] = tunnelOpenNb;
        LodCaveCull.Prepared blockedPrep = LodCaveCull.Prepare(tunnelCenter, blockedNb, 0, LodCaveCull.DefaultReach,
            preserveSurfaceSight: true, borrowRebuild: false);
        c.True(blockedPrep.Fills(32, 20, 63), "outside-target blocker in west margin plugs horizontal through-tunnel");

        // Case B: worldHeight = 266 > span = 192 -> maxStart = 74, exercising BOTH 64-height
        // groups (group 0: baseY=0, group 1: baseY=64) for rising (dy=+1) and falling (dy=-1)
        // straight tunnels that stay strictly below tallTop so sky sweeps cannot reach them.
        const int tallTop = 264; // worldHeight = 266, maxStart = 74
        LodSection BuildSlopedSection(int xOffset, bool blockAtWx5)
        {
            LodSection s = MakeSolidSection(tallTop);
            for (int x = 0; x < Grid; x++)
            {
                int wx = xOffset + x;
                if (blockAtWx5 && wx == 5) continue;
                // Group 0 rising tunnel along z=20: y(wx) = 2 + wx (lowest height 2)
                int yRise0 = 2 + wx;
                s.SetColumn(LodSection.ColumnIndex(x, 20), new[]
                {
                    LodSection.PackRun(rock, tallTop, yRise0 + 1),
                    LodSection.PackRun(rock, yRise0, 0),
                });
                // Group 1 rising tunnel along z=28: y(wx) = 65 + wx (lowest height 65 >= 64, max 256 < 264)
                int yRise1 = 65 + wx;
                s.SetColumn(LodSection.ColumnIndex(x, 28), new[]
                {
                    LodSection.PackRun(rock, tallTop, yRise1 + 1),
                    LodSection.PackRun(rock, yRise1, 0),
                });
                // Group 0 falling tunnel along z=40: y(wx) = 254 - wx (lowest height 63)
                int yFall0 = 254 - wx;
                s.SetColumn(LodSection.ColumnIndex(x, 40), new[]
                {
                    LodSection.PackRun(rock, tallTop, yFall0 + 1),
                    LodSection.PackRun(rock, yFall0, 0),
                });
                // Group 1 falling tunnel along z=48: y(wx) = 256 - wx (lowest height 65 >= 64, max 256 < 264)
                int yFall1 = 256 - wx;
                s.SetColumn(LodSection.ColumnIndex(x, 48), new[]
                {
                    LodSection.PackRun(rock, tallTop, yFall1 + 1),
                    LodSection.PackRun(rock, yFall1, 0),
                });
            }
            return s;
        }

        SectionSnapshot?[] slopedNb = SolidEightNeighbors(tallTop);
        slopedNb[0] = Fixtures.Snap(BuildSlopedSection(0, blockAtWx5: false));
        SectionSnapshot slopedCenter = Fixtures.Snap(BuildSlopedSection(Grid, blockAtWx5: false));
        slopedNb[1] = Fixtures.Snap(BuildSlopedSection(Grid * 2, blockAtWx5: false));
        LodCaveCull.Prepared slopedPrep = LodCaveCull.Prepare(slopedCenter, slopedNb, 0, LodCaveCull.DefaultReach,
            preserveSurfaceSight: true, borrowRebuild: false);
        c.False(slopedPrep.Fills(0, 20, 2 + Grid), "group-0 rising through-window ray survives across 64-bit word boundary");
        c.False(slopedPrep.Fills(32, 20, 2 + Grid + 32), "group-0 rising through-window ray reaches center of section");
        c.False(slopedPrep.Fills(32, 28, 65 + Grid + 32), "group-1 (baseY>=64) rising through-window ray reaches center of section");
        c.False(slopedPrep.Fills(32, 40, 254 - (Grid + 32)), "group-0 falling through-window ray reaches center of section");
        c.False(slopedPrep.Fills(32, 48, 256 - (Grid + 32)), "group-1 (baseY>=64) falling through-window ray reaches center of section");

        // Blocking wx=5 (outside target) must plug ALL FOUR sloped rays in the center section!
        SectionSnapshot?[] slopedBlockedNb = SolidEightNeighbors(tallTop);
        slopedBlockedNb[0] = Fixtures.Snap(BuildSlopedSection(0, blockAtWx5: true));
        slopedBlockedNb[1] = slopedNb[1];
        LodCaveCull.Prepared slopedBlocked = LodCaveCull.Prepare(slopedCenter, slopedBlockedNb, 0, LodCaveCull.DefaultReach,
            preserveSurfaceSight: true, borrowRebuild: false);
        c.True(slopedBlocked.Fills(32, 20, 2 + Grid + 32), "outside-target blocker plugs group-0 rising ray");
        c.True(slopedBlocked.Fills(32, 28, 65 + Grid + 32), "outside-target blocker plugs group-1 rising ray");
        c.True(slopedBlocked.Fills(32, 40, 254 - (Grid + 32)), "outside-target blocker plugs group-0 falling ray");
        c.True(slopedBlocked.Fills(32, 48, 256 - (Grid + 32)), "outside-target blocker plugs group-1 falling ray");

        // Case C: exact boundary count == worldHeight (worldHeight = 192, topY = 190 -> maxStart = 0, groupLen = 1)
        const int exactTop = 190; // worldHeight = 192 == span
        LodSection BuildExactSlope(int xOffset)
        {
            LodSection s = MakeSolidSection(exactTop);
            for (int x = 0; x < Grid; x++)
            {
                int wx = xOffset + x;
                int y = wx; // y(0)=0 .. y(191)=191 (highest 2 cells are sky above exactTop=190)
                if (y < exactTop)
                {
                    s.SetColumn(LodSection.ColumnIndex(x, 30), y > 0
                        ? new[] { LodSection.PackRun(rock, exactTop, y + 1), LodSection.PackRun(rock, y, 0) }
                        : new[] { LodSection.PackRun(rock, exactTop, 1) });
                }
            }
            return s;
        }
        SectionSnapshot?[] exactNb = SolidEightNeighbors(exactTop);
        exactNb[0] = Fixtures.Snap(BuildExactSlope(0));
        exactNb[1] = Fixtures.Snap(BuildExactSlope(Grid * 2));
        LodCaveCull.Prepared exactPrep = LodCaveCull.Prepare(Fixtures.Snap(BuildExactSlope(Grid)), exactNb,
            0, LodCaveCull.DefaultReach, preserveSurfaceSight: true, borrowRebuild: false);
        c.False(exactPrep.Fills(32, 30, Grid + 32), "count == worldHeight preserves the single valid sloped ray");
        // Verify raw daylight/sight parity against the legacy daylight path at the exact count == worldHeight boundary.
        byte[] exactFast = exactPrep.CellsSpan.ToArray();
        byte[] exactLegacy;
        try
        {
            LodCaveCull.ForceLegacyDaylightForChecks = true;
            exactLegacy = LodCaveCull.Prepare(Fixtures.Snap(BuildExactSlope(Grid)), exactNb,
                0, LodCaveCull.DefaultReach, preserveSurfaceSight: true, borrowRebuild: false).CellsSpan.ToArray();
        }
        finally
        {
            LodCaveCull.ForceLegacyDaylightForChecks = false;
        }
        c.True(exactFast.AsSpan().SequenceEqual(exactLegacy),
            "count == worldHeight matches legacy daylight raw bytes exactly");
    }

    /// <summary>
    /// Verifies CollectSide's conservative bounds on two adversarial run layouts:
    ///  1. A zero-height slab right at cur above an overlapping solid run [10, 16) leaves only
    ///     the uncovered upper wall [16, 20) exposed at x=11 (not the covered [10, 16) lower half).
    ///  2. An out-of-order thin run below yBottom followed by a solid cover [10, 20) still
    ///     skips the thin run and hides the shared wall at x=11 completely.
    /// </summary>
    static void ZeroHeightSlabSideBounds(Check c)
    {
        static List<(float MinY, float MaxY)> WallQuadsOnPlaneX(MeshResult mesh, float planeX)
        {
            var spans = new List<(float, float)>();
            for (int t = 0; t + 5 < mesh.IndexCount; t += 6)
            {
                int i0 = mesh.Indices[t], i1 = mesh.Indices[t + 1], i2 = mesh.Indices[t + 2], i3 = mesh.Indices[t + 4];
                if (i3 >= mesh.VertexCount) continue;
                // Collect unique vertices of the two triangles forming one quad
                float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
                float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
                for (int k = 0; k < 6; k++)
                {
                    int v = mesh.Indices[t + k];
                    float x = mesh.Xyz[v * 3];
                    float y = mesh.Xyz[v * 3 + 1];
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
                if (MathF.Abs(minX - planeX) < 0.01f && MathF.Abs(maxX - planeX) < 0.01f && maxY > minY + 0.01f)
                    spans.Add((minY, maxY));
            }
            return spans;
        }

        // Case 1: Zero-height slab at cur (20) above solid [10, 16) on east neighbor (x=11).
        var s = new LodSection();
        int stone = s.FindOrAddPaletteEntry(blockId: 1, color: 0x00808080, flags: 0);
        int slab = s.FindOrAddPaletteEntry(blockId: 2, color: 0x00909090, flags: LodPaletteEntry.FlagHalf);
        s.SetColumn(LodSection.ColumnIndex(10, 10), new[] { LodSection.PackRun(stone, 20, 10) });
        s.SetColumn(LodSection.ColumnIndex(11, 10), new[]
        {
            LodSection.PackRun(slab, 20, 20),
            LodSection.PackRun(stone, 16, 10),
        });
        var job = Fixtures.Job(s, key: LodWorld.SectionKey(0, 0, 0), neighbors: new SectionSnapshot?[8]);
        job.CaveCullReach = 0;
        job.HalfBlockLevels = 1;
        job.OpaqueOutput = LodGpuGeometryRetention.All;
        MeshResult mesh = LodMesher.BuildMesh(job, pooledOutput: false);
        List<(float MinY, float MaxY)> slabWalls = WallQuadsOnPlaneX(mesh, 11f);
        c.Eq(1, slabWalls.Count, "zero-height slab at cur exposes exactly one shared wall quad at x=11");
        c.True(slabWalls.Count == 1 && MathF.Abs(slabWalls[0].MinY - 16f) < 0.01f && MathF.Abs(slabWalls[0].MaxY - 20f) < 0.01f,
            "the exposed shared wall spans [16, 20) only, keeping [10, 16) covered by the solid run below");

        // Case 2: Out-of-order thin run [3, 4) before solid cover [10, 20) on east neighbor (x=11)
        // must NOT trigger an early break before the thin filter; shared wall at x=11 must stay hidden.
        var sThin = new LodSection();
        int stoneT = sThin.FindOrAddPaletteEntry(blockId: 1, color: 0x00808080, flags: 0);
        int thinT = sThin.FindOrAddPaletteEntry(blockId: 2, color: 0x00408040, flags: LodPaletteEntry.FlagThin);
        sThin.SetColumn(LodSection.ColumnIndex(10, 10), new[] { LodSection.PackRun(stoneT, 20, 10) });
        sThin.SetColumn(LodSection.ColumnIndex(11, 10), new[]
        {
            LodSection.PackRun(thinT, 4, 3),
            LodSection.PackRun(stoneT, 20, 10),
        });
        var thinJob = Fixtures.Job(sThin, key: LodWorld.SectionKey(0, 0, 0), neighbors: new SectionSnapshot?[8]);
        thinJob.CaveCullReach = 0;
        thinJob.OpaqueOutput = LodGpuGeometryRetention.All;
        MeshResult thinMesh = LodMesher.BuildMesh(thinJob, pooledOutput: false);
        List<(float MinY, float MaxY)> thinWalls = WallQuadsOnPlaneX(thinMesh, 11f);
        c.False(thinWalls.Any(w => w.MaxY > 10.01f && w.MinY < 19.99f),
            "out-of-order thin run below yBottom does not expose the shared solid wall [10, 20) at x=11");
    }

    /// <summary>
    /// Positive-control proof that accepting late diagonal neighbour arrivals as culling-only
    /// (without forcing a seam repair) is visually safe:
    ///  1. With NW diagonal absent, a buried corner cavity stays open (fail-open).
    ///  2. With NW diagonal present, that buried cell fills, every cell filled in the absent
    ///     case remains filled (monotone subset), and all exterior/top/cardinal-border faces
    ///     remain identical, including when a cardinal neighbour published with NW absent.
    /// </summary>
    static void LateDiagonalArrivalIsCullingOnly(Check c)
    {
        const int rock = 0;
        const int topY = 96;
        LodSection MakeCornerCave()
        {
            LodSection s = MakeSolidSection(topY);
            // Buried cavity touching the NW corner (cx=0..6, cz=0..6, y=20..26), completely roofed
            // by 70 blocks of rock (> reach 64) and connecting into the west/north galleries.
            for (int z = 0; z <= 6; z++)
            {
                for (int x = 0; x <= 6; x++)
                {
                    s.SetColumn(LodSection.ColumnIndex(x, z), new[]
                    {
                        LodSection.PackRun(rock, topY, 26),
                        LodSection.PackRun(rock, 20, 0),
                    });
                }
            }
            return s;
        }

        // West and North cardinal neighbours have a buried corridor reaching toward the NW corner
        // so light from an absent NW diagonal floods through the corner into (cx=3, cz=3, y=22),
        // while solid rock seals the exterior surface and cardinal edges when NW is present.
        LodSection MakeWestWithCornerGallery()
        {
            LodSection s = MakeSolidSection(topY);
            for (int z = 0; z <= 6; z++)
            {
                for (int x = Grid - 10; x < Grid; x++)
                {
                    s.SetColumn(LodSection.ColumnIndex(x, z), new[]
                    {
                        LodSection.PackRun(rock, topY, 26),
                        LodSection.PackRun(rock, 20, 0),
                    });
                }
            }
            return s;
        }

        LodSection MakeNorthWithCornerGallery()
        {
            LodSection s = MakeSolidSection(topY);
            for (int z = Grid - 10; z < Grid; z++)
            {
                for (int x = 0; x <= 6; x++)
                {
                    s.SetColumn(LodSection.ColumnIndex(x, z), new[]
                    {
                        LodSection.PackRun(rock, topY, 26),
                        LodSection.PackRun(rock, 20, 0),
                    });
                }
            }
            return s;
        }

        SectionSnapshot self = Fixtures.Snap(MakeCornerCave());
        SectionSnapshot west = Fixtures.Snap(MakeWestWithCornerGallery());
        SectionSnapshot north = Fixtures.Snap(MakeNorthWithCornerGallery());
        SectionSnapshot solid = Fixtures.Snap(MakeSolidSection(topY));

        var nbAbsentNw = new SectionSnapshot?[] { west, solid, north, solid, null, solid, solid, solid };
        var nbPresentNw = new SectionSnapshot?[] { west, solid, north, solid, solid, solid, solid, solid };

        CaveOutcome absent = CaptureCaveOutcome(self, nbAbsentNw, 0, LodCaveCull.DefaultReach,
            preserveSurfaceSight: true, borrowRebuild: false);
        CaveOutcome present = CaptureCaveOutcome(self, nbPresentNw, 0, LodCaveCull.DefaultReach,
            preserveSurfaceSight: true, borrowRebuild: false);

        static bool MaskBit(CaveOutcome o, int cx, int cz, int y)
        {
            int bit = ((cz + 1) * BorderSpan + (cx + 1)) * o.WorldHeight + y;
            return (o.FillMask[bit >> 6] & (1UL << (bit & 63))) != 0;
        }

        // Positive control: with NW absent, buried corner cell (3,3,22) stays open; with NW present, it fills.
        c.False(MaskBit(absent, 3, 3, 22), "positive control: absent NW diagonal fails open on buried corner cavity");
        c.True(MaskBit(present, 3, 3, 22), "present NW diagonal fills the buried corner cavity");

        // Monotonicity: every cell filled when NW is absent stays filled when NW arrives (culling-only).
        bool monotone = true;
        for (int w = 0; w < absent.FillMask.Length; w++)
        {
            if ((absent.FillMask[w] & ~present.FillMask[w]) != 0)
            {
                monotone = false;
                break;
            }
        }
        c.True(monotone, "late diagonal arrival only adds fills and never un-fills previously filled cells");

        // Mesh check: top surface (y == topY) and cardinal-border surface geometry stay intact;
        // present-NW mesh has strictly fewer vertices than absent-NW mesh (cave faces removed only).
        var jobAbsent = new MeshJob
        {
            Key = LodWorld.SectionKey(0, 1, 1), Self = self, Neighbors = nbAbsentNw,
            CaveCullReach = LodCaveCull.DefaultReach, OpaqueOutput = LodGpuGeometryRetention.All,
        };
        var jobPresent = new MeshJob
        {
            Key = LodWorld.SectionKey(0, 1, 1), Self = self, Neighbors = nbPresentNw,
            CaveCullReach = LodCaveCull.DefaultReach, OpaqueOutput = LodGpuGeometryRetention.All,
        };
        MeshResult meshAbsent = LodMesher.BuildMesh(jobAbsent, pooledOutput: false);
        MeshResult meshPresent = LodMesher.BuildMesh(jobPresent, pooledOutput: false);
        c.True(meshPresent.VertexCount < meshAbsent.VertexCount,
            "present NW diagonal removes buried cave geometry rather than adding faces");

        // Surface cap at y=topY AND all shared cardinal-border faces (x=0, z=0) must be identical
        // across absent/present NW, proving the late diagonal changes buried cave geometry only.
        static List<(float MinX, float MaxX, float MinY, float MaxY, float MinZ, float MaxZ)> QuadsMatching(
            MeshResult mesh, Func<float, float, float, float, float, float, bool> pred)
        {
            var list = new List<(float, float, float, float, float, float)>();
            for (int t = 0; t + 5 < mesh.IndexCount; t += 6)
            {
                float minX = float.PositiveInfinity, maxX = float.NegativeInfinity;
                float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
                float minZ = float.PositiveInfinity, maxZ = float.NegativeInfinity;
                for (int k = 0; k < 6; k++)
                {
                    int v = mesh.Indices[t + k];
                    float x = mesh.Xyz[v * 3], y = mesh.Xyz[v * 3 + 1], z = mesh.Xyz[v * 3 + 2];
                    if (x < minX) minX = x; if (x > maxX) maxX = x;
                    if (y < minY) minY = y; if (y > maxY) maxY = y;
                    if (z < minZ) minZ = z; if (z > maxZ) maxZ = z;
                }
                if (pred(minX, maxX, minY, maxY, minZ, maxZ))
                    list.Add((minX, maxX, minY, maxY, minZ, maxZ));
            }
            list.Sort();
            return list;
        }

        var topAbsent = QuadsMatching(meshAbsent, (_, _, y0, y1, _, _) => MathF.Abs(y0 - topY) < 0.01f && MathF.Abs(y1 - topY) < 0.01f);
        var topPresent = QuadsMatching(meshPresent, (_, _, y0, y1, _, _) => MathF.Abs(y0 - topY) < 0.01f && MathF.Abs(y1 - topY) < 0.01f);
        c.True(topAbsent.Count > 0 && topAbsent.SequenceEqual(topPresent),
            "late diagonal arrival leaves every exterior top-surface quad identical");

        var westBorderAbsent = QuadsMatching(meshAbsent, (x0, x1, _, _, _, _) => MathF.Abs(x0) < 0.01f && MathF.Abs(x1) < 0.01f);
        var westBorderPresent = QuadsMatching(meshPresent, (x0, x1, _, _, _, _) => MathF.Abs(x0) < 0.01f && MathF.Abs(x1) < 0.01f);
        c.True(westBorderAbsent.SequenceEqual(westBorderPresent),
            "late diagonal arrival leaves west cardinal-border faces identical");

        var northBorderAbsent = QuadsMatching(meshAbsent, (_, _, _, _, z0, z1) => MathF.Abs(z0) < 0.01f && MathF.Abs(z1) < 0.01f);
        var northBorderPresent = QuadsMatching(meshPresent, (_, _, _, _, z0, z1) => MathF.Abs(z0) < 0.01f && MathF.Abs(z1) < 0.01f);
        c.True(northBorderAbsent.SequenceEqual(northBorderPresent),
            "late diagonal arrival leaves north cardinal-border faces identical");

        c.True(GroundCoverageEqual(meshAbsent.OpaqueGroundCoverage, meshPresent.OpaqueGroundCoverage),
            "late diagonal arrival leaves exterior ground coverage completely unchanged");
        c.Eq(meshAbsent.Heights.Opaque.MaxY, meshPresent.Heights.Opaque.MaxY,
            "late diagonal arrival preserves exterior roof height");
        var westMixedJob = new MeshJob
        {
            Key = LodWorld.SectionKey(0, 0, 1), Self = west,
            Neighbors = new SectionSnapshot?[] { solid, self, null, solid, solid, north, solid, solid },
            CaveCullReach = LodCaveCull.DefaultReach, OpaqueOutput = LodGpuGeometryRetention.All,
        };
        MeshResult westMixed = LodMesher.BuildMesh(westMixedJob, pooledOutput: false);
        c.Eq(topY, (int)westMixed.Heights.Opaque.MaxY,
            "adjacent cardinal neighbour built with missing diagonal preserves full surface roof");
        var westMixedEastEdge = QuadsMatching(westMixed, (x0, x1, _, _, _, _) => MathF.Abs(x0 - Grid) < 0.01f && MathF.Abs(x1 - Grid) < 0.01f);
        c.Eq(0, westMixedEastEdge.Count,
            "adjacent cardinal neighbour built with missing diagonal emits no spurious wall on the shared east seam");
    }
}
