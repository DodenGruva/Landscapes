namespace VintageHorizons.Checks;

/// <summary>
/// Phase 8 cluster geometry and command granularity. These checks establish that the
/// clustered stream is an exact partition of the accepted packed stream, that every box
/// encloses the geometry its command draws, and that missing cluster data falls back as
/// one whole section rather than publishing a partial horizon.
/// </summary>
public static class PackedClusterChecks
{
    public static void Run(Check c)
    {
        GridAndExactCoverage(c);
        LocalBoundsAcrossLevels(c);
        ClusterCommands(c);
        SelectedClusterRetention(c);
        SelectiveClusteredMesherOutput(c);
        MissingClustersFailOpen(c);
        StandInQuartersSelectClusters(c);
    }

    /// <summary>
    /// A coarse section standing in for one waiting quarter submits that quarter's clusters and no
    /// others (0.4.135). Before, it submitted all sixteen and covered the three ready quarters too.
    /// </summary>
    static void StandInQuartersSelectClusters(Check c)
    {
        var backend = new FakeBackend();
        LodGpuArenaLimits small = new(256 * 1024, 8 * 1024 * 1024, 16);
        using var mirror = new LodGpuGeometryMirror(
            backend, 8 * 1024 * 1024,
            vertexLimits: small, indexLimits: small,
            packedLimits: small, clusteredPackedLimits: small);
        long key = LodWorld.SectionKey(3, 5, 6);
        MeshResult mesh = LodMesher.BuildMesh(Fixtures.Job(
            Fixtures.SolidSection(yTop: 70, yBottom: 5), key));
        mirror.Mirror(Publication(key, mesh, includeClusters: true));
        mirror.TryGet(key, out LodGpuGeometryMirror.MirroredSection section);

        int northEast = LodStandInPolicy.QuarterBit(1, 0);
        var expectedStarts = new List<int>();
        foreach (LodPackedCluster cluster in section.PackedClusters)
        {
            if (LodStandInPolicy.QuarterOfCluster(cluster.Cell) != northEast) continue;
            expectedStarts.Add((int)((section.FirstClusteredPackedQuad + cluster.FirstQuad)
                * LodPackedQuadFormat.PulledVerticesPerQuad));
        }
        c.True(expectedStarts.Count > 0 && expectedStarts.Count < section.PackedClusters.Length,
            "setup: one quarter holds some of the section's clusters, not all");

        var quarter = new LodGpuIndirectBuilder(packed: true, clustered: true);
        quarter.Begin();
        c.True(quarter.Add(section, Facts(key), quarters: northEast),
            "a stand-in covering one quarter is recorded");
        quarter.End(mirror);
        c.Eq(expectedStarts.Count, quarter.CommandCount, "it submits only that quarter's clusters");
        var starts = new List<int>();
        for (int i = 0; i < quarter.CommandCount; i++)
            starts.Add(LodGpuIndirectCommand.ReadInt(
                quarter.Commands, i, LodGpuPackedIndirectCommand.BaseVertexOffset));
        c.SeqEq(expectedStarts, starts, "and exactly those clusters' quad ranges");
        c.Eq(1, quarter.AddedSections, "coverage is still counted per section");

        var whole = new LodGpuIndirectBuilder(packed: true, clustered: true);
        whole.Begin();
        whole.Add(section, Facts(key));
        whole.End(mirror);
        c.Eq(section.PackedClusters.Length, whole.CommandCount,
            "an ordinary draw still submits every cluster");

        // A waiting quarter with no ground in it: recorded, nothing to draw, and not a failure -
        // a refusal here would be reported as a missing section and trip the required-path alarm.
        long cornerKey = LodWorld.SectionKey(3, 9, 9);
        MeshResult corner = LodMesher.BuildMesh(Fixtures.Job(NorthWestOnly(), cornerKey));
        mirror.Mirror(Publication(cornerKey, corner, includeClusters: true));
        mirror.TryGet(cornerKey, out LodGpuGeometryMirror.MirroredSection cornerSection);
        var empty = new LodGpuIndirectBuilder(packed: true, clustered: true);
        empty.Begin();
        c.True(empty.Add(cornerSection, Facts(cornerKey), quarters: LodStandInPolicy.QuarterBit(1, 1)),
            "a stand-in for a quarter with no ground in it is still recorded");
        c.Eq(0, empty.CommandCount, "with nothing to draw");
        c.Eq(0, empty.CandidatesDropped, "and is not counted as refused");
        int cornerMask = empty.CanAddClusterMask(cornerSection);
        c.True((cornerMask & VintageHorizons.Render.LodShadowMapMath.QuarterClusterCellsMask(0, 0)) != 0,
            "CanAddClusterMask reports populated NW cluster cells");
        c.Eq(0, cornerMask & VintageHorizons.Render.LodShadowMapMath.QuarterClusterCellsMask(1, 1),
            "CanAddClusterMask reports zero clusters in empty SE quarter");
    }

    /// <summary>Ground in the north-west quarter only.</summary>
    static LodSection NorthWestOnly()
    {
        var section = new LodSection();
        section.FindOrAddPaletteEntry(blockId: 1, color: 0x00806040, flags: 0);
        ulong[] run = { LodSection.PackRun(0, 30, 0) };
        for (int cz = 0; cz < LodSection.GridSize / 2; cz++)
            for (int cx = 0; cx < LodSection.GridSize / 2; cx++)
                section.SetColumn(LodSection.ColumnIndex(cx, cz), run);
        return section;
    }

    static void GridAndExactCoverage(Check c)
    {
        c.Eq(4, LodPackedClusterBuilder.SubdivisionsPerAxis,
            "the measured Phase 8 grid is four cells per axis");
        c.Eq(16, LodPackedClusterBuilder.CellCount,
            "a full section has at most sixteen cluster commands");
        c.Eq(16, LodPackedClusterBuilder.ColumnsPerCell,
            "cluster cells tile all sixty-four section columns exactly");

        MeshResult mesh = LodMesher.BuildMesh(Fixtures.Job(
            Fixtures.SolidSection(yTop: 40, yBottom: 3)));
        c.Eq(16, mesh.PackedOpaqueClusters.Length,
            "a full flat section populates every spatial cluster");
        c.True(mesh.ClusteredPackedOpaqueQuads.Length > mesh.PackedOpaqueQuads.Length,
            "the comparison records the real cost of splitting large greedy quads");

        int next = 0;
        foreach (LodPackedCluster cluster in mesh.PackedOpaqueClusters)
        {
            c.Eq(next, cluster.FirstQuad, $"cell {cluster.Cell} begins after the previous cell");
            next += cluster.QuadCount;
        }
        c.Eq(mesh.ClusteredPackedOpaqueQuads.Length / LodPackedQuadFormat.WordsPerQuad,
            next, "cluster ranges cover the complete stream with no gap or overlap");

        Dictionary<LodPackedFace, double> whole = Areas(mesh.PackedOpaqueQuads);
        Dictionary<LodPackedFace, double> split = Areas(mesh.ClusteredPackedOpaqueQuads);
        foreach (LodPackedFace face in Enum.GetValues<LodPackedFace>())
            c.Near(whole.GetValueOrDefault(face), split.GetValueOrDefault(face), 0.001,
                face + " area is unchanged by cluster subdivision");
    }

    static void LocalBoundsAcrossLevels(Check c)
    {
        foreach (int level in new[] { 0, 2, LodWorld.MaxLevel })
        {
            long key = LodWorld.SectionKey(level, 2, -3);
            MeshResult mesh = LodMesher.BuildMesh(Fixtures.Job(
                Fixtures.SolidSection(yTop: 80, yBottom: 7), key));
            int step = LodWorld.ColumnStepBlocks(level);

            foreach (LodPackedCluster cluster in mesh.PackedOpaqueClusters)
            {
                int cellX = cluster.Cell % LodPackedClusterBuilder.SubdivisionsPerAxis;
                int cellZ = cluster.Cell / LodPackedClusterBuilder.SubdivisionsPerAxis;
                float cellMinX = cellX * LodPackedClusterBuilder.ColumnsPerCell * step;
                float cellMaxX = cellMinX + LodPackedClusterBuilder.ColumnsPerCell * step;
                float cellMinZ = cellZ * LodPackedClusterBuilder.ColumnsPerCell * step;
                float cellMaxZ = cellMinZ + LodPackedClusterBuilder.ColumnsPerCell * step;
                c.True(cluster.MinX >= cellMinX && cluster.MaxX <= cellMaxX
                    && cluster.MinZ >= cellMinZ && cluster.MaxZ <= cellMaxZ,
                    $"L{level} cell {cluster.Cell} bounds stay inside their spatial cell");

                for (int q = 0; q < cluster.QuadCount; q++)
                {
                    int quad = cluster.FirstQuad + q;
                    for (int v = 0; v < LodPackedQuadFormat.VerticesPerQuad; v++)
                    {
                        LodPackedQuadFormat.DecodeVertex(
                            mesh.ClusteredPackedOpaqueQuads, quad, v, step,
                            out float x, out float y, out float z, out _);
                        c.True(x >= cluster.MinX && x <= cluster.MaxX
                            && y >= cluster.MinY && y <= cluster.MaxY
                            && z >= cluster.MinZ && z <= cluster.MaxZ,
                            $"L{level} cell {cluster.Cell} bounds enclose quad {q} vertex {v}");
                    }
                }
            }
        }
    }

    static void ClusterCommands(Check c)
    {
        var backend = new FakeBackend();
        LodGpuArenaLimits small = new(256 * 1024, 8 * 1024 * 1024, 16);
        using var mirror = new LodGpuGeometryMirror(
            backend, 8 * 1024 * 1024,
            vertexLimits: small, indexLimits: small,
            packedLimits: small, clusteredPackedLimits: small);
        long key = LodWorld.SectionKey(2, 3, -4);
        MeshResult mesh = LodMesher.BuildMesh(Fixtures.Job(
            Fixtures.SolidSection(yTop: 70, yBottom: 5), key));
        c.True(mirror.Mirror(Publication(key, mesh, includeClusters: true)),
            "the clustered companion publishes beside accepted geometry");
        mirror.TryGet(key, out LodGpuGeometryMirror.MirroredSection section);
        c.True(section.ClusteredPackedQuads.IsLive,
            "cluster commands never point at an uncommitted arena range");
        c.Eq(mesh.PackedOpaqueClusters.Length, section.PackedClusters.Length,
            "the mirror copies the complete immutable cluster table");

        LodGpuSectionFacts facts = Facts(key);
        var builder = new LodGpuIndirectBuilder(packed: true, clustered: true);
        builder.Begin();
        c.True(builder.Add(section, facts), "one CPU-approved section admits all its clusters");
        builder.End(mirror);

        c.True(builder.Packed && builder.Clustered,
            "the command list identifies clustered packed geometry explicitly");
        c.Eq(1, builder.AddedSections, "coverage remains section-based");
        c.Eq(section.PackedClusters.Length, builder.CommandCount,
            "one independently culled command is emitted per populated cluster");
        c.Eq(1, builder.Batches.Count,
            "clusters sharing one regional page remain one multi-draw batch");

        for (int i = 0; i < section.PackedClusters.Length; i++)
        {
            LodPackedCluster cluster = section.PackedClusters[i];
            c.Eq((uint)(cluster.QuadCount * LodPackedQuadFormat.IndicesPerQuad),
                LodGpuIndirectCommand.ReadUInt(
                    builder.Commands, i, LodGpuPackedIndirectCommand.CountOffset),
                $"cluster {i} command covers only its contiguous quad range");
            c.Eq((int)((section.FirstClusteredPackedQuad + cluster.FirstQuad)
                    * LodPackedQuadFormat.PulledVerticesPerQuad),
                LodGpuIndirectCommand.ReadInt(
                    builder.Commands, i, LodGpuPackedIndirectCommand.BaseVertexOffset),
                $"cluster {i} command starts at its own packed range");
            c.Near(facts.OriginRelX + cluster.MinX,
                LodGpuCullBox.ReadFloat(builder.Boxes, i, LodGpuCullBox.MinOffset),
                0.0001, $"cluster {i} cull box uses its local X minimum");
            c.Near(facts.OriginRelY + cluster.MinY,
                LodGpuCullBox.ReadFloat(builder.Boxes, i, LodGpuCullBox.MinOffset + 4),
                0.0001, $"cluster {i} cull box uses its geometry Y minimum");
            c.Near(facts.OriginRelZ + cluster.MaxZ,
                LodGpuCullBox.ReadFloat(builder.Boxes, i, LodGpuCullBox.MaxOffset + 8),
                0.0001, $"cluster {i} cull box uses its local Z maximum");
            c.Near(facts.SectionSize,
                LodGpuSectionRecord.ReadFloat(
                    builder.Records, i, LodGpuSectionRecord.SectionSizeOffset),
                0.0001, $"cluster {i} keeps whole-section shader addressing");
        }
    }

    static void MissingClustersFailOpen(Check c)
    {
        var backend = new FakeBackend();
        LodGpuArenaLimits small = new(256 * 1024, 8 * 1024 * 1024, 16);
        using var mirror = new LodGpuGeometryMirror(
            backend, 8 * 1024 * 1024,
            vertexLimits: small, indexLimits: small,
            packedLimits: small, clusteredPackedLimits: small);
        long key = LodWorld.SectionKey(0, 7, 9);
        MeshResult mesh = LodMesher.BuildMesh(Fixtures.Job(
            Fixtures.SolidSection(yTop: 20, yBottom: 2), key));
        mirror.Mirror(Publication(key, mesh, includeClusters: false));
        mirror.TryGet(key, out LodGpuGeometryMirror.MirroredSection section);

        var clusters = new LodGpuIndirectBuilder(packed: true, clustered: true);
        clusters.Begin();
        c.False(clusters.Add(section, Facts(key)),
            "missing cluster publication refuses the complete section command set");
        c.Eq(1, clusters.CandidatesDropped,
            "the refused cluster section remains visible in telemetry");
        c.Eq(0, clusters.CommandCount,
            "a failure cannot leave a partially drawn cluster set");

        var whole = new LodGpuIndirectBuilder(packed: true);
        whole.Begin();
        c.True(whole.Add(section, Facts(key)),
            "the accepted whole-section packed fallback remains ready");
    }

    static void SelectedClusterRetention(Check c)
    {
        var backend = new FakeBackend();
        LodGpuArenaLimits small = new(256 * 1024, 8 * 1024 * 1024, 16);
        using var mirror = new LodGpuGeometryMirror(
            backend, 8 * 1024 * 1024,
            vertexLimits: small, indexLimits: small,
            packedLimits: small, clusteredPackedLimits: small,
            retention: LodGpuGeometryRetention.ClusteredPacked);
        long key = LodWorld.SectionKey(2, -5, 6);
        MeshResult mesh = LodMesher.BuildMesh(Fixtures.Job(
            Fixtures.SolidSection(yTop: 70, yBottom: 5), key));

        c.True(mirror.Mirror(Publication(key, mesh, includeClusters: true)),
            "the selected cluster-only representation publishes");
        mirror.TryGet(key, out LodGpuGeometryMirror.MirroredSection section);
        c.False(section.Vertices.IsLive || section.Indices.IsLive,
            "cluster selection retains no expanded regional spans");
        c.False(section.PackedQuads.IsLive,
            "cluster selection retains no unused whole-section packed span");
        c.True(section.ClusteredPackedQuads.IsLive,
            "cluster selection retains the exact selected stream");
        c.Eq(0L, mirror.LiveBytes, "expanded regional live bytes remain zero");
        c.Eq(0L, mirror.PackedLiveBytes, "whole-section packed live bytes remain zero");
        c.True(mirror.ClusteredPackedLiveBytes > 0,
            "the selected cluster bytes are reported");

        var clustered = new LodGpuIndirectBuilder(packed: true, clustered: true);
        clustered.Begin();
        c.True(clustered.Add(section, Facts(key)),
            "the selected cluster stream still builds complete commands");
        clustered.End(mirror);
        c.True(clustered.CommandCount > 0,
            "the selected cluster-only arena remains drawable");

        var whole = new LodGpuIndirectBuilder(packed: true);
        whole.Begin();
        c.False(whole.Add(section, Facts(key)),
            "an unselected whole-section copy is absent rather than silently retained");
    }

    /// <summary>
    /// Step 1A: production jobs request ClusteredPacked only, emitting zero expanded or
    /// flat-packed opaque arrays while keeping semantic counts, texture-slot presence,
    /// opaque/water height spans, shadow tops, ground coverage, water arrays, cave-audit
    /// counts, and cluster geometry byte-identical — and mirroring without Xyz.
    /// </summary>
    static void SelectiveClusteredMesherOutput(Check c)
    {
        long key = LodWorld.SectionKey(0, 2, -3);
        // Mixed terrain + water + nonzero texture slots so greedy quads, water output,
        // shadow tops, and texture-slot flags are all exercised together.
        LodSection section = new();
        int stone = section.FindOrAddPaletteEntry(
            blockId: 1, color: unchecked((int)0xFF808080), flags: 0, textureSlot: 7);
        int water = section.FindOrAddPaletteEntry(
            blockId: 2, color: unchecked((int)0x80205090), flags: LodPaletteEntry.FlagWater);
        var batch = new ulong[]?[LodSection.GridSize * LodSection.GridSize];
        for (int cz = 0; cz < LodSection.GridSize; cz++)
        {
            for (int cx = 0; cx < LodSection.GridSize; cx++)
            {
                int top = 32 + ((cx + cz * 3) & 7);
                if (cx < 24 && cz < 24)
                {
                    // Submerged riverbed with water above it.
                    batch[LodSection.ColumnIndex(cx, cz)] =
                    [
                        LodSection.PackRun(stone, 28, 4),
                        LodSection.PackRun(water, 34, 28),
                    ];
                }
                else
                {
                    batch[LodSection.ColumnIndex(cx, cz)] = [LodSection.PackRun(stone, top, 4)];
                }
            }
        }
        section.ReplaceColumns(batch, out _);

        MeshJob allJob = Fixtures.Job(section, key, emitTextureSlots: true);
        MeshJob clusteredJob = Fixtures.Job(section, key, emitTextureSlots: true);
        clusteredJob.OpaqueOutput = LodGpuGeometryRetention.ClusteredPacked;

        MeshResult full = LodMesher.BuildMesh(allJob);
        MeshResult lean = LodMesher.BuildMesh(clusteredJob);

        c.Eq(0, lean.Xyz.Length, "clustered-only production mesh emits no expanded Xyz array");
        c.Eq(0, lean.Rgba.Length, "clustered-only production mesh emits no expanded Rgba array");
        c.Eq(0, lean.Indices.Length, "clustered-only production mesh emits no expanded Indices array");
        c.Eq(0, lean.PackedOpaqueQuads.Length, "clustered-only production mesh emits no flat-packed array");
        c.Eq(0, lean.PackedOpaqueQuadCount, "clustered-only production mesh reports zero flat-packed quads");
        c.True(full.HasTextureSlots, "textured fixture reports opaque texture slots under full output");
        c.Eq(full.HasTextureSlots, lean.HasTextureSlots, "HasTextureSlots is preserved without expanded arrays");
        c.Eq(full.VertexCount, lean.VertexCount, "semantic opaque vertex count is preserved");
        c.Eq(full.IndexCount, lean.IndexCount, "semantic opaque index count is preserved");
        c.True(full.WaterIndexCount > 0, "mixed fixture emits live water geometry");
        c.Eq(full.WaterVertexCount, lean.WaterVertexCount, "water vertex count is preserved");
        c.Eq(full.WaterIndexCount, lean.WaterIndexCount, "water index count is preserved");
        c.True(full.WaterXyz.AsSpan(0, full.WaterVertexCount * 3)
            .SequenceEqual(lean.WaterXyz.AsSpan(0, lean.WaterVertexCount * 3)),
            "water position array prefix is identical");
        c.True(full.WaterRgba.AsSpan(0, full.WaterVertexCount * 4)
            .SequenceEqual(lean.WaterRgba.AsSpan(0, lean.WaterVertexCount * 4)),
            "water colour array prefix is identical");
        c.True(full.WaterIndices.AsSpan(0, full.WaterIndexCount)
            .SequenceEqual(lean.WaterIndices.AsSpan(0, lean.WaterIndexCount)),
            "water index array prefix is identical");
        c.Eq(full.Heights.Opaque, lean.Heights.Opaque, "opaque height span is preserved");
        c.Eq(full.Heights.Water, lean.Heights.Water, "water height span is preserved");
        c.Eq(full.ShadowTopsSide, lean.ShadowTopsSide, "coarse shadow-top side is preserved");
        c.True((full.ShadowTops ?? []).AsSpan().SequenceEqual((lean.ShadowTops ?? []).AsSpan()),
            "coarse shadow tops are preserved");
        c.Eq(full.FineShadowTopsSide, lean.FineShadowTopsSide, "fine shadow-top side is preserved");
        c.True((full.FineShadowTops ?? []).AsSpan().SequenceEqual((lean.FineShadowTops ?? []).AsSpan()),
            "fine shadow tops are preserved");
        c.Eq(full.OpaqueGroundCoverage.CellsPerEdge, lean.OpaqueGroundCoverage.CellsPerEdge,
            "opaque ground coverage dimensions are preserved");
        bool coverageMatches = true;
        for (int cz = 0; cz < full.OpaqueGroundCoverage.CellsPerEdge; cz++)
        {
            for (int cx = 0; cx < full.OpaqueGroundCoverage.CellsPerEdge; cx++)
            {
                if (full.OpaqueGroundCoverage.Covered(cx, cz) != lean.OpaqueGroundCoverage.Covered(cx, cz))
                    coverageMatches = false;
            }
        }
        c.True(coverageMatches, "opaque ground coverage cells are preserved");
        c.True(full.ClusteredPackedOpaqueQuads.SequenceEqual(lean.ClusteredPackedOpaqueQuads),
            "clustered-only opaque quads match full-output quads word for word");
        c.True(full.PackedOpaqueClusters.SequenceEqual(lean.PackedOpaqueClusters),
            "clustered-only cluster descriptors match full-output descriptors");
        long fullOpaqueExpandedBytes = full.VertexCount * 16L + full.IndexCount * sizeof(int);
        c.True(lean.EstimatedClusteredPackedOpaqueBytes * 5L <= fullOpaqueExpandedBytes,
            "clustered-only opaque upload byte estimate drops at least 5x relative to expanded");

        // Cave-culling parity: AuditVerticesWithCulling and VertexCount must match between
        // All and ClusteredPacked outputs.
        allJob.CaveCullReach = 24;
        clusteredJob.CaveCullReach = 24;
        long auditBeforeFull = System.Threading.Interlocked.Read(ref LodMesher.AuditVerticesWithCulling);
        MeshResult culledFull = LodMesher.BuildMesh(allJob);
        long auditDeltaFull = System.Threading.Interlocked.Read(ref LodMesher.AuditVerticesWithCulling) - auditBeforeFull;
        long auditBeforeLean = System.Threading.Interlocked.Read(ref LodMesher.AuditVerticesWithCulling);
        MeshResult culledLean = LodMesher.BuildMesh(clusteredJob);
        long auditDeltaLean = System.Threading.Interlocked.Read(ref LodMesher.AuditVerticesWithCulling) - auditBeforeLean;
        c.Eq(culledFull.VertexCount, culledLean.VertexCount,
            "cave-culled vertex count matches between All and ClusteredPacked");
        c.Eq(auditDeltaFull, auditDeltaLean,
            "AuditVerticesWithCulling advances identically without expanded arrays");
        clusteredJob.CaveCullReach = 0;

        MeshResult pooled = LodMesher.BuildMesh(clusteredJob, pooledOutput: true);
        c.Eq(0, pooled.Xyz.Length, "pooled clustered-only mesh rents no expanded Xyz array");
        c.Eq(lean.HasTextureSlots, pooled.HasTextureSlots, "pooled clustered-only mesh keeps HasTextureSlots");
        c.Eq(lean.WaterVertexCount, pooled.WaterVertexCount, "pooled clustered-only mesh keeps water vertex count");
        c.Eq(lean.WaterIndexCount, pooled.WaterIndexCount, "pooled clustered-only mesh keeps water index count");
        c.Eq(lean.ClusteredPackedOpaqueQuadCount, pooled.ClusteredPackedOpaqueQuadCount,
            "pooled clustered-only mesh preserves live clustered quad count");
        c.Eq(lean.EstimatedClusteredPackedOpaqueBytes, pooled.EstimatedClusteredPackedOpaqueBytes,
            "pooled clustered-only byte estimate matches exact output");
        c.True(lean.WaterXyz.AsSpan(0, lean.WaterVertexCount * 3)
            .SequenceEqual(pooled.WaterXyz.AsSpan(0, pooled.WaterVertexCount * 3)),
            "pooled water position prefix matches exact output");
        c.True(lean.WaterRgba.AsSpan(0, lean.WaterVertexCount * 4)
            .SequenceEqual(pooled.WaterRgba.AsSpan(0, pooled.WaterVertexCount * 4)),
            "pooled water colour prefix matches exact output");
        c.True(lean.WaterIndices.AsSpan(0, lean.WaterIndexCount)
            .SequenceEqual(pooled.WaterIndices.AsSpan(0, pooled.WaterIndexCount)),
            "pooled water index prefix matches exact output");
        int clusteredWords = pooled.ClusteredPackedOpaqueQuadCount * LodPackedQuadFormat.WordsPerQuad;
        c.True(lean.ClusteredPackedOpaqueQuads.AsSpan()
            .SequenceEqual(pooled.ClusteredPackedOpaqueQuads.AsSpan(0, clusteredWords)),
            "pooled clustered-only quad prefix matches exact clustered-only quads");
        pooled.ReturnPooledArrays();

        var backend = new FakeBackend();
        LodGpuArenaLimits small = new(256 * 1024, 8 * 1024 * 1024, 16);
        using var mirror = new LodGpuGeometryMirror(
            backend, 8 * 1024 * 1024,
            vertexLimits: small, indexLimits: small,
            packedLimits: small, clusteredPackedLimits: small,
            retention: LodGpuGeometryRetention.ClusteredPacked);
        var pub = new LodRenderPublication(
            new LodRenderResourceIdentity(1, key, 1, 1, 0),
            null, null,
            lean.VertexCount, lean.IndexCount, 0, 0, 0,
            new LodRenderGeometry(
                null, null, null,
                null, 0,
                lean.ClusteredPackedOpaqueQuads, lean.PackedOpaqueClusters));
        LodGpuMirrorOutcome outcome = mirror.TryMirror(pub, retainPreviousOnFailure: true, out long uploaded);
        c.Eq(LodGpuMirrorOutcome.Mirrored, outcome,
            "clustered-only mirror publishes when expanded Xyz/Rgba/Indices are null");
        c.Eq(lean.EstimatedClusteredPackedOpaqueBytes, uploaded,
            "transactional mirror reports exact clustered packed upload bytes");
        c.True(mirror.TryGet(key, out LodGpuGeometryMirror.MirroredSection mirrored),
            "mirrored clustered-only section is resident without expanded arrays");
        var builder = new LodGpuIndirectBuilder(packed: true, clustered: true);
        builder.Begin();
        c.True(builder.Add(mirrored, Facts(key)),
            "clustered-only section built without Xyz remains drawable");
        builder.End(mirror);
        c.True(builder.CommandCount > 0, "clustered-only mirror produces draw commands");
    }

    static Dictionary<LodPackedFace, double> Areas(uint[] words)
    {
        var result = new Dictionary<LodPackedFace, double>();
        int quads = words.Length / LodPackedQuadFormat.WordsPerQuad;
        for (int q = 0; q < quads; q++)
        {
            double area = TriangleArea(words, q, 0, 1, 2)
                + TriangleArea(words, q, 3, 4, 5);
            LodPackedFace face = LodPackedQuadFormat.FaceOf(words, q);
            result[face] = result.GetValueOrDefault(face) + area;
        }
        return result;
    }

    static double TriangleArea(uint[] words, int quad, int a, int b, int d)
    {
        LodPackedQuadFormat.DecodeVertex(words, quad, a, 1,
            out float ax, out float ay, out float az, out _);
        LodPackedQuadFormat.DecodeVertex(words, quad, b, 1,
            out float bx, out float by, out float bz, out _);
        LodPackedQuadFormat.DecodeVertex(words, quad, d, 1,
            out float dx, out float dy, out float dz, out _);
        double ux = bx - ax, uy = by - ay, uz = bz - az;
        double vx = dx - ax, vy = dy - ay, vz = dz - az;
        double cx = uy * vz - uz * vy;
        double cy = uz * vx - ux * vz;
        double cz = ux * vy - uy * vx;
        return 0.5 * Math.Sqrt(cx * cx + cy * cy + cz * cz);
    }

    static LodRenderPublication Publication(long key, MeshResult mesh, bool includeClusters)
    {
        return new LodRenderPublication(
            new LodRenderResourceIdentity(1, key, 1, 1, 0),
            null, null,
            mesh.VertexCount, mesh.IndexCount, 0, 0, 0,
            new LodRenderGeometry(
                mesh.Xyz, mesh.Rgba, mesh.Indices,
                mesh.PackedOpaqueQuads, mesh.PackedOpaqueQuadCount,
                includeClusters ? mesh.ClusteredPackedOpaqueQuads : null,
                includeClusters ? mesh.PackedOpaqueClusters : null));
    }

    static LodGpuSectionFacts Facts(long key)
    {
        int footprint = LodWorld.KeyFootprintBlocks(key);
        return new LodGpuSectionFacts(
            key,
            OriginRelX: 100f,
            OriginRelY: -64f,
            OriginRelZ: -250f,
            SectionSize: footprint,
            NoiseOriginX: 1000f,
            NoiseOriginZ: -2000f,
            ColumnBlocks: LodWorld.ColumnStepBlocks(LodWorld.KeyLevel(key)),
            MaskOriginX: 0,
            MaskOriginZ: 0,
            OpenEdges: 0,
            BoxMinY: -60f,
            BoxMaxY: 20f);
    }

    sealed class FakeBackend : ILodGpuArenaBackend
    {
        readonly Dictionary<(LodGpuArenaKind Kind, int Page), byte[]> pages = new();
        int nextPage = 1;
        long nextFence = 1;

        public int CreatePage(LodGpuArenaKind kind, long bytes)
        {
            int page = nextPage++;
            pages[(kind, page)] = new byte[bytes];
            return page;
        }

        public bool Upload(LodGpuArenaKind kind, int page, long offset, ReadOnlySpan<byte> data)
        {
            if (!pages.TryGetValue((kind, page), out byte[]? target)) return false;
            data.CopyTo(target.AsSpan((int)offset));
            return true;
        }

        public bool TryRead(LodGpuArenaKind kind, int page, long offset, Span<byte> destination)
        {
            if (!pages.TryGetValue((kind, page), out byte[]? source)) return false;
            source.AsSpan((int)offset, destination.Length).CopyTo(destination);
            return true;
        }

        public void DeletePage(LodGpuArenaKind kind, int page) => pages.Remove((kind, page));
        public long CreateFence() => nextFence++;
        public bool FenceSignaled(long fence) => true;
        public void DeleteFence(long fence) { }
    }
}
