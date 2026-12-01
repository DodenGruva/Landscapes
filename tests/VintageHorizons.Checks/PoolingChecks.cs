using VintageHorizons.Silhouette;

namespace VintageHorizons.Checks;

/// <summary>
/// 0.4.131's reused storage must produce exactly what fresh storage does. Reuse fails quietly:
/// a value a previous job left in a buffer, read where the new job wrote nothing, is a wrong
/// texel or vertex that looks like ordinary terrain or fog. So each pooled path is compared
/// bit for bit with the allocating one, after the reused storage has been dirtied by a job of
/// a different shape and size.
/// </summary>
public static class PoolingChecks
{
    public static void Run(Check c)
    {
        FogBuildsMatchFreshStorage(c);
        PooledMeshesMatchExactOnes(c);
        PooledClusteredDirectUploadAndOwnership(c);
        BorrowedCaveFillMatchesTheCopy(c);
        ColumnBatchesComeBackClean(c);
    }

    const float Spill = LodSilhouetteFogVolume.DefaultSpillBlocks;

    static LodSilhouetteFogVolume.Prepared FogInput(int tilesWide, ulong signature, int shift)
    {
        var mask = new LodSilhouetteSeamMask();
        mask.BeginBuild(0, 0, tilesWide - 1, 0, signature);
        for (int tile = 0; tile < tilesWide; tile++)
        {
            var coverage = LodSilhouetteCoverage.Empty;
            for (int z = 0; z < LodSilhouetteField.CoverageCellsPerEdge; z++)
                for (int x = 0; x < 4 + z / 2 + shift; x++)
                    coverage = coverage.WithCovered(x, z);
            mask.SetTile(tile, 0, coverage);
        }
        mask.CompleteBuild();
        return LodSilhouetteFogVolume.Prepare(mask, (x, z) => 80f + x + z, Spill, 8f);
    }

    static void FogBuildsMatchFreshStorage(Check c)
    {
        LodSilhouetteFogVolume.Prepared before = FogInput(1, 41, 0);
        LodSilhouetteFogVolume.Prepared moved = FogInput(1, 42, 2);
        LodSilhouetteFogVolume.Prepared wide = FogInput(2, 43, 1);

        LodSilhouetteFogFieldArrays freshBefore = LodSilhouetteFogVolume.Build(before);
        LodSilhouetteFogFieldArrays freshMoved = LodSilhouetteFogVolume.Build(moved);
        LodSilhouetteFogFieldArrays freshWide = LodSilhouetteFogVolume.Build(wide);
        c.True(freshWide.Width * freshWide.Height != freshBefore.Width * freshBefore.Height,
            "the fixture really has fields of two sizes");

        var scratch = new LodSilhouetteFogVolume.Scratch();
        var halves = new LodSilhouetteFogVolume.HalfPool();

        LodSilhouetteFogFieldArrays pooled = LodSilhouetteFogVolume.Build(before, default, scratch, halves);
        SameField(c, freshBefore, pooled, "a pooled build matches a fresh one");
        halves.Return(pooled.HalfTexels);

        // A larger field through the same storage, then the first again: whatever the larger
        // one left behind must not show through.
        pooled = LodSilhouetteFogVolume.Build(wide, default, scratch, halves);
        SameField(c, freshWide, pooled, "a pooled build of a larger field matches a fresh one");
        halves.Return(pooled.HalfTexels);
        pooled = LodSilhouetteFogVolume.Build(before, default, scratch, halves);
        SameField(c, freshBefore, pooled,
            "a pooled build after a larger one leaves nothing of it behind");
        c.True(pooled.HalfTexels.Length >= freshBefore.HalfTexels.Length,
            "a pooled field's array can be longer than its texels");
        c.True(halves.Reused > 0, "the half-float arrays really are reused");

        // The residual: carried from the shown field onto the moved one, in pooled storage
        // that last held a different residual.
        LodSilhouetteFogResidual? fresh = LodSilhouetteFogVolume.BuildResidual(
            freshMoved, freshBefore.Layer, null, 0f, 0.1f, Spill);
        LodSilhouetteFogFieldArrays shown = pooled;
        // Junk where the moved field and its residual will be rented: a large half-float in
        // every element, so anything not written shows up as a mismatch.
        for (int i = 0; i < 2; i++)
        {
            ushort[] dirty = halves.Rent(freshMoved.Width * freshMoved.Height * 4);
            Array.Fill(dirty, (ushort)0x7BFF);
            halves.Return(dirty);
        }
        LodSilhouetteFogFieldArrays movedPooled = LodSilhouetteFogVolume.Build(moved, default, scratch, halves);
        SameField(c, freshMoved, movedPooled, "the moved field matches in pooled storage too");
        LodSilhouetteFogResidual? residual = LodSilhouetteFogVolume.BuildResidual(
            movedPooled, shown.Layer, null, 0f, 0.1f, Spill, default, halves);
        c.True(fresh != null && residual != null, "the moved seam leaves a residual both ways");
        if (fresh != null && residual != null)
        {
            int n = fresh.Layer.Width * fresh.Layer.Height * 4;
            c.True(fresh.Layer.Width == residual.Layer.Width
                    && fresh.Layer.Height == residual.Layer.Height
                    && fresh.MaxWeight == residual.MaxWeight
                    && fresh.LiveTexels == residual.LiveTexels
                    && fresh.Layer.HalfTexels.AsSpan(0, n).SequenceEqual(residual.Layer.HalfTexels.AsSpan(0, n)),
                "a pooled residual matches a fresh one, read through a pooled shown layer");
        }
    }

    static void SameField(Check c, LodSilhouetteFogFieldArrays expected,
        LodSilhouetteFogFieldArrays actual, string what)
    {
        int n = expected.Width * expected.Height * 4;
        bool same = expected.Width == actual.Width && expected.Height == actual.Height
            && expected.OriginBlockX == actual.OriginBlockX && expected.OriginBlockZ == actual.OriginBlockZ
            && expected.TexelBlocks == actual.TexelBlocks
            && expected.CoreBlocks == actual.CoreBlocks
            && expected.StaircaseDeviationBlocks == actual.StaircaseDeviationBlocks
            && expected.PathSamples == actual.PathSamples
            && actual.Texels.Length >= n && actual.HalfTexels.Length >= n
            && expected.Texels.AsSpan(0, n).SequenceEqual(actual.Texels.AsSpan(0, n))
            && expected.HalfTexels.AsSpan(0, n).SequenceEqual(actual.HalfTexels.AsSpan(0, n));
        c.True(same, what);
    }

    /// <summary>Uneven ground, with a lake over part of it, so both passes emit.</summary>
    static LodSection Terrain(int seed)
    {
        var s = new LodSection();
        s.FindOrAddPaletteEntry(blockId: 1, color: 0x00806040, flags: 0);
        s.FindOrAddPaletteEntry(blockId: 2, color: 0x00304080, flags: LodPaletteEntry.FlagWater);
        for (int col = 0; col < Fixtures.Total; col++)
        {
            int ground = 20 + (col * 7 + seed * 13) % 11;
            bool lake = (col / LodSection.GridSize + seed) % 5 == 0 && ground < 26;
            ulong[] runs = lake
                ? new[] { LodSection.PackRun(1, 28, ground), LodSection.PackRun(0, ground, 0) }
                : new[] { LodSection.PackRun(0, ground, 0) };
            s.SetColumn(col, runs);
        }
        return s;
    }

    static void PooledMeshesMatchExactOnes(Check c)
    {
        LodSection[] sections = { Terrain(1), Fixtures.SolidSection(yTop: 12), Terrain(4), Terrain(1) };
        bool allSame = true, anyWater = false;
        for (int i = 0; i < sections.Length; i++)
        {
            MeshResult exact = LodMesher.BuildMesh(Fixtures.Job(sections[i]));
            MeshResult pooled = LodMesher.BuildMesh(Fixtures.Job(sections[i]), pooledOutput: true);
            anyWater |= exact.WaterIndexCount > 0;
            allSame &= pooled.ArraysPooled
                && exact.VertexCount == pooled.VertexCount && exact.IndexCount == pooled.IndexCount
                && exact.WaterVertexCount == pooled.WaterVertexCount
                && exact.WaterIndexCount == pooled.WaterIndexCount
                && exact.PackedOpaqueQuadCount == pooled.PackedOpaqueQuadCount
                && exact.ClusteredPackedOpaqueQuadCount == pooled.ClusteredPackedOpaqueQuadCount
                && Prefix(exact.Xyz, pooled.Xyz, exact.VertexCount * 3)
                && Prefix(exact.Rgba, pooled.Rgba, exact.VertexCount * 4)
                && Prefix(exact.Indices, pooled.Indices, exact.IndexCount)
                && Prefix(exact.PackedOpaqueQuads, pooled.PackedOpaqueQuads,
                    exact.PackedOpaqueQuadCount * LodPackedQuadFormat.WordsPerQuad)
                && Prefix(exact.WaterXyz, pooled.WaterXyz, exact.WaterVertexCount * 3)
                && Prefix(exact.WaterRgba, pooled.WaterRgba, exact.WaterVertexCount * 4)
                && Prefix(exact.WaterIndices, pooled.WaterIndices, exact.WaterIndexCount)
                && Prefix(exact.ClusteredPackedOpaqueQuads, pooled.ClusteredPackedOpaqueQuads,
                    exact.ClusteredPackedOpaqueQuadCount * LodPackedQuadFormat.WordsPerQuad)
                && exact.PackedOpaqueClusters.AsSpan().SequenceEqual(pooled.PackedOpaqueClusters)
                && exact.EstimatedClusteredPackedOpaqueBytes == pooled.EstimatedClusteredPackedOpaqueBytes
                && exact.EstimatedUploadBytes == pooled.EstimatedUploadBytes;
            // Handed back before the next build, so that build reuses them dirty.
            pooled.ReturnPooledArrays();
            allSame &= !pooled.ArraysPooled
                && pooled.Xyz.Length == 0
                && pooled.ClusteredPackedOpaqueQuads.Length == 0
                && pooled.PackedOpaqueClusters.Length == 0
                && pooled.WaterXyz == null;
            pooled.ReturnPooledArrays();
            c.False(exact.ArraysPooled, "an ordinary build keeps exact arrays a caller may hold");
        }
        c.True(anyWater, "the fixture really emits water");
        c.True(allSame,
            "pooled meshes match exact ones across sizes, water included, and hand back cleanly");
    }

    static void PooledClusteredDirectUploadAndOwnership(Check c)
    {
        long key = LodWorld.SectionKey(0, 3, -2);
        LodSection section = Terrain(7);
        MeshJob exactJob = Fixtures.Job(section, key);
        exactJob.OpaqueOutput = LodGpuGeometryRetention.ClusteredPacked;
        MeshJob pooledJob = Fixtures.Job(section, key);
        pooledJob.OpaqueOutput = LodGpuGeometryRetention.ClusteredPacked;

        MeshResult exact = LodMesher.BuildMesh(exactJob, pooledOutput: false);

        // Dirty the exact ArrayPool<uint> bucket that pooledJob will rent from (so rented
        // buffers are guaranteed to carry trailing 0xDEAD_BEEF junk and a power-of-two length
        // not divisible by WordsPerQuad == 3).
        uint[] dirty = System.Buffers.ArrayPool<uint>.Shared.Rent(exact.ClusteredPackedOpaqueQuads.Length);
        Array.Fill(dirty, 0xDEAD_BEEFu);
        System.Buffers.ArrayPool<uint>.Shared.Return(dirty);

        MeshResult pooled = LodMesher.BuildMesh(pooledJob, pooledOutput: true);
        c.True(pooled.ArraysPooled, "pooled clustered build marks ArraysPooled");
        c.Eq(exact.ClusteredPackedOpaqueQuadCount, pooled.ClusteredPackedOpaqueQuadCount,
            "pooled clustered quad count matches exact build");
        c.True(pooled.ClusteredPackedOpaqueQuads.Length
            > pooled.ClusteredPackedOpaqueQuadCount * LodPackedQuadFormat.WordsPerQuad,
            "pooled clustered buffer really has trailing dirty slack past the live quad words");
        c.Eq(exact.EstimatedUploadBytes, pooled.EstimatedUploadBytes,
            "pooled clustered EstimatedUploadBytes ignores trailing pool slack");

        LodPackedCluster[] originalClusters = pooled.PackedOpaqueClusters;
        var backend = new Step1BFakeArenaBackend();
        LodGpuArenaLimits limits = new(256 * 1024, 4 * 1024 * 1024, 16);
        using var mirror = new LodGpuGeometryMirror(
            backend, 4 * 1024 * 1024, verify: true,
            vertexLimits: limits, indexLimits: limits,
            packedLimits: limits, clusteredPackedLimits: limits,
            retention: LodGpuGeometryRetention.ClusteredPacked);

        var pub = new LodRenderPublication(
            new LodRenderResourceIdentity(1, key, 1, 1, 0),
            null, null,
            pooled.VertexCount, pooled.IndexCount, 0, 0, 0,
            new LodRenderGeometry(
                null, null, null, null, 0,
                pooled.ClusteredPackedOpaqueQuads,
                pooled.PackedOpaqueClusters,
                pooled.ClusteredPackedOpaqueQuadCount,
                TransferClusterOwnership: true));
        LodGpuMirrorOutcome outcome = mirror.TryMirror(pub, retainPreviousOnFailure: true, out long uploaded);
        c.Eq(LodGpuMirrorOutcome.Mirrored, outcome,
            "pooled clustered buffer with power-of-two length mirrors and verifies cleanly");
        c.Eq(exact.EstimatedClusteredPackedOpaqueBytes, uploaded,
            "uploaded byte count matches exact clustered quad bytes, excluding pooled slack");
        if (BitConverter.IsLittleEndian)
        {
            c.Eq(0, mirror.ScratchBytes,
                "little-endian packed upload uses zero-copy byte view with zero scratch allocation");
        }
        c.True(mirror.TryGet(key, out LodGpuGeometryMirror.MirroredSection mirrored),
            "mirrored section is resident after pooled upload");
        c.True(ReferenceEquals(originalClusters, mirrored.PackedClusters),
            "TransferClusterOwnership adopts cluster metadata directly without cloning");

        // Returning pooled arrays clears result references while leaving mirrored metadata intact.
        pooled.ReturnPooledArrays();
        c.Eq(0, pooled.ClusteredPackedOpaqueQuads.Length, "ReturnPooledArrays releases clustered words");
        c.Eq(0, pooled.PackedOpaqueClusters.Length, "ReturnPooledArrays clears result cluster reference");
        c.True(exact.PackedOpaqueClusters.AsSpan().SequenceEqual(mirrored.PackedClusters),
            "adopted cluster metadata remains intact after result ReturnPooledArrays");

        // Verify uploaded bytes match explicit EncodeBytes word-for-word.
        byte[] expectedBytes = new byte[exact.EstimatedClusteredPackedOpaqueBytes];
        LodPackedQuadFormat.EncodeBytes(
            exact.ClusteredPackedOpaqueQuads, exact.ClusteredPackedOpaqueQuadCount, expectedBytes);
        byte[] storedBytes = new byte[expectedBytes.Length];
        c.True(mirror.ClusteredPackedArena.TryRead(mirrored.ClusteredPackedQuads, storedBytes),
            "stored arena bytes read back cleanly");
        c.True(expectedBytes.AsSpan().SequenceEqual(storedBytes),
            "zero-copy direct upload produces bytes identical to explicit EncodeBytes");

        // Malformed clustered inputs must fail as InvalidFormat and retain the resident mesh
        // rather than clearing it as ClearedEmpty.
        (string label, LodRenderGeometry geom)[] malformed =
        {
            ("out-of-range explicit quad count", new LodRenderGeometry(
                null, null, null, null, 0,
                exact.ClusteredPackedOpaqueQuads, exact.PackedOpaqueClusters,
                ClusteredPackedQuadCount: exact.ClusteredPackedOpaqueQuadCount + 1)),
            ("positive count with null storage", new LodRenderGeometry(
                null, null, null, null, 0,
                ClusteredPackedQuads: null, PackedClusters: exact.PackedOpaqueClusters,
                ClusteredPackedQuadCount: 4)),
            ("zero count with non-empty descriptors", new LodRenderGeometry(
                null, null, null, null, 0,
                ClusteredPackedQuads: new uint[64], PackedClusters: exact.PackedOpaqueClusters,
                ClusteredPackedQuadCount: 0)),
            ("negative count below -1 sentinel", new LodRenderGeometry(
                null, null, null, null, 0,
                ClusteredPackedQuads: exact.ClusteredPackedOpaqueQuads,
                PackedClusters: exact.PackedOpaqueClusters,
                ClusteredPackedQuadCount: -2)),
        };
        foreach ((string label, LodRenderGeometry badGeom) in malformed)
        {
            var badPub = new LodRenderPublication(
                new LodRenderResourceIdentity(1, key, 2, 2, 0),
                null, null, 0, 0, 0, 0, 0, badGeom);
            LodGpuGeometryMirror.StagedMirror badStage = mirror.StageMirror(badPub);
            c.Eq(LodGpuMirrorOutcome.Failed, badStage.Outcome, $"{label} fails cleanly");
            c.Eq(LodGpuMirrorFailureReason.InvalidFormat, badStage.FailureReason,
                $"{label} reports InvalidFormat");
            c.True(mirror.TryGet(key, out LodGpuGeometryMirror.MirroredSection stillLive)
                && stillLive.ClusteredPackedQuads == mirrored.ClusteredPackedQuads,
                $"{label} retains the previous resident section");
        }

        // A valid empty pooled buffer (count == 0, empty descriptors, unused pooled slack)
        // clears cleanly as ClearedEmpty.
        var emptyPooledPub = new LodRenderPublication(
            new LodRenderResourceIdentity(1, key, 3, 0, 0),
            null, null, 0, 0, 0, 0, 0,
            new LodRenderGeometry(
                null, null, null, null, 0,
                ClusteredPackedQuads: new uint[64],
                PackedClusters: Array.Empty<LodPackedCluster>(),
                ClusteredPackedQuadCount: 0));
        c.Eq(LodGpuMirrorOutcome.ClearedEmpty,
            mirror.TryMirror(emptyPooledPub, retainPreviousOnFailure: true, out _),
            "zero-count pooled buffer with empty descriptors clears as ClearedEmpty");
        c.False(mirror.TryGet(key, out _), "valid empty pooled replacement retires prior section");

        // ClearMeshWork, Dispose, and late post-Dispose completions all return pooled arrays.
        var worker = new LodWorker();
        MeshResult queuedForClear = LodMesher.BuildMesh(pooledJob, pooledOutput: true);
        c.True(queuedForClear.ArraysPooled, "queued result starts with pooled arrays");
        worker.PublishMeshResult(queuedForClear);
        worker.ClearMeshWork();
        c.False(queuedForClear.ArraysPooled, "ClearMeshWork returns pooled arrays from dropped results");
        c.Eq(0, queuedForClear.ClusteredPackedOpaqueQuads.Length,
            "ClearMeshWork clears clustered quad array references on dropped results");

        MeshResult queuedForDispose = LodMesher.BuildMesh(pooledJob, pooledOutput: true);
        worker.PublishMeshResult(queuedForDispose);
        worker.Dispose();
        c.False(queuedForDispose.ArraysPooled, "Dispose drains and returns queued pooled results");

        MeshResult lateAfterDispose = LodMesher.BuildMesh(pooledJob, pooledOutput: true);
        worker.PublishMeshResult(lateAfterDispose);
        c.False(lateAfterDispose.ArraysPooled,
            "an in-flight build finishing after Dispose returns its own pooled arrays immediately");
        c.Eq(0, worker.MeshResults.Count,
            "a late build finishing after Dispose cannot enqueue onto a closed queue");
    }

    sealed class Step1BFakeArenaBackend : ILodGpuArenaBackend
    {
        int nextPage = 1;
        long nextFence = 1;
        readonly Dictionary<(LodGpuArenaKind, int), byte[]> pages = new();

        public int CreatePage(LodGpuArenaKind kind, long bytes)
        {
            int id = nextPage++;
            pages[(kind, id)] = new byte[bytes];
            return id;
        }

        public bool Upload(LodGpuArenaKind kind, int page, long offset, ReadOnlySpan<byte> data)
        {
            if (!pages.TryGetValue((kind, page), out byte[]? buffer)) return false;
            data.CopyTo(buffer.AsSpan((int)offset, data.Length));
            return true;
        }

        public bool TryRead(LodGpuArenaKind kind, int page, long offset, Span<byte> destination)
        {
            if (!pages.TryGetValue((kind, page), out byte[]? buffer)) return false;
            buffer.AsSpan((int)offset, destination.Length).CopyTo(destination);
            return true;
        }

        public void DeletePage(LodGpuArenaKind kind, int page) => pages.Remove((kind, page));
        public long CreateFence() => nextFence++;
        public bool FenceSignaled(long fence) => true;
        public void DeleteFence(long fence) { }
    }

    static bool Prefix<T>(T[]? expected, T[]? actual, int count) where T : IEquatable<T>
    {
        if (count == 0) return true;
        if (expected == null || actual == null || actual.Length < count) return false;
        return expected.AsSpan(0, count).SequenceEqual(actual.AsSpan(0, count));
    }

    const int Grid = LodSection.GridSize;

    static SectionSnapshot Ground(params (int X, int Z, int Bottom, int Top)[] cavities)
    {
        var runs = new List<ulong>();
        var starts = new int[Grid * Grid + 1];
        for (int cz = 0; cz < Grid; cz++)
        {
            for (int cx = 0; cx < Grid; cx++)
            {
                int col = LodSection.ColumnIndex(cx, cz);
                starts[col] = runs.Count;
                int top = 120;
                foreach (var gap in cavities.Where(v => v.X == cx && v.Z == cz).OrderByDescending(v => v.Top))
                {
                    if (gap.Top < top) runs.Add(LodSection.PackRun(1, top, gap.Top));
                    top = gap.Bottom;
                }
                if (top > 0) runs.Add(LodSection.PackRun(1, top, 0));
            }
        }
        starts[Grid * Grid] = runs.Count;
        return new SectionSnapshot
        {
            Runs = runs.ToArray(),
            ColumnStart = starts,
            Captured = Enumerable.Repeat(true, Grid * Grid).ToArray(),
            PaletteColors = new[] { 0, unchecked((int)0xFF808080) },
            PaletteFlags = new byte[] { 0, 0 },
            PaletteTintSlots = new byte[] { 0, 0 },
            PaletteTextureSlots = new ushort[] { 0, 0 },
        };
    }

    static void BorrowedCaveFillMatchesTheCopy(Check c)
    {
        var neighbours = new SectionSnapshot?[] { Ground(), Ground(), Ground(), Ground(),
            Ground(), Ground(), Ground(), Ground() };
        SectionSnapshot small = Ground((32, 32, 40, 48));
        SectionSnapshot large = Ground(Enumerable.Range(0, 40)
            .Select(i => (10 + i, 12 + i % 7, 30 + i % 5, 44 + i % 9)).ToArray());

        bool same = true;
        foreach (SectionSnapshot input in new[] { small, large, small })
        {
            SectionSnapshot copy = LodCaveCull.FillUnseen(input, neighbours, 0, LodCaveCull.DefaultReach);
            SectionSnapshot borrowed = LodCaveCull.Prepare(input, neighbours, 0, LodCaveCull.DefaultReach).Self;
            c.False(ReferenceEquals(copy, input), "the fixture really is filled");
            for (int col = 0; col < Grid * Grid && same; col++)
                same = copy.ColumnRuns(col).SequenceEqual(borrowed.ColumnRuns(col));
        }
        c.True(same, "a borrowed filled section matches the copied one, after a larger fill used the workspace");
    }

    static void ColumnBatchesComeBackClean(Check c)
    {
        ulong[]?[] batch = LodMeshArrays.RentColumnBatch();
        c.True(batch.Length >= Grid * Grid, "a column batch has a slot for every column");
        batch[0] = new ulong[] { 1 };
        batch[Grid * Grid - 1] = new ulong[] { 2 };
        LodMeshArrays.ReturnColumnBatch(batch);
        ulong[]?[] again = LodMeshArrays.RentColumnBatch();
        c.True(again.All(column => column == null),
            "a batch comes back with every column empty, whoever held it before");
        LodMeshArrays.ReturnColumnBatch(again);
    }
}
