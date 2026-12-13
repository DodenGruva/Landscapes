using System.IO.Compression;
using System.Reflection;
using System.Text.RegularExpressions;
using VintageHorizons.Net;
using VintageHorizons.Silhouette;
using Vintagestory.Client.NoObf;

namespace VintageHorizons.Checks;

/// <summary>
/// Horizon silhouettes, first look (PLAN_HORIZON_SILHOUETTES_AND_FRONTIER P1). First the tile
/// format, the source order, the lattice interpolation and the mesh, as pure functions; then the
/// wiring no compiler sees: message order on both sides, declared uniforms, the sampler layout.
/// </summary>
public static class SilhouetteChecks
{
    // Positive, like real world coordinates.
    const int TileX = 1000, TileZ = 2000;

    public static void Run(Check c)
    {
        FogTakesTerrainShade(c);
        TileCellMapping(c);
        SilhouetteRequestsAreBounded(c);
        TileSourceOrder(c);
        TileRoundTrip(c);
        TileRejectsBadPayloads(c);
        FillFromKnownCells(c);
        FeatherSoftensPeaks(c);
        MeshMatchesAcrossTileBorders(c);
        MeshSeaAndCoverage(c);
        MeshResolutionsAndUnderlay(c);
        ZeroApronSkipsCoverageRemeshesAndDistanceScans(c);
        StableReplacementLevelSelection(c);
        RememberedCoverageHoldsInsideItsMargins(c);
        SeamFogMaskAndVolume(c);
        SeamFogMedium(c);
        SeamFogNoise(c);
        ClientSettingsArithmetic(c);
        FeatureGate(c);
        PreviewAdmission(c);
        TileMergeAndSnapshot(c);
        WorldgenErrorBrake(c);
        HeightComparisonArithmetic(c);
        PresampleAndMapFiles(c);
        AcceleratorSelectionAndSampling(c);
        TileTransferState(c);
        BuilderYieldRules(c);
        SeamFogUploadValidationAndLazyPrepare(c);
    }

    static void StableReplacementLevelSelection(Check c)
    {
        var resident = new LodSilhouetteCoverage[LodWorld.MaxLevel + 1];
        resident[1] = resident[1].WithCovered(3, 4);
        resident[2] = resident[2].WithCovered(3, 4);
        resident[3] = resident[3].WithCovered(3, 4);
        c.Eq(2, LodTerrainRenderer.SelectStableSilhouetteLevel(resident, 2, 3, 4),
            "the distance-selected resident level owns a Farseer cell");

        resident[2] = LodSilhouetteCoverage.Empty;
        c.Eq(3, LodTerrainRenderer.SelectStableSilhouetteLevel(resident, 2, 3, 4),
            "a missing target keeps the coarser resident parent as the stable fallback");

        resident[3] = LodSilhouetteCoverage.Empty;
        c.Eq(1, LodTerrainRenderer.SelectStableSilhouetteLevel(resident, 2, 3, 4),
            "a finer descendant owns the cell only after the target and parent chain are absent");
        c.Eq(-1, LodTerrainRenderer.SelectStableSilhouetteLevel(resident, 2, 8, 8),
            "a cell with no resident level remains Farseer-owned");
    }

    /// <summary>
    /// dev.30 remembers each tile's coverage while the camera stays inside the margins the answer
    /// came with. Moving less than the camera margin, or the terrain's end less than its margin,
    /// must give exactly the same cells, or the remembered answer would open a hole or double an
    /// edge. Since dev.31 the snapped camera's jump at a chunk line spends the end margin with the
    /// end's own change, so moves jump it too. Random ground over many tiles, cameras, ends and caps.
    /// </summary>
    static void RememberedCoverageHoldsInsideItsMargins(Check c)
    {
        var random = new Random(30);
        var resident = new LodSilhouetteCoverage[LodWorld.MaxLevel + 1];
        var covered = new LodSilhouetteCoverage[LodWorld.MaxLevel + 1];
        int decisions = 0, owning = 0, finite = 0, moves = 0, differed = 0;
        float[] ends = { 1500f, 3000f, 6000f, 9000f };
        int[] caps = { 0, 2048, 4096 };
        for (int trial = 0; trial < 600; trial++)
        {
            for (int level = 0; level <= LodWorld.MaxLevel; level++)
            {
                LodSilhouetteCoverage r = LodSilhouetteCoverage.Empty, g = LodSilhouetteCoverage.Empty;
                for (int z = 0; z < LodSilhouetteField.CoverageCellsPerEdge; z++)
                    for (int x = 0; x < LodSilhouetteField.CoverageCellsPerEdge; x++)
                    {
                        if (random.NextDouble() >= 0.6) continue;
                        r = r.WithCovered(x, z);
                        if (random.NextDouble() < 0.8) g = g.WithCovered(x, z);
                    }
                resident[level] = r;
                covered[level] = g;
            }
            double cameraX = 20000 + random.NextDouble() * 512;
            double cameraZ = 20000 + random.NextDouble() * 512;
            double snappedX = LodFarDistance.SnapCamera(cameraX);
            double snappedZ = LodFarDistance.SnapCamera(cameraZ);
            int tileX = (int)(cameraX / 512) + random.Next(-14, 15);
            int tileZ = (int)(cameraZ / 512) + random.Next(-14, 15);
            float end = ends[random.Next(ends.Length)];
            float cull = LodFarDistance.CullDistanceSquared(caps[random.Next(caps.Length)]);

            var held = LodTerrainRenderer.DecideSilhouetteCoverage(resident, covered, tileX, tileZ,
                cameraX, cameraZ, snappedX, snappedZ, end, cull);
            decisions++;
            if (!held.Covered.IsEmpty) owning++;
            if (!double.IsPositiveInfinity(held.CameraMargin)) finite++;
            for (int move = 0; move < 8; move++)
            {
                double cameraStep = double.IsPositiveInfinity(held.CameraMargin)
                    ? 200 : held.CameraMargin * random.NextDouble() * 0.999;
                double angle = random.NextDouble() * Math.PI * 2;
                double endBudget = double.IsPositiveInfinity(held.EndMargin)
                    ? 200 : held.EndMargin * random.NextDouble() * 0.999;
                double snapShare = random.NextDouble();
                double snapAngle = random.NextDouble() * Math.PI * 2;
                double snapStep = endBudget * snapShare;
                double endStep = endBudget * (1 - snapShare) * (random.Next(2) == 0 ? -1 : 1);
                var moved = LodTerrainRenderer.DecideSilhouetteCoverage(resident, covered,
                    tileX, tileZ, cameraX + Math.Cos(angle) * cameraStep,
                    cameraZ + Math.Sin(angle) * cameraStep,
                    snappedX + Math.Cos(snapAngle) * snapStep, snappedZ + Math.Sin(snapAngle) * snapStep,
                    end + (float)endStep, cull);
                moves++;
                if (moved.Covered != held.Covered) differed++;
            }
        }
        c.Eq(0, differed, "a remembered Farseer coverage holds while the camera and the terrain's "
            + $"end stay inside its margins ({moves} moves over {decisions} answers)");
        c.True(owning > decisions / 10 && finite > decisions / 2,
            $"the margin check saw owned cells ({owning}) and finite margins ({finite}) in {decisions} answers");
    }

    static void SeamFogMaskAndVolume(Check c)
    {
        var replacements = LodSilhouetteCoverage.Empty;
        for (int z = 0; z < LodSilhouetteField.CoverageCellsPerEdge; z++)
            for (int x = 0; x < 8; x++)
                replacements = replacements.WithCovered(x, z);

        var mask = new LodSilhouetteSeamMask();
        c.True(mask.BeginBuild(-2, 3, -2, 3, 17),
            "a new visible Farseer tile starts a seam-fog mask build");
        mask.SetTile(-2, 3, replacements);
        mask.CompleteBuild();

        int minX = -2 * LodSilhouetteField.CoverageCellsPerEdge;
        int minZ = 3 * LodSilhouetteField.CoverageCellsPerEdge;
        byte lodSide = mask.StateAt(minX + 7, minZ + 5);
        byte farseerSide = mask.StateAt(minX + 8, minZ + 5);
        c.True((lodSide & LodSilhouetteSeamMask.Replaced) != 0
                && (lodSide & LodSilhouetteSeamMask.EastEdge) != 0,
            "the last LOD-owned cell marks the exact edge toward Farseer");
        c.True((farseerSide & LodSilhouetteSeamMask.Replaced) == 0
                && (farseerSide & LodSilhouetteSeamMask.WestEdge) != 0,
            "the first Farseer-owned cell marks the same edge back toward LOD terrain");
        c.Eq((byte)0, (byte)(mask.StateAt(minX, minZ + 5)
                & LodSilhouetteSeamMask.EdgeMask),
            "cells more than one chunk from the join carry no seam fog");
        c.Eq((byte)0, mask.StateAt(minX - 1, minZ + 5),
            "a missing neighbour tile is not invented as a Farseer/LOD seam");

        c.Eq(LodSilhouetteField.CoverageCellsPerEdge, mask.Boundaries.Count,
            "one unique vertical centreline edge is emitted for each chunk along the join");
        LodSilhouetteFogFieldArrays volume = LodSilhouetteFogVolume.Build(mask, (_, _) => 100f);
        c.Eq(volume.Width * volume.Height * 4, volume.Texels.Length,
            "the continuous fog field stores exactly four coherent channels per texel");
        c.True(volume.Width <= LodSilhouetteFogVolume.MaxFieldTextureEdge
                && volume.Height <= LodSilhouetteFogVolume.MaxFieldTextureEdge
                && (long)volume.Width * volume.Height <= LodSilhouetteFogVolume.MaxFieldTexels,
            "the fog field keeps both GPU allocation and CPU transform storage bounded");
        c.True(volume.Texels.All(float.IsFinite),
            "the signed distance, ground, skip distance and endpoint fade are all finite");
        c.Eq(1, volume.PathCount,
            "a straight ownership frontier becomes one continuous fog path");
        c.Eq(2, volume.OpenPathEnds,
            "a straight frontier has only two faded ends, never one pair per chunk edge");
        c.True(volume.PathSamples > mask.Boundaries.Count,
            "the distance field samples between grid vertices instead of reproducing chunk steps");
        c.Near(100f, volume.MinGroundY, 0.0001f,
            "the field retains the minimum sampled handoff ground");
        c.Near(100f, volume.MaxGroundY, 0.0001f,
            "the field retains the maximum sampled handoff ground");

        float edgeX = (minX + 8f) * LodSilhouetteSeamMask.CellBlocks;
        float edgeZ = (minZ + 5.5f) * LodSilhouetteSeamMask.CellBlocks;
        float lodDistance = volume.SampleChannel(edgeX - 24f, edgeZ, 0);
        float farseerDistance = volume.SampleChannel(edgeX + 24f, edgeZ, 0);
        c.True(lodDistance < 0f && farseerDistance > 0f,
            "the directed field is negative over LOD terrain and positive over Farseer");
        c.True(volume.SampleChannel(edgeX, edgeZ, 2) <= volume.TexelBlocks * 1.5f,
            "the unsigned channel reaches zero continuously at the ownership frontier");
        float spill = LodSilhouetteFogVolume.DefaultSpillBlocks;
        c.True(LodSilhouetteFogVolume.SideReach(1f, spill)
                > LodSilhouetteFogVolume.SideReach(-1f, spill),
            "the continuous bank keeps the intended wider shoulder over Farseer terrain");
        c.True(volume.Texels.Where((_, i) => (i & 3) == 3).Min() <= 0.001f,
            "a true path endpoint reaches a fully faded end instead of exposing a cap");
        c.True(LodSilhouetteFogVolume.MarchStepBlocks(1f)
                < LodSilhouetteFogVolume.MarchStepBlocks(0f),
            "the fog quality dial increases raymarch precision instead of adding planes");
        c.True(volume.StaircaseDeviationBlocks < 2f
                && volume.CoreBlocks == LodSilhouetteFogVolume.MinCoreBlocks,
            "a straight frontier needs only the narrowest sealed core");
        float reach = LodSilhouetteFogVolume.FogReach(spill,
            LodSilhouetteFogVolume.MaxEdgeSoftness, LodSilhouetteFogVolume.MaxCoreBlocks,
            LodSilhouetteFogVolume.MaxStripHalfBlocks);
        c.True(volume.OriginBlockX <= edgeX - reach
                && volume.OriginBlockX + volume.Width * volume.TexelBlocks >= edgeX + reach,
            "the field holds the whole fade and the strip's fringe, so the march never stops at a hard field edge");

        var cornerReplacements = LodSilhouetteCoverage.Empty;
        for (int z = 0; z < 8; z++)
            for (int x = 0; x < 8; x++)
                cornerReplacements = cornerReplacements.WithCovered(x, z);
        var cornerMask = new LodSilhouetteSeamMask();
        cornerMask.BeginBuild(0, 0, 0, 0, 18);
        cornerMask.SetTile(0, 0, cornerReplacements);
        cornerMask.CompleteBuild();
        LodSilhouetteFogFieldArrays cornerVolume =
            LodSilhouetteFogVolume.Build(cornerMask, (_, _) => 100f);
        c.Eq(1, cornerVolume.PathCount,
            "an L-shaped ownership frontier is one path through its grid turn");
        c.Eq(2, cornerVolume.OpenPathEnds,
            "the L-shaped path fades only at its two true ends, not at its corner");
        c.True(cornerVolume.DiagonalCenterlineSpans > 0,
            "curve smoothing replaces the L-shaped path's hard corner with diagonal spans");
        float corner = 8f * LodSilhouetteSeamMask.CellBlocks;
        float cornerDistance = cornerVolume.SampleChannel(
            corner + spill * 0.45f, corner + spill * 0.45f, 0);
        c.True(cornerDistance > 0f && cornerDistance < LodSilhouetteFogVolume.BankReach(
                spill, LodSilhouetteFogVolume.DefaultEdgeSoftness, cornerVolume.CoreBlocks),
            "the continuous distance field fills the Farseer-side diagonal of a grid turn");

        var stairReplacements = LodSilhouetteCoverage.Empty;
        for (int z = 0; z < LodSilhouetteField.CoverageCellsPerEdge; z++)
            for (int x = 0; x < 4 + z / 2; x++)
                stairReplacements = stairReplacements.WithCovered(x, z);
        var stairMask = new LodSilhouetteSeamMask();
        stairMask.BeginBuild(0, 0, 0, 0, 19);
        stairMask.SetTile(0, 0, stairReplacements);
        stairMask.CompleteBuild();
        LodSilhouetteFogFieldArrays stairVolume =
            LodSilhouetteFogVolume.Build(stairMask, (x, z) => 80f + x + z);
        c.True(stairMask.Boundaries.Count > LodSilhouetteField.CoverageCellsPerEdge,
            "the staircase fixture contains both chunk-aligned risers and treads");
        c.Eq(1, stairVolume.PathCount,
            "a long sawtooth ownership frontier is traced as one continuous path");
        c.Eq(2, stairVolume.OpenPathEnds,
            "the sawtooth creates no artificial fog caps at its many grid turns");
        c.True(stairVolume.DiagonalCenterlineSpans > 0,
            "bounded simplification turns the distant sawtooth into a fluid diagonal curve");
        c.True(stairVolume.StaircaseDeviationBlocks > 2f
                && stairVolume.CoreBlocks >= stairVolume.StaircaseDeviationBlocks
                    + LodSilhouetteFogVolume.CoreMarginBlocks - 0.001f,
            "the sealed core is measured from how far the staircase strays from the rounded curve");
        float strayed = 0f;
        foreach (LodSilhouetteBoundaryEdge edge in stairMask.Boundaries)
        {
            for (int part = 0; part <= 2; part++)
            {
                float x = (edge.StartGridX + (edge.EndGridX - edge.StartGridX) * part * 0.5f)
                    * LodSilhouetteSeamMask.CellBlocks;
                float z = (edge.StartGridZ + (edge.EndGridZ - edge.StartGridZ) * part * 0.5f)
                    * LodSilhouetteSeamMask.CellBlocks;
                if (stairVolume.SampleChannel(x, z, 3) < 0.99f) continue;
                strayed = MathF.Max(strayed, MathF.Abs(stairVolume.SampleChannel(x, z, 0)));
            }
        }
        c.True(strayed <= stairVolume.CoreBlocks,
            "every full-strength point of the real staircase lies inside the sealed core");

        // The curve is local: continuing the same frontier into a second tile, far from here,
        // must not move the fog here. The whole-path simplification of 0.4.123 could, which
        // is how the ribbon moved with the camera's tile window.
        var continued = LodSilhouetteCoverage.Empty;
        for (int z = 0; z < LodSilhouetteField.CoverageCellsPerEdge; z++)
            for (int x = 0; x < Math.Min(LodSilhouetteField.CoverageCellsPerEdge, 12 + z / 2); x++)
                continued = continued.WithCovered(x, z);
        var longMask = new LodSilhouetteSeamMask();
        longMask.BeginBuild(0, 0, 0, 1, 21);
        longMask.SetTile(0, 0, stairReplacements);
        longMask.SetTile(0, 1, continued);
        longMask.CompleteBuild();
        LodSilhouetteFogFieldArrays shortField = LodSilhouetteFogVolume.Build(
            LodSilhouetteFogVolume.Prepare(stairMask, (x, z) => 80f + x + z, spill, 8f));
        LodSilhouetteFogFieldArrays longField = LodSilhouetteFogVolume.Build(
            LodSilhouetteFogVolume.Prepare(longMask, (x, z) => 80f + x + z, spill, 8f));
        float largestShift = 0f;
        for (int row = 2; row <= 6; row++)
        {
            float z = row * LodSilhouetteSeamMask.CellBlocks;
            float frontier = (4 + row / 2) * LodSilhouetteSeamMask.CellBlocks;
            for (float x = frontier - 48f; x <= frontier + 48f; x += 8f)
                largestShift = MathF.Max(largestShift, MathF.Abs(
                    shortField.SampleChannel(x, z, 0) - longField.SampleChannel(x, z, 0)));
        }
        c.True(largestShift < 1f,
            $"extending the frontier 300+ blocks away leaves the fog here in place (moved {largestShift:0.00})");
        c.Eq(8f, LodSilhouetteFogVolume.TexelBlocksForReach(4096f, spill),
            "a 4,096-block reach keeps the finest field texels");
        c.True(LodSilhouetteFogVolume.TexelBlocksForReach(16384f, spill) > 8f
                && LodSilhouetteFogVolume.TexelBlocksForReach(16384f, spill)
                    == LodSilhouetteFogVolume.TexelBlocksForReach(16384f, spill),
            "the field's texel size follows the reach, not the momentary tile window");
        c.Eq(volume.Texels.Length, volume.HalfTexels.Length,
            "the worker converts every texel to half floats for the upload");
        SeamFogResidual(c, stairReplacements, spill);

        var islandReplacements = LodSilhouetteCoverage.Empty;
        for (int z = 4; z < 12; z++)
            for (int x = 4; x < 12; x++)
                islandReplacements = islandReplacements.WithCovered(x, z);
        var islandMask = new LodSilhouetteSeamMask();
        islandMask.BeginBuild(0, 0, 0, 0, 20);
        islandMask.SetTile(0, 0, islandReplacements);
        islandMask.CompleteBuild();
        LodSilhouetteFogFieldArrays islandVolume =
            LodSilhouetteFogVolume.Build(islandMask, (_, _) => 100f);
        c.Eq(1, islandVolume.PathCount,
            "a closed ownership island remains one continuous fog loop");
        c.Eq(0, islandVolume.OpenPathEnds,
            "a closed fog loop has no artificial faded caps");
        c.True(islandVolume.DiagonalCenterlineSpans > 0,
            "closed-loop corners receive the same organic curve smoothing");

        c.False(mask.BeginBuild(-2, 3, -2, 3, 17),
            "unchanged ownership reuses the seam-fog mask without rebuilding");

        SeamMaskFastPathMatchesBruteForce(c);
    }

    /// <summary>
    /// 0.5.4-dev.17: verifies the flat byte[] + uniform-tile perimeter fast path in
    /// <see cref="LodSilhouetteSeamMask"/> matches a direct brute-force cell-by-cell reference
    /// bit-for-bit (every cell state, BoundaryCells count, and exact ordered Boundaries list)
    /// across randomized full, empty, mixed, available-masked, missing tiles, and grow/shrink rebuilds.
    /// </summary>
    static void SeamMaskFastPathMatchesBruteForce(Check c)
    {
        var rng = new Random(17054);
        var mask = new LodSilhouetteSeamMask();
        const int edge = LodSilhouetteField.CoverageCellsPerEdge;
        c.Eq(16, edge, "ShortWord row fast path matches 16 coverage cells per tile edge");

        for (int trial = 0; trial < 40; trial++)
        {
            int minTileX = rng.Next(-4, 4);
            int minTileZ = rng.Next(-4, 4);
            int spanX = trial % 3 == 0 ? 1 : rng.Next(2, 6);
            int spanZ = trial % 4 == 0 ? 1 : rng.Next(2, 6);
            int maxTileX = minTileX + spanX - 1;
            int maxTileZ = minTileZ + spanZ - 1;

            int minCellX = minTileX * edge;
            int minCellZ = minTileZ * edge;
            int width = spanX * edge;
            int depth = spanZ * edge;
            var refCells = new byte[width * depth];
            var refTiles = new List<(int TileX, int TileZ, LodSilhouetteCoverage Rep, LodSilhouetteCoverage? Avail)>();

            // Build tiles in a shuffled order to verify exact tile-list ordering is preserved.
            for (int tz = minTileZ; tz <= maxTileZ; tz++)
            {
                for (int tx = minTileX; tx <= maxTileX; tx++)
                {
                    int kind = rng.Next(8);
                    if (kind == 0) continue; // missing neighbour tile

                    LodSilhouetteCoverage rep = kind switch
                    {
                        1 => LodSilhouetteCoverage.Empty,
                        2 => LodSilhouetteCoverage.Full,
                        _ => RandomCoverage(rng, kind == 3 ? 0.15 : kind == 4 ? 0.85 : 0.5),
                    };
                    LodSilhouetteCoverage? avail = (rng.Next(5)) switch
                    {
                        0 => null,
                        1 => LodSilhouetteCoverage.Full,
                        2 => LodSilhouetteCoverage.Empty,
                        _ => RandomCoverage(rng, 0.7),
                    };
                    refTiles.Add((tx, tz, rep, avail));
                }
            }
            // Shuffle tile insertion order.
            for (int i = refTiles.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                (refTiles[i], refTiles[j]) = (refTiles[j], refTiles[i]);
            }

            c.True(mask.BeginBuild(minTileX, minTileZ, maxTileX, maxTileZ, (ulong)(trial + 1000)),
                $"trial {trial} starts a fresh seam-mask build");
            foreach (var (tx, tz, rep, avail) in refTiles)
            {
                mask.SetTile(tx, tz, rep, avail);
                int tcx = tx * edge, tcz = tz * edge;
                for (int z = 0; z < edge; z++)
                {
                    for (int x = 0; x < edge; x++)
                    {
                        if (avail is { } within && !within.Covered(x, z)) continue;
                        byte st = (byte)(LodSilhouetteSeamMask.Available
                            | (rep.Covered(x, z) ? LodSilhouetteSeamMask.Replaced : 0));
                        refCells[(tcz + z - minCellZ) * width + (tcx + x - minCellX)] = st;
                    }
                }
            }
            mask.CompleteBuild();

            byte RefAt(int cx, int cz)
            {
                int lx = cx - minCellX, lz = cz - minCellZ;
                if ((uint)lx >= (uint)width || (uint)lz >= (uint)depth) return 0;
                return refCells[lz * width + lx];
            }
            bool RefOpp(int cx, int cz, bool replaced)
            {
                byte n = RefAt(cx, cz);
                return (n & LodSilhouetteSeamMask.Available) != 0
                    && ((n & LodSilhouetteSeamMask.Replaced) != 0) != replaced;
            }

            int refBoundaryCells = 0;
            var refBoundaries = new List<LodSilhouetteBoundaryEdge>();
            foreach (var (tx, tz, _, _) in refTiles)
            {
                int tcx = tx * edge, tcz = tz * edge;
                for (int z = 0; z < edge; z++)
                {
                    for (int x = 0; x < edge; x++)
                    {
                        int cx = tcx + x, cz = tcz + z;
                        byte st = RefAt(cx, cz);
                        if ((st & LodSilhouetteSeamMask.Available) == 0) continue;
                        bool replaced = (st & LodSilhouetteSeamMask.Replaced) != 0;
                        if (RefOpp(cx - 1, cz, replaced)) st |= LodSilhouetteSeamMask.WestEdge;
                        if (RefOpp(cx + 1, cz, replaced)) st |= LodSilhouetteSeamMask.EastEdge;
                        if (RefOpp(cx, cz - 1, replaced)) st |= LodSilhouetteSeamMask.NorthEdge;
                        if (RefOpp(cx, cz + 1, replaced)) st |= LodSilhouetteSeamMask.SouthEdge;
                        if ((st & LodSilhouetteSeamMask.EdgeMask) != 0) refBoundaryCells++;
                        refCells[(cz - minCellZ) * width + (cx - minCellX)] = st;
                        if ((st & LodSilhouetteSeamMask.EastEdge) != 0)
                            refBoundaries.Add(replaced
                                ? new LodSilhouetteBoundaryEdge(cx + 1, cz + 1, cx + 1, cz)
                                : new LodSilhouetteBoundaryEdge(cx + 1, cz, cx + 1, cz + 1));
                        if ((st & LodSilhouetteSeamMask.SouthEdge) != 0)
                            refBoundaries.Add(replaced
                                ? new LodSilhouetteBoundaryEdge(cx, cz + 1, cx + 1, cz + 1)
                                : new LodSilhouetteBoundaryEdge(cx + 1, cz + 1, cx, cz + 1));
                    }
                }
            }

            c.Eq(refBoundaryCells, mask.BoundaryCells, $"trial {trial} BoundaryCells matches brute force");
            c.Eq(refBoundaries.Count, mask.Boundaries.Count, $"trial {trial} Boundaries.Count matches brute force");
            bool edgesExact = true;
            for (int i = 0; i < refBoundaries.Count; i++)
            {
                if (refBoundaries[i] != mask.Boundaries[i]) { edgesExact = false; break; }
            }
            c.True(edgesExact, $"trial {trial} Boundaries order and orientation match brute force bit-for-bit");

            bool statesExact = true;
            for (int z = -1; z <= depth && statesExact; z++)
            {
                for (int x = -1; x <= width; x++)
                {
                    if (mask.StateAt(minCellX + x, minCellZ + z) != RefAt(minCellX + x, minCellZ + z))
                    {
                        statesExact = false;
                        break;
                    }
                }
            }
            c.True(statesExact, $"trial {trial} every cell StateAt (including out-of-bounds) matches brute force");
        }
    }

    static LodSilhouetteCoverage RandomCoverage(Random rng, double fillProbability)
    {
        var cov = LodSilhouetteCoverage.Empty;
        for (int z = 0; z < LodSilhouetteField.CoverageCellsPerEdge; z++)
            for (int x = 0; x < LodSilhouetteField.CoverageCellsPerEdge; x++)
                if (rng.NextDouble() < fillProbability)
                    cov = cov.WithCovered(x, z);
        return cov;
    }

    /// <summary>
    /// A moved seam's old fog dissolves instead of vanishing (0.4.125): the field shown before
    /// the move is carried onto the new lattice at full weight plus the build's head start,
    /// only where the new field differs, and an earlier residual carries on with what it has
    /// left. The fixture moves four rows of a staircase frontier two cells toward Farseer.
    /// </summary>
    static void SeamFogResidual(Check c, LodSilhouetteCoverage before, float spill)
    {
        var after = before;
        for (int z = 6; z <= 9; z++)
            for (int x = 0; x < 6 + z / 2; x++)
                after = after.WithCovered(x, z);
        LodSilhouetteFogFieldArrays Field(LodSilhouetteCoverage coverage, ulong signature)
        {
            var mask = new LodSilhouetteSeamMask();
            mask.BeginBuild(0, 0, 0, 0, signature);
            mask.SetTile(0, 0, coverage);
            mask.CompleteBuild();
            return LodSilhouetteFogVolume.Build(
                LodSilhouetteFogVolume.Prepare(mask, (x, z) => 80f + x + z, spill, 8f));
        }
        LodSilhouetteFogFieldArrays old = Field(before, 31), moved = Field(after, 32);
        const float headStart = 0.1f;
        LodSilhouetteFogResidual? residual = LodSilhouetteFogVolume.BuildResidual(
            moved, old.Layer, null, 0f, headStart, spill);
        c.True(residual != null && residual.LiveTexels > 0,
            "a moved seam leaves fog behind to dissolve");
        if (residual == null) return;
        LodSilhouetteFogLayer layer = residual.Layer;
        c.True(layer.Width == moved.Width && layer.Height == moved.Height
                && layer.OriginBlockX == moved.OriginBlockX
                && layer.OriginBlockZ == moved.OriginBlockZ && layer.TexelBlocks == moved.TexelBlocks,
            "the residual lies on the new field's lattice, so the shader reads both with one coordinate");
        float Weight(LodSilhouetteFogLayer l, float worldX, float worldZ)
        {
            int x = (int)MathF.Floor((worldX - l.OriginBlockX) / l.TexelBlocks);
            int z = (int)MathF.Floor((worldZ - l.OriginBlockZ) / l.TexelBlocks);
            return (float)BitConverter.UInt16BitsToHalf(l.HalfTexels[(z * l.Width + x) * 4 + 3]);
        }
        // Row 7's old frontier cell, where the seam moved away from, and row 14's, which is
        // several smoothing windows from the move and did not change.
        float movedWeight = Weight(layer, (4 + 7 / 2) * LodSilhouetteSeamMask.CellBlocks,
            7.5f * LodSilhouetteSeamMask.CellBlocks);
        float stillWeight = Weight(layer, (4 + 14 / 2) * LodSilhouetteSeamMask.CellBlocks,
            14.5f * LodSilhouetteSeamMask.CellBlocks);
        c.Near(1f + headStart, movedWeight, 0.01f,
            "fog shown until the move starts whole, with a head start for the build's own time");
        c.Eq(0f, stillWeight,
            "where the new field draws the same fog, nothing is left to dissolve or evaluate twice");
        c.Near(1f + headStart, residual.MaxWeight, 0.01f,
            "the residual is gone once its largest weight has elapsed");

        LodSilhouetteFogResidual? carried = LodSilhouetteFogVolume.BuildResidual(
            moved, null, layer, 0.25f, headStart, spill);
        c.True(carried != null, "a newer field carries on an earlier residual still dissolving");
        if (carried != null)
            c.Near(movedWeight - 0.25f, Weight(carried.Layer, (4 + 7 / 2) * LodSilhouetteSeamMask.CellBlocks,
                    7.5f * LodSilhouetteSeamMask.CellBlocks), 0.01f,
                "an earlier residual keeps dissolving from where it was, not from the start");
        c.True(LodSilhouetteFogVolume.BuildResidual(moved, null, layer, 2f, headStart, spill) == null,
            "a residual whose time has run out leaves nothing");
        LodSilhouetteFogLayer coarse = old.Layer with { TexelBlocks = old.TexelBlocks * 2f };
        c.True(LodSilhouetteFogVolume.BuildResidual(moved, coarse, null, 0f, headStart, spill) == null,
            "fields on different lattices, after a reach change, do not blend");
        c.True(LodSilhouetteFogVolume.BuildResidual(old, old.Layer, null, 0f, headStart, spill) == null,
            "republishing the same fog leaves nothing to dissolve");
    }

    /// <summary>
    /// The seam fog's deterministic parts: the strip's vertical column is its promised optical
    /// depth whatever its depth, it frays out past its band rather than ending at a line, and
    /// the bank thins away from the seam and toward its top.
    /// </summary>
    static void SeamFogMedium(Check c)
    {
        float spill = LodSilhouetteFogVolume.DefaultSpillBlocks;
        float Column(float top, float weight)
        {
            const int samples = 8192;
            float step = top * 2f / samples;
            float column = 0f;
            for (int i = 0; i < samples; i++)
                column += LodSilhouetteFogVolume.StripExtinction((i + 0.5f) * step, top, weight)
                    * step;
            return column;
        }
        foreach (float top in new[] { 0.8f, 3f, 5.3f, 16f, 23f })
            c.Near(LodSilhouetteFogVolume.StripOpticalDepth, Column(top, 1f), 0.02f,
                $"the strip's vertical column over its band is its promised depth for a {top}-block top");
        c.True(1f - MathF.Exp(-LodSilhouetteFogVolume.StripOpticalDepth) > 0.96f,
            "the strip alone hides more than 96% of the seam along the shortest, vertical path");
        c.Near(LodSilhouetteFogVolume.StripOpticalDepth * 0.25f, Column(3f, 0.5f), 0.02f,
            "a strip half dissolved keeps a quarter of its depth, so it clears at an even pace");
        c.True(LodSilhouetteFogVolume.StripExtinction(0f, 3f, weight: 0f) == 0f,
            "a faded open end or a dissolved residual carries no strip");
        c.Near(1f, LodSilhouetteFogVolume.StripLateral(0f), 1e-6f,
            "the strip is whole over its band");
        float falloff = LodSilhouetteFogVolume.StripFalloffBlocks;
        c.True(LodSilhouetteFogVolume.StripLateral(falloff) > 0.2f
                && LodSilhouetteFogVolume.StripLateral(falloff) < 0.5f
                && LodSilhouetteFogVolume.StripLateral(3.5f * falloff) == 0f,
            "past its band the strip frays out gradually and ends within its reach");
        bool inside = true;
        for (float deviation = 0f; deviation <= 60f; deviation += 0.5f)
            inside &= LodSilhouetteFogVolume.StripHalfWidth(deviation)
                    >= MathF.Min(deviation + 2f * LodSilhouetteFogVolume.StripWanderBlocks,
                        LodSilhouetteFogVolume.MaxStripHalfBlocks)
                && LodSilhouetteFogVolume.StripHalfWidth(deviation)
                    <= LodSilhouetteFogVolume.CoreHalfWidth(deviation);
        c.True(inside,
            "the strip's band covers the measured staircase past its edge's largest wander, within the bank's core");
        c.Eq(LodSilhouetteFogVolume.MaxStripHalfBlocks, LodSilhouetteFogVolume.StripHalfWidth(float.NaN),
            "an unmeasurable staircase takes the widest strip");
        c.True(LodSilhouetteFogVolume.FogReach(8f, 0f, 30f, 26f)
                >= LodSilhouetteFogVolume.StripReach(26f)
                && LodSilhouetteFogVolume.FogReach(8f, 0f, 30f, 26f)
                    >= LodSilhouetteFogVolume.BankReach(8f, 0f, 30f),
            "the march's reach covers the strip's fringe even under a narrow bank");
        c.Near(1f, LodSilhouetteFogVolume.HeightProfile(0.3f * 56f, 56f), 1e-6f,
            "the bank is full through its ground layer");
        c.True(LodSilhouetteFogVolume.HeightProfile(56f, 56f) < 0.25f,
            "the bank thins with height toward its top");
        c.Near(1f, LodSilhouetteFogVolume.Envelope(0f, spill), 1e-6f,
            "the bank does not thin inside the core");
        c.True(LodSilhouetteFogVolume.Envelope(spill, spill) < 0.1f
                && LodSilhouetteFogVolume.Envelope(spill * 0.5f, spill) > 0.25f,
            "the bank fades gradually over the spread rather than ending at a line");
        c.Eq(LodSilhouetteFogVolume.MinCoreBlocks, LodSilhouetteFogVolume.CoreHalfWidth(0f),
            "the core never shrinks below its floor");
        c.Eq(LodSilhouetteFogVolume.MaxCoreBlocks, LodSilhouetteFogVolume.CoreHalfWidth(float.NaN),
            "an unmeasurable staircase takes the widest core");
    }

    /// <summary>The baked noise texture tiles, is deterministic, and has independent channels.</summary>
    static void SeamFogNoise(Check c)
    {
        byte[] texels = LodSilhouetteFogNoise.Texels;
        int size = LodSilhouetteFogNoise.Size;
        c.Eq(size * size * size * LodSilhouetteFogNoise.Channels, texels.Length,
            "the seam-fog noise is one RGBA byte per texel");
        c.Eq(LodSilhouetteFogNoise.PeriodCells * LodSilhouetteFogNoise.TexelsPerCell, size,
            "the noise texture holds exactly one repeat of the lattice");
        bool tiles = true;
        foreach (var (x, y, z) in new[] { (0.3f, 1.7f, 2.2f), (5.5f, 9.1f, 15.9f), (15.99f, 0.01f, 7.5f) })
            for (int channel = 0; channel < LodSilhouetteFogNoise.Channels; channel++)
                tiles &= MathF.Abs(LodSilhouetteFogNoise.ValueNoise(x, y, z, channel)
                    - LodSilhouetteFogNoise.ValueNoise(x + 16f, y - 16f, z + 32f, channel)) < 1e-5f;
        c.True(tiles, "the noise repeats exactly every lattice period, so the texture wraps without a seam");
        int differing = 0;
        for (int i = 0; i < texels.Length; i += 4 * 97)
            if (texels[i] != texels[i + 1] || texels[i + 1] != texels[i + 2]) differing++;
        c.True(differing > texels.Length / (4 * 97) * 9 / 10,
            "the four noise channels are independent patterns");
        c.True(texels.Min() < 40 && texels.Max() > 215,
            "the noise spans nearly the whole byte range");
    }

    public static void RunWiring(Check c)
    {
        MessageOrderMatches(c);
        PreviewsNeverReachCapture(c);
        GeneratorSilencePausesTheBuilder(c);
        CapturedHeightsReachTiles(c);
        StoreKeepsTilesAcrossSessions(c);
        ClientTilesPersistAcrossRejoin(c);
        StoredTilesAreReadBeforePreviewing(c);
        PreviewsStayFewPerRegion(c);
        AcceleratorComparisonWiring(c);
        TileTransportWiring(c);
        UploadedUniformsAreDeclared(c);
        SamplerLayout(c);
        OffStateIsTheOldBehaviour(c);
        P4RenderingAndSettingsWiring(c);
    }

    /// <summary>The bounded manifest/request lifecycle, without a live network channel.</summary>
    static void TileTransferState(Check c)
    {
        const long session = 47;
        var state = new LodSilhouetteTransferState();
        state.Reset(session);
        long[] keys = Enumerable.Range(0, LodAssist.ManifestKeysPerMessage + 1)
            .Select(i => LodSilhouetteTile.KeyOf(i - 1024, i % 7 - 3)).ToArray();
        int[] revisions = Enumerable.Repeat(1, LodAssist.ManifestKeysPerMessage).ToArray();
        c.True(state.Apply(new AssistSilhouetteManifest
        {
            Sequence = 0, Last = false, SessionId = session,
            Keys = keys[..LodAssist.ManifestKeysPerMessage], Revisions = revisions,
        }), "the first protocol-sized silhouette manifest chunk is accepted");
        c.True(state.Apply(new AssistSilhouetteManifest
        {
            Sequence = 1, Last = true, SessionId = session,
            Keys = keys[^1..], Revisions = new[] { 2 },
        }), "the final silhouette manifest chunk is accepted");
        c.Eq(LodAssist.ManifestKeysPerMessage + 1, state.Offered,
            "manifest chunking retains every offered key");
        c.True(state.ManifestComplete, "the final chunk completes the silhouette manifest");
        c.False(state.Apply(new AssistSilhouetteManifest
        {
            Sequence = 2, Last = true, SessionId = session - 1,
            Keys = new[] { LodSilhouetteTile.KeyOf(9999, 9999) }, Revisions = new[] { 1 },
        }), "a previous world's manifest is rejected");
        c.False(state.Apply(new AssistSilhouetteManifest
        {
            Sequence = 2, Last = true, SessionId = session,
            Keys = new[] { keys[0] }, Revisions = Array.Empty<int>(),
        }), "a manifest whose key and revision arrays disagree is rejected");

        long[] requested = state.Select(0, 0, _ => 0, now: 1000);
        c.Eq(LodAssist.MaxSilhouetteTilesInFlight, requested.Length,
            "one request batch fills but never exceeds the silhouette in-flight cap");
        c.Eq(LodAssist.MaxSilhouetteTilesInFlight, state.InFlight,
            "request slots remain held until replies arrive");
        c.True(state.ExpectsReply(session, requested[0])
                && !state.ExpectsReply(session - 1, requested[0]),
            "worker decode accepts only an expected reply from the current session");
        c.Eq(0, state.Select(0, 0, _ => 0, now: 1000).Length,
            "a full in-flight set admits no more requests");

        long retry = requested[0];
        c.False(state.BeginReply(session - 1, retry),
            "an old-session reply cannot release a current-world slot");
        c.True(state.BeginReply(session, retry), "a current reply releases its exact slot");
        c.True(state.Failed(retry, retryable: true, now: 1000),
            "a retryable answer leaves the offer alive");
        c.False(state.Select(0, 0, _ => 0, now: 1000).Contains(retry),
            "retry backoff prevents an immediate request loop");
        foreach (long key in requested.Skip(1))
        {
            c.True(state.BeginReply(session, key), "each current reply releases its slot");
            state.Succeeded(key);
        }
        c.True(state.Select(0, 0, key => key == retry ? 0 : 1,
                now: 1000 + LodSilhouetteTransferState.RetryDelayMs).Contains(retry),
            "the retryable key becomes eligible again after its bounded delay");
        c.True(state.BeginReply(session, retry), "the retried key owns a new slot");
        c.False(state.Failed(retry, retryable: false, now: 9999),
            "an explicit refusal is terminal");
        c.Eq(1, state.Refused, "terminal refusals are remembered");
        state.Prune(key => key == keys[1]);
        c.Eq(1, state.Offered, "moving reach prunes old manifest offers from client memory");
        c.True(LodSilhouetteClient.WithinReach(LodSilhouetteTile.KeyOf(3, 0), 0, 0, 1536),
            "the one-tile margin keeps the tile whose near edge meets it");
        c.False(LodSilhouetteClient.WithinReach(LodSilhouetteTile.KeyOf(4, 0), 0, 0, 1536),
            "a tile beyond the reach and margin is not retained");
    }

    static void BuilderYieldRules(Check c)
    {
        c.Eq(EnumSilhouetteYield.None, LodSilhouetteBuilder.YieldReason(
                EnumWorldGenAuthority.None, EnumWorldGenGate.None, 0),
            "an idle generator leaves silhouette work runnable");
        foreach (EnumWorldGenAuthority authority in Enum.GetValues<EnumWorldGenAuthority>())
            if (authority != EnumWorldGenAuthority.None)
                c.Eq(EnumSilhouetteYield.GenerationJob,
                    LodSilhouetteBuilder.YieldReason(authority, EnumWorldGenGate.None, 0),
                    "silhouettes yield to authority " + authority);
        foreach (EnumWorldGenGate gate in Enum.GetValues<EnumWorldGenGate>())
            if (gate != EnumWorldGenGate.None)
                c.True(LodSilhouetteBuilder.YieldReason(EnumWorldGenAuthority.None, gate, 0)
                        != EnumSilhouetteYield.None,
                    "silhouettes yield to gate " + gate);
        c.Eq(EnumSilhouetteYield.EngineChunks, LodSilhouetteBuilder.YieldReason(
                EnumWorldGenAuthority.None, EnumWorldGenGate.None, LodSilhouetteBuilder.YieldGeneratingChunks),
            "the measured real-chunk threshold independently yields silhouette work");
        c.Eq(EnumSilhouetteYield.EngineChunks, LodSilhouetteBuilder.YieldReason(
                EnumWorldGenAuthority.None, EnumWorldGenGate.EngineQueue, 0),
            "a full engine queue counts as the game's own chunks");
        c.Eq(EnumSilhouetteYield.ServerLoad, LodSilhouetteBuilder.YieldReason(
                EnumWorldGenAuthority.None, EnumWorldGenGate.ServerOverload, 0),
            "a struggling server is named on its own");
        c.Eq(EnumSilhouetteYield.CacheBacklog, LodSilhouetteBuilder.YieldReason(
                EnumWorldGenAuthority.None, EnumWorldGenGate.SaveBacklogAge, 0),
            "the save gate is named, which is the suspect TODO could not confirm");
    }

    static void TileTransportWiring(Check c)
    {
        string client = Source("src", "Net", "LodAssistClient.cs");
        string server = Source("src", "Net", "LodAssistServerSystem.cs");
        string builder = Source("src", "Silhouette", "LodSilhouetteBuilder.cs");
        string silhouette = Source("src", "Silhouette", "LodSilhouetteClient.cs");
        string transfer = Source("src", "Silhouette", "LodSilhouetteTransferState.cs");
        c.True(client.Contains("SetMessageHandler<AssistSilhouetteManifest>(OnSilhouetteManifest)",
                StringComparison.Ordinal)
                && server.Contains("SetMessageHandler<AssistSilhouetteTileRequest>(OnSilhouetteTileRequest)",
                    StringComparison.Ordinal),
            "both halves install the final manifest/request handlers");
        c.True(builder.Contains("Take(LodAssist.ManifestKeysPerMessage)", StringComparison.Ordinal)
                && builder.Contains("Sequence = demand.ManifestSequence", StringComparison.Ordinal)
                && builder.Contains("demand.ManifestSequence++", StringComparison.Ordinal),
            "the server chunks silhouette manifests with an ordered sequence");
        c.True(builder.Contains("MaxSilhouetteTilesPerSecondTotal", StringComparison.Ordinal)
                && builder.Contains("demand.SendAllowance", StringComparison.Ordinal),
            "tile replies have independent total and per-player limits");
        c.True(builder.Contains("SendRefusal", StringComparison.Ordinal)
                && builder.Contains("Retryable = retryable", StringComparison.Ordinal),
            "server tile requests end in data, refusal, or retryable state");
        c.True(builder.Contains("demand.Requests.Peek()", StringComparison.Ordinal)
                && builder.Contains("if (!sendTile", StringComparison.Ordinal),
            "a failed channel send retains the request instead of silently consuming it");
        c.True(transfer.Contains("MaxSilhouetteTilesInFlight", StringComparison.Ordinal)
                && silhouette.Contains("message.SessionId", StringComparison.Ordinal)
                && silhouette.Contains("message.Revision < wantedRevision", StringComparison.Ordinal),
            "the client caps requests and rejects old sessions and stale revisions");
        c.True(Regex.IsMatch(silhouette,
                @"void StartDecode[\s\S]*?Task\.Run\([\s\S]*?LodSilhouetteTile\.Decode")
                && silhouette.Contains("MaxDecodedPublishesPerPump", StringComparison.Ordinal),
            "tile inflation and decode run off-thread and publish through a bounded main-thread queue");
        Match reach = Regex.Match(silhouette,
            @"public void SetReachBlocks[\s\S]*?\n    }\r?\n\r?\n    public void SetHillSoftness");
        c.True(reach.Success
                && !reach.Value.Contains("Clear();", StringComparison.Ordinal)
                && reach.Value.Contains("reachRequestDirty = enabled", StringComparison.Ordinal),
            "changing reach retains the current horizon and requests additions instead of clearing every mesh");
        c.True(silhouette.Contains("MaxMeshSnapshotsPerPump = 1", StringComparison.Ordinal)
                && silhouette.Contains("MaxPrunesPerPump", StringComparison.Ordinal)
                && silhouette.Contains("TryTakeDirty(out long key)", StringComparison.Ordinal)
                && !silhouette.Contains("long NearestDirty()", StringComparison.Ordinal),
            "mesh snapshots and pruning are bounded, and dirty work no longer scans the whole reach each tick");
        c.True(builder.Contains("TransportVersion < LodAssist.SilhouetteTransportVersion", StringComparison.Ordinal)
                && silhouette.Contains("message.SessionId == 0", StringComparison.Ordinal),
            "the direct-push prototype remains usable only as a mixed-version fallback");
    }

    /// <summary>
    /// The accelerator comparison's arithmetic on a hand-computed set: nearest-rank percentiles,
    /// bias, land/sea disagreement overall and on the coast, and quiet sea-level answers.
    /// </summary>
    static void HeightComparisonArithmetic(Check c)
    {
        const int sea = 110;
        var points = new List<LodHeightPoint>
        {
            new(0, 0, 120, 121, EnumSilhouetteOrigin.Captured),
            new(4, 0, 130, 127, EnumSilhouetteOrigin.Captured),
            new(8, 0, 112, 108, EnumSilhouetteOrigin.Preview),
            new(12, 0, 100, 100, EnumSilhouetteOrigin.Captured),
            new(16, 0, 150, 170, EnumSilhouetteOrigin.Preview),
            new(20, 0, 109, 110, EnumSilhouetteOrigin.Captured),
        };
        LodHeightComparison r = LodHeightComparison.Of(points, sea, new[] { 1.0, 2.0, 3.0 });
        c.Eq(6, r.Count, "every point is compared");
        c.Eq((4, 2), (r.Captured, r.Previewed), "points are counted by where their real height came from");
        c.Eq((1, 20, 20, 20), (r.MedianAbs, r.P90Abs, r.P95Abs, r.MaxAbs),
            "errors 0,1,1,3,4,20 give median 1 and 90%, 95% and max 20 by nearest rank");
        c.Near(2.5, r.MeanSigned, 1e-9, "the bias is the mean signed error (+15 over 6)");
        c.Eq(2, r.LandSeaDisagreements, "land read as sea and sea read as land both count");
        c.Eq((2, 1, 2), (r.CoastCount, r.CoastMedianAbs, r.CoastLandSeaDisagreements),
            "coast points are those within 4 blocks of sea level, with their own figures");
        c.Eq((1, 0), (r.SampledAtSeaLevel, r.RealAtSeaLevel), "answers exactly at sea level are counted");
        c.Eq((2.0, 3.0, 3.0), (r.MeanMs, r.P95Ms, r.MaxMs), "sample times give mean, 95% and max");
        c.Eq(16, r.Worst[0].X, "the worst point comes first");
        c.True(r.Describe("Test sampler").Contains("land/sea disagrees at 2 points (33.3%)", StringComparison.Ordinal),
            "the report states the land/sea disagreement plainly");
        c.Eq(0, LodHeightComparison.Of(new List<LodHeightPoint>(), sea, Array.Empty<double>()).Count,
            "an empty comparison reports no points");
    }

    /// <summary>
    /// The comparison's square and files (P0.3; Session 94's side-by-side and unexplored-land test):
    /// the cells of a chunk square, and presample and map files that read back what was written.
    /// </summary>
    static void PresampleAndMapFiles(Check c)
    {
        List<(int X, int Z)> cells = LodAcceleratorPresampleRun.SquareCells(100, -3, 1);
        c.Eq(9 * LodSilhouetteTile.ChunkCells, cells.Count, "a square of radius 1 is 3x3 chunks of 8x8 cells");
        c.True(cells.Contains((99 * 32, -4 * 32)) && cells.Contains((101 * 32 + 28, -2 * 32 + 28))
                && cells.All(p => p.X % 4 == 0 && p.Z % 4 == 0),
            "cells are the 4-block corners of every chunk in the square, negative coordinates included");

        string dir = Path.Combine(Path.GetTempPath(), "vh-silhouette-compare-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var presample = new LodPresample
            {
                Accelerators = new[] { "A", "B" }, SeaLevel = 110, TakenUtc = "2026-09-15T00:00:00Z",
            };
            presample.Cells[(0, 4)] = new LodPresampleCell(false, new int?[] { 112, null }, new[] { 1.5, 0 });
            presample.Cells[(-8, 12)] = new LodPresampleCell(true, new int?[] { 90, 91 }, new[] { 0.25, 0.5 });
            string path = Path.Combine(dir, "w-presample.csv.gz");
            LodHeightSampleFile.WritePresample(path, presample);
            LodPresample? back = LodHeightSampleFile.ReadPresample(path);
            c.True(back != null && back.Accelerators.SequenceEqual(new[] { "A", "B" }) && back.SeaLevel == 110
                    && back.TakenUtc == presample.TakenUtc,
                "a presample reads back its accelerators, sea level and time");
            c.True(back != null && back.Cells.Count == 2
                    && back.Cells[(0, 4)] is { Held: false } first && first.Heights[0] == 112 && first.Heights[1] == null
                    && first.Ms[0] == 1.5 && back.Cells[(-8, 12)].Held && back.Cells[(-8, 12)].Heights[1] == 91,
                "every cell reads back, with a failed answer as none");
            c.True(LodHeightSampleFile.ReadPresample(Path.Combine(dir, "missing.csv.gz")) == null,
                "a missing presample reads as none");

            string map = Path.Combine(dir, "w-map.csv.gz");
            LodHeightSampleFile.WriteMap(map, new[] { "A" }, 110, "t", new[]
            {
                new LodMapRow(0, 4, 111, EnumSilhouetteOrigin.Captured, new int?[] { 112 }, new int?[] { 113 }),
                new LodMapRow(4, 4, 90, EnumSilhouetteOrigin.Preview, new int?[] { null }, null),
            });
            string[] rows;
            using (var reader = new StreamReader(new GZipStream(File.OpenRead(map), CompressionMode.Decompress)))
                rows = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToArray();
            c.True(rows[0] == "# vintagehorizons silhouette map 1" && rows.Contains("x,z,real,origin,a0now,a0before")
                    && rows.Contains("0,4,111,C,112,113") && rows.Contains("4,4,90,P,,"),
                "the map has a header and one row per cell, empty where nothing was answered");
            c.True(LodHeightSampleFile.ReadPresample(map) == null, "a map is never read as a presample");
            c.False(File.Exists(path + ".tmp") || File.Exists(map + ".tmp"),
                "files are moved into place, leaving no temporary copy");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    static void AcceleratorComparisonWiring(Check c)
    {
        string assist = Source("src", "Net", "LodAssistServerSystem.cs");
        string run = Source("src", "Silhouette", "LodAcceleratorComparisonRun.cs");
        string builder = Source("src", "Silhouette", "LodSilhouetteBuilder.cs");
        string presampleRun = Source("src", "Silhouette", "LodAcceleratorPresampleRun.cs");
        c.True(Regex.IsMatch(assist, @"BeginSubCommand\(""presample""\)[\s\S]*?HandleWith\(StartAcceleratorPresample\)"),
            "the presample is a subcommand of the same admin command");
        c.True(presampleRun.Contains("IsBackground = true", StringComparison.Ordinal)
                && presampleRun.Contains("accelerators[a].Sample(", StringComparison.Ordinal),
            "the presample calls accelerators on its own background thread");
        c.True(assist.Contains("sapi.WorldManager.MapSizeX / Vintagestory.API.Config.GlobalConstants.ChunkSize / 2",
                StringComparison.Ordinal),
            "from the console both commands centre where /wgen pregen does");
        c.True(run.Contains("LodHeightSampleFile.ReadPresample(presamplePath)", StringComparison.Ordinal)
                && run.Contains("LodHeightSampleFile.WriteMap(", StringComparison.Ordinal),
            "the comparison reads the presample and writes the map");
        c.False(Source("src", "Silhouette", "LodHeightAccelerators.cs").Contains("before rivers", StringComparison.Ordinal),
            "no accelerator is labelled as before rivers: both include river valleys (G205)");
        c.True(Regex.IsMatch(assist,
                @"Create\(""dlsilhouetteserver""\)[\s\S]*?RequiresPrivilege\(Privilege\.controlserver\)[\s\S]*?BeginSubCommand\(""compare""\)"),
            "the accelerator comparison is an admin subcommand of the server's silhouette command");
        c.True(run.Contains("IsBackground = true", StringComparison.Ordinal)
                && run.Contains("accelerator.Sample(", StringComparison.Ordinal),
            "accelerators are called on the comparison's own background thread");
        c.True(builder.Contains("ILodHeightAccelerator? accelerator", StringComparison.Ordinal)
                && builder.Contains("LodSilhouetteAcceleratorSampling.Apply", StringComparison.Ordinal)
                && builder.Contains("engine previews take over", StringComparison.Ordinal),
            "the accepted accelerator runs in the builder and a named failure falls back to previews");
        c.True(assist.Contains("LodHeightAccelerators.Preferred(LodHeightAccelerators.Find(sapi))",
                StringComparison.Ordinal),
            "the live builder selects one accepted accelerator through the explicit preference rule");
    }

    sealed class FakeAccelerator(EnumLodHeightAccelerator kind, string name) : ILodHeightAccelerator
    {
        public EnumLodHeightAccelerator Kind => kind;
        public string Name => name;
        public int[] Sample(IReadOnlyList<(int X, int Z)> positions) => new int[positions.Count];
    }

    /// <summary>The owner's accepted P0.3 choice and the coarse tile geometry it unlocks.</summary>
    static void AcceleratorSelectionAndSampling(Check c)
    {
        var algernon = new FakeAccelerator(EnumLodHeightAccelerator.AlgernonsTerrainSampler, "Algernon");
        var watersheds = new FakeAccelerator(EnumLodHeightAccelerator.Watersheds, "Watersheds");
        c.True(ReferenceEquals(watersheds, LodHeightAccelerators.Preferred(new[] { algernon, watersheds })),
            "Watersheds is preferred when both accepted accelerators are installed");
        c.True(ReferenceEquals(algernon, LodHeightAccelerators.Preferred(new[] { algernon })),
            "Algernon's Terrain Sampler is accepted when Watersheds is absent");
        c.True(LodHeightAccelerators.Preferred(Array.Empty<ILodHeightAccelerator>()) == null,
            "no installed accelerator leaves the standalone preview path");

        (int X, int Z)[] positions = LodSilhouetteAcceleratorSampling.Positions(TileX, TileZ);
        c.Eq(64, positions.Length, "a tile gets one accepted sample every 64 blocks");
        c.Eq((TileX * 512, TileZ * 512), positions[0], "the coarse grid starts at the tile's minimum corner");
        c.Eq((TileX * 512 + 448, TileZ * 512 + 448), positions[^1],
            "the coarse grid ends one spacing before the next tile");

        var tile = new LodSilhouetteTile(TileX, TileZ);
        c.True(LodSilhouetteAcceleratorSampling.NeedsSamples(tile), "an empty tile needs its coarse samples");
        int[] heights = Enumerable.Repeat(120, positions.Length).ToArray();
        c.True(LodSilhouetteAcceleratorSampling.Apply(tile, heights), "the coarse result changes the tile");
        c.Eq(64, tile.KnownCells, "all coarse points are stored as sparse cells");
        c.Eq(EnumSilhouetteOrigin.Accelerator, tile.OriginAt(0, 0), "coarse cells retain accelerator provenance");
        c.False(LodSilhouetteAcceleratorSampling.NeedsSamples(tile), "a complete coarse tile is not sampled again");

        tile.SetCell(0, 0, 111, EnumSilhouetteOrigin.Preview);
        c.Eq((EnumSilhouetteOrigin.Preview, (ushort)111),
            (tile.OriginAt(0, 0), tile.TryGetHeight(0, 0, out ushort refined) ? refined : (ushort)0),
            "an engine preview replaces an accelerator answer at the same cell");
        c.False(tile.SetCell(0, 0, 130, EnumSilhouetteOrigin.Accelerator),
            "an accelerator never replaces the better preview");

        int[] ocean = Enumerable.Repeat(82, 64).ToArray();
        c.False(LodSilhouetteAcceleratorSampling.TryCoastPreview(TileX, TileZ, ocean, 82,
                out _, out _),
            "pure ocean does not spend a world-generator preview");
        int[] inland = Enumerable.Repeat(120, 64).ToArray();
        c.False(LodSilhouetteAcceleratorSampling.TryCoastPreview(TileX, TileZ, inland, 82,
                out _, out _),
            "confident inland terrain does not spend a preview");
        int[] coast = Enumerable.Repeat(82, 64).ToArray();
        coast[9] = 84;
        c.True(LodSilhouetteAcceleratorSampling.TryCoastPreview(TileX, TileZ, coast, 82,
                out int coastCx, out int coastCz)
                && coastCx >= TileX * 16 && coastCx < TileX * 16 + 16
                && coastCz >= TileZ * 16 && coastCz < TileZ * 16 + 16,
            "a coast or low dry lake candidate receives one in-tile engine preview");
    }

    /// <summary>
    /// The error brake counts only errors logged while previews wait on the generator, never the
    /// mod's own lines, and trips once at its threshold (Session 93: bodanboys logged 99 and 144
    /// such errors before its stalls; test2 none).
    /// </summary>
    static void WorldgenErrorBrake(Check c)
    {
        var brake = new LodWorldgenErrorBrake("[dodenslandscapes]");
        brake.Observe(Vintagestory.API.Common.EnumLogType.Error, "Exception: {0}", "before any preview");
        c.Eq(0, brake.ErrorsDuringPreviews, "an error with no previews outstanding does not count");

        brake.SetPreviewsOutstanding(4);
        brake.Observe(Vintagestory.API.Common.EnumLogType.Warning, "a warning");
        brake.Observe(Vintagestory.API.Common.EnumLogType.Error, "[dodenslandscapes] one of our own lines");
        c.Eq(0, brake.ErrorsDuringPreviews, "warnings and the mod's own errors do not count");

        brake.Observe(Vintagestory.API.Common.EnumLogType.Error, "Exception: {0}",
            "System.IndexOutOfRangeException: Index was outside the bounds of the array.\n   at TerraPrety.Rivers.CoastMap.GenLayer");
        brake.Observe(Vintagestory.API.Common.EnumLogType.Fatal, "a fatal line");
        c.False(brake.Tick(), "below the threshold the brake holds off");
        brake.Observe(Vintagestory.API.Common.EnumLogType.Error, "a third error");
        c.True(brake.Tick(), "the brake trips on the tick the threshold is reached");
        c.True(brake.Tripped && !brake.Tick(), "and stays tripped, reporting it once");
        c.True(brake.FirstError != null
                && brake.FirstError.StartsWith("Exception: System.IndexOutOfRangeException", StringComparison.Ordinal)
                && !brake.FirstError.Contains('\n'),
            "the first counted error is kept, formatted, on one line");
    }

    static void PreviewsStayFewPerRegion(Check c)
    {
        string builder = Source("src", "Silhouette", "LodSilhouetteBuilder.cs");
        c.Eq(4, LodSilhouetteBuilder.MaxPeeksInFlight,
            "at most four previews wait on the generator, so a stop leaves little behind");
        c.True(builder.Contains("if (!useAccelerator && TileHasHeights(tileKey)) continue;",
                StringComparison.Ordinal)
                && builder.Contains("!claimedTiles.Add(tileKey)", StringComparison.Ordinal),
            "the preview-only path keeps one preview per unexplored region and never duplicates claimed work");
        c.True(Regex.IsMatch(builder, @"void EnsureListening\(\)[\s\S]*?sapi\.Logger\.EntryAdded \+= logWatcher;"),
            "the error brake reads the server log only once someone asks for silhouettes");
        c.True(Regex.IsMatch(builder, @"void StopListening\(\)[\s\S]*?sapi\.Logger\.EntryAdded -= logWatcher;")
                && Regex.IsMatch(builder, @"public void Dispose\(\)[\s\S]*?sapi\.Logger\.EntryAdded -= logWatcher;"),
            "and stops reading it when nobody asks, and at shutdown");
        c.True(builder.Contains("bool previewsAvailable = admission.IsOpen && !errorBrake.Tripped;",
                StringComparison.Ordinal)
                && builder.Contains("while (previewsAvailable && peeks < allowance", StringComparison.Ordinal),
            "a tripped brake stops probes and previews while the independent accelerator may continue");
    }

    /// <summary>
    /// An older copy of a tile (the stored one) fills what a newer copy lacks and never
    /// overrides it from the same source; a snapshot is independent of later changes.
    /// </summary>
    static void TileMergeAndSnapshot(Check c)
    {
        int cx = TileX * 16, cz = TileZ * 16;
        var older = new LodSilhouetteTile(TileX, TileZ, revision: 40);
        older.SetChunk(cx, cz, HeightMap((_, _) => 70), EnumSilhouetteOrigin.Captured);
        older.SetChunk(cx + 1, cz, HeightMap((_, _) => 71), EnumSilhouetteOrigin.Preview);
        older.SetChunk(cx + 2, cz, HeightMap((_, _) => 72), EnumSilhouetteOrigin.Preview);

        var newer = new LodSilhouetteTile(TileX, TileZ);
        newer.SetChunk(cx, cz, HeightMap((_, _) => 90), EnumSilhouetteOrigin.Preview);
        newer.SetChunk(cx + 1, cz, HeightMap((_, _) => 91), EnumSilhouetteOrigin.Preview);
        newer.SetChunk(cx + 3, cz, HeightMap((_, _) => 93), EnumSilhouetteOrigin.Captured);

        c.True(newer.MergeFrom(older), "merging an older copy that knows more changes the tile");
        c.True(newer.TryGetHeight(0, 0, out ushort better) && better == 70
                && newer.OriginAt(0, 0) == EnumSilhouetteOrigin.Captured,
            "a cell the older copy knows from a better source takes it");
        c.True(newer.TryGetHeight(8, 0, out ushort same) && same == 91,
            "where both know a cell from the same source, the newer height stands");
        c.True(newer.TryGetHeight(16, 0, out ushort onlyOlder) && onlyOlder == 72,
            "a cell only the older copy knows is taken");
        c.True(newer.TryGetHeight(24, 0, out ushort onlyNewer) && onlyNewer == 93,
            "a cell only the newer copy knows is kept");
        c.Eq(4 * 64, newer.KnownCells, "merged cells are counted once");
        c.Eq(older.Revision + 1, newer.Revision, "the revision passes the older copy's, so it never goes back");
        c.False(newer.MergeFrom(older), "merging the same copy again changes nothing");
        c.Eq(older.Revision + 1, newer.Revision, "no change, no new revision");
        c.Throws<ArgumentException>(() => newer.MergeFrom(new LodSilhouetteTile(TileX + 1, TileZ)),
            "only copies of the same tile merge");

        LodSilhouetteTile copy = newer.Snapshot();
        newer.SetChunk(cx + 5, cz, HeightMap((_, _) => 95), EnumSilhouetteOrigin.Preview);
        c.False(copy.TryGetHeight(40, 0, out _), "a snapshot does not see later changes");
        c.Eq(4 * 64, copy.KnownCells, "a snapshot keeps the count it was taken with");
        c.Eq(older.Revision + 1, copy.Revision, "and the revision");
    }

    static bool WaitForIndex(LodSilhouetteStore store, out HashSet<long> keys)
    {
        long deadline = Environment.TickCount64 + 5000;
        while (Environment.TickCount64 < deadline)
        {
            if (store.TryTakeIndex(out keys)) return true;
            Thread.Sleep(2);
        }
        keys = new HashSet<long>();
        return false;
    }

    static LodSilhouetteStoredTile? WaitForLoad(LodSilhouetteStore store)
    {
        long deadline = Environment.TickCount64 + 5000;
        while (Environment.TickCount64 < deadline)
        {
            if (store.TryTakeLoaded(out LodSilhouetteStoredTile result)) return result;
            Thread.Sleep(2);
        }
        return null;
    }

    static void RunSql(string path, string sql)
    {
        var options = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = path, Pooling = false };
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection(options.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// The tile store keeps tiles across sessions. A tile saved before a close is listed and
    /// read back after reopening; a later save merges into the stored row rather than replacing
    /// it; a row that does not decode reads as nothing; a store of another format is emptied.
    /// </summary>
    static void StoreKeepsTilesAcrossSessions(Check c)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vh-silhouette-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "world-silhouette-server.db");
        int cx = TileX * 16, cz = TileZ * 16;
        var logger = new CaptureLogger();
        try
        {
            using (var store = new LodSilhouetteStore(path, logger))
            {
                c.True(WaitForIndex(store, out HashSet<long> keys) && keys.Count == 0, "a new store lists no tiles");
                var first = new LodSilhouetteTile(TileX, TileZ);
                first.SetChunk(cx, cz, HeightMap((_, _) => 80), EnumSilhouetteOrigin.Preview);
                c.True(store.Save(first.Snapshot()), "a save is accepted");
            }

            using (var store = new LodSilhouetteStore(path, logger))
            {
                c.True(WaitForIndex(store, out HashSet<long> keys)
                        && keys.SetEquals(new[] { LodSilhouetteTile.KeyOf(TileX, TileZ) }),
                    "a reopened store lists the tile saved before it closed");

                // Rebuilt this session without reading the stored copy first: the write must merge.
                var second = new LodSilhouetteTile(TileX, TileZ);
                second.SetChunk(cx + 1, cz, HeightMap((_, _) => 81), EnumSilhouetteOrigin.Captured);
                store.Save(second.Snapshot());
                long deadline = Environment.TickCount64 + 5000;
                while (store.Saved < 1 && Environment.TickCount64 < deadline) Thread.Sleep(2);

                c.True(store.TryRequestLoad(TileX, TileZ), "a load is accepted");
                LodSilhouetteTile? merged = WaitForLoad(store)?.Tile;
                c.True(merged != null && merged.TryGetHeight(0, 0, out ushort kept) && kept == 80
                        && merged.TryGetHeight(8, 0, out ushort added) && added == 81,
                    "a later save merges into the stored row instead of replacing it");

                c.True(store.TryRequestLoad(TileX + 5, TileZ), "a load of a tile never stored is accepted");
                LodSilhouetteStoredTile? none = WaitForLoad(store);
                c.True(none != null && none.Value.Tile == null, "a tile the store never held reads as nothing");
            }

            RunSql(path, "INSERT OR REPLACE INTO Tile (TX, TZ, Revision, Data, ModifiedMs) VALUES (1, 2, 1, x'0102', 0);");
            using (var store = new LodSilhouetteStore(path, logger))
            {
                WaitForIndex(store, out _);
                store.TryRequestLoad(1, 2);
                LodSilhouetteStoredTile? broken = WaitForLoad(store);
                c.True(broken != null && broken.Value.Tile == null && store.Undecodable == 1,
                    "a row that does not decode reads as nothing, and is counted");
            }

            RunSql(path, "UPDATE Meta SET Value = '0' WHERE Key = 'SchemaVersion';");
            using (var store = new LodSilhouetteStore(path, logger))
            {
                c.True(WaitForIndex(store, out HashSet<long> keys) && keys.Count == 0,
                    "a store written in another format is emptied when opened");
                c.False(store.OpenFailed, "and still opens");
            }
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// P5's client cache is lazy, supplies a drawable tile before a network answer, and yields to
    /// the exact server reply even if the server rebuilt its store and restarted at revision one.
    /// Closing the switch flushes and closes the cache; merely configuring an off client creates
    /// no file.
    /// </summary>
    static void ClientTilesPersistAcrossRejoin(Check c)
    {
        string dir = Path.Combine(Path.GetTempPath(), "vh-silhouette-client-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string coldPath = Path.Combine(dir, "off-silhouette.db");
        string path = Path.Combine(dir, "world-silhouette.db");
        int cx = TileX * 16, cz = TileZ * 16;
        long key = LodSilhouetteTile.KeyOf(TileX, TileZ);
        int earlyTileX = TileX + 1, earlyCx = earlyTileX * 16;
        long earlyKey = LodSilhouetteTile.KeyOf(earlyTileX, TileZ);
        var logger = new CaptureLogger();
        try
        {
            var oldTile = new LodSilhouetteTile(TileX, TileZ);
            oldTile.SetChunk(cx, cz, HeightMap((_, _) => 140), EnumSilhouetteOrigin.Preview);
            oldTile = LodSilhouetteTile.Decode(TileX, TileZ, 7, oldTile.Encode())!;
            using (var seed = new LodSilhouetteStore(path, logger, mergeStoredRows: false))
            {
                WaitForIndex(seed, out _);
                c.True(seed.Save(oldTile.Snapshot()), "the earlier client's tile is queued for persistence");
            }

            bool available = true;
            long session = 0;
            var requested = new List<long>();
            using (var client = new LodSilhouetteClient(logger, () => available,
                (on, _, id) =>
                {
                    if (on) session = id;
                    return true;
                },
                (keys, _) =>
                {
                    requested.AddRange(keys);
                    return true;
                }))
            {
                client.SetStorePath(coldPath);
                client.Pump(new LodWorld(), TileX * LodSilhouetteTile.TileBlocks,
                    TileZ * LodSilhouetteTile.TileBlocks, 110);
                c.False(File.Exists(coldPath),
                    "an off client does not create or open its configured silhouette store");

                available = false;
                client.SetEnabled(true);
                client.Pump(new LodWorld(), TileX * LodSilhouetteTile.TileBlocks,
                    TileZ * LodSilhouetteTile.TileBlocks, 110);
                c.False(client.StoreOpen || File.Exists(coldPath),
                    "an enabled client does not open a store when the server does not advertise silhouettes");
                client.SetEnabled(false);

                client.SetStorePath(null);
                available = true;
                client.SetEnabled(true);
                var world = new LodWorld();
                client.Pump(world, TileX * LodSilhouetteTile.TileBlocks,
                    TileZ * LodSilhouetteTile.TileBlocks, 110);

                var earlyTile = new LodSilhouetteTile(earlyTileX, TileZ);
                earlyTile.SetChunk(earlyCx, cz, HeightMap((_, _) => 95), EnumSilhouetteOrigin.Captured);
                client.OnTileArrived(new AssistSilhouetteTile
                {
                    TileX = earlyTileX,
                    TileZ = TileZ,
                    Key = earlyKey,
                    Revision = 3,
                    Payload = earlyTile.Encode(),
                    SessionId = 0,
                });
                long deadline = Environment.TickCount64 + 5000;
                while (client.TilesReceived == 0 && Environment.TickCount64 < deadline)
                {
                    client.Pump(world, TileX * LodSilhouetteTile.TileBlocks,
                        TileZ * LodSilhouetteTile.TileBlocks, 110);
                    Thread.Sleep(2);
                }
                c.Eq(1, client.TileCount,
                    "a server tile may arrive before LevelFinalize supplies the client store path");

                client.SetStorePath(path);
                deadline = Environment.TickCount64 + 5000;
                while (client.TileCount < 2 && Environment.TickCount64 < deadline)
                {
                    client.Pump(world, TileX * LodSilhouetteTile.TileBlocks,
                        TileZ * LodSilhouetteTile.TileBlocks, 110);
                    Thread.Sleep(2);
                }
                c.Eq(2, client.TileCount, "a persisted client tile is held before the server sends it again");
                c.Eq(1, client.TilesLoadedFromStore, "the instant-rejoin tile is identified as a local read");
                c.True(client.StoreOpen, "the enabled, advertised feature owns an open client store");

                client.OnManifestArrived(new AssistSilhouetteManifest
                {
                    Sequence = 0,
                    Last = true,
                    SessionId = session,
                    Keys = new[] { key },
                    Revisions = new[] { 1 },
                });
                deadline = Environment.TickCount64 + 5000;
                while (!requested.Contains(key) && Environment.TickCount64 < deadline)
                {
                    client.Pump(world, TileX * LodSilhouetteTile.TileBlocks,
                        TileZ * LodSilhouetteTile.TileBlocks, 110);
                    Thread.Sleep(2);
                }
                c.True(requested.Contains(key),
                    "a higher persisted revision does not hide a server whose revision sequence restarted");

                var current = new LodSilhouetteTile(TileX, TileZ);
                current.SetChunk(cx, cz, HeightMap((_, _) => 80), EnumSilhouetteOrigin.Captured);
                client.OnTileArrived(new AssistSilhouetteTile
                {
                    TileX = TileX,
                    TileZ = TileZ,
                    Key = key,
                    Revision = 1,
                    Payload = current.Encode(),
                    SessionId = session,
                });
                int receivedBeforeReplacement = client.TilesReceived;
                deadline = Environment.TickCount64 + 5000;
                while (client.TilesReceived == receivedBeforeReplacement && Environment.TickCount64 < deadline)
                {
                    client.Pump(world, TileX * LodSilhouetteTile.TileBlocks,
                        TileZ * LodSilhouetteTile.TileBlocks, 110);
                    Thread.Sleep(2);
                }
                c.Eq(receivedBeforeReplacement + 1, client.TilesReceived,
                    "the current server answer replaces the persisted copy");

                client.SetEnabled(false);
                c.False(client.StoreOpen, "switching silhouettes off closes the client store");
                c.Eq(0, client.TileCount, "switching silhouettes off drops persisted tiles from RAM too");
            }

            using (var reopened = new LodSilhouetteStore(path, logger, mergeStoredRows: false))
            {
                c.True(WaitForIndex(reopened, out HashSet<long> keys) && keys.Contains(key),
                    "the server replacement remains indexed after the client closes");
                c.True(reopened.TryRequestLoad(TileX, TileZ), "the replaced client tile can be read back");
                LodSilhouetteTile? stored = WaitForLoad(reopened)?.Tile;
                c.True(stored != null && stored.Revision == 1
                        && stored.TryGetHeight(0, 0, out ushort height) && height == 80,
                    "client persistence keeps the server's exact lower-revision answer, not a merge");
                c.True(reopened.TryRequestLoad(earlyTileX, TileZ),
                    "a tile received before the store path existed can be read back");
                LodSilhouetteTile? earlyStored = WaitForLoad(reopened)?.Tile;
                c.True(earlyStored != null && earlyStored.Revision == 3
                        && earlyStored.TryGetHeight(0, 0, out ushort earlyHeight) && earlyHeight == 95,
                    "opening the client store backfills authoritative tiles already held in memory");
            }
        }
        finally
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    static void StoredTilesAreReadBeforePreviewing(Check c)
    {
        string builder = Source("src", "Silhouette", "LodSilhouetteBuilder.cs");
        string assist = Source("src", "Net", "LodAssistServerSystem.cs");
        c.True(Regex.IsMatch(builder,
                @"if \(!TileReady\(tileKey\)\)[\s\S]*?return EnumProbeStep\.Paused;[\s\S]*?Probe\(cx, cz\);"),
            "a tile's stored copy is read back before anything in it is previewed");
        c.True(builder.Contains("if (store != null && storedBeforeSession == null) return;", StringComparison.Ordinal),
            "nothing is previewed until the store has said which tiles it holds");
        c.True(assist.Contains("GameWorldSave += OnSilhouettesWorldSave", StringComparison.Ordinal)
                && assist.Contains("void OnSilhouettesWorldSave() => silhouettes?.SaveDirty();", StringComparison.Ordinal),
            "changed tiles are written at every world save");
        c.True(Regex.IsMatch(builder, @"public void Dispose\(\)[\s\S]*?SaveDirty\(\);\s*store\?\.Dispose\(\);"),
            "shutdown saves what changed before it closes the store");
        c.True(Regex.IsMatch(assist, @"storePath != null && File\.Exists\(storePath\)\s*\?\s*OpenSilhouetteStore\(storePath\)")
                && Regex.IsMatch(builder, @"if \(store == null && openStore != null\)\s*\{[^}]*store = openStore\(\);"),
            "a world that has never used silhouettes gets no tile store file until a player asks for them");
    }

    /// <summary>
    /// Silence from the world-generation thread pauses new preview work and never stops it for
    /// the session (0.5.4-dev.31). Players on heavy modpacks saw previews stop at every login:
    /// one chunk-thread tick serves one preview, then up to 30 generation steps, so a healthy
    /// tick can outlast the 20 s window.
    /// </summary>
    static void PreviewAdmission(Check c)
    {
        long t;
        var idle = new LodPreviewAdmission();
        for (t = 0; t < 60_000; t += 50) idle.Tick(t);
        c.True(idle.IsOpen && idle.Pauses == 0, "silence with nothing asked of the generator is not a pause");

        var answering = new LodPreviewAdmission();
        long asked = answering.Issued();
        for (t = 0; t < 120_000; t += 50)
        {
            if (t % 15_000 == 0 && t > 0) { answering.Answered(asked, t); asked = answering.Issued(); }
            answering.Tick(t);
        }
        c.Eq(0, answering.Pauses, "a generator that answers every 15 s never pauses admission");

        // A heavy modpack: four previews out, one answered per 21 s chunk-thread tick.
        var heavy = new LodPreviewAdmission();
        var batch = new long[4];
        for (int i = 0; i < 4; i++) batch[i] = heavy.Issued();
        int paused = 0, checks = 0, reopened = 0;
        long reopenedAt = -1;
        for (t = 0; t <= 200_000; t += 50)
        {
            if (t > 0 && t % 21_000 == 0 && t / 21_000 <= 4) heavy.Answered(batch[t / 21_000 - 1], t);
            LodAdmissionEvent e = heavy.Tick(t);
            if (e == LodAdmissionEvent.Paused) paused++;
            if (e == LodAdmissionEvent.CheckDue) checks++;
            if (e == LodAdmissionEvent.Reopened && reopenedAt < 0) { reopened++; reopenedAt = t; }
        }
        c.Eq(1, paused, "a 21 s tick pauses admission once; the rest of that batch is exempt after reopening");
        c.Eq(LodPreviewAdmission.SilenceMs, heavy.PausedAtMs, "after 20 s of silence, not before");
        c.Eq(1, reopened, "and admission reopens");
        c.Eq(0, checks, "answers during the cooldown make a recovery check unnecessary");
        c.Eq(LodPreviewAdmission.SilenceMs + LodPreviewAdmission.BaseCooldownMs, reopenedAt,
            "admission reopens when the 30 s cooldown ends");
        c.True(heavy.IsOpen && heavy.OutstandingCount == 0, "previews are not stopped for the session");

        // Sol's P1: one preview of a batch answers, then the generator freezes in ordinary
        // generation with no new work submitted. The rest of the batch is still owed.
        var frozen = new LodPreviewAdmission();
        long one = frozen.Issued();
        for (int i = 0; i < 3; i++) frozen.Issued();
        LodAdmissionEvent last = LodAdmissionEvent.None;
        for (t = 0; t <= 60_000 && last == LodAdmissionEvent.None; t += 50)
        {
            if (t == 5_000) frozen.Answered(one, t);
            last = frozen.Tick(t);
        }
        c.Eq(LodAdmissionEvent.Paused, last, "one answer does not excuse the others in the batch");
        c.Eq(25_000L, frozen.PausedAtMs, "the pause comes 20 s after that answer");

        // G273: the only preview out was dropped by the engine; nothing else is asked. The
        // recovery check reopens admission, and the dropped preview no longer holds it shut.
        var dropped = new LodPreviewAdmission();
        dropped.Issued();
        var events = new List<(long, LodAdmissionEvent)>();
        for (t = 0; t <= 600_000; t += 50)
        {
            LodAdmissionEvent e = dropped.Tick(t);
            if (e != LodAdmissionEvent.None) events.Add((t, e));
            if (e == LodAdmissionEvent.CheckDue) dropped.CheckSubmitted(t);
            if (dropped.CheckOutstanding && t >= 50_100) dropped.CheckAnswered(t);
        }
        c.Eq(1, dropped.Pauses, "a dropped preview pauses admission once, not every cooldown");
        c.Eq(1, dropped.ChecksSent, "one recovery check");
        c.True(events.Count == 3 && events[0].Item2 == LodAdmissionEvent.Paused
                && events[1] == (50_000, LodAdmissionEvent.CheckDue)
                && events[2].Item2 == LodAdmissionEvent.Reopened && events[2].Item1 <= 50_150,
            "pause at 20 s, check when the cooldown ends at 50 s, reopen as soon as it answers");
        c.True(dropped.IsOpen && dropped.OutstandingCount == 1,
            "the dropped preview, still outstanding, does not hold admission shut");
        long fresh = dropped.Issued();
        for (; t <= 625_000; t += 50) dropped.Tick(t);
        c.Eq(2, dropped.Pauses, "but work submitted after reopening is owed again");
        dropped.Answered(fresh, t);

        // A recovery check that is never answered is charged once, and no second one is sent.
        var deaf = new LodPreviewAdmission();
        deaf.Issued();
        int timedOut = 0;
        for (t = 0; t <= 1_200_000; t += 50)
        {
            LodAdmissionEvent e = deaf.Tick(t);
            if (e == LodAdmissionEvent.CheckDue) deaf.CheckSubmitted(t);
            if (e == LodAdmissionEvent.CheckTimedOut) timedOut++;
        }
        c.Eq(1, deaf.ChecksSent, "at most one recovery check is outstanding across cooldowns");
        c.Eq(1, timedOut, "an unanswered check is charged once");
        c.Eq(1, deaf.FailedRecoveries, "one failed recovery");
        c.Eq(2 * LodPreviewAdmission.BaseCooldownMs, deaf.CooldownMs, "which doubles the cooldown");
        c.False(deaf.IsOpen, "with nothing heard, admission stays paused");
        deaf.CheckAnswered(t);
        LodAdmissionEvent late = LodAdmissionEvent.None;
        for (; t <= 1_201_000 && late == LodAdmissionEvent.None; t += 50) late = deaf.Tick(t);
        c.Eq(LodAdmissionEvent.Reopened, late, "its late answer reopens admission");

        // Failed recoveries are forgiven after five minutes open.
        long forgiveAt = t + LodPreviewAdmission.ForgiveAfterOpenMs;
        for (; t <= forgiveAt + 100; t += 50) deaf.Tick(t);
        c.Eq(0, deaf.FailedRecoveries, "five minutes open resets the cooldown to 30 s");

        var retiring = new LodPreviewAdmission();
        long expired = retiring.Issued();
        retiring.Retired(expired);
        for (t = 0; t <= 60_000; t += 50) retiring.Tick(t);
        c.True(retiring.IsOpen && retiring.OutstandingCount == 0, "a preview the builder gave up on is not owed");

        var gap = new LodPreviewAdmission();
        gap.Issued();
        for (t = 0; t <= 15_000; t += 50) gap.Tick(t);
        t += 6_000; // a save or a hitch: the builder itself did not run
        for (; t <= 40_000; t += 50) gap.Tick(t);
        c.True(gap.IsOpen, "a gap between builder ticks restarts the count instead of charging the generator");
        for (; t <= 42_000; t += 50) gap.Tick(t);
        c.False(gap.IsOpen, "silence after the gap still counts");

        // The queue: identity, one retry after expiry, then the position is let go.
        var queue = new LodPreviewQueue();
        queue.Enqueue(new LodPreviewCandidate(3, 4));
        c.True(queue.TryIssueNext(0, 1, out LodPreviewAttempt first), "a waiting candidate is issued");
        var givenUp = new List<(int, int)>();
        var recheck = new List<LodPreviewCandidate>();
        c.Eq(0, queue.Expire(LodPreviewQueue.ExpiryMs, recheck, givenUp), "not expired at exactly five minutes");
        c.Eq(1, queue.Expire(LodPreviewQueue.ExpiryMs + 1, recheck, givenUp), "expired after");
        c.True(givenUp.Count == 0 && recheck.Count == 1 && recheck[0] == new LodPreviewCandidate(3, 4, 1, true)
                && queue.PendingCount == 0 && queue.Retried == 1,
            "a first expiry is handed back to be checked for existence again, not previewed straight away");
        queue.Enqueue(new LodPreviewCandidate(3, 4, Retries: 1, Checked: true)); // checked: still missing
        c.True(queue.TryIssueNext(400_000, 2, out LodPreviewAttempt retry) && retry.Retries == 1
                && retry.Attempt != first.Attempt, "the retry is a new attempt of the same candidate");
        c.False(queue.TryLand(3, 4, first.Attempt), "the first attempt's late callback does not land the retry");
        c.Eq(1, queue.InFlightCount, "the retry is still in flight");
        queue.Expire(400_000 + LodPreviewQueue.ExpiryMs + 1, recheck, givenUp);
        c.True(givenUp.Count == 1 && givenUp[0] == (3, 4) && queue.PendingCount == 0 && queue.GivenUp == 1,
            "a second expiry is terminal and handed back for release");

        queue.Enqueue(new LodPreviewCandidate(5, 6));
        queue.Enqueue(new LodPreviewCandidate(7, 8));
        c.True(queue.TryIssueNext(0, 3, out LodPreviewAttempt landed) && queue.TryLand(5, 6, landed.Attempt),
            "an answer for the attempt in flight lands");
        var drained = new List<(int, int)>();
        queue.DrainPending(drained);
        c.True(drained.Count == 1 && drained[0] == (7, 8) && queue.PendingCount == 0,
            "draining hands every waiting candidate back for release");

        // Sol: with a generator that answers existence checks only every 25 s, re-checking on
        // every reopening could keep a candidate cycling between check and queue forever.
        queue.Enqueue(new LodPreviewCandidate(1, 1));
        queue.Enqueue(new LodPreviewCandidate(2, 2, Checked: true));
        var recheckOnReopen = new List<LodPreviewCandidate>();
        queue.TakeUnchecked(recheckOnReopen);
        c.True(recheckOnReopen.Count == 1 && recheckOnReopen[0] == new LodPreviewCandidate(1, 1, 0, true)
                && queue.PendingCount == 1, "reopening re-checks only candidates not checked since a pause");
        queue.Enqueue(recheckOnReopen[0]); // its check answered "missing" during the next pause
        recheckOnReopen.Clear();
        queue.TakeUnchecked(recheckOnReopen);
        c.True(recheckOnReopen.Count == 0 && queue.PendingCount == 2,
            "a candidate already re-checked stays queued for its preview on the next reopening");
        c.True(queue.TryIssueNext(0, 10, out LodPreviewAttempt sent) && sent.Cx == 2
                && queue.TryIssueNext(0, 11, out LodPreviewAttempt sentToo) && sentToo.Cx == 1,
            "and both are previewed in order");

        // dev.32: the engine serves our previews first in, first out, so a younger one coming
        // back proves every older one still in flight was dropped (G273).
        var fifo = new LodPreviewQueue();
        fifo.Enqueue(new LodPreviewCandidate(10, 0));
        fifo.Enqueue(new LodPreviewCandidate(11, 0, Retries: 1));
        fifo.Enqueue(new LodPreviewCandidate(12, 0));
        fifo.Enqueue(new LodPreviewCandidate(13, 0));
        fifo.TryIssueNext(0, 100, out _);
        fifo.TryIssueNext(0, 101, out _);
        fifo.TryIssueNext(0, 102, out _);
        fifo.TryIssueNext(0, 103, out _);
        c.True(fifo.TryLand(10, 0, 100), "the oldest lands normally");
        var dropRetry = new List<LodPreviewCandidate>();
        var dropLater = new List<LodPreviewCandidate>();
        var dropGivenUp = new List<(int, int)>();
        var dropRetired = new List<long>();
        c.Eq(0, fifo.TakeDropped(100, dropRetry, dropLater, dropGivenUp, dropRetired), "nothing older than the oldest");
        c.Eq(2, fifo.TakeDropped(103, dropRetry, dropLater, dropGivenUp, dropRetired),
            "attempt 103 landing proves 101 and 102 were dropped");
        c.True(dropRetired.Count == 2 && dropRetired.Contains(101) && dropRetired.Contains(102)
                && fifo.InFlightCount == 1 && fifo.TryLand(13, 0, 103),
            "only the older attempts are retired; the landing one is untouched");
        c.True(dropRetry.Count == 2 && dropRetry.All(r => r.Checked && r.Drops == 1)
                && dropRetry.Exists(r => r.Cx == 11 && r.Retries == 1) && dropGivenUp.Count == 0,
            "a drop is retried at once, keeping the expiry retry and counting the drop");

        // A stale (expired, then re-issued) answer also proves ordering, for lower numbers only.
        var stale = new LodPreviewQueue();
        stale.Enqueue(new LodPreviewCandidate(20, 0));
        stale.Enqueue(new LodPreviewCandidate(21, 0));
        stale.TryIssueNext(0, 5, out _);
        stale.TryIssueNext(0, 9, out _);
        dropRetry.Clear(); dropRetired.Clear();
        c.True(!stale.TryLand(30, 0, 7) && stale.TakeDropped(7, dropRetry, dropLater, dropGivenUp, dropRetired) == 1
                && dropRetired.Count == 1 && dropRetired[0] == 5 && stale.InFlightCount == 1,
            "a stale answer retires only attempts older than itself");

        // Sol: a player standing still through repeated drops still gets the tile. Three quick
        // drops send the candidate for one delayed re-check; only three more let it go.
        var stubborn = new LodPreviewQueue();
        var candidate = new LodPreviewCandidate(40, 0);
        int delayedAt = 0, letGo = 0;
        long number = 1;
        for (int i = 0; i < 2 * LodPreviewQueue.MaxDrops + 1 && letGo == 0; i++)
        {
            stubborn.Enqueue(candidate);
            stubborn.Enqueue(new LodPreviewCandidate(41, i));
            stubborn.TryIssueNext(0, number++, out _);
            stubborn.TryIssueNext(0, number, out _);
            dropRetry.Clear(); dropLater.Clear(); dropGivenUp.Clear();
            stubborn.TryLand(41, i, number);
            stubborn.TakeDropped(number++, dropRetry, dropLater, dropGivenUp, dropRetired);
            if (dropGivenUp.Count > 0) letGo = i + 1;
            else if (dropLater.Count > 0) { delayedAt = i + 1; candidate = dropLater[0]; }
            else candidate = dropRetry[0];
        }
        c.Eq(LodPreviewQueue.MaxDrops, delayedAt, "the third quick drop schedules a delayed re-check, not a release");
        c.Eq(2 * LodPreviewQueue.MaxDrops, letGo, "only three more drops after it let the position go");

        // An expiry keeps the drop count, so the cap holds across one.
        var mixed = new LodPreviewQueue();
        mixed.Enqueue(new LodPreviewCandidate(50, 0, Drops: 2));
        mixed.TryIssueNext(0, 1, out _);
        var expiredRetry = new List<LodPreviewCandidate>();
        mixed.Expire(LodPreviewQueue.ExpiryMs + 1, expiredRetry, dropGivenUp);
        c.True(expiredRetry.Count == 1 && expiredRetry[0].Drops == 2 && expiredRetry[0].Retries == 1,
            "an expiry retry keeps the candidate's drop count");
    }

    static void GeneratorSilencePausesTheBuilder(Check c)
    {
        string builder = Source("src", "Silhouette", "LodSilhouetteBuilder.cs");
        c.True(builder.Contains("GeneratorAnswered(sequence);", StringComparison.Ordinal)
                && builder.Contains("GeneratorAnswered(attempt);", StringComparison.Ordinal),
            "both the probe callback and the preview landing tell admission the generator answered");
        c.True(builder.Contains("bool previewsAvailable = admission.IsOpen && !errorBrake.Tripped;",
                StringComparison.Ordinal)
                && builder.Contains("ProbeNext(demand, previewsAvailable)", StringComparison.Ordinal),
            "a paused generator holds probes and previews while the independent accelerator may continue");
        c.True(Regex.IsMatch(builder, @"void Tick\(\)\s*\{[^}]*WatchGenerator\(now\);"),
            "the builder watches the generator on every tick");
        Match watch = Regex.Match(builder, @"void WatchGenerator\(long now\)(.*?)\n    \}", RegexOptions.Singleline);
        c.True(watch.Success && !watch.Groups[1].Value.Contains("SendMessage", StringComparison.Ordinal)
                && !watch.Groups[1].Value.Contains("Clear()", StringComparison.Ordinal),
            "a pause posts nothing in chat and drops no planned work");
        c.True(Regex.IsMatch(builder, @"else if \(listening && !errorBrake\.Tripped && AnyDemandCovers\(tileKey\)\)\s*\{[^}]*previews\.Enqueue\(candidate\);"),
            "a missing column found during a pause is kept for previewing after it");
        Match queuePreview = Regex.Match(builder, @"bool QueuePreview\(int cx, int cz, bool onlyIfEmpty\)(.*?)\n    \}",
            RegexOptions.Singleline);
        c.True(queuePreview.Success && !Regex.IsMatch(queuePreview.Groups[1].Value, @"\bProbe\(")
                && queuePreview.Groups[1].Value.Contains("deferredProbes.Enqueue(new LodPreviewCandidate(cx, cz));",
                    StringComparison.Ordinal),
            "an accelerator request never reaches the engine directly: it waits for IssueWork's gates");
        c.True(builder.Contains("foreach (LodPreviewCandidate retry in retries) deferredProbes.Enqueue(retry);",
                StringComparison.Ordinal)
                && builder.Contains("previews.Enqueue(candidate);", StringComparison.Ordinal),
            "an expired preview is checked for existence again before it is previewed once more");
        c.True(Regex.IsMatch(builder, @"&& later\.DueMs <= now\)\s*\{\s*delayedProbes\.Dequeue\(\);\s*"
                + @"if \(AnyDemandCovers\(TileKeyOfChunk\(later\.Candidate\.Cx, later\.Candidate\.Cz\)\)\)\s*"
                + @"deferredProbes\.Enqueue\(later\.Candidate\);"),
            "a candidate dropped three times is checked again once its wait is over, while someone still needs it");
        c.True(Regex.IsMatch(builder, @"case LodAdmissionEvent\.Reopened:(?:(?!break;)[\s\S])*RecheckHeldPreviews\(\);"),
            "previews held through a pause are checked for existence again on reopening");
        c.True(Regex.IsMatch(builder,
                @"&& previews\.PendingCount < MaxPeeksInFlight && !budget\.Expired\s+&& deferredProbes\.TryDequeue")
                && Regex.IsMatch(builder,
                @"&& previews\.PendingCount < MaxPeeksInFlight && !budget\.Expired\s+&& coastProbes\.TryDequeue"),
            "deferred checks share the preview backlog limit, so optional coast work cannot crowd out new tiles");
        int discovery = builder.IndexOf("// Then probe further out, players in turn.", StringComparison.Ordinal);
        int coastDrain = builder.IndexOf("&& coastProbes.TryDequeue", StringComparison.Ordinal);
        int requiredDrain = builder.IndexOf("&& deferredProbes.TryDequeue", StringComparison.Ordinal);
        c.True(requiredDrain > 0 && discovery > requiredDrain && coastDrain > discovery,
            "required deferred checks first, then discovery, then coastline refinements with what is left");
        Match queueCoast = Regex.Match(builder, @"bool QueuePreview\(int cx, int cz, bool onlyIfEmpty\)(.*?)\n    \}",
            RegexOptions.Singleline);
        c.True(queueCoast.Success && !queueCoast.Groups[1].Value.Contains("admission.IsOpen", StringComparison.Ordinal)
                && queueCoast.Groups[1].Value.Contains("else coastProbes.Enqueue(new LodPreviewCandidate(cx, cz));",
                    StringComparison.Ordinal),
            "a coastline refinement asked for during a pause is kept, not lost for good");
        c.True(Regex.IsMatch(builder,
                @"GeneratorAnswered\(attempt\);\s*(//[^\n]*\n\s*)*RetireDroppedBefore\(attempt\);[\s\S]*?else if \(heights == null\)"),
            "every answer, even an empty or stale one, retires older dropped previews before anything returns early");
        c.True(builder.Contains("attempted.Remove(LodColumnMap.Key(cx, cz));", StringComparison.Ordinal),
            "a released position can be discovered again");
        c.True(Regex.IsMatch(builder, @"BrakeOnErrors\(\);\s*WatchGenerator\(now\);")
                && builder.Contains("if (!errorBrake.Tripped) SubmitRecoveryCheck(now);", StringComparison.Ordinal),
            "no recovery check is sent once the error brake has tripped, nor on the tick it trips");
        c.True(builder.Contains("while (probes < MaxProbeIssuesPerTick && idle < demandOrder.Count && !budget.Expired)",
                StringComparison.Ordinal)
                && builder.Contains("|| previews.PendingCount >= MaxPeeksInFlight))", StringComparison.Ordinal),
            "a full preview queue holds only engine probes, never the accelerator");
    }

    static ushort[] HeightMap(Func<int, int, int> height)
    {
        var map = new ushort[LodSilhouetteTile.HeightMapLength];
        for (int z = 0; z < LodSilhouetteTile.ChunkBlocks; z++)
            for (int x = 0; x < LodSilhouetteTile.ChunkBlocks; x++)
                map[z * LodSilhouetteTile.ChunkBlocks + x] = (ushort)height(x, z);
        return map;
    }

    static void TileCellMapping(Check c)
    {
        var tile = new LodSilhouetteTile(TileX, TileZ);
        int cx = TileX * 16 + 5, cz = TileZ * 16 + 12;
        ushort[] map = HeightMap((x, z) => 1000 + x + 32 * z);
        c.True(tile.SetChunk(cx, cz, map, EnumSilhouetteOrigin.Preview), "a new chunk changes the tile");
        c.Eq(64, tile.KnownCells, "one chunk fills its 8x8 cells");
        c.Eq(1, tile.Revision, "the first change is revision 1");

        bool allMatch = true;
        for (int j = 0; j < 8; j++)
        {
            for (int i = 0; i < 8; i++)
            {
                bool known = tile.TryGetHeight(5 * 8 + i, 12 * 8 + j, out ushort h);
                allMatch &= known && h == map[j * 4 * 32 + i * 4]
                    && tile.OriginAt(5 * 8 + i, 12 * 8 + j) == EnumSilhouetteOrigin.Preview;
            }
        }
        c.True(allMatch, "each cell takes the height at its minimum corner (Farseer's sampling)");
        c.False(tile.TryGetHeight(6 * 8, 12 * 8, out _), "the neighbouring chunk's cells stay unknown");
        c.Eq(LodWorld.SectionKey(3, TileX, TileZ), tile.Key, "a tile is keyed by its L3 section key");
        c.Eq((TileX, TileZ), LodSilhouetteTile.TileOfChunk(cx, cz), "a chunk maps to the tile that holds it");
        c.Throws<ArgumentOutOfRangeException>(
            () => tile.SetChunk(TileX * 16 + 16, cz, map, EnumSilhouetteOrigin.Preview),
            "a chunk outside the tile is refused");

        double expected = 0;
        for (int k = 0; k < 64; k++) expected += map[k / 8 * 4 * 32 + k % 8 * 4];
        expected /= 64;
        c.True(tile.TryChunkMean(5, 12, out double mean) && Math.Abs(mean - expected) < 1e-9,
            "a chunk mean is the mean of its known cells");
        c.False(tile.TryChunkMean(4, 12, out _), "a chunk with no data has no mean");
    }

    static void TileSourceOrder(Check c)
    {
        int cx = TileX * 16, cz = TileZ * 16;
        ushort[] low = HeightMap((_, _) => 70), mid = HeightMap((_, _) => 80), high = HeightMap((_, _) => 90);
        var tile = new LodSilhouetteTile(TileX, TileZ);
        tile.SetChunk(cx, cz, low, EnumSilhouetteOrigin.Accelerator);
        c.Eq((0, 0, 64), (tile.CapturedCells, tile.PreviewCells, tile.AcceleratorCells),
            "a tile caches accelerator source counts as cells arrive");
        c.True(tile.SetChunk(cx, cz, high, EnumSilhouetteOrigin.Preview),
            "a preview replaces an accelerator sample");
        c.Eq((0, 64, 0), (tile.CapturedCells, tile.PreviewCells, tile.AcceleratorCells),
            "source-count caches follow a better-source replacement");
        c.Eq(EnumSilhouetteOrigin.Preview, tile.OriginAt(0, 0), "the cell now holds the preview");
        int revision = tile.Revision;
        c.False(tile.SetChunk(cx, cz, low, EnumSilhouetteOrigin.Accelerator),
            "an accelerator sample never replaces a preview");
        c.False(tile.SetChunk(cx, cz, high, EnumSilhouetteOrigin.Preview),
            "the same preview again changes nothing");
        c.Eq(revision, tile.Revision, "no change, no new revision");
        c.True(tile.SetChunk(cx, cz, mid, EnumSilhouetteOrigin.Captured), "captured terrain replaces a preview");
        c.Eq((64, 0, 0), (tile.CapturedCells, tile.PreviewCells, tile.AcceleratorCells),
            "captured source-count caches replace preview counts in constant time");
        c.False(tile.SetChunk(cx, cz, high, EnumSilhouetteOrigin.Preview),
            "a preview never replaces captured terrain");
        c.True(tile.TryGetHeight(0, 0, out ushort h) && h == 80, "captured heights are kept");
        c.Eq(64, tile.KnownCells, "replacing cells does not count them twice");
    }

    static void TileRoundTrip(Check c)
    {
        var tile = new LodSilhouetteTile(TileX, TileZ);
        tile.SetChunk(TileX * 16 + 4, TileZ * 16 + 4,
            HeightMap((x, z) => 60 + (x * 7 + z * 3) % 200), EnumSilhouetteOrigin.Preview);
        tile.SetChunk(TileX * 16 + 15, TileZ * 16,
            HeightMap((x, z) => 300 + x - z), EnumSilhouetteOrigin.Captured);
        byte[] payload = tile.Encode();
        LodSilhouetteTile? back = LodSilhouetteTile.Decode(TileX, TileZ, 7, payload);
        c.True(back != null, "an encoded tile decodes");
        if (back == null) return;
        c.Eq(tile.KnownCells, back.KnownCells, "known cells survive the round trip");
        c.Eq((tile.CapturedCells, tile.PreviewCells, tile.AcceleratorCells),
            (back.CapturedCells, back.PreviewCells, back.AcceleratorCells),
            "cached source counts survive the round trip without a client-thread rescan");
        c.Eq(7, back.Revision, "the decoded revision is the message's");

        bool same = true;
        for (int z = 0; z < LodSilhouetteTile.CellsPerEdge; z++)
        {
            for (int x = 0; x < LodSilhouetteTile.CellsPerEdge; x++)
            {
                bool a = tile.TryGetHeight(x, z, out ushort ha), b = back.TryGetHeight(x, z, out ushort hb);
                same &= a == b && ha == hb && tile.OriginAt(x, z) == back.OriginAt(x, z);
            }
        }
        c.True(same, "every cell's origin and height survive the round trip");

        LodSilhouetteTile? empty = LodSilhouetteTile.Decode(1, 2, 0, new LodSilhouetteTile(1, 2).Encode());
        c.True(empty != null && empty.KnownCells == 0, "an empty tile round-trips");
        c.True(payload.Length < 2048, $"a sparse tile stays small on the wire ({payload.Length} bytes)");
    }

    static byte[] Deflated(byte format, byte[] body)
    {
        using var output = new MemoryStream();
        output.WriteByte(format);
        using (var deflate = new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true))
            deflate.Write(body, 0, body.Length);
        return output.ToArray();
    }

    static byte[] Concat(params byte[][] parts) => parts.SelectMany(part => part).ToArray();

    static byte[] StatesWithKnown(int known)
    {
        var states = new byte[LodSilhouetteTile.CellCount / 4];
        for (int cell = 0; cell < known; cell++)
            states[cell >> 2] |= (byte)(2 << ((cell & 3) * 2));
        return states;
    }

    static void TileRejectsBadPayloads(Check c)
    {
        var tile = new LodSilhouetteTile(TileX, TileZ);
        tile.SetChunk(TileX * 16, TileZ * 16, HeightMap((_, _) => 100), EnumSilhouetteOrigin.Preview);
        byte[] good = tile.Encode();
        byte v = LodSilhouetteTile.FormatVersion;

        var cases = new List<(string Name, byte[]? Payload)>
        {
            ("null", null),
            ("empty", Array.Empty<byte>()),
            ("format byte only", new[] { v }),
            ("unknown format", Concat(new byte[] { 2 }, good[1..])),
            ("truncated", good[..(good.Length / 2)]),
            ("not deflate", new byte[] { v, 1, 2, 3, 4, 5, 6, 7, 8 }),
            ("states only, heights missing", Deflated(v, StatesWithKnown(3))),
            ("one height short", Deflated(v, Concat(StatesWithKnown(3), new byte[] { 1, 0, 2, 0 }))),
            ("trailing byte", Deflated(v, Concat(StatesWithKnown(1), new byte[] { 1, 0, 9 }))),
            ("oversized body", Deflated(v,
                new byte[LodSilhouetteTile.CellCount / 4 + 2 * LodSilhouetteTile.CellCount + 64])),
        };
        foreach ((string name, byte[]? payload) in cases)
        {
            LodSilhouetteTile? decoded = null;
            c.NoThrow(() => decoded = LodSilhouetteTile.Decode(TileX, TileZ, 1, payload),
                "decoding " + name + " does not throw");
            c.True(decoded == null, "decoding " + name + " is refused");
        }
        c.True(LodSilhouetteTile.Decode(TileX, TileZ, 1,
                Deflated(v, Concat(StatesWithKnown(1), new byte[] { 1, 0 }))) is { KnownCells: 1 },
            "a hand-built one-cell tile is accepted, so the refusals above are not refusing everything");
    }

    /// <summary>A tile's 3x3 neighbourhood as the fill and the mesher read it, indexed [z, x].</summary>
    static LodSilhouetteTile?[,] Neighbourhood(Func<int, int, LodSilhouetteTile?> tileAt, int centreX, int centreZ)
    {
        var hood = new LodSilhouetteTile?[LodSilhouetteFill.NeighbourhoodTiles, LodSilhouetteFill.NeighbourhoodTiles];
        for (int dz = -1; dz <= 1; dz++)
            for (int dx = -1; dx <= 1; dx++)
                hood[dz + 1, dx + 1] = tileAt(centreX + dx, centreZ + dz);
        return hood;
    }

    static LodSilhouetteTile FullTile(int tileX, int tileZ, int height)
    {
        var tile = new LodSilhouetteTile(tileX, tileZ);
        ushort[] map = HeightMap((_, _) => height);
        for (int cz = 0; cz < LodSilhouetteTile.ChunksPerEdge; cz++)
            for (int cx = 0; cx < LodSilhouetteTile.ChunksPerEdge; cx++)
                tile.SetChunk(tileX * 16 + cx, tileZ * 16 + cz, map, EnumSilhouetteOrigin.Captured);
        return tile;
    }

    /// <summary>
    /// A deterministic scatter over the 4x4 tiles around the fixture tile: about one chunk in
    /// eight known, and one tile missing entirely.
    /// </summary>
    static Dictionary<(int, int), LodSilhouetteTile> SparseWorld()
    {
        var world = new Dictionary<(int, int), LodSilhouetteTile>();
        for (int tz = TileZ - 1; tz <= TileZ + 2; tz++)
        {
            for (int tx = TileX - 1; tx <= TileX + 2; tx++)
            {
                if ((tx * 7 + tz * 3) % 5 == 1) continue;
                var tile = new LodSilhouetteTile(tx, tz);
                for (int cz = 0; cz < LodSilhouetteTile.ChunksPerEdge; cz++)
                {
                    for (int cx = 0; cx < LodSilhouetteTile.ChunksPerEdge; cx++)
                    {
                        int hash = tx * 73856093 ^ tz * 19349663 ^ cx * 83492791 ^ cz * 2654435;
                        if ((hash & 7) != 0) continue;
                        int ground = 100 + (hash >> 3 & 63);
                        tile.SetChunk(tx * 16 + cx, tz * 16 + cz, HeightMap((x, z) => ground + (x ^ z) % 5),
                            EnumSilhouetteOrigin.Preview);
                    }
                }
                world[(tx, tz)] = tile;
            }
        }
        return world;
    }

    static void FillFromKnownCells(Check c)
    {
        int stride = LodSilhouetteTile.CellsPerEdge + 1;
        c.Eq(LodSilhouetteTile.CellsPerEdge, 1 << (LodSilhouetteFill.Levels - 1),
            "the fill's top level holds one cell per tile");

        var one = new LodSilhouetteTile(TileX, TileZ);
        one.SetChunk(TileX * 16 + 4, TileZ * 16 + 4, HeightMap((x, z) => 100 + x + z), EnumSilhouetteOrigin.Preview);
        LodSilhouetteTile?[,] alone = Neighbourhood((x, z) => x == TileX && z == TileZ ? one : null, TileX, TileZ);
        float[] filled = LodSilhouetteFill.FillCentre(alone);
        bool kept = true;
        for (int j = 0; j < 8; j++)
        {
            for (int i = 0; i < 8; i++)
            {
                one.TryGetHeight(32 + i, 32 + j, out ushort h);
                kept &= filled[(32 + j) * stride + 32 + i] == h;
            }
        }
        c.True(kept, "known cells keep their own heights exactly");
        c.True(filled.All(h => !float.IsNaN(h)), "one known chunk fills its whole tile and the closing edges");
        c.True(filled.All(h => h >= 100 && h <= 100 + 28 + 28), "filled heights stay within the known ones");
        c.SeqEq(filled, LodSilhouetteFill.FillCentre(alone), "the same data fills the same way twice");
        c.True(LodSilhouetteFill.FillCentre(new LodSilhouetteTile?[3, 3]).All(float.IsNaN),
            "with nothing known, nothing is filled");

        var west = new LodSilhouetteTile(TileX - 1, TileZ);
        west.SetChunk((TileX - 1) * 16 + 15, TileZ * 16 + 8, HeightMap((_, _) => 150), EnumSilhouetteOrigin.Captured);
        float[] beside = LodSilhouetteFill.FillCentre(
            Neighbourhood((x, z) => x == TileX - 1 && z == TileZ ? west : null, TileX, TileZ));
        c.Near(150, beside[64 * stride], 1e-3, "an empty tile takes a known neighbour's heights at their border");
        c.True(float.IsNaN(beside[64 * stride + LodSilhouetteTile.CellsPerEdge]),
            "and they stop before the tile beyond, rather than spreading without limit");

        c.True(LodSilhouetteField.IsLatticeChunk(LodSilhouetteField.LatticeChunkOfNode(625),
                LodSilhouetteField.LatticeChunkOfNode(2000))
            && !LodSilhouetteField.IsLatticeChunk(16000, 16004), "lattice chunks sit at 4 mod 8");
        c.Eq(7, LodSilhouetteField.NodeOfLatticeChunk(LodSilhouetteField.LatticeChunkOfNode(7)),
            "a node and its lattice chunk convert both ways");
        c.Eq(9, LodSilhouetteField.TilesReading(TileX, TileZ).Distinct().Count(),
            "a tile's heights reach its own mesh and its eight neighbours'");
    }

    static void MeshMatchesAcrossTileBorders(Check c)
    {
        const int sea = 110;
        Dictionary<(int, int), LodSilhouetteTile> world = SparseWorld();
        LodSilhouetteTile? At(int x, int z) => world.GetValueOrDefault((x, z));
        LodSilhouetteMeshArrays? left = LodSilhouetteField.BuildMesh(
            Neighbourhood(At, TileX, TileZ), LodSilhouetteCoverage.Empty, sea);
        LodSilhouetteMeshArrays? right = LodSilhouetteField.BuildMesh(
            Neighbourhood(At, TileX + 1, TileZ), LodSilhouetteCoverage.Empty, sea);
        LodSilhouetteMeshArrays? below = LodSilhouetteField.BuildMesh(
            Neighbourhood(At, TileX, TileZ + 1), LodSilhouetteCoverage.Empty, sea);
        c.True(left != null && right != null && below != null, "tiles with known cells around them mesh");
        if (left == null || right == null || below == null) return;

        int verts = LodSilhouetteField.DefaultQuadsPerEdge + 1;
        bool eastWest = true, northSouth = true;
        for (int k = 0; k < verts; k++)
        {
            eastWest &= left.Xyz[(k * verts + verts - 1) * 3 + 1] == right.Xyz[k * verts * 3 + 1];
            northSouth &= left.Xyz[((verts - 1) * verts + k) * 3 + 1] == below.Xyz[k * 3 + 1];
        }
        c.True(eastWest, "neighbouring tiles agree on every vertex of their shared east-west border");
        c.True(northSouth, "neighbouring tiles agree on every vertex of their shared north-south border");

        float[] filled = LodSilhouetteFill.FillCentreFeathered(
            Neighbourhood(At, TileX, TileZ),
            LodSilhouetteField.FeatherRadiusFor(LodSilhouetteField.DefaultHillSoftness),
            LodSilhouetteField.FeatherStrengthFor(LodSilhouetteField.DefaultHillSoftness));
        int stride = LodSilhouetteTile.CellsPerEdge + 1;
        int step = LodSilhouetteTile.CellsPerEdge / LodSilhouetteField.DefaultQuadsPerEdge;
        bool direct = true;
        for (int b = 1; b < verts - 1; b++)
        {
            for (int a = 1; a < verts - 1; a++)
            {
                float h = filled[b * step * stride + a * step];
                float expected = float.IsNaN(h) ? sea : Math.Max(h, sea);
                direct &= left.Xyz[(b * verts + a) * 3 + 1] == expected;
            }
        }
        c.True(direct, "an interior mesh vertex takes the gently feathered height of its cell, clamped to sea level");
    }

    static void FeatherSoftensPeaks(Check c)
    {
        var world = new Dictionary<(int, int), LodSilhouetteTile>();
        for (int tz = TileZ - 1; tz <= TileZ + 1; tz++)
            for (int tx = TileX - 1; tx <= TileX + 1; tx++)
                world[(tx, tz)] = FullTile(tx, tz, 100);
        world[(TileX, TileZ)].SetCell(64, 64, 220, EnumSilhouetteOrigin.Captured);
        LodSilhouetteTile?[,] neighbourhood = Neighbourhood(
            (x, z) => world.GetValueOrDefault((x, z)), TileX, TileZ);
        float[] raw = LodSilhouetteFill.FillCentre(neighbourhood);
        float[] feathered = LodSilhouetteFill.FillCentreFeathered(neighbourhood,
            LodSilhouetteField.FeatherRadiusFor(LodSilhouetteField.DefaultHillSoftness),
            LodSilhouetteField.FeatherStrengthFor(LodSilhouetteField.DefaultHillSoftness));
        float[] softest = LodSilhouetteFill.FillCentreFeathered(neighbourhood,
            LodSilhouetteField.FeatherRadiusFor(1f), LodSilhouetteField.FeatherStrengthFor(1f));
        int stride = LodSilhouetteTile.CellsPerEdge + 1;
        int peak = 64 * stride + 64;
        c.True(feathered[peak] < raw[peak] && feathered[peak] > 100,
            "render-only feathering rounds an isolated hard peak without flattening it");
        c.True(feathered[peak + 1] > raw[peak + 1],
            "the removed peak height feathers into its immediate skyline instead of disappearing");
        c.True(softest[peak] < feathered[peak],
            "the hill-softness dial has a visibly stronger rolling-hill endpoint");
    }

    static void CapturedHeightsReachTiles(Check c)
    {
        string pipeline = Source("src", "Lod", "LodPipeline.cs");
        string capture = Source("src", "Net", "LodServerCaptureSystem.cs");
        string assist = Source("src", "Net", "LodAssistServerSystem.cs");
        string builder = Source("src", "Silhouette", "LodSilhouetteBuilder.cs");
        c.True(Regex.IsMatch(pipeline,
                @"public bool CaptureColumn\([\s\S]*?PreviewHeightsCaptured[\s\S]*?WorldGenTerrainHeightMap[\s\S]*?return true;"),
            "a previewed column's worldgen heights are offered as its capture job is created");
        c.True(Regex.IsMatch(capture,
                @"if \(Config\.SilhouettesEnabled\(sapi\.Server\.IsDedicated\)\)\s*\{[^}]*PreviewHeightsCaptured ="),
            "the pipeline's height hook is attached only while the server offers silhouettes");
        c.True(Regex.IsMatch(assist,
                @"if \(!config\.SilhouetteHeightsKept\(sapi\.Server\.IsDedicated, measuring\)\)[\s\S]*?return;[\s\S]*?ChunkColumnLoaded \+= OnColumnLoadedForSilhouettes"),
            "loaded columns' heights are read only while the server keeps silhouette heights");
        c.True(assist.Contains("silhouettesOffered = config.SilhouettesEnabled(sapi.Server.IsDedicated);", StringComparison.Ordinal)
                && assist.Contains("(silhouettesOffered ? LodAssist.FeatureSilhouetteTiles : 0)", StringComparison.Ordinal)
                && Regex.IsMatch(assist, @"if \(silhouettes == null \|\| !silhouettesOffered \|\|"),
            "a server that only measures silhouette heights neither advertises silhouettes nor answers a request");
        c.Eq(1, Regex.Matches(assist, @"GetEnvironmentVariable\(LodServerConfig\.MeasureSilhouettesVariable\)").Count,
            "the measuring switch is read in one place");
        string script = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "scripts", "silhouette-compare.ps1"));
        c.True(script.Contains($"$psi.Environment['{LodServerConfig.MeasureSilhouettesVariable}'] = '1'", StringComparison.Ordinal),
            "the comparison script starts its test server with the measuring switch the server reads");
        c.Eq(1, Regex.Matches(assist, @"ChunkColumnLoaded \+=").Count,
            "the silhouette side subscribes to column loads in one place");
        c.True(builder.Contains("SetChunk(cx, cz, heights, EnumSilhouetteOrigin.Captured)", StringComparison.Ordinal),
            "captured heights enter tiles as captured, the best source");
        c.True(builder.Contains("TileHasHeights(tileKey)", StringComparison.Ordinal),
            "the builder never previews in a tile whose heights it holds");
    }

    static void MeshSeaAndCoverage(Check c)
    {
        const int sea = 110;
        LodSilhouetteTile?[,] deep = Neighbourhood((x, z) => FullTile(x, z, sea - 20), TileX, TileZ);
        LodSilhouetteMeshArrays? flat = LodSilhouetteField.BuildMesh(
            deep, LodSilhouetteCoverage.Empty, sea);
        c.True(flat != null && Enumerable.Range(0, flat.VertexCount).All(v => flat.Xyz[v * 3 + 1] == sea),
            "ground below sea level draws as a flat sea");
        LodSilhouetteMeshArrays? fullFallback = LodSilhouetteField.BuildMesh(
            deep, LodSilhouetteCoverage.Full, sea);
        c.True(fullFallback != null,
            "a data-covered tile keeps fallback geometry until a live replacement owns it");
        c.True(LodSilhouetteField.BuildMesh(new LodSilhouetteTile?[3, 3],
                LodSilhouetteCoverage.Empty, sea) == null,
            "a tile with nothing known around it has no mesh");

        LodSilhouetteCoverage oneCell = LodSilhouetteCoverage.Empty.WithCovered(0, 0);
        LodSilhouetteMeshArrays? cut = LodSilhouetteField.BuildMesh(deep, oneCell, sea,
            quadsPerEdge: LodSilhouetteField.HighQuadsPerEdge);
        int quads = LodSilhouetteField.HighQuadsPerEdge * LodSilhouetteField.HighQuadsPerEdge;
        int quadsPerCellEdge = LodSilhouetteField.CoverageCellBlocks
            / (LodSilhouetteTile.TileBlocks / LodSilhouetteField.HighQuadsPerEdge);
        c.Eq(quads * 6, cut?.IndexCount ?? -1,
            "partial coverage keeps a complete mesh as the cached-terrain underlay");
        c.True(oneCell.Covered(0, 0)
                && !oneCell.Covered(1, 0)
                && !oneCell.Covered(0, 1),
            "the coverage predicate selects exactly its own 32-block chunk footprint");
        LodSilhouetteCoverage anotherCell = LodSilhouetteCoverage.Empty.WithCovered(1, 0);
        LodSilhouetteCoverage bothCells = oneCell.Union(anotherCell);
        c.True(bothCells.Contains(oneCell) && bothCells.Contains(anotherCell)
                && !oneCell.Contains(anotherCell),
            "the live replacement mask can prove every apron dependency before sinking it");
        c.Eq(oneCell, bothCells.Intersect(oneCell),
            "resident footprints can retain exact data-covered cells without claiming neighbours");
        if (cut == null) return;
        int verts = LodSilhouetteField.HighQuadsPerEdge + 1;
        c.Eq((float)sea, cut.Xyz[quadsPerCellEdge * 3 + 1],
            "the underlay keeps Farseer's own broad sampled boundary before the GPU sink");
        c.Eq((float)sea, cut.Xyz[(quadsPerCellEdge + 1) * 3 + 1], "a vertex away from cached terrain does not");
        c.Eq((float)sea, cut.Xyz[(verts * verts - 1) * 3 + 1], "the far corner is untouched");
    }

    static void MeshResolutionsAndUnderlay(Check c)
    {
        const int sea = 110;
        LodSilhouetteTile?[,] deep = Neighbourhood((x, z) => FullTile(x, z, sea - 20), TileX, TileZ);
        LodSilhouetteCoverage covered = LodSilhouetteCoverage.Empty.WithCovered(0, 0);

        LodSilhouetteMeshSet? set = LodSilhouetteField.BuildMeshes(deep, covered, sea);
        c.True(set != null, "a partially covered tile publishes its three resolutions together");
        if (set == null) return;
        c.Eq((16, 8, 4), (set.High.QuadsPerEdge, set.Medium.QuadsPerEdge, set.Low.QuadsPerEdge),
            "the lightweight mesh set contains 32-, 64- and 128-block quads");
        c.True(set.ByteCount > set.High.ByteCount,
            "the upload budget accounts for all three arrays rather than only the selected one");
        c.Eq(covered, set.CoveredCells,
            "the GPU receives the exact cached-cell mask used to shape the frontier");

        foreach (LodSilhouetteMeshArrays mesh in new[] { set.High, set.Medium, set.Low })
        {
            c.Eq((float)sea, mesh.Xyz[1],
                $"the covered interior of the {mesh.QuadsPerEdge}-quad mesh remains safe fallback sea");
            c.Eq(0f, mesh.EdgeDistanceUv[0],
                $"the {mesh.QuadsPerEdge}-quad mesh records zero distance at the cached frontier");
            c.True(mesh.EdgeDistanceUv[^2] > LodSilhouetteField.DefaultUnderlayWidthBlocks,
                $"the {mesh.QuadsPerEdge}-quad mesh records the far corner outside the default apron");
        }
        // The owner's settled edge (2026-10-13): no sink, the narrowest climb. Both are fixed,
        // so a config saved with the old 64/384 defaults draws the same edge as a fresh one.
        c.Eq(0f, LodSilhouetteField.DefaultUnderlayDepthBlocks,
            "the Farseer edge is not sunk below the cached terrain");
        c.Eq(32f, LodSilhouetteField.DefaultUnderlayWidthBlocks,
            "and climbs back over the narrowest width");
        LodSilhouetteSettings oldSave = LodSilhouetteSettings.Default with
        {
            UnderlayDepthBlocks = 64f, UnderlayWidthBlocks = 384f,
        };
        c.Eq((0f, 32f), (oldSave.Normalize().UnderlayDepthBlocks, oldSave.Normalize().UnderlayWidthBlocks),
            "a value stored by an older build is held to the fixed edge");

        var neighbourCoverage = new LodSilhouetteCoverage[3, 3];
        neighbourCoverage[1, 0] = LodSilhouetteCoverage.Full;
        LodSilhouetteMeshSet? besideCache = LodSilhouetteField.BuildMeshes(
            deep, neighbourCoverage, sea);
        c.True(besideCache != null, "an uncovered Farseer tile beside cached terrain still draws");
        if (besideCache != null)
        {
            int middleLeft = LodSilhouetteField.HighQuadsPerEdge / 2
                * (LodSilhouetteField.HighQuadsPerEdge + 1) * 2;
            int middleRight = middleLeft + LodSilhouetteField.HighQuadsPerEdge * 2;
            c.Eq(0f, besideCache.High.EdgeDistanceUv[middleLeft],
                "the Farseer edge begins where the neighbouring cached tile ends");
            c.Eq(512f, besideCache.High.EdgeDistanceUv[middleRight],
                "the far side records its true distance so the live width dial can reshape it");
        }

        c.Eq(LodSilhouetteField.HighQuadsPerEdge,
            LodSilhouetteField.ResolutionFor(1000, 1000, 0.35f),
            "a large on-screen tile selects the high silhouette mesh");
        c.Eq(LodSilhouetteField.MediumQuadsPerEdge,
            LodSilhouetteField.ResolutionFor(1000, 8000, 0.35f),
            "a medium on-screen tile selects the medium silhouette mesh");
        c.Eq(LodSilhouetteField.LowQuadsPerEdge,
            LodSilhouetteField.ResolutionFor(1000, 16000, 0.35f),
            "a small on-screen tile selects the low silhouette mesh");
        c.Eq(LodSilhouetteField.HighQuadsPerEdge,
            LodSilhouetteField.ResolutionFor(1000, 8000, 1f),
            "the sharp end of the dial retains fine distant peaks");
        c.Eq(LodSilhouetteField.LowQuadsPerEdge,
            LodSilhouetteField.ResolutionFor(1000, 8000, 0f),
            "the soft end of the dial chooses the broadest distant samples");
        c.Eq(LodSilhouetteField.LowQuadsPerEdge,
            LodSilhouetteField.ResolutionFor(0, 1),
            "an unavailable screen scale fails to the cheapest mesh");
    }

    static void ZeroApronSkipsCoverageRemeshesAndDistanceScans(Check c)
    {
        c.False(LodSilhouetteField.ApronEnabled(0f), "zero underlay depth disables the edge apron");
        c.False(LodSilhouetteField.ApronEnabled(-5f), "negative underlay depth disables the edge apron");
        c.False(LodSilhouetteField.ApronEnabled(float.NaN), "non-finite underlay depth disables the edge apron");
        c.True(LodSilhouetteField.ApronEnabled(1f), "positive underlay depth enables the edge apron");

        const int sea = 110;
        LodSilhouetteTile?[,] deep = Neighbourhood((x, z) => FullTile(x, z, sea - 20), TileX, TileZ);
        var emptyCoverage = new LodSilhouetteCoverage[3, 3];
        LodSilhouetteMeshSet? flat = LodSilhouetteField.BuildMeshes(deep, emptyCoverage, sea);
        c.True(flat != null, "an empty coverage neighbourhood still builds all three silhouette meshes");
        if (flat != null)
        {
            c.True(flat.CoveredCells.IsEmpty, "empty coverage produces an empty apron mask");
            foreach (LodSilhouetteMeshArrays mesh in new[] { flat.High, flat.Medium, flat.Low })
            {
                bool allMax = true;
                for (int v = 0; v < mesh.VertexCount; v++)
                    if (mesh.EdgeDistanceUv[v * 2] != LodSilhouetteField.MaxUnderlayWidthBlocks)
                    {
                        allMax = false;
                        break;
                    }
                c.True(allMax, $"empty coverage fast-path fills {mesh.QuadsPerEdge}-quad UV with MaxUnderlayWidthBlocks");
            }
        }

        var logger = new CaptureLogger();
        var world = new LodWorld();
        int sectionsPerEdge = LodSilhouetteTile.TileBlocks / LodSection.SectionBlocks;
        double playerX = TileX * (double)LodSilhouetteTile.TileBlocks + 16;
        double playerZ = TileZ * (double)LodSilhouetteTile.TileBlocks + 16;
        long keyA = LodSilhouetteTile.KeyOf(TileX, TileZ);

        using var client = new LodSilhouetteClient(logger, () => true,
            (_, _, _) => true, (_, _) => true);
        c.False(client.ApronActive, "a new silhouette client starts with zero-apron fast-path active");
        client.SetEnabled(true);
        client.Pump(world, playerX, playerZ, sea);

        void DeliverTile(int tx, int tz, int rev, int height)
        {
            var t = new LodSilhouetteTile(tx, tz);
            t.SetChunk(tx * 16, tz * 16, HeightMap((_, _) => height), EnumSilhouetteOrigin.Captured);
            client.OnTileArrived(new AssistSilhouetteTile
            {
                TileX = tx,
                TileZ = tz,
                Key = LodSilhouetteTile.KeyOf(tx, tz),
                Revision = rev,
                Payload = t.Encode(),
                SessionId = 0,
            });
        }

        List<LodSilhouetteClient.MeshResult> WaitUntilQuiet(int minBuilt)
        {
            var results = new List<LodSilhouetteClient.MeshResult>();
            long deadline = Environment.TickCount64 + 5000;
            while ((client.MeshesBuilt < minBuilt || client.PendingMeshes > 0 || client.TilesInFlight > 0)
                && Environment.TickCount64 < deadline)
            {
                client.Pump(world, playerX, playerZ, sea);
                while (client.TryTakeFinished(out LodSilhouetteClient.MeshResult r)) results.Add(r);
                Thread.Sleep(2);
            }
            while (client.TryTakeFinished(out LodSilhouetteClient.MeshResult r)) results.Add(r);
            return results;
        }

        DeliverTile(TileX, TileZ, rev: 1, height: 130);
        DeliverTile(TileX + 1, TileZ, rev: 1, height: 135);
        List<LodSilhouetteClient.MeshResult> initial = WaitUntilQuiet(minBuilt: 2);
        int builtAfterInitial = client.MeshesBuilt;
        c.True(builtAfterInitial >= 2 && client.PendingMeshes == 0,
            "initial silhouette tiles mesh cleanly under zero-apron mode");
        c.True(initial.All(r => r.Meshes != null && r.Meshes.CoveredCells.IsEmpty),
            "zero-apron meshes skip coverage snapshots and carry an empty apron cell mask");

        // Add cached L0 coverage inside TileX,TileZ: must NOT trigger apron-only remeshes at depth 0.
        world.HasDataSet.Add(LodWorld.SectionKey(0, TileX * sectionsPerEdge, TileZ * sectionsPerEdge));
        for (int i = 0; i < 16; i++) client.Pump(world, playerX, playerZ, sea);
        c.Eq(0, client.PendingMeshes, "coverage changes queue no apron-only remeshes when apron depth is zero");
        c.Eq(builtAfterInitial, client.MeshesBuilt, "no silhouette tile remeshes for coverage at zero apron depth");

        // New height data must still remesh the tile and its neighbour.
        DeliverTile(TileX, TileZ, rev: 2, height: 160);
        WaitUntilQuiet(minBuilt: builtAfterInitial + 2);
        int builtAfterHeight = client.MeshesBuilt;
        c.True(builtAfterHeight >= builtAfterInitial + 2,
            "height-driven silhouette updates still remesh the tile and its neighbour at zero apron depth");

        // Enabling a positive apron depth re-arms coverage tracking and remeshes with real apron cells.
        client.SetUnderlayDepthBlocks(32f);
        c.True(client.ApronActive, "positive underlay depth activates apron tracking on the client");
        List<LodSilhouetteClient.MeshResult> apronResults = WaitUntilQuiet(minBuilt: builtAfterHeight + 2);
        int builtAfterApron = client.MeshesBuilt;
        c.True(apronResults.Any(r => r.Key == keyA && r.Meshes != null && !r.Meshes.CoveredCells.IsEmpty),
            "enabling apron depth remeshes tiles with live cached-terrain apron cells");

        // Another coverage change while apron is active must trigger a coverage remesh.
        world.HasDataSet.Add(LodWorld.SectionKey(0, TileX * sectionsPerEdge + 1, TileZ * sectionsPerEdge));
        List<LodSilhouetteClient.MeshResult> coverageUpdate = WaitUntilQuiet(minBuilt: builtAfterApron + 2);
        c.True(client.MeshesBuilt >= builtAfterApron + 2
                && coverageUpdate.Any(r => r.Key == keyA && r.Meshes != null && r.Meshes.CoveredCells.Covered(2, 0)),
            "with positive apron depth, coverage changes still trigger neighbour apron remeshes");

        // Switching back to zero depth disables coverage remeshes again.
        client.SetUnderlayDepthBlocks(0f);
        c.False(client.ApronActive, "setting underlay depth back to zero disables apron tracking");
        int builtBeforeDisableCoverage = client.MeshesBuilt;
        world.HasDataSet.Add(LodWorld.SectionKey(0, TileX * sectionsPerEdge + 2, TileZ * sectionsPerEdge));
        for (int i = 0; i < 16; i++) client.Pump(world, playerX, playerZ, sea);
        c.Eq(0, client.PendingMeshes, "returning to zero depth stops coverage-driven remeshes");
        c.Eq(builtBeforeDisableCoverage, client.MeshesBuilt, "no remesh runs after returning to zero apron depth");
    }

    static void FeatureGate(Check c)
    {
        c.True(LodAssist.SilhouettesAvailable(1, LodAssist.FeatureSilhouetteTiles),
            "an advertised feature on a usable protocol is available");
        c.False(LodAssist.SilhouettesAvailable(0, LodAssist.FeatureSilhouetteTiles),
            "without a usable protocol there are no silhouettes");
        c.False(LodAssist.SilhouettesAvailable(1, LodAssist.FeatureWorldGeneration),
            "a server without the bit is never sent a silhouette request");
    }

    static void ClientSettingsArithmetic(Check c)
    {
        c.Eq(0f, LodSilhouetteFogVolume.LoginFade(0), "no fog at the moment of entering a world");
        c.Eq(0f, LodSilhouetteFogVolume.LoginFade(LodSilhouetteFogVolume.LoginHoldSeconds),
            "nor through the whole hold");
        c.Near(0.5, LodSilhouetteFogVolume.LoginFade(
                LodSilhouetteFogVolume.LoginHoldSeconds + LodSilhouetteFogVolume.LoginFadeSeconds / 2), 1e-4,
            "then it fades in");
        c.Eq(1f, LodSilhouetteFogVolume.LoginFade(60), "and is at full strength after it");
        c.Eq(1f, LodSilhouetteFogVolume.LoginFade(double.NaN), "a broken clock never hides the fog");
        LodSilhouetteSettings defaults = LodSilhouetteSettings.Default;
        c.True(defaults.Enabled && defaults.ReachBlocks == 8192
                && defaults.ReachBlocks == LodPreset.Quality.FarseerReach,
            "a fresh client asks for the Quality preset's 8,192-block silhouette reach");
        c.Eq((2f, 0.75f, 0.70f, 0.5f, 0.25f),
            (defaults.SkyTint, defaults.LightLevelBias, defaults.FadeBias, defaults.OutlineDetail,
                defaults.HillSoftness),
            "and draws the owner's tuned look (2026-10-13)");
        var fresh = new VintageHorizonsConfig();
        c.Eq((8192, 2f, 0.75f, 0.70f),
            (fresh.SilhouetteReachBlocks, fresh.SilhouetteSkyTint, fresh.SilhouetteLightLevelBias,
                fresh.SilhouetteFadeBias),
            "a fresh config file starts from the same values");
        c.Eq(1024, LodSilhouetteSettings.ClampReach(-1),
            "silhouette reach clamps to the 1,024-block floor");
        c.Eq(32768, LodSilhouetteSettings.ClampReach(int.MaxValue),
            "silhouette reach clamps to the shared 32,768-block scale endpoint");
        c.Eq(2560, LodSilhouetteSettings.ClampReach(2700),
            "silhouette reach snaps to 512-block increments");
        c.Eq(4096, LodThresholdScaleLayout.SnapSilhouetteReach(4096),
            "Farseer reach remains independently adjustable inside the cached draw edge");
        c.Eq(256, LodThresholdScaleLayout.SnapDrawDistance(1),
            "the cached distance can sit below Farseer's floor, for a short view distance");
        c.Eq(320, LodThresholdScaleLayout.SnapDrawDistance(300),
            "below 1,024 the cached distance snaps to 64-block increments");
        c.Eq(960, LodThresholdScaleLayout.SnapDrawDistance(970), "up to the last one before 1,024");
        c.Eq(1024, LodThresholdScaleLayout.SnapDrawDistance(1010), "which meets the coarse steps exactly");
        c.Eq(1408, LodThresholdScaleLayout.SnapDrawDistance(1400),
            "above that it snaps to 128-block increments");
        c.Eq(1152, LodThresholdScaleLayout.SnapDrawDistance(1100), "starting straight after 1,024");
        c.Eq(8192, LodThresholdScaleLayout.SnapDrawDistance(8192),
            "and every preset's distance is still a step of the scale");
        c.Eq(32768, LodThresholdScaleLayout.SnapDrawDistance(int.MaxValue),
            "the cached distance clamps to the scale's end");

        LodSilhouetteSettings repaired = (defaults with
        {
            ReachBlocks = int.MaxValue,
            SkyTint = float.NaN,
            TintRed = -1,
            TintStrength = 2,
            LightLevelBias = 0,
            FadeBias = 2,
            GlobeEffect = float.PositiveInfinity,
            UnderlayDepthBlocks = float.NegativeInfinity,
            UnderlayWidthBlocks = float.PositiveInfinity,
            OutlineDetail = float.PositiveInfinity,
            HillSoftness = float.NaN,
            FogStrength = float.NaN,
            FogCoverage = -1,
            FogSpillBlocks = float.PositiveInfinity,
            FogHeightBlocks = -1,
            FogFloorDepthBlocks = float.NaN,
            FogBillowSizeBlocks = float.PositiveInfinity,
            FogDriftSpeed = -1,
            FogLayerDetail = 2,
            FogEdgeSoftness = float.NaN,
        }).Normalize();
        c.Eq(32768, repaired.ReachBlocks, "a hand-edited reach is normalized");
        c.Near(defaults.SkyTint, repaired.SkyTint, 1e-6, "a non-finite dial returns to its default");
        c.Eq((0f, 1f), (repaired.TintRed, repaired.TintStrength),
            "colour settings stay inside their shader range");
        c.Eq((0.51f, 0.95f, defaults.GlobeEffect, defaults.UnderlayDepthBlocks,
                defaults.UnderlayWidthBlocks, defaults.OutlineDetail, defaults.HillSoftness),
            (repaired.LightLevelBias, repaired.FadeBias, repaired.GlobeEffect,
                repaired.UnderlayDepthBlocks, repaired.UnderlayWidthBlocks,
                repaired.OutlineDetail, repaired.HillSoftness),
            "bias, underlay, geometry and softness settings avoid invalid inputs and curves");
        c.Eq((defaults.FogStrength, 0f, defaults.FogSpillBlocks,
                LodSilhouetteFogVolume.MinHeightBlocks, defaults.FogFloorDepthBlocks,
                defaults.FogBillowSizeBlocks,
                LodSilhouetteFogVolume.MinDriftSpeed, LodSilhouetteFogVolume.MaxLayerDetail,
                defaults.FogEdgeSoftness),
            (repaired.FogStrength, repaired.FogCoverage, repaired.FogSpillBlocks,
                repaired.FogHeightBlocks, repaired.FogFloorDepthBlocks,
                repaired.FogBillowSizeBlocks, repaired.FogDriftSpeed,
                repaired.FogLayerDetail, repaired.FogEdgeSoftness),
            "all fog dials repair non-finite values and clamp hand-edited config ranges");
        c.False((defaults with { FogEnabled = false }).Normalize().FogEnabled,
            "normalization keeps the seam fog switch off when it was saved off");
        c.True(defaults.FogEnabled, "the seam fog is on by default");
    }

    // 0.5.3-dev.100 (owner's 19:50 shot: the seam fog stayed "supernaturally bright" under overcast and
    // shadows): the fog takes the ground's shade through the Terrain shade dial, default all of it.
    static void FogTakesTerrainShade(Check c)
    {
        LodSilhouetteSettings defaults = LodSilhouetteSettings.Default;
        c.Eq(1f, defaults.FogTerrainShade, "the fog takes all of the ground's shade by default");
        c.Eq(0f, (defaults with { FogTerrainShade = -2f }).Normalize().FogTerrainShade, "the dial stays in 0-1");
        c.Eq(1f, (defaults with { FogTerrainShade = float.NaN }).Normalize().FogTerrainShade,
            "a broken saved value falls back to the default");
        c.True(VintageHorizonsConfigDialog.SilhouetteRows.Any(r => r.Key == "sil-fog-terrain-shade"),
            "Terrain shade is a dial on the Seam fog page");
        string fragment = Source("assets", "dodenslandscapes", "shaders", "lodsilhouettefogvolume.fsh");
        string draw = Source("src", "Render", "LodTerrainRenderer.SilhouetteFog.cs");
        c.True(fragment.Contains("outFog.rgb *= vhFogTerrainShade(rayDirection * (fogDepthSum / fogWeightSum));", StringComparison.Ordinal)
                && fragment.Contains("float shade = mix(clearCap, cloudCap, cloudMix);", StringComparison.Ordinal)
                && draw.Contains("ApplyFogTerrainShade(p, cam);", StringComparison.Ordinal)
                && draw.Contains("GL.BindTexture(TextureTarget.Texture2D, textureUnit7);", StringComparison.Ordinal),
            "the march shades its fog as terrain is shaded there, and gives units 5-7 back");
    }

    static string Source(params string[] parts) => File.ReadAllText(
        Path.Combine(new[] { GameAssemblies.RepoRoot, "VintageHorizons" }.Concat(parts).ToArray()));

    static void MessageOrderMatches(Check c)
    {
        static List<string> Order(string source) => Regex.Matches(source, @"RegisterMessageType<(\w+)>\(\)")
            .Select(m => m.Groups[1].Value).ToList();
        List<string> client = Order(Source("src", "Net", "LodAssistClient.cs"));
        List<string> server = Order(Source("src", "Net", "LodAssistServerSystem.cs"));
        c.SeqEq(client, server, "client and server register the assist messages in the same order");
        c.SeqEq(new[]
        {
            "AssistHello", "AssistWelcome", "AssistKeyManifest", "AssistSectionRequest", "AssistSection",
            "AssistWorldGenRequest", "AssistWorldGenStatus", "AssistSilhouetteRequest",
            "AssistSilhouetteManifest", "AssistSilhouetteTileRequest", "AssistSilhouetteTile",
            "AssistImportStatus", "AssistClimateRequest", "AssistClimateReply",
        }, client, "the silhouette messages are appended after the world-generation pair, in the plan's "
            + "order, the 0.5.1 import status after them, and 0.5.3's far climate pair last");
    }

    static void PreviewsNeverReachCapture(Check c)
    {
        string builder = Source("src", "Silhouette", "LodSilhouetteBuilder.cs");
        foreach (string call in new[] { "CaptureColumn(", "QueueColumn(", "LoadChunkColumn", "TryAcquire(" })
            c.False(builder.Contains(call, StringComparison.Ordinal),
                "the silhouette builder never calls " + call.TrimEnd('('));
        c.True(builder.Contains("UntilPass = EnumWorldGenPass.Terrain", StringComparison.Ordinal),
            "silhouette previews stop at the Terrain pass");
    }

    static void UploadedUniformsAreDeclared(Check c)
    {
        string pass = Source("src", "Render", "LodTerrainRenderer.Silhouette.cs")
            + Source("src", "Render", "LodTerrainRenderer.SilhouetteFog.cs");
        List<string> names = Regex.Matches(pass, @"\bp\.Uniform(?:Matrix)?\(""(\w+)""")
            .Select(m => m.Groups[1].Value).Distinct().ToList();
        string engine = Path.Combine(GameAssemblies.GamePath, "assets", "game", "shaderincludes");
        string declared = Source("assets", "dodenslandscapes", "shaders", "lodsilhouette.vsh")
            + Source("assets", "dodenslandscapes", "shaders", "lodsilhouette.fsh")
            + Source("assets", "dodenslandscapes", "shaders", "lodsilhouettefogvolume.vsh")
            + Source("assets", "dodenslandscapes", "shaders", "lodsilhouettefogvolume.fsh")
            + Source("assets", "dodenslandscapes", "shaders", "lodsilhouettefogupsample.vsh")
            + Source("assets", "dodenslandscapes", "shaders", "lodsilhouettefogupsample.fsh")
            + Source("assets", "dodenslandscapes", "shaders", "lodsilhouettefogcomposite.vsh")
            + Source("assets", "dodenslandscapes", "shaders", "lodsilhouettefogcomposite.fsh")
            + Source("assets", "dodenslandscapes", "shaders", "lodsilhouettefogmask.vsh")
            + Source("assets", "dodenslandscapes", "shaders", "lodsilhouettefogmask.fsh")
            + File.ReadAllText(Path.Combine(engine, "fogandlight.vsh"))
            + File.ReadAllText(Path.Combine(engine, "fogandlight.fsh"));
        c.True(names.Count >= 15, $"found the silhouette pass's uniform uploads ({names.Count})");
        List<string> missing = names.Where(name => !Regex.IsMatch(declared, @"uniform\s+\w+\s+" + name + @"\b")).ToList();
        c.SeqEq(Array.Empty<string>(), missing,
            "every uniform the silhouette pass uploads is declared (the engine throws otherwise, G174)");
    }

    static void SamplerLayout(Check c)
    {
        // The installed engine's own include expansion and sampler collector, as in
        // TerrainSamplerChecks: no compile and no GL call is needed to see a unit collision.
        var flags = BindingFlags.NonPublic | BindingFlags.Static;
        FieldInfo includes = typeof(ShaderRegistry).GetField("includes", flags)!;
        MethodInfo expand = typeof(ShaderRegistry).GetMethod("HandleIncludes", flags)!;
        MethodInfo collect = typeof(ShaderProgram).GetMethod("collectUniformNames",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        object? previous = includes.GetValue(null);
        var sources = new Dictionary<string, string>();
        foreach (string directory in new[]
        {
            Path.Combine(GameAssemblies.GamePath, "assets", "game", "shaderincludes"),
            Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes", "shaderincludes"),
        })
            foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                sources[Path.GetFileName(file)] = File.ReadAllText(file);

        try
        {
            includes.SetValue(null, sources);
            var program = new ShaderProgram();
            var names = new HashSet<string>();
            foreach (string stage in new[] { "vsh", "fsh" })
            {
                string code = (string)expand.Invoke(null,
                    [program, Source("assets", "dodenslandscapes", "shaders", "lodsilhouette." + stage), null])!;
                collect.Invoke(program, [code, names]);
            }
            c.True(program.textureLocations.ContainsKey("sky") && program.textureLocations.ContainsKey("glow"),
                "the silhouette program samples the engine's sky and glow");
            LodTerrainSamplerLayout.Configure(program);
            c.Eq(program.textureLocations.Count, program.textureLocations.Values.Distinct().Count(),
                "the silhouette program has no sampler aliases after layout configuration");
            // A unit number is held to the combined limit, 48 at the least on OpenGL 3.3.
            // The 16 a fragment stage is promised counts samplers it actually reads.
            c.True(program.textureLocations.Values.All(unit => unit < 48),
                "the silhouette program stays within the baseline combined-unit limit");
            foreach (var binding in LodTerrainSamplerLayout.Bindings)
                if (program.textureLocations.TryGetValue(binding.Name, out int unit))
                    c.Eq(binding.Unit, unit, "the silhouette program binds " + binding.Name + " where the terrain programs do");
        }
        finally
        {
            includes.SetValue(null, previous);
        }

        string pass = Source("src", "Render", "LodTerrainRenderer.Silhouette.cs").Replace("\r\n", "\n");
        c.True(pass.Contains("bool terrainOk = silhouetteProg.Compile();", StringComparison.Ordinal)
                && pass.Contains("bool fogOk = silhouetteFogVolumeProg.Compile();",
                    StringComparison.Ordinal)
                && pass.Contains("if (terrainOk) LodTerrainSamplerLayout.Configure(silhouetteProg);",
                    StringComparison.Ordinal),
            "both silhouette programs compile and the sampler-using terrain program is configured before use");
    }

    static void OffStateIsTheOldBehaviour(Check c)
    {
        string renderer = Source("src", "Render", "LodTerrainRenderer.cs");
        string pass = Source("src", "Render", "LodTerrainRenderer.Silhouette.cs");
        c.True(Regex.IsMatch(renderer,
                @"Math\.Max\(LodFarDistance\.RequiredProjection\(EffectiveFarDistance\),\s*SilhouetteProjectionDistance\)"),
            "the far plane takes the larger of the cached and the silhouette extents");
        c.True(Regex.IsMatch(pass, @"SilhouetteProjectionDistance\s*=>[^;]*Enabled: true[^;]*: 0f;"),
            "the silhouette extent is zero unless silhouettes are on and drawing");
        c.True(pass.Contains("if (!silhouetteShaderWanted) return;", StringComparison.Ordinal),
            "the silhouette program is never compiled until silhouettes are first switched on");
    }

    static void P4RenderingAndSettingsWiring(Check c)
    {
        string client = Source("src", "Silhouette", "LodSilhouetteClient.cs");
        string field = Source("src", "Silhouette", "LodSilhouetteField.cs");
        string pass = Source("src", "Render", "LodTerrainRenderer.Silhouette.cs")
            + Source("src", "Render", "LodTerrainRenderer.SilhouetteCoverage.cs");
        string renderer = Source("src", "Render", "LodTerrainRenderer.cs");
        string waterDepth = Source("src", "Render", "LodTerrainRenderer.WaterDepth.cs");
        string fogPass = Source("src", "Render", "LodTerrainRenderer.SilhouetteFog.cs");
        string fogVolume = Source("src", "Render", "LodSilhouetteFogVolume.cs");
        string vertex = Source("assets", "dodenslandscapes", "shaders", "lodsilhouette.vsh");
        string fragment = Source("assets", "dodenslandscapes", "shaders", "lodsilhouette.fsh");
        string inputs = Source("assets", "dodenslandscapes", "shaderincludes", "lodfragmentinputs.fsh");
        string finish = Source("assets", "dodenslandscapes", "shaderincludes", "lodsurfacefinish.fsh");
        string color = Source("assets", "dodenslandscapes", "shaderincludes", "lodsilhouettecolor.fsh");
        string fogVertex = Source("assets", "dodenslandscapes", "shaders", "lodsilhouettefogvolume.vsh");
        string fogFragment = Source("assets", "dodenslandscapes", "shaders", "lodsilhouettefogvolume.fsh");
        string dialog = Source("src", "Gui", "VintageHorizonsConfigDialog.cs");
        string scale = Source("src", "Gui", "LodThresholdScaleElement.cs");
        string mod = Source("src", "VintageHorizonsModSystem.cs")
            + Source("src", "VintageHorizonsModSystem.Silhouettes.cs");

        c.True(field.Contains("BuildMeshes", StringComparison.Ordinal)
                && field.Contains("HighQuadsPerEdge = 16", StringComparison.Ordinal)
                && field.Contains("MediumQuadsPerEdge = 8", StringComparison.Ordinal)
                && field.Contains("LowQuadsPerEdge = 4", StringComparison.Ordinal),
            "Farseer builds lightweight 16, 8 and 4-quad tile meshes");
        c.True(!client.Contains("CaptureAnchors", StringComparison.Ordinal)
                && !client.Contains("DirtyAnchorNeighbours", StringComparison.Ordinal)
                && !field.Contains("TryJoinAnchor", StringComparison.Ordinal),
            "Farseer no longer copies or chases exact cached-terrain edge heights");
        c.True(pass.Contains("LodSilhouetteField.ResolutionFor(", StringComparison.Ordinal)
                && pass.Contains("ScreenBlockScale", StringComparison.Ordinal)
                && pass.Contains("SilhouetteOutlineDetail", StringComparison.Ordinal)
                && pass.Contains("mesh.At(draw.Resolution)", StringComparison.Ordinal)
                && pass.Contains("silhouetteFrustum.BoxInView", StringComparison.Ordinal),
            "the draw pass frustum-culls and chooses one of three meshes from screen scale and the geometry dial");

        c.True(fragment.Contains("if (vhSilhouetteReplaced(replacementCell)) discard;",
                    StringComparison.Ordinal)
                && fragment.Contains("tilePos", StringComparison.Ordinal)
                && fragment.Contains("replacementCells0", StringComparison.Ordinal)
                && pass.Contains("SilhouetteStableReplacementCoverage", StringComparison.Ordinal)
                && pass.Contains("liveMeshStats.TryGetValue(key", StringComparison.Ordinal)
                && pass.Contains("Add(mesh.FogHeightHash);", StringComparison.Ordinal)
                && pass.Contains("resident.OpaqueGroundCoverage.Covered", StringComparison.Ordinal)
                && pass.Contains("level <= LodWorld.MaxLevel", StringComparison.Ordinal)
                && pass.Contains("readinessMask.ColumnHasReady", StringComparison.Ordinal)
                && !renderer.Contains("AddSilhouetteLodReplacements(recorded)", StringComparison.Ordinal)
                && field.Contains("CoveredCells = coveredCells", StringComparison.Ordinal),
            "Farseer yields exact 32-block cells to stable installed ground and refreshes fog when seam heights change");
        c.True(fragment.Contains("dFdx(worldPos.xyz)", StringComparison.Ordinal)
                && fragment.Contains("directionalShade", StringComparison.Ordinal)
                && fragment.Contains("depthShade", StringComparison.Ordinal)
                && vertex.Contains("horizonDepth", StringComparison.Ordinal),
            "Farseer separates overlapping ridges with camera-independent slope and depth contrast");
        c.True(waterDepth.Contains("PrepareSilhouetteFrame();", StringComparison.Ordinal)
                && pass.Contains("silhouetteSeamMask.SetTile(", StringComparison.Ordinal)
                && pass.Contains("QueueSilhouetteFogVolume(silhouettes.ReachBlocks, SilhouetteFogHeightAtGrid);", StringComparison.Ordinal)
                && !renderer.Contains("DrawSilhouetteFogVolume();", StringComparison.Ordinal)
                && fogPass.Contains("LodSilhouetteFogVolume.Build(", StringComparison.Ordinal)
                && fogPass.Contains("silhouetteFogBuildTask = Task.Run", StringComparison.Ordinal)
                && pass.Contains("PublishSilhouetteFogVolume()",
                    StringComparison.Ordinal)
                && fogPass.Contains("SilhouetteFogAfterOitOrder = 1.0", StringComparison.Ordinal)
                && fogPass.Contains("EnumRenderStage.AfterOIT", StringComparison.Ordinal)
                && renderer.Contains("RegisterSilhouetteFogStage();", StringComparison.Ordinal)
                && waterDepth.Contains("FinishWaterFrame, 0.99", StringComparison.Ordinal)
                && fogPass.Contains("GL.DepthMask(false);", StringComparison.Ordinal)
                && fogPass.Contains("GL.Enable(EnableCap.Blend);", StringComparison.Ordinal)
                && fogPass.Contains("GL.BlendEquationSeparate(", StringComparison.Ordinal)
                && fogPass.Contains("BlendingFactorSrc.One,", StringComparison.Ordinal)
                && fogPass.Contains("BlendingFactorDest.OneMinusSrcAlpha", StringComparison.Ordinal)
                && !fogPass.Contains("GlToggleBlend(true);", StringComparison.Ordinal)
                && fogPass.Contains("GL.ColorMask(true, true, true, false);", StringComparison.Ordinal)
                && fogPass.Contains(
                    "p.Uniform(\"farViewDistance\", reach);",
                    StringComparison.Ordinal)
                && fogPass.Contains("p.BindTexture2D(\"sceneDepth\"", StringComparison.Ordinal)
                && fogPass.Contains("p.BindTexture2D(\"fogField\"", StringComparison.Ordinal)
                && fogPass.Contains("PixelInternalFormat.Rgba16f", StringComparison.Ordinal)
                && fogPass.Contains("GL.DrawArrays(PrimitiveType.Triangles, 0, 3);",
                    StringComparison.Ordinal)
                && !fogPass.Contains("RenderMesh", StringComparison.Ordinal)
                && !fogPass.Contains("FramebufferAttachment.DepthAttachment", StringComparison.Ordinal)
                && fogVolume.Contains("DefaultSpillBlocks = 36f", StringComparison.Ordinal)
                && fogVolume.Contains("DefaultHeightBlocks = 24f", StringComparison.Ordinal)
                && fogVolume.Contains("Felzenszwalb", StringComparison.Ordinal)
                && fogVertex.Contains("gl_VertexID", StringComparison.Ordinal)
                && fogFragment.Contains("vhFogFbm", StringComparison.Ordinal)
                && fogFragment.Contains("uniform sampler2D sceneDepth", StringComparison.Ordinal)
                && fogFragment.Contains("uniform sampler2D fogField", StringComparison.Ordinal)
                && fogFragment.Contains("uniform sampler3D fogNoise", StringComparison.Ordinal)
                && fogFragment.Contains("textureLod(fogNoise", StringComparison.Ordinal)
                && fogFragment.Contains("for (int stepIndex = 0; stepIndex < MaxFogSteps",
                    StringComparison.Ordinal)
                && fogFragment.Contains("segmentAlpha", StringComparison.Ordinal)
                && fogFragment.Contains("vhFogShape", StringComparison.Ordinal)
                && fogFragment.Contains("bankExtinction = (bank + haze) * max(0.0, fogStrength) * under;",
                    StringComparison.Ordinal)
                && fogFragment.Contains("* weight * weight * max(0.0, fogSeamStrength);",
                    StringComparison.Ordinal)
                && fogFragment.Contains("fogCoverage", StringComparison.Ordinal)
                && !inputs.Contains("lodsilhouettefog.fsh", StringComparison.Ordinal)
                && !fragment.Contains("vhSilhouetteSeamFog", StringComparison.Ordinal)
                && !finish.Contains("vhSilhouetteSeamFog", StringComparison.Ordinal),
            "the exact ownership edge drives one depth-aware continuous volume after water composition");
        // The drift dial has to be a rate. Multiplying elapsed time by the live speed displaces
        // the whole pattern by that elapsed time the moment the dial moves, which is the only
        // motion 0.4.109 and earlier ever showed, and none between adjustments.
        c.True(fogPass.Contains("AdvanceSilhouetteFogDrift(deltaSeconds);", StringComparison.Ordinal)
                && fogPass.Contains("+ seconds * SilhouetteFogDriftBlocksPerSecond)", StringComparison.Ordinal)
                && fogPass.Contains("SilhouetteFogDriftBlocksPerSecond", StringComparison.Ordinal)
                && fogPass.Contains("SilhouetteFogMaxDriftStepSeconds", StringComparison.Ordinal)
                && fogPass.Contains("p.Uniform(\"fogDriftBlocks\", silhouetteFogDriftBlocks);",
                    StringComparison.Ordinal)
                && !fogPass.Contains("fogTime", StringComparison.Ordinal)
                && !fogPass.Contains("p.Uniform(\"fogDriftSpeed\"", StringComparison.Ordinal)
                && !fogFragment.Contains("fogTime", StringComparison.Ordinal)
                && !fogFragment.Contains("fogDriftSpeed", StringComparison.Ordinal)
                && fogFragment.Contains("uniform float fogDriftBlocks;", StringComparison.Ordinal)
                && fogFragment.Contains(
                    "fogWorld + vec3(fogDriftBlocks, 0.0, fogDriftBlocks * -0.67)",
                    StringComparison.Ordinal),
            "billow drift is an integrated world-space distance, not elapsed time times the dial");
        // Every uniform the draw uploads must be declared, or the engine throws at the call site.
        foreach (string uniform in new[]
        {
            "fogStrength", "fogCoverage", "fogSpillBlocks", "fogHeightBlocks",
            "fogFloorDepthBlocks", "fogBillowSizeBlocks", "fogEdgeSoftness",
            "fogLayerDetail", "fogDriftBlocks", "fogCoreBlocks", "fogPixelScale", "dayLight",
            "fogSeamStrength", "fogStripHalfBlocks", "fogStripHeightBlocks", "fogResidualElapsed",
            "fogCurtainFloorY", "fogFallBlocks",
        })
            c.True(fogFragment.Contains("uniform float " + uniform + ";", StringComparison.Ordinal)
                    && fogPass.Contains("p.Uniform(\"" + uniform + "\"", StringComparison.Ordinal),
                uniform + " is both declared by the fog shader and uploaded by its draw");
        c.True(fogFragment.Contains("uniform int fogResidualActive;", StringComparison.Ordinal)
                && fogPass.Contains("p.Uniform(\"fogResidualActive\", residualActive ? 1 : 0);",
                    StringComparison.Ordinal)
                && fogFragment.Contains("uniform sampler2D fogResidual;", StringComparison.Ordinal)
                && fogPass.Contains("p.BindTexture2D(\"fogResidual\"", StringComparison.Ordinal)
                && fogPass.Contains("int textureUnit3 = GL.GetInteger(GetPName.TextureBinding2D);",
                    StringComparison.Ordinal)
                && fogPass.Contains("GL.BindTexture(TextureTarget.Texture2D, textureUnit3);",
                    StringComparison.Ordinal)
                && fogPass.Contains("LodSilhouetteFogVolume.BuildResidual(", StringComparison.Ordinal)
                && fogPass.Contains("silhouetteFogShownLayer = arrays.Layer;", StringComparison.Ordinal)
                && fogFragment.Contains("bank = max(bank, oldBank);", StringComparison.Ordinal)
                && fogFragment.Contains("strip = max(strip, oldStrip);", StringComparison.Ordinal),
            "the fog shown before a seam move is built off-thread into a residual on its own unit, "
                + "restored after the draw, and blended by the thicker of old and new");
        c.True(fogFragment.Contains("vhFogStripGround(ground, landingY)", StringComparison.Ordinal)
                && fogFragment.Contains("bool lands = opaqueDepth < 1.0", StringComparison.Ordinal)
                && fogFragment.Contains("stepBlocks = min(stepBlocks, max(0.3, (stripRoom + 0.35 * stripDepth) / descent));",
                    StringComparison.Ordinal),
            "the strip rests on the surface each ray lands on, and no step jumps over it");
        string mockup = Source("..", "scripts", "fog-mockup", "ShippedFog.cs");
        c.True(fogFragment.Contains("closing = max(closing, (lastStripHeight - stripHeightNow) / (rayDistance - lastStripAt));",
                    StringComparison.Ordinal)
                && fogFragment.Contains("float descent = max(0.02, closing);", StringComparison.Ordinal)
                && !fogFragment.Contains("float descent = max(0.02, -rayDirection.y);", StringComparison.Ordinal)
                && mockup.Contains("closing = MathF.Max(closing, (lastStripHeight - stripHeightNow) / (rayDistance - lastStripAt));",
                    StringComparison.Ordinal),
            "a step onto the strip is limited by how fast the ray closes on it, so looking uphill along a "
                + "seam it cannot jump over the strip; the mock-up marches the same way");
        c.True(fogFragment.Contains("float signedDistance = field.r", StringComparison.Ordinal)
                && fogFragment.Contains("weight * cut", StringComparison.Ordinal)
                && fogFragment.Contains("pow(envelope, 0.75)", StringComparison.Ordinal)
                && fogFragment.Contains("vhFogExpectedDensity(threshold)", StringComparison.Ordinal)
                && fogFragment.Contains("vec3 sunDirection", StringComparison.Ordinal)
                && fogFragment.Contains("SunProbeBlocks", StringComparison.Ordinal)
                && fogFragment.Contains("mix(0.64, 0.93, light)", StringComparison.Ordinal)
                && !fogFragment.Contains("GuardProfile", StringComparison.Ordinal)
                && !fogFragment.Contains("vhFogSeamSealDensity", StringComparison.Ordinal),
            "the fog is an eroded, sunlit bank over a sized strip, not noise over a pasted-in wall");
        // The shader's medium and its CPU mirror must be the same numbers.
        foreach ((string name, float value) in new[]
        {
            ("StripOpticalDepth", LodSilhouetteFogVolume.StripOpticalDepth),
            ("StripColumnFraction", LodSilhouetteFogVolume.StripColumnFraction),
            ("StripFalloffBlocks", LodSilhouetteFogVolume.StripFalloffBlocks),
            ("StripWanderBlocks", LodSilhouetteFogVolume.StripWanderBlocks),
            ("StripMarginBlocks", LodSilhouetteFogVolume.StripMarginBlocks),
            ("StripAnchorNearBlocks", LodSilhouetteFogVolume.StripAnchorNearBlocks),
            ("StripAnchorFarBlocks", LodSilhouetteFogVolume.StripAnchorFarBlocks),
            ("StripAnchorReachBlocks", LodSilhouetteFogVolume.StripAnchorReachBlocks),
            ("BankCrossingOpticalDepth", LodSilhouetteFogVolume.BankCrossingOpticalDepth),
            ("HazeCrossingOpticalDepth", LodSilhouetteFogVolume.HazeCrossingOpticalDepth),
            ("BankMeanDensity", LodSilhouetteFogVolume.BankMeanDensity),
            ("ShoulderFraction", LodSilhouetteFogVolume.ShoulderFraction),
            ("HazeFraction", LodSilhouetteFogVolume.HazeFraction),
            ("FarseerReachScale", LodSilhouetteFogVolume.FarseerReachScale),
            ("GroundLayerFraction", LodSilhouetteFogVolume.GroundLayerFraction),
            ("ScaleHeightFraction", LodSilhouetteFogVolume.ScaleHeightFraction),
            ("CurtainExtinction", LodSilhouetteFogVolume.CurtainExtinction),
            ("CurtainFalloffBlocks", LodSilhouetteFogVolume.CurtainFalloffBlocks),
            ("CurtainWanderBlocks", LodSilhouetteFogVolume.CurtainWanderBlocks),
            ("CurtainLipBlocks", LodSilhouetteFogVolume.CurtainLipBlocks),
            ("CurtainLipDepthBlocks", LodSilhouetteFogVolume.CurtainLipDepthBlocks),
            ("CurtainLipRiseBlocks", LodSilhouetteFogVolume.CurtainLipRiseBlocks),
            ("CurtainBottomFadeBlocks", LodSilhouetteFogVolume.CurtainBottomFadeBlocks),
            ("CurtainInnerFadeBlocks", LodSilhouetteFogVolume.CurtainInnerFadeBlocks),
            ("CurtainStreakStretch", LodSilhouetteFogVolume.CurtainStreakStretch),
            ("CurtainTopSlowdown", LodSilhouetteFogVolume.CurtainTopSlowdown),
            ("CurtainSpillRadiusBlocks", LodSilhouetteFogVolume.CurtainSpillRadiusBlocks),
            ("CurtainTurnBlocks", LodSilhouetteFogVolume.CurtainTurnBlocks),
            ("CurtainStripFadeBlocks", LodSilhouetteFogVolume.CurtainStripFadeBlocks),
            ("CurtainTopBillowBlocks", LodSilhouetteFogVolume.CurtainTopBillowBlocks),
            ("CurtainStepPixels", LodSilhouetteFogVolume.CurtainStepPixels),
            ("CurtainMinStepBlocks", LodSilhouetteFogVolume.CurtainMinStepBlocks),
            ("CurtainOutwardReachBlocks", LodSilhouetteFogVolume.CurtainOutwardReachBlocks),
            ("CurtainHiddenStepDepth", LodSilhouetteFogVolume.CurtainHiddenStepDepth),
            ("CurtainSheetInsetBlocks", LodSilhouetteFogVolume.CurtainSheetInsetBlocks),
            ("CurtainStepDepth", LodSilhouetteFogVolume.CurtainStepDepth),
            ("CurtainEddyScale", LodSilhouetteFogVolume.CurtainEddyScale),
            ("CurtainEddyFallRatio", LodSilhouetteFogVolume.CurtainEddyFallRatio),
            ("CurtainBendBlocks", LodSilhouetteFogVolume.CurtainBendBlocks),
            ("CurtainFootBlocks", LodSilhouetteFogVolume.CurtainFootBlocks),
            ("CurtainFootBoost", LodSilhouetteFogVolume.CurtainFootBoost),
            ("CurtainStripDepthBlocks", LodSilhouetteFogVolume.CurtainStripDepthBlocks),
            ("CurtainDripBlocks", LodSilhouetteFogVolume.CurtainDripBlocks),
            ("CurtainDripDrift", LodSilhouetteFogVolume.CurtainDripDrift),
            ("CurtainStreakLow", LodSilhouetteFogVolume.CurtainStreakLow),
            ("CurtainStreakHigh", LodSilhouetteFogVolume.CurtainStreakHigh),
            ("CurtainGapShade", LodSilhouetteFogVolume.CurtainGapShade),
            ("NoisePeriod", (float)LodSilhouetteFogNoise.PeriodCells),
            ("NoiseTexelsPerCell", (float)LodSilhouetteFogNoise.TexelsPerCell),
        })
        {
            string literal = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!literal.Contains('.')) literal += ".0";
            c.True(fogFragment.Contains($"const float {name} = {literal};", StringComparison.Ordinal),
                $"the fog shader's {name} matches its CPU mirror ({literal})");
        }
        c.True(fogPass.Contains("GL.TexImage3D(TextureTarget.Texture3D", StringComparison.Ordinal)
                && fogPass.Contains("GL.GenerateMipmap(GenerateMipmapTarget.Texture3D)",
                    StringComparison.Ordinal)
                && fogPass.Contains("TextureWrapMode.Repeat", StringComparison.Ordinal)
                && fogPass.Contains("GL.GetUniformLocation(p.ProgramId, \"fogNoise\")",
                    StringComparison.Ordinal)
                && fogPass.Contains("int textureUnit2 = GL.GetInteger(GetPName.TextureBinding3D);",
                    StringComparison.Ordinal)
                && fogPass.Contains("GL.BindTexture(TextureTarget.Texture3D, textureUnit2);",
                    StringComparison.Ordinal)
                && fogPass.Contains("_ = LodSilhouetteFogNoise.Texels;", StringComparison.Ordinal)
                && fogPass.Contains("silhouetteFogCoreBlocks = arrays.CoreBlocks;",
                    StringComparison.Ordinal),
            "the baked noise is made off-thread, uploaded once as a tiling mipmapped 3D texture "
                + "on its own unit, and restored after the draw");
        c.True(pass.Contains("bool SilhouetteFogReady => !SilhouetteFogEnabled", StringComparison.Ordinal)
                && pass.Contains("if (!SilhouetteFogEnabled && (silhouetteFogFieldTexture != 0",
                    StringComparison.Ordinal)
                && pass.Contains("else if (SilhouetteFogEnabled && silhouetteSeamMask.HasEdges",
                    StringComparison.Ordinal)
                && fogPass.Contains("if (!SilhouetteFogEnabled || !silhouetteSeamMask.HasEdges)",
                    StringComparison.Ordinal)
                && fogPass.Contains("|| !SilhouetteFogEnabled || silhouetteFogFieldTexture == 0",
                    StringComparison.Ordinal),
            "the seam fog switch is a real off: no field is built or held, no pass is drawn, "
                + "and Farseer is not held back waiting for fog");
        c.True(mod.Contains("capi.ChatCommands.Create(\"dlfog\")", StringComparison.Ordinal)
                && mod.Contains("current with { FogEnabled = action == \"on\" }", StringComparison.Ordinal)
                && dialog.Contains("\"silhouette-fog\"", StringComparison.Ordinal)
                && dialog.Contains("pendingSilhouettes with { FogEnabled = on }", StringComparison.Ordinal)
                && mod.Contains("public bool SilhouetteFog = true;", StringComparison.Ordinal)
                && mod.Contains("config.SilhouetteFog = value.FogEnabled;", StringComparison.Ordinal),
            "the seam fog has a saved switch on General and a session .dlfog toggle");
        int reset = mod.IndexOf("void ResetOutdatedFogDials(bool fromFile)", StringComparison.Ordinal);
        int guard = mod.IndexOf("if (!fromFile) return;", reset, StringComparison.Ordinal);
        int store = mod.IndexOf("capi.StoreModConfig(config, \"dodenslandscapes.json\");", reset,
            StringComparison.Ordinal);
        c.True(reset > 0 && guard > reset && store > guard
                && mod.Contains("ResetOutdatedFogDials(configLoaded);", StringComparison.Ordinal)
                && mod.Contains("config.SilhouetteFogModel = LodSilhouetteFogVolume.FogModel;",
                    StringComparison.Ordinal)
                && mod.Contains("public int SilhouetteFogModel;", StringComparison.Ordinal),
            "fog dials saved for an older fog model are reset once, and an unreadable file is never overwritten");
        string upsample = Source("assets", "dodenslandscapes", "shaders", "lodsilhouettefogupsample.fsh");
        c.True(fogFragment.Contains("layout(location = 1) out vec2 outDistance;", StringComparison.Ordinal)
                && fogFragment.Contains("bool wantFar = ((lowTexel.x + lowTexel.y) & 1) == 0;",
                    StringComparison.Ordinal)
                // No discard: a sparse frame draws only its tiles, so every pixel shaded marches
                // (throwing pixels away saved nothing in dev.74 and 17% in dev.76).
                && !fogFragment.Contains("discard", StringComparison.Ordinal)
                && upsample.Contains("exp(-cornerGap[corner] / tolerance)", StringComparison.Ordinal)
                && fogPass.Contains("EnsureSilhouetteFogLowTarget(primary.Width, primary.Height);",
                    StringComparison.Ordinal)
                && fogPass.Contains("PixelInternalFormat.Rg32f", StringComparison.Ordinal)
                && fogPass.Contains("DrawBuffersEnum.ColorAttachment1", StringComparison.Ordinal)
                && fogPass.Contains("p = silhouetteFogUpsampleProg;", StringComparison.Ordinal)
                && pass.Contains("bool upsampleOk = silhouetteFogUpsampleProg.Compile();",
                    StringComparison.Ordinal),
            "the fog marches a quarter of the rays at half resolution, recording each ray's length, "
                + "and a depth-aware upsample rebuilds full resolution");
        c.True(fogFragment.Contains("uniform int fogResolutionScale;", StringComparison.Ordinal)
                && upsample.Contains("uniform int fogResolutionScale;", StringComparison.Ordinal)
                && fogFragment.Contains("ivec2 depthTexel = clamp(lowTexel * blockSize", StringComparison.Ordinal)
                && fogFragment.Contains("corner < blockSize * blockSize", StringComparison.Ordinal)
                && upsample.Contains("int scale = clamp(fogResolutionScale, 1, 2);", StringComparison.Ordinal)
                && fogPass.Split("p.Uniform(\"fogResolutionScale\", SilhouetteFogResolutionScale);").Length == 3
                && fogPass.Contains("int width = Math.Max(1, (fullWidth + scale - 1) / scale);",
                    StringComparison.Ordinal)
                && mod.Contains("renderer.SilhouetteFogFullResolution = action == \"fullres\";",
                    StringComparison.Ordinal),
            "`.dlfog fullres` marches every pixel: both fog programs declare and receive the scale, and "
                + "the march target is sized by it");
        string composite = Source("assets", "dodenslandscapes", "shaders", "lodsilhouettefogcomposite.fsh");
        string silhouettePass = Source("src", "Render", "LodTerrainRenderer.Silhouette.cs");
        c.True(fogFragment.Contains("uniform int fogSampleCorner;", StringComparison.Ordinal)
                && fogFragment.Contains("fogSampleCorner >= 0 && oneSurface ? (fogSampleCorner & 3)",
                    StringComparison.Ordinal)
                && fogFragment.Contains("outDistance = vec2(0.0, float(chosenCorner));", StringComparison.Ordinal)
                && upsample.Contains("uniform sampler2D fogHistory;", StringComparison.Ordinal)
                && upsample.Contains("vec4 remembered = clamp(textureLod(fogHistory, previousUv, 0.0), lo, hi);",
                    StringComparison.Ordinal)
                && upsample.Contains("bool exact = int(ownRay.y + 0.5) == ownCorner && vhFresh(ownBlock);",
                    StringComparison.Ordinal)
                && composite.Contains("if (fog.a < 0.002) discard;", StringComparison.Ordinal)
                && silhouettePass.Contains("bool compositeOk = silhouetteFogCompositeProg.Compile();",
                    StringComparison.Ordinal)
                && silhouettePass.Contains("RegisterShader(\"lodsilhouettefogcomposite\"",
                    StringComparison.Ordinal)
                && fogPass.Contains("bool remember = SilhouetteFogMemory && SilhouetteFogHistoryUsable(projection, cam);",
                    StringComparison.Ordinal)
                && fogPass.Contains("p.BindTexture2D(\"fogHistory\", silhouetteFogHistoryTexture[previousHistory], 3);",
                    StringComparison.Ordinal)
                && fogPass.Contains("p.BindTexture2D(\"fogResolved\", silhouetteFogHistoryTexture[nextHistory], 1);",
                    StringComparison.Ordinal)
                && fogPass.Contains("? SilhouetteFogSampleCorners[(sparse ? silhouetteFogSampleTurn >> 1 : silhouetteFogSampleTurn) & 3]",
                    StringComparison.Ordinal)
                && fogPass.Contains("DisposeSilhouetteFogHistory();", StringComparison.Ordinal)
                && mod.Contains("renderer.SilhouetteFogMemory = value == null", StringComparison.Ordinal),
            "the fog remembers: one-surface blocks turn through their texels, the upsample blends with the "
                + "reprojected last frame held to this frame's neighbours, a composite lays the result over "
                + "the scene, and `.dlfog memory off` brings back the fog as it was");
        // The memory's turning texel is the one screen-keyed choice in the march; it is averaged by
        // the memory and gone without it (G348's screen-fixed grain had no memory to average it).
        c.True(Regex.Matches(upsample, @"uniform\s+\w+\s+(\w+)\s*;").Select(m => m.Groups[1].Value)
                .All(name => fogPass.Contains("\"" + name + "\"", StringComparison.Ordinal)),
            "every uniform the fog upsample declares is uploaded or bound by the draw");
        string fogMockup = Source("..", "scripts", "fog-mockup", "ShippedFog.cs");
        c.True(fogFragment.Contains("if (n.detailWeight > 0.0 && fogEdgeSoftness > 0.0 && density > 0.0 && density < 1.0)",
                    StringComparison.Ordinal)
                && fogFragment.Contains("float thread = vhFogNoise(n.threadCells, n.detailLod).a;", StringComparison.Ordinal)
                && !fogFragment.Contains("n.thread =", StringComparison.Ordinal)
                && fogMockup.Contains("float thread = Noise(n.ThreadCells, n.DetailLod).W;", StringComparison.Ordinal),
            "the thread noise is looked up only where partly dense fog can be eroded, in the shader and the mock-up");
        c.True(fogFragment.Contains("const float SunProbeReuseBlocks = 3.0;", StringComparison.Ordinal)
                && fogFragment.Contains("if (distance(fieldPosition, probedAt) > SunProbeReuseBlocks)", StringComparison.Ordinal)
                && fogFragment.Contains("towardSun = (bank * 0.35 + probedBank", StringComparison.Ordinal)
                && fogMockup.Contains("Vector3.Distance(fieldPosition, probedAt) > K(\"SunProbeReuseBlocks\")",
                    StringComparison.Ordinal),
            "a look toward the sun is reused by samples within 3 blocks of it, in the shader and the mock-up");
        string fogComposite = Source("assets", "dodenslandscapes", "shaders", "lodsilhouettefogcomposite.fsh");
        c.True(upsample.Contains("if (strongest < 0.002) discard;", StringComparison.Ordinal)
                && fogComposite.Contains("if (fog.a < 0.002) discard;", StringComparison.Ordinal)
                && upsample.IndexOf("if (strongest < 0.002)", StringComparison.Ordinal)
                    < upsample.IndexOf("texelFetch(sceneDepth", StringComparison.Ordinal)
                && upsample.IndexOf("if (strongest < 0.002)", StringComparison.Ordinal)
                    < upsample.IndexOf("textureLod(fogHistory", StringComparison.Ordinal),
            "the upsample stops before any depth or memory read where no ray around a pixel has fog the "
                + "composite would draw");
        // A discarded pixel must read as no fog, now and to next frame's memory: the result texture
        // is cleared to zero before the upsample draws into it.
        int resultBind = fogPass.IndexOf("silhouetteFogHistoryFramebuffer[nextHistory]);", StringComparison.Ordinal);
        int resultClear = fogPass.IndexOf("GL.ClearBuffer(ClearBuffer.Color, 0, SilhouetteFogNoFog);", StringComparison.Ordinal);
        int upsampleUse = fogPass.IndexOf("p = silhouetteFogUpsampleProg;", StringComparison.Ordinal);
        c.True(resultBind > 0 && resultClear > resultBind && upsampleUse > resultClear
                && fogPass.Contains("static readonly float[] SilhouetteFogNoFog = new float[4];", StringComparison.Ordinal)
                && !fogPass.Contains("GL.ClearColor(", StringComparison.Ordinal)
                && upsample.Split("discard").Length == 3,
            "the fog's result is cleared to no fog before the upsample, which skips fog-free pixels, without "
                + "touching the game's clear colour or allocating");
        c.True(upsample.Contains("bool vhFresh(ivec2 block)", StringComparison.Ordinal)
                && upsample.Contains("return fogMarchParity < 0 || ((tile.x + tile.y) & 1) == fogMarchParity;",
                    StringComparison.Ordinal)
                && upsample.Contains("const int SparseTileBlocks = 8;", StringComparison.Ordinal)
                && fogVertex.Contains("const int SparseTileBlocks = 8;", StringComparison.Ordinal)
                && fogPass.Contains("internal const int SilhouetteFogSparseTileBlocks = 8;", StringComparison.Ordinal)
                && upsample.Contains("if (anyFresh && !cornerFresh[corner]) continue;", StringComparison.Ordinal)
                && upsample.Contains("if (!anyFresh) share = 1.0;", StringComparison.Ordinal),
            "on a sparse frame the upsample blends only rays marched this frame where any are near, and "
                + "where none are it keeps the memory, which moved with the camera");
        c.True(fogVertex.Contains("uniform int fogMarchParity;", StringComparison.Ordinal)
                && fogVertex.Contains("int column = 2 * (quad - row * perRow) + ((row + fogMarchParity) & 1);",
                    StringComparison.Ordinal)
                && fogVertex.Contains("vec2 block = column < tilesX ? vec2(min(corner, lowSize)) : vec2(0.0);",
                    StringComparison.Ordinal)
                && fogPass.Contains("marchVertices = 6 * tilesY * ((tilesX + 1) / 2);", StringComparison.Ordinal)
                && fogPass.Contains("GL.DrawArrays(PrimitiveType.Triangles, 0, marchVertices);", StringComparison.Ordinal)
                && fogPass.Split("p.Uniform(\"fogMarchParity\", marchParity);").Length == 3
                && !fogPass.Contains("packedWidth", StringComparison.Ordinal)
                && fogPass.Contains("bool sparse = remember && SilhouetteFogSparse && !silhouetteFogLowRecreated",
                    StringComparison.Ordinal)
                && fogPass.Contains("int marchParity = sparse ? silhouetteFogSampleTurn & 1 : -1;", StringComparison.Ordinal)
                && fogPass.Contains("(sparse ? silhouetteFogSampleTurn >> 1 : silhouetteFogSampleTurn) & 3", StringComparison.Ordinal)
                && fogPass.Contains("silhouetteFogSampleTurn = (silhouetteFogSampleTurn + 1) & 7;", StringComparison.Ordinal)
                && fogPass.Contains("silhouetteFogLowRecreated = true;", StringComparison.Ordinal)
                && mod.Contains("renderer.SilhouetteFogSparse = value == null", StringComparison.Ordinal),
            "the sparse march runs only with something to remember and kept rays to keep, each half "
                + "visits all four texels, and `.dlfog sparse` compares it");
        // The tile mask: a tile looks at every ray a pixel of it can read - its nearest marched ray is
        // at most one block past the tile and the memory's range one more - so the upsample may
        // skip a tile on the mask alone. Since dev.78 the skipped tiles are never drawn: the
        // upsample's vertex shader collapses their squares.
        string fogMask = Source("assets", "dodenslandscapes", "shaders", "lodsilhouettefogmask.fsh");
        string upsampleVertex = Source("assets", "dodenslandscapes", "shaders", "lodsilhouettefogupsample.vsh");
        c.True(fogMask.Contains("ivec2 first = tile * fogMaskTileBlocks - ivec2(1);", StringComparison.Ordinal)
                && fogMask.Contains("int span = fogMaskTileBlocks + 3;", StringComparison.Ordinal)
                && fogMask.Contains("outMask = strongest >= 0.002 ? 1.0 : 0.0;", StringComparison.Ordinal)
                && !upsample.Contains("fogTileMask", StringComparison.Ordinal)
                && upsampleVertex.Contains("bool foggy = texelFetch(fogTileMask, tile, 0).r >= 0.5;", StringComparison.Ordinal)
                && upsampleVertex.Contains("int tilePixels = fogMaskTileBlocks * clamp(fogResolutionScale, 1, 2);",
                    StringComparison.Ordinal)
                && fogPass.Contains("int resolveVertices = 6 * silhouetteFogMaskWidth * silhouetteFogMaskHeight;",
                    StringComparison.Ordinal)
                && fogPass.Contains("GL.DrawArrays(PrimitiveType.Triangles, 0, resolveVertices);", StringComparison.Ordinal)
                && silhouettePass.Contains("bool maskOk = silhouetteFogMaskProg.Compile();", StringComparison.Ordinal)
                && silhouettePass.Contains("RegisterShader(\"lodsilhouettefogmask\"", StringComparison.Ordinal)
                && fogPass.Contains("p.BindTexture2D(\"fogTileMask\", silhouetteFogMaskTexture, 4);", StringComparison.Ordinal)
                && fogPass.Contains("int textureUnit4 = GL.GetInteger(GetPName.TextureBinding2D);", StringComparison.Ordinal)
                && fogPass.Contains("GL.BindTexture(TextureTarget.Texture2D, textureUnit4);", StringComparison.Ordinal),
            "a low-resolution tile mask says where any fog can reach, the upsample draws only those tiles, "
                + "and the extra texture unit is restored after the draw");
        c.True(Regex.Matches(upsampleVertex, @"uniform\s+\w+\s+(\w+)\s*;").Select(m => m.Groups[1].Value)
                .All(name => fogPass.Contains("\"" + name + "\"", StringComparison.Ordinal)),
            "every uniform the fog upsample's vertex shader declares is uploaded or bound by the draw");
        // No fog read needs neighbouring pixels' coordinates: none of these textures has mip levels,
        // so naming level 0 changes nothing in the picture, and a thrown-away pixel can stop.
        string[] fogShaders = { fogFragment, upsample, upsampleVertex, fogVertex, fogMask,
            Source("assets", "dodenslandscapes", "shaders", "lodsilhouettefogcomposite.fsh") };
        c.True(fogShaders.All(s => !Regex.IsMatch(s, @"\btexture\(") && !s.Contains("dFdx", StringComparison.Ordinal)
                    && !s.Contains("fwidth", StringComparison.Ordinal))
                && fogPass.Split("(int)TextureMinFilter.Linear);").Length >= 3
                && !fogPass.Contains("GenerateMipmap(GenerateMipmapTarget.Texture2D)", StringComparison.Ordinal),
            "every seam-fog read names its level, and the 2D fog textures have no mip levels to choose from");
        c.True(Regex.Matches(fogMask, @"uniform\s+\w+\s+(\w+)\s*;").Select(m => m.Groups[1].Value)
                .All(name => fogPass.Contains("\"" + name + "\"", StringComparison.Ordinal)),
            "every uniform the fog's tile mask declares is uploaded or bound by the draw");
        // The upsample's timing probe: a discard before any read, or a one-pixel scissor that is
        // put back as it was.
        int probeDiscard = upsample.IndexOf("if (fogResolveProbe == 1) discard;", StringComparison.Ordinal);
        c.True(probeDiscard > upsample.IndexOf("void main()", StringComparison.Ordinal)
                && probeDiscard < upsample.IndexOf("texelFetch(", upsample.IndexOf("void main()", StringComparison.Ordinal),
                    StringComparison.Ordinal)
                && fogPass.Contains("p.Uniform(\"fogResolveProbe\", SilhouetteFogProbe == SilhouetteFogProbeMode.Empty ? 1 : 0);",
                    StringComparison.Ordinal)
                && fogPass.Contains("bool scissorWasOn = probeTiny && GL.IsEnabled(EnableCap.ScissorTest);", StringComparison.Ordinal)
                && fogPass.Contains("if (probeTiny && !scissorWasOn) GL.Disable(EnableCap.ScissorTest);", StringComparison.Ordinal)
                && mod.Contains("case \"tiny\": renderer.SilhouetteFogProbe = LodTerrainRenderer.SilhouetteFogProbeMode.Tiny; break;",
                    StringComparison.Ordinal)
                && fogPass.Contains("bool marchScissorWasOn = probeMarch && GL.IsEnabled(EnableCap.ScissorTest);", StringComparison.Ordinal)
                && fogPass.Contains("if (probeMarch && !marchScissorWasOn) GL.Disable(EnableCap.ScissorTest);", StringComparison.Ordinal)
                && mod.Contains("case \"march\": renderer.SilhouetteFogProbe = LodTerrainRenderer.SilhouetteFogProbeMode.March; break;",
                    StringComparison.Ordinal),
            "`.dlfog probe empty|tiny|march|off` times the fog's upsample or march with no work or one pixel, "
                + "and restores the scissor");
        // The step-limit test: the same budget in shader and renderer, and the limit only ever
        // stops a ray sooner.
        c.True(fogFragment.Contains("const int MaxFogSteps = 192;", StringComparison.Ordinal)
                && fogPass.Contains("internal const int SilhouetteFogMaxSteps = 192;", StringComparison.Ordinal)
                && fogPass.Contains("public int SilhouetteFogStepLimit { get; set; } = SilhouetteFogMaxSteps;",
                    StringComparison.Ordinal)
                && fogFragment.Contains("if (rayDistance >= marchEnd || transmittance < 0.01 || stepIndex >= fogStepLimit) break;",
                    StringComparison.Ordinal)
                && fogPass.Contains("p.Uniform(\"fogStepLimit\", Math.Clamp(SilhouetteFogStepLimit, 1, SilhouetteFogMaxSteps));",
                    StringComparison.Ordinal),
            "`.dlfog steps` stops rays sooner for a timing test and changes nothing at its default of 192");
        foreach (string part in new[] { "vh:fog march", "vh:fog mask", "vh:fog resolve", "vh:fog composite" })
            c.True(fogPass.Contains("SilhouetteFogCapturePart(\"" + part + "\")", StringComparison.Ordinal),
                "`.dlframe` times the fog's " + part[7..] + " pass on its own");
        c.True(silhouetteFogMemoryShares(), "the memory keeps more where a pixel was filled in than where it was marched");
        static bool silhouetteFogMemoryShares() =>
            LodTerrainRenderer.SilhouetteFogMemoryFilled > LodTerrainRenderer.SilhouetteFogMemoryExact
            && LodTerrainRenderer.SilhouetteFogMemoryFilled < 1f && LodTerrainRenderer.SilhouetteFogMemoryExact > 0f;
        c.True(fogFragment.Contains("lod + 1.02 < NoiseFlatLod", StringComparison.Ordinal)
                && fogFragment.Contains("if (contribution >= 0.0005)", StringComparison.Ordinal)
                && fogFragment.Contains("scattered += litColour * contribution;",
                    StringComparison.Ordinal)
                && fogPass.Contains("PixelType.HalfFloat", StringComparison.Ordinal),
            "sub-pixel octaves are skipped, faint steps reuse the last lighting, and the field uploads as half floats");
        c.True(fogFragment.Contains("float farStep = max(baseStep, rayDistance * FarStepFraction);",
                    StringComparison.Ordinal)
                && fogFragment.Contains("clamp(stepDepth / previousExtinction, 0.75, farStep)",
                    StringComparison.Ordinal)
                && fogFragment.Contains("? CurtainHiddenStepDepth", StringComparison.Ordinal)
                && fogFragment.Contains(": vhFogBankless(field.r, heightAboveGround) ? CurtainStepDepth : 0.35;",
                    StringComparison.Ordinal)
                && fogFragment.Contains("float stepDepth = fogCurtainActive != 0 && transmittance < 0.5",
                    StringComparison.Ordinal)
                && fogFragment.Contains("float middle = rayDistance + stepBlocks * 0.5;",
                    StringComparison.Ordinal),
            "thin fog far away is crossed in longer strides, dense fog keeps short ones, and each "
                + "segment is sampled at its middle so longer strides do not undercount thickening fog");
        c.True(pass.Contains("silhouetteFogTiles.Add(mesh);", StringComparison.Ordinal)
                && pass.Contains("SilhouetteFogCoverageRefreshesPerFrame", StringComparison.Ordinal)
                && pass.Contains("silhouetteSeamMask.SetTile(mesh.TileX, mesh.TileZ, mesh.FogReplacements);",
                    StringComparison.Ordinal)
                && !pass.Contains("foreach (SilhouetteFrameDraw draw in silhouetteFrameDraws)\n                silhouetteSeamMask.SetTile",
                    StringComparison.Ordinal)
                && fogPass.Contains("LodSilhouetteFogVolume.TexelBlocksForReach(", StringComparison.Ordinal),
            "the fog outline is built from every Farseer tile within reach, not only those in view");
        c.True(mod.Contains("if (previous is 2 or 3)", StringComparison.Ordinal)
                && mod.Contains("config.SilhouetteFogSeamStrength = defaults.FogSeamStrength;",
                    StringComparison.Ordinal)
                && LodSilhouetteFogVolume.FogModel == 4,
            "moving to the strip-and-bank fog resets only the densities, keeping the player's other fog dials");
        c.True(field.Contains("DefaultUnderlayDepthBlocks = 0f", StringComparison.Ordinal)
                && field.Contains("DefaultUnderlayWidthBlocks = 32f", StringComparison.Ordinal)
                && field.Contains("EdgeDistance(", StringComparison.Ordinal)
                && vertex.Contains("uniform float underlaySinkBlocks", StringComparison.Ordinal)
                && vertex.Contains("uniform float underlayWidthBlocks", StringComparison.Ordinal)
                && vertex.Contains("underlayDataIn.x", StringComparison.Ordinal)
                && vertex.Contains("float distStart = viewDistance * 0.785;", StringComparison.Ordinal)
                && vertex.Contains("uniform int underlayActive", StringComparison.Ordinal)
                && fragment.Contains("if (dist > 1.0) discard;", StringComparison.Ordinal)
                && !fragment.Contains("dist < 0.0", StringComparison.Ordinal)
                && !vertex.Contains("cacheFadeStart", StringComparison.Ordinal)
                && pass.Contains("SilhouetteUnderlayDepthBlocks", StringComparison.Ordinal)
                && pass.Contains("SilhouetteUnderlayWidthBlocks", StringComparison.Ordinal)
                && pass.Contains("data.Uv = mesh.EdgeDistanceUv", StringComparison.Ordinal)
                && pass.Contains("p.Uniform(\"underlaySinkBlocks\"", StringComparison.Ordinal)
                && pass.Contains("p.Uniform(\"underlayWidthBlocks\"", StringComparison.Ordinal),
            "Farseer remains a near-side fallback and its ready cached-terrain edge has live depth and width");
        c.True(pass.Contains("SilhouetteUploadBytesPerFrame", StringComparison.Ordinal)
                && pass.Contains("SilhouetteUploadMillisecondsPerFrame", StringComparison.Ordinal)
                && pass.Contains("rapi.GlEnableCullFace();", StringComparison.Ordinal)
                && !pass.Contains("rapi.GlDisableCullFace();", StringComparison.Ordinal)
                && pass.IndexOf("silhouetteMeshes[result.Key] = next;", StringComparison.Ordinal)
                    < pass.IndexOf("old?.Dispose();", StringComparison.Ordinal),
            "silhouette uploads have count, byte and time bounds, cull hidden back faces, and publish before disposal");
        // Since 0.4.146 the seam fog does not need Farseer (owner, 2026-10-13): switched off,
        // Farseer's own meshes go and the fog carries on over the cached terrain's edge.
        c.True(pass.Contains("if (silhouetteMeshes.Count > 0) ReleaseSilhouetteTerrainMeshes();",
                    StringComparison.Ordinal)
                && pass.Contains("PrepareTerrainFogFrame();", StringComparison.Ordinal)
                && pass.Contains("ReleaseSilhouetteMeshes();", StringComparison.Ordinal)
                && client.Contains("Clear();", StringComparison.Ordinal),
            "switching silhouettes off releases Farseer's GPU meshes and drops client tile state, keeping the fog");

        c.True(color.Contains("vhSilhouetteTerrainColor", StringComparison.Ordinal)
                && fragment.Contains("#include lodsilhouettecolor.fsh", StringComparison.Ordinal)
                && inputs.Contains("#include lodsilhouettecolor.fsh", StringComparison.Ordinal),
            "the pass and cached fade use one shared silhouette colour function");
        c.True(finish.Contains("if (silhouetteEnabled == 1)", StringComparison.Ordinal)
                && renderer.Contains("SilhouetteFadeTargetActive ? 1 : 0", StringComparison.Ordinal),
            "cached terrain changes fade target only while complete silhouette GPU tiles can draw");
        c.True(pass.IndexOf("if (silhouetteMeshes.Count == 0)", StringComparison.Ordinal)
                < pass.IndexOf("silhouetteShaderWanted = true;", StringComparison.Ordinal),
            "an unavailable server never causes even the lazy silhouette shader compile");

        // Farseer's tab went in 0.4.166 (owner, 2026-10-19): its two switches are on General and
        // every dial is in the Developer tab's Farseer look and Seam fog groups.
        c.True(dialog.Contains("const string FarseerTitle = \"Farseer Horizon\";", StringComparison.Ordinal)
                && dialog.Contains("\"silhouette-enabled\", FarseerTitle, FarseerCost,", StringComparison.Ordinal)
                && dialog.Contains("\"silhouette-enabled\"", StringComparison.Ordinal)
                && dialog.Contains("ComposeSilhouetteDials", StringComparison.Ordinal)
                && dialog.Contains("SilhouetteRows", StringComparison.Ordinal)
                && dialog.Contains("Geometry detail", StringComparison.Ordinal)
                && dialog.Contains("Hill softness", StringComparison.Ordinal)
                && dialog.Contains("Seam strip density", StringComparison.Ordinal)
                && dialog.Contains("Fog density", StringComparison.Ordinal)
                && dialog.Contains("Fog quality", StringComparison.Ordinal),
            "Farseer's switches are on General and every look and fog dial is on Developer");
        c.True(scale.Contains("DrawMarker", StringComparison.Ordinal)
                && scale.Contains("SilhouetteMarker", StringComparison.Ordinal)
                && scale.Contains("silhouettesEnabled", StringComparison.Ordinal)
                && scale.Contains("MarkerText(index)", StringComparison.Ordinal)
                && scale.Contains("MarkerText(index), CairoFont.WhiteDetailText()", StringComparison.Ordinal)
                && scale.Contains("$\"L{index + 1} {blocks.ToString(\"N0\", CultureInfo.InvariantCulture)}\"", StringComparison.Ordinal),
            "General's distance scale uses the Vanilla label font and puts each LOD distance on one line beside its name (owner, 2026-11-23)");
        c.True(dialog.Contains("int reach = LodSilhouetteSettings.ClampReach(blocks);",
                    StringComparison.Ordinal)
                && dialog.Contains("silhouettes.Preview(pendingSilhouettes);", StringComparison.Ordinal),
            "both Reach controls apply an independent Farseer distance immediately");
        // Owner, 2026-10-19: Farseer is on in every preset, even at the cached distance, because
        // it fills unexplored ground; Performance gives up only the seam fog (owner, 2026-11-03:
        // reach 8,192 measured essentially free there since the coverage cache).
        c.True(LodPreset.All.All(preset => preset.Farseer)
                && LodPreset.Performance.FarseerReach == 8192 && !LodPreset.Performance.SeamFog
                && LodPreset.Balanced.FarseerReach == 8192 && LodPreset.Balanced.SeamFog
                && LodPreset.Quality.FarseerReach == 8192 && LodPreset.Quality.SeamFog,
            "every preset has Farseer at 8,192; Performance without fog, Balanced and Quality with it");
        foreach (string name in new[]
        {
            "HorizonSilhouettes", "SilhouetteReachBlocks", "SilhouetteSkyTint",
            "SilhouetteTintRed", "SilhouetteTintGreen", "SilhouetteTintBlue",
            "SilhouetteTintStrength", "SilhouetteLightLevelBias", "SilhouetteFadeBias",
            "SilhouetteGlobeEffect", "SilhouetteUnderlayDepthBlocks",
            "SilhouetteUnderlayWidthBlocks",
            "SilhouetteOutlineDetail", "SilhouetteHillSoftness",
            "SilhouetteFogStrength", "SilhouetteFogCoverage", "SilhouetteFogSpillBlocks",
            "SilhouetteFogHeightBlocks", "SilhouetteFogFloorDepthBlocks",
            "SilhouetteFogBillowSizeBlocks", "SilhouetteFogDriftSpeed",
            "SilhouetteFogLayerDetail", "SilhouetteFogEdgeSoftness", "SilhouetteFogModel",
            "SilhouetteFogSeamStrength", "SilhouetteFogStripHeightBlocks", "SilhouetteFogFadeSeconds",
        })
            c.True(mod.Contains(name, StringComparison.Ordinal), name + " is persisted in client config");
    }

    /// <summary>
    /// Pre-release review S5: tile requests had no per-message or per-player bound, a player
    /// with no demand had every key refused at once, and every repeat of a silhouette request
    /// re-planned the reach and wrote two server log lines.
    /// </summary>
    static void SilhouetteRequestsAreBounded(Check c)
    {
        c.True(LodSilhouetteBuilder.MaxTileKeysPerRequest >= LodAssist.MaxSilhouetteTilesInFlight
                && LodSilhouetteBuilder.MaxTileRequestsQueued >= LodAssist.MaxSilhouetteTilesInFlight,
            "the honest client's largest request and whole in-flight allowance fit inside the bounds");

        string builder = Source("src", "Silhouette", "LodSilhouetteBuilder.cs");
        int start = builder.IndexOf("public void RequestTiles(", StringComparison.Ordinal);
        int end = start < 0 ? -1 : builder.IndexOf("public bool Forget(", start, StringComparison.Ordinal);
        string tiles = start < 0 || end < 0 ? "" : builder[start..end];
        int cap = tiles.IndexOf("keys.Length > MaxTileKeysPerRequest", StringComparison.Ordinal);
        int refuse = tiles.IndexOf("SendRefusal(", StringComparison.Ordinal);
        c.True(cap >= 0 && refuse > cap,
            "an oversized tile request is dropped before any key is refused");
        c.True(tiles.Contains("MaxTileRequestsQueued - demand.Requests.Count", StringComparison.Ordinal),
            "and a player's queue stops at its bound");

        int request = builder.IndexOf("public void Request(", StringComparison.Ordinal);
        int repeat = request < 0 ? -1 : builder.IndexOf("IsUnchangedRepeat(", request, StringComparison.Ordinal);
        int replan = request < 0 ? -1 : builder.IndexOf("Recentre(demand, force: true)", request, StringComparison.Ordinal);
        c.True(repeat > request && replan > repeat,
            "an unchanged repeat is turned away before the reach is re-planned");
        c.True(builder.Contains("demand.AskedReachBlocks == askedReach", StringComparison.Ordinal),
            "comparing what the client asked for, so two reaches the server clamps alike are not mistaken for a repeat");

        // Nothing may be ignored for good: a client sending the same request every second is
        // heard again once five seconds have passed since the last one acted on.
        long actedOn = 10_000;
        bool heardAgain = false;
        for (long now = actedOn + 1000; now <= actedOn + 60_000; now += 1000)
        {
            if (LodSilhouetteBuilder.IsUnchangedRepeat(unchanged: true, actedOn, now)) continue;
            heardAgain = now <= actedOn + LodSilhouetteBuilder.RepeatRequestIgnoreMs;
            break;
        }
        c.True(heardAgain, "a repeat sent every second is acted on again within five seconds");
        c.False(LodSilhouetteBuilder.IsUnchangedRepeat(unchanged: false, actedOn, actedOn + 1),
            "a changed request is acted on at once");
        c.False(LodSilhouetteBuilder.IsUnchangedRepeat(unchanged: true, long.MinValue, 0),
            "and so is a player's first");
        int ignored = request < 0 ? -1 : builder.IndexOf("WarnRequestFlood(player, \"repeated", request, StringComparison.Ordinal);
        int returned = ignored < 0 ? -1 : builder.IndexOf("return;", ignored, StringComparison.Ordinal);
        string ignoreBranch = ignored < 0 || returned < 0 ? "" : builder[(repeat < 0 ? ignored : repeat)..returned];
        c.False(ignoreBranch.Contains("LastRequestMs = now", StringComparison.Ordinal),
            "an ignored repeat does not restart the window");

        // Movement never depends on the client asking again: every tick re-centres each demand
        // on the player's live position and offers the tiles that came into reach.
        c.True(Regex.IsMatch(builder,
                @"void Tick\(\)[\s\S]*?foreach \(Demand demand in demands\.Values\) Recentre\(demand, force: false\);[\s\S]*?SendOffers\(\);"),
            "a moving player's reach follows them on the server, then the new tiles are offered");

        string server = Source("src", "Net", "LodAssistServerSystem.cs");
        int handler = server.IndexOf("void OnSilhouetteTileRequest(", StringComparison.Ordinal);
        int drop = handler < 0 ? -1 : server.IndexOf("LodSilhouetteBuilder.MaxTileKeysPerRequest", handler, StringComparison.Ordinal);
        int queued = handler < 0 ? -1 : server.IndexOf("EnqueueMainThreadTask", handler, StringComparison.Ordinal);
        c.True(drop > handler && queued > drop,
            "the server drops an oversized tile request on the network thread, before queuing work");
    }

    /// <summary>
    /// 0.5.4-dev.16: bucketed 2-slot FIFO texture pool for TexSubImage2D reuse under a single
    /// isolated batch GL error + pixel-unpack guard, lazy coalesced Prepare() with mode-scoped
    /// cancellation that never strands terrain-fog requests, 1-frame publish/prepare stagger,
    /// publish-time mode/reach metadata, and flat CPU-only vh:prepare:farseer:* sub-phase marks.
    /// </summary>
    static void SeamFogUploadValidationAndLazyPrepare(Check c)
    {
        // Bucketed FIFO texture pool + no double-ownership invariant.
        c.Eq(256, LodTerrainRenderer.SilhouetteFogTexturePool.BucketEdge(2), "minimum edge rounds to 256 bucket");
        c.Eq(256, LodTerrainRenderer.SilhouetteFogTexturePool.BucketEdge(256), "exact 256 stays 256");
        c.Eq(512, LodTerrainRenderer.SilhouetteFogTexturePool.BucketEdge(257), "257 rounds up to 512 bucket");
        c.Eq(2048, LodTerrainRenderer.SilhouetteFogTexturePool.BucketEdge(4096), "edge caps at MaxFieldTextureEdge");
        c.True(LodTerrainRenderer.SilhouetteFogTexturePool.FitsBucket(512, 512, 300, 400),
            "512x512 spare fits 300x400 field");
        c.False(LodTerrainRenderer.SilhouetteFogTexturePool.FitsBucket(512, 512, 513, 400),
            "spare smaller than width is rejected");
        c.False(LodTerrainRenderer.SilhouetteFogTexturePool.FitsBucket(1024, 512, 200, 200),
            "oversized spare (> 2x bucket) is rejected so VRAM shrinks cleanly");

        var pool = new LodTerrainRenderer.SilhouetteFogTexturePool();
        var deleted = new List<int>();
        var slot1 = new LodTerrainRenderer.SilhouetteFogTextureSlot(101, 512, 512);
        var slot2 = new LodTerrainRenderer.SilhouetteFogTextureSlot(102, 512, 512);
        var slot3 = new LodTerrainRenderer.SilhouetteFogTextureSlot(103, 512, 512);
        var slot4 = new LodTerrainRenderer.SilhouetteFogTextureSlot(104, 512, 512);
        var slot5 = new LodTerrainRenderer.SilhouetteFogTextureSlot(105, 512, 512);
        pool.Return(slot1, retiredFrame: 10, deleted.Add);
        pool.Return(slot2, retiredFrame: 11, deleted.Add);
        pool.Return(slot3, retiredFrame: 12, deleted.Add);
        pool.Return(slot4, retiredFrame: 13, deleted.Add);
        c.Eq(4, pool.SpareCount, "pool holds up to 4 spares within byte budget");
        c.Eq(0, deleted.Count, "no deletion while within 4-slot cap and byte cap");
        bool threwDuplicate = false;
        try { pool.Return(slot1, retiredFrame: 14, deleted.Add); }
        catch (InvalidOperationException) { threwDuplicate = true; }
        c.True(threwDuplicate, "returning an already-pooled handle throws instead of creating double ownership");

        // Returning a 5th spare evicts the oldest (slot1 = 101) in FIFO order.
        pool.Return(slot5, retiredFrame: 14, deleted.Add);
        c.Eq(1, deleted.Count, "5th spare evicts oldest");
        c.Eq(101, deleted[0], "oldest handle (101) is evicted first");
        c.False(pool.TryTakeMatching(400, 400, currentFrame: 14, out _),
            "recently retired spares (< 4 frames old) are skipped to avoid GPU pipeline sync stalls");
        c.True(pool.TryTakeMatching(400, 400, currentFrame: 15, out var taken) && taken.Handle == 102,
            "TryTakeMatching borrows oldest aged matching spare (102) first (FIFO)");
        c.False(pool.ContainsHandle(102), "borrowed handle is removed from spare list (never live and spare)");
        pool.Clear(deleted.Add);
        c.Eq(0, pool.SpareCount, "Clear empties pool");
        c.Eq(0L, pool.SpareBytes, "Clear releases all spare bytes");
        c.Eq(4, deleted.Count, "Clear deletes remaining 3 spare handles (103, 104, 105)");

        // 0.5.4-dev.18: paired 768x768 publishes at 2-frame cadence (frames 0, 2, 4, 6, ...) must
        // reach steady-state 0 allocations after warm-up (6 textures total = 2 live + 4 spares = 27 MiB).
        var cadencePool = new LodTerrainRenderer.SilhouetteFogTexturePool();
        var cadenceDeleted = new List<int>();
        int nextHandle = 200;
        var liveMain = new LodTerrainRenderer.SilhouetteFogTextureSlot(nextHandle++, 768, 768);
        var liveRes = new LodTerrainRenderer.SilhouetteFogTextureSlot(nextHandle++, 768, 768);
        int allocsAfterWarmup = 0;
        for (int step = 1; step <= 10; step++)
        {
            long frame = step * 2L; // 2-frame stagger (publish -> 1 wait frame -> publish)
            if (!cadencePool.TryTakeMatching(570, 710, frame, out var newMain))
            {
                newMain = new LodTerrainRenderer.SilhouetteFogTextureSlot(nextHandle++, 768, 768);
                if (step >= 3) allocsAfterWarmup++;
            }
            if (!cadencePool.TryTakeMatching(570, 710, frame, out var newRes))
            {
                newRes = new LodTerrainRenderer.SilhouetteFogTextureSlot(nextHandle++, 768, 768);
                if (step >= 3) allocsAfterWarmup++;
            }
            long budget = LodTerrainRenderer.SilhouetteFogTexturePool.SpareByteBudget(newMain.Bytes + newRes.Bytes);
            cadencePool.Return(liveMain, frame, cadenceDeleted.Add, budget);
            cadencePool.Return(liveRes, frame, cadenceDeleted.Add, budget);
            liveMain = newMain;
            liveRes = newRes;
        }
        c.Eq(0, allocsAfterWarmup, "paired 768x768 publishes at 2-frame cadence hit 0 allocations after warm-up");
        c.Eq(0, cadenceDeleted.Count, "paired 768x768 publishes at 2-frame cadence trigger 0 evictions");
        c.True(cadencePool.SpareBytes <= 18L * 1024 * 1024, "768x768 spare bytes stay within 18 MiB budget");

        // Oversized retiree trap (ChatGPT R2): when live budget shrinks to 18 MiB, returning a 32 MiB
        // 2048x2048 retiree must delete the oversized retiree directly without evicting useful smaller spares.
        var budgetPool = new LodTerrainRenderer.SilhouetteFogTexturePool();
        var budgetDeleted = new List<int>();
        budgetPool.Return(new LodTerrainRenderer.SilhouetteFogTextureSlot(301, 768, 768), 10, budgetDeleted.Add, 18L * 1024 * 1024);
        budgetPool.Return(new LodTerrainRenderer.SilhouetteFogTextureSlot(302, 768, 768), 11, budgetDeleted.Add, 18L * 1024 * 1024);
        var huge = new LodTerrainRenderer.SilhouetteFogTextureSlot(399, 2048, 2048); // 32 MiB > 18 MiB budget
        budgetPool.Return(huge, 12, budgetDeleted.Add, 18L * 1024 * 1024);
        c.Eq(1, budgetDeleted.Count, "oversized retiree is deleted directly");
        c.Eq(399, budgetDeleted[0], "deleted handle is the oversized retiree (399), not smaller spares");
        c.Eq(2, budgetPool.SpareCount, "existing useful 768x768 spares survive oversized retiree rejection");

        // At 2048x2048 (32 MiB each), SpareByteBudget caps idle spares at 64 MiB (max 2 spares, not 128 MiB).
        long cap2048 = LodTerrainRenderer.SilhouetteFogTexturePool.SpareByteBudget(64L * 1024 * 1024);
        c.Eq(64L * 1024 * 1024, cap2048, "2048x2048 spare budget clamps at 64 MiB");
        var largePool = new LodTerrainRenderer.SilhouetteFogTexturePool();
        var largeDeleted = new List<int>();
        largePool.Return(new LodTerrainRenderer.SilhouetteFogTextureSlot(401, 2048, 2048), 1, largeDeleted.Add, cap2048);
        largePool.Return(new LodTerrainRenderer.SilhouetteFogTextureSlot(402, 2048, 2048), 2, largeDeleted.Add, cap2048);
        largePool.Return(new LodTerrainRenderer.SilhouetteFogTextureSlot(403, 2048, 2048), 3, largeDeleted.Add, cap2048);
        c.Eq(2, largePool.SpareCount, "2048x2048 pool evicts down to 2 spares (64 MiB) under byte cap");
        c.Eq(64L * 1024 * 1024, largePool.SpareBytes, "2048x2048 spare bytes never exceed 64 MiB cap");
        c.Eq(1, largeDeleted.Count, "3rd 2048x2048 spare evicts oldest (401)");
        c.Eq(401, largeDeleted[0], "evicted 2048x2048 spare is oldest handle");

        // ChatGPT R3 Blocker #2: cancellation inside BuildResidual must return its rented array to HalfPool.
        var mask = new LodSilhouetteSeamMask();
        LodSilhouetteCoverage halfTile = LodSilhouetteCoverage.Empty;
        for (int z = 0; z < 16; z++)
            for (int x = 0; x < 8; x++)
                halfTile = halfTile.WithCovered(x, z);
        mask.BeginBuild(0, 0, 0, 0, 42);
        mask.SetTile(0, 0, halfTile);
        mask.CompleteBuild();
        var prep = LodSilhouetteFogVolume.Prepare(mask, (_, _) => 100f);
        var halves = new LodSilhouetteFogVolume.HalfPool();
        LodSilhouetteFogFieldArrays builtField = LodSilhouetteFogVolume.Build(prep, default, null, halves);
        int expectedLength = builtField.HalfTexels.Length;
        using var cancelNow = new CancellationTokenSource();
        cancelNow.Cancel();
        bool residualCancelled = false;
        try
        {
            LodSilhouetteFogVolume.BuildResidual(
                builtField, builtField.Layer, null, 0f, 0.1f, prep.SpillBlocks, cancelNow.Token, halves);
        }
        catch (OperationCanceledException) { residualCancelled = true; }
        c.True(residualCancelled, "BuildResidual honours cancellation token");
        ushort[] reusedAfterCancel = halves.Rent(expectedLength);
        c.True(reusedAfterCancel.Length == expectedLength && !ReferenceEquals(reusedAfterCancel, builtField.HalfTexels),
            "BuildResidual cancellation returns its rented residual buffer back to HalfPool without leaking");
        halves.Return(reusedAfterCancel);
        halves.Return(builtField.HalfTexels);

        // Lazy Prepare coalescing gate: repeated queues while running coalesce without starting.
        var gate = new LodTerrainRenderer.SilhouetteFogBuildGate();
        c.False(gate.Queue(followsTerrain: false), "first queue while idle is not coalesced");
        c.True(gate.TryTakePendingForStart(out long rev1) && rev1 == 1 && gate.BuildRunning && !gate.HasPending,
            "idle worker slot immediately claims revision 1");
        c.False(gate.Queue(followsTerrain: false), "first queue while running marks pending without coalescing");
        c.True(gate.Queue(followsTerrain: false), "second queue while running coalesces without running Prepare");
        c.True(gate.Queue(followsTerrain: false), "third queue while running coalesces without running Prepare");
        c.False(gate.TryTakePendingForStart(out _), "cannot start a second build while one is running");
        c.False(gate.CompleteRunning(rev1), "older completed revision is rejected when newer work is queued");
        c.True(gate.TryTakePendingForStart(out long rev4) && rev4 == 4 && gate.BuildRunning && !gate.HasPending,
            "freed worker slot claims the latest coalesced revision (4)");
        c.True(gate.CompleteRunning(rev4), "completed build with no newer queue publishes as newest");

        // ChatGPT Blocker #2 scenario: settings reapply with Farseer off calls ReleaseSilhouetteTerrainMeshes
        // (outgoingFollowsTerrain: false) while a terrain-curtain update is running and another is pending.
        gate.Queue(followsTerrain: true);
        c.True(gate.TryTakePendingForStart(out long tRun) && gate.RunningFollowsTerrain, "starts terrain curtain build");
        gate.Queue(followsTerrain: true);
        c.True(gate.HasPending && gate.PendingFollowsTerrain, "newer terrain curtain request is pending");
        bool cancelOnFarseerDrop = gate.DropForMode(outgoingFollowsTerrain: false, out bool droppedOnFarseerDrop);
        c.False(cancelOnFarseerDrop || droppedOnFarseerDrop,
            "dropping Farseer mode leaves terrain-curtain running and pending work completely untouched");
        c.False(gate.CompleteRunning(tRun), "superseded terrain build does not publish");
        c.True(gate.TryTakePendingForStart(out long tNext) && gate.CompleteRunning(tNext),
            "pending terrain-curtain request starts and publishes cleanly after Farseer-off settings reapply");

        // Claude R2 scenario: Farseer build running, terrain-curtain build already queued, then
        // DropForMode(outgoingFollowsTerrain: false) cancels the obsolete Farseer build without
        // stranding the surviving terrain-curtain pending revision.
        gate.Queue(followsTerrain: false);
        c.True(gate.TryTakePendingForStart(out long fRun) && !gate.RunningFollowsTerrain, "starts Farseer build");
        gate.Queue(followsTerrain: true);
        c.True(gate.HasPending && gate.PendingFollowsTerrain, "terrain curtain request is pending behind Farseer");
        bool cancelFarseer = gate.DropForMode(outgoingFollowsTerrain: false, out bool droppedPending);
        c.True(cancelFarseer && !droppedPending && gate.HasPending,
            "DropForMode(Farseer) cancels running Farseer build while keeping pending terrain request");
        c.False(gate.CompleteRunning(fRun), "cancelled Farseer build does not publish");
        c.True(gate.TryTakePendingForStart(out long tAfterCancel) && gate.CompleteRunning(tAfterCancel),
            "surviving terrain request has its PendingRevision re-stamped and publishes cleanly");

        // Farseer takeover drops/cancels outgoing terrain work.
        gate.Queue(followsTerrain: true);
        c.True(gate.TryTakePendingForStart(out long tOld), "starts terrain build");
        gate.Queue(followsTerrain: true);
        bool cancelTerrain = gate.DropForMode(outgoingFollowsTerrain: true, out bool droppedTerrain);
        c.True(cancelTerrain && droppedTerrain && !gate.HasPending,
            "Farseer takeover drops pending terrain work and cancels running terrain build");
        c.False(gate.CompleteRunning(tOld), "obsolete terrain build does not publish after Farseer takeover");

        // Cancel invalidates both running and pending builds.
        gate.Queue(followsTerrain: false);
        c.True(gate.TryTakePendingForStart(out long revCancel), "starts build before Cancel");
        gate.Queue(followsTerrain: false);
        gate.Cancel();
        c.False(gate.HasPending || gate.BuildRunning, "Cancel clears both pending and running state");
        c.False(gate.CompleteRunning(revCancel), "cancelled revision never publishes as newest");

        // Wiring checks: single batch error + pixel-unpack guard, rollback, stagger, lazy Prepare,
        // publish-time mode metadata, dual-capacity shader uniforms, and CPU-only hitch marks.
        string fog = Source("src", "Render", "LodTerrainRenderer.SilhouetteFog.cs");
        string sil = Source("src", "Render", "LodTerrainRenderer.Silhouette.cs");
        string tfog = Source("src", "Render", "LodTerrainRenderer.TerrainFog.cs");
        string fogShader = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
            "assets", "dodenslandscapes", "shaders", "lodsilhouettefogvolume.fsh"));

        int batchStart = fog.IndexOf("void UploadSilhouetteFogBatch(", StringComparison.Ordinal);
        int batchEnd = batchStart < 0 ? -1 : fog.IndexOf("void RollbackSilhouetteFogTexture(", batchStart, StringComparison.Ordinal);
        string batchBody = batchStart >= 0 && batchEnd > batchStart ? fog[batchStart..batchEnd] : "";
        string unpackGuardSrc = Source("src", "Render", "Gpu", "LodGlPixelUnpackGuard.cs");
        c.True(batchBody.Contains("TryEstablishBaseline", StringComparison.Ordinal)
                && batchBody.Contains("LodGlPixelUnpackGuard.CaptureAndReset(alignment: 4, include3D: true)", StringComparison.Ordinal)
                && batchBody.Contains("unpackGuard.Restore();", StringComparison.Ordinal)
                && batchBody.Contains("GL.GetError()", StringComparison.Ordinal)
                && batchBody.Contains("RollbackSilhouetteFogTexture(next, nextReused);", StringComparison.Ordinal)
                && batchBody.Contains("RollbackSilhouetteFogTexture(nextResidual, residualReused);", StringComparison.Ordinal)
                && unpackGuardSrc.Contains("PixelUnpackBufferBinding", StringComparison.Ordinal)
                && unpackGuardSrc.Contains("UnpackRowLength", StringComparison.Ordinal)
                && unpackGuardSrc.Contains("UnpackSkipPixels", StringComparison.Ordinal)
                && unpackGuardSrc.Contains("UnpackSkipRows", StringComparison.Ordinal)
                && unpackGuardSrc.Contains("UnpackImageHeight", StringComparison.Ordinal)
                && unpackGuardSrc.Contains("UnpackSkipImages", StringComparison.Ordinal)
                && unpackGuardSrc.Contains("UnpackAlignment", StringComparison.Ordinal)
                && unpackGuardSrc.Contains("UnpackSwapBytes", StringComparison.Ordinal),
            "UploadSilhouetteFogBatch guards 2D/3D pixel-unpack state, runs one isolated batch GL.GetError(), and rolls back on failure");

        c.True(fog.Contains("frameCounter == silhouetteFogLastPublishFrame", StringComparison.Ordinal)
                && fog.Contains("silhouetteFogLastPublishFrame = frameCounter;", StringComparison.Ordinal),
            "publish and Prepare are staggered by 1 frame so one frame never stacks fogupload + fogswap + fogprep");

        int queueStart = fog.IndexOf("void QueueSilhouetteFogVolume(", StringComparison.Ordinal);
        int queueEnd = queueStart < 0 ? -1 : fog.IndexOf("void DropPendingSilhouetteFogRequest(", queueStart, StringComparison.Ordinal);
        string queueBody = queueStart >= 0 && queueEnd > queueStart ? fog[queueStart..queueEnd] : "";
        int startStart = fog.IndexOf("void StartPendingSilhouetteFogBuild(", StringComparison.Ordinal);
        int startEnd = startStart < 0 ? -1 : fog.IndexOf("void ReturnUnshownSilhouetteFogArrays(", startStart, StringComparison.Ordinal);
        string startBody = startStart >= 0 && startEnd > startStart ? fog[startStart..startEnd] : "";
        c.True(queueBody.Length > 0
                && !queueBody.Contains("LodSilhouetteFogVolume.Prepare(", StringComparison.Ordinal)
                && !queueBody.Contains("silhouetteFogReachBlocks =", StringComparison.Ordinal)
                && !queueBody.Contains("silhouetteFogCurtain =", StringComparison.Ordinal)
                && startBody.Contains("LodSilhouetteFogVolume.Prepare(", StringComparison.Ordinal)
                && startBody.Contains("request.ReachBlocks", StringComparison.Ordinal)
                && startBody.Contains("halves.Return(field?.HalfTexels);", StringComparison.Ordinal),
            "Prepare runs lazily with request.ReachBlocks, mode metadata applies at publish time, and worker cancellation returns rented halves");

        c.True(sil.Contains("silhouetteFogFieldTexture != 0 && !silhouetteFogCurtain;", StringComparison.Ordinal),
            "SilhouetteFogReady requires a published Farseer field rather than accepting an old terrain-curtain field");
        c.True(fogShader.All(ch => ch < 128)
                && fogShader.Contains("uniform vec2 fieldTextureSize;", StringComparison.Ordinal)
                && fogShader.Contains("uniform vec2 residualTextureSize;", StringComparison.Ordinal)
                && fogShader.Contains("vhFieldSampleUv(", StringComparison.Ordinal)
                && fog.Contains("p.Uniform(\"fieldTextureSize\"", StringComparison.Ordinal)
                && fog.Contains("p.Uniform(\"residualTextureSize\"", StringComparison.Ordinal),
            "lodsilhouettefogvolume.fsh is pure ASCII and samples fogField and fogResidual with independent backing texture sizes");

        string combined = fog + "\n" + sil + "\n" + tfog;
        foreach (string part in new[]
        {
            "HitchPrepareFarseerMeshes",
            "HitchPrepareFarseerShader",
            "HitchPrepareFarseerFogUpload",
            "HitchPrepareFarseerFogSwap",
            "HitchPrepareFarseerFogPrep",
            "HitchPrepareFarseerWalk",
            "HitchPrepareFarseerMask",
        })
            c.True(combined.Contains($"HitchPrepareFarseerOther, {part}, timeGpu: false", StringComparison.Ordinal),
                $"farseer sub-phase {part} uses HitchPrepareFarseerOther and is CPU-only (timeGpu: false)");
    }
}
