using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace VintageHorizons;

/// <summary>
/// The expanded representation the established renderer already uploads: three floats of
/// position and four colour bytes per vertex, six 32-bit indices per quad. Phase 2 changes
/// where those bytes live, never what they mean, so a packed format can be measured later
/// against a submission path that is already known to be correct.
/// </summary>
internal static class LodGpuGeometryFormat
{
    public const int VertexStrideBytes = 16;
    public const int IndexStrideBytes = 4;
    public const int PositionOffset = 0;
    public const int ColorOffset = 12;

    public static long VertexBytes(int vertexCount) =>
        Math.Max(0, (long)vertexCount) * VertexStrideBytes;

    public static long IndexBytes(int indexCount) =>
        Math.Max(0, (long)indexCount) * IndexStrideBytes;

    /// <summary>
    /// Interleaves the separate position and colour arrays into arena bytes. Little-endian
    /// is written explicitly rather than reinterpreted: the encoding is then the same fact
    /// in the check tier as on the GPU, on any host this mod can run on.
    /// </summary>
    public static void EncodeVertices(
        float[] xyz, byte[] rgba, int vertexCount, Span<byte> destination)
    {
        if (vertexCount < 0) throw new ArgumentOutOfRangeException(nameof(vertexCount));
        if (xyz.Length < vertexCount * 3) throw new ArgumentException("short position array", nameof(xyz));
        if (rgba.Length < vertexCount * 4) throw new ArgumentException("short colour array", nameof(rgba));
        if (destination.Length < vertexCount * VertexStrideBytes)
            throw new ArgumentException("short destination", nameof(destination));

        for (int i = 0; i < vertexCount; i++)
        {
            Span<byte> vertex = destination.Slice(i * VertexStrideBytes, VertexStrideBytes);
            BinaryPrimitives.WriteSingleLittleEndian(vertex[PositionOffset..], xyz[i * 3]);
            BinaryPrimitives.WriteSingleLittleEndian(vertex[(PositionOffset + 4)..], xyz[i * 3 + 1]);
            BinaryPrimitives.WriteSingleLittleEndian(vertex[(PositionOffset + 8)..], xyz[i * 3 + 2]);
            vertex[ColorOffset] = rgba[i * 4];
            vertex[ColorOffset + 1] = rgba[i * 4 + 1];
            vertex[ColorOffset + 2] = rgba[i * 4 + 2];
            vertex[ColorOffset + 3] = rgba[i * 4 + 3];
        }
    }

    /// <summary>
    /// Indices are stored exactly as the mesher produced them, section-local. A regional
    /// draw rebases them with the allocation's base vertex, which keeps the stored bytes
    /// comparable to the legacy content one for one.
    /// </summary>
    public static void EncodeIndices(int[] indices, int indexCount, Span<byte> destination)
    {
        if (indexCount < 0) throw new ArgumentOutOfRangeException(nameof(indexCount));
        if (indices.Length < indexCount) throw new ArgumentException("short index array", nameof(indices));
        if (destination.Length < indexCount * IndexStrideBytes)
            throw new ArgumentException("short destination", nameof(destination));

        for (int i = 0; i < indexCount; i++)
            BinaryPrimitives.WriteInt32LittleEndian(destination[(i * IndexStrideBytes)..], indices[i]);
    }

    public static void DecodeVertex(
        ReadOnlySpan<byte> source, int index, out float x, out float y, out float z, out uint color)
    {
        ReadOnlySpan<byte> vertex = source.Slice(index * VertexStrideBytes, VertexStrideBytes);
        x = BinaryPrimitives.ReadSingleLittleEndian(vertex[PositionOffset..]);
        y = BinaryPrimitives.ReadSingleLittleEndian(vertex[(PositionOffset + 4)..]);
        z = BinaryPrimitives.ReadSingleLittleEndian(vertex[(PositionOffset + 8)..]);
        color = BinaryPrimitives.ReadUInt32LittleEndian(vertex[ColorOffset..]);
    }

    public static int DecodeIndex(ReadOnlySpan<byte> source, int index) =>
        BinaryPrimitives.ReadInt32LittleEndian(source[(index * IndexStrideBytes)..]);
}

[Flags]
internal enum LodGpuGeometryRetention
{
    None = 0,
    Expanded = 1,
    Packed = 2,
    ClusteredPacked = 4,
    All = Expanded | Packed | ClusteredPacked,
}

internal enum LodGpuMirrorOutcome
{
    Mirrored,
    ClearedEmpty,
    Failed,
}

internal enum LodGpuMirrorFailureReason
{
    None,
    InvalidFormat,
    CapacityExhausted,
    Oversize,
    BackendAllocationFailed,
    UploadRejected,
    VerificationMismatch,
}

/// <summary>
/// Regional geometry mirror for live opaque sections. Production retains exactly the selected
/// expanded, packed, or clustered-packed representation; validation fixtures may request all
/// three. The established per-section resources remain outside this mirror as the complete
/// fallback when selected publication or drawing is unavailable.
/// </summary>
internal sealed class LodGpuGeometryMirror : IDisposable
{
    internal readonly record struct MirroredSection(
        LodRenderResourceIdentity Identity,
        long RegionId,
        long GroupId,
        LodGpuArenaRange Vertices,
        LodGpuArenaRange Indices,
        int VertexCount,
        int IndexCount,
        LodGpuArenaRange PackedQuads,
        int PackedQuadCount,
        LodGpuArenaRange ClusteredPackedQuads,
        LodPackedCluster[] PackedClusters)
    {
        /// <summary>The value a regional multi-draw would use to rebase stored indices.</summary>
        public long BaseVertex => Vertices.Offset / LodGpuGeometryFormat.VertexStrideBytes;

        public long FirstIndex => Indices.Offset / LodGpuGeometryFormat.IndexStrideBytes;

        public long FirstPackedQuad => PackedQuads.Offset / LodPackedQuadFormat.StrideBytes;

        public long FirstClusteredPackedQuad =>
            ClusteredPackedQuads.Offset / LodPackedQuadFormat.StrideBytes;
    }

    internal readonly struct StagedMirror
    {
        public readonly long Key;
        public readonly LodGpuMirrorOutcome Outcome;
        public readonly LodGpuMirrorFailureReason FailureReason;
        public readonly MirroredSection NewSection;
        public readonly bool HadPrevious;
        public readonly MirroredSection Previous;
        public readonly long LiveBytes;
        public readonly long TransferredBytes;

        public StagedMirror(
            long key,
            LodGpuMirrorOutcome outcome,
            MirroredSection newSection,
            bool hadPrevious,
            MirroredSection previous,
            long liveBytes,
            long transferredBytes,
            LodGpuMirrorFailureReason failureReason = LodGpuMirrorFailureReason.None)
        {
            Key = key;
            Outcome = outcome;
            FailureReason = failureReason;
            NewSection = newSection;
            HadPrevious = hadPrevious;
            Previous = previous;
            LiveBytes = liveBytes;
            TransferredBytes = transferredBytes;
        }
    }

    /// <summary>
    /// Sections per region edge, at each level. Eight keeps a region's geometry inside a
    /// handful of pages while staying small enough that a moving camera retires whole
    /// regions rather than scattering live spans across all of them.
    /// </summary>
    internal const int DefaultRegionShift = 3;

    readonly LodGpuArena vertices;
    readonly LodGpuArena indices;
    readonly LodGpuArena packed;
    readonly LodGpuArena clusteredPacked;
    readonly Dictionary<long, MirroredSection> sections = new();

    /// <summary>
    /// Page sets belonging to each world region, oldest first. A region needs more than one
    /// once its current set fills up, and a set is the unit one indirect batch can draw.
    /// </summary>
    readonly Dictionary<long, List<long>> regionGroups = new();
    readonly int regionShift;
    readonly bool singleRegion;
    readonly bool verify;
    readonly LodGpuGeometryRetention retention;
    long nextGroupId;
    byte[] scratch = [];
    byte[] readback = [];

    public LodGpuArena VertexArena => vertices;
    public LodGpuArena IndexArena => indices;
    public LodGpuArena PackedArena => packed;
    public LodGpuArena ClusteredPackedArena => clusteredPacked;
    public bool Verifying => verify;
    public bool RetainsExpanded => retention.HasFlag(LodGpuGeometryRetention.Expanded);
    public bool RetainsPacked => retention.HasFlag(LodGpuGeometryRetention.Packed);
    public bool RetainsClusteredPacked =>
        retention.HasFlag(LodGpuGeometryRetention.ClusteredPacked);
    public LodGpuGeometryRetention Retention => retention;
    public int Count => sections.Count;
    public long MirroredSections { get; private set; }
    public long Replacements { get; private set; }
    public long SkippedSections { get; private set; }
    public long VerifiedSections { get; private set; }
    public long VerificationFailures { get; private set; }
    public long CommittedBytes => vertices.CommittedBytes + indices.CommittedBytes;
    public long LiveBytes => vertices.LiveBytes + indices.LiveBytes;
    public long PendingRetireBytes => vertices.PendingRetireBytes + indices.PendingRetireBytes;
    public long AllocationFailures => vertices.AllocationFailures + indices.AllocationFailures;
    public long PackedAllocationFailures => packed.AllocationFailures;
    public long ClusteredPackedAllocationFailures => clusteredPacked.AllocationFailures;
    public long PackedLiveBytes => packed.LiveBytes;
    public long ClusteredPackedLiveBytes => clusteredPacked.LiveBytes;
    public long PackedCommittedBytes => packed.CommittedBytes;
    public long ClusteredPackedCommittedBytes => clusteredPacked.CommittedBytes;
    public long TotalLiveBytes => LiveBytes + PackedLiveBytes + ClusteredPackedLiveBytes;
    public long TotalCommittedBytes =>
        CommittedBytes + PackedCommittedBytes + ClusteredPackedCommittedBytes;
    public long PackedMirroredSections { get; private set; }
    public long PackedSkippedSections { get; private set; }
    public long ClusteredPackedMirroredSections { get; private set; }
    public long ClusteredPackedSkippedSections { get; private set; }

    /// <summary>
    /// Monotonic counter incremented whenever reclamation or a full clear actually returns
    /// arena capacity to the free pool. Callers deferring arena-refused sections wait for
    /// this generation to advance instead of spinning on every frame.
    /// </summary>
    public long CapacityReclaimedGeneration { get; private set; }

    /// <summary>Current size of the CPU encoding scratch buffer (zero on little-endian packed paths).</summary>
    internal int ScratchBytes => scratch.Length;

    public LodGpuGeometryMirror(
        ILodGpuArenaBackend backend,
        long ceilingBytes,
        bool verify = false,
        int regionShift = DefaultRegionShift,
        LodGpuArenaLimits? vertexLimits = null,
        LodGpuArenaLimits? indexLimits = null,
        LodGpuArenaLimits? packedLimits = null,
        LodGpuArenaLimits? clusteredPackedLimits = null,
        LodGpuGeometryRetention retention = LodGpuGeometryRetention.All,
        bool singleRegion = false)
    {
        if (retention == LodGpuGeometryRetention.None
            || (retention & ~LodGpuGeometryRetention.All) != 0)
            throw new ArgumentOutOfRangeException(nameof(retention));

        vertices = new LodGpuArena(
            backend,
            LodGpuArenaKind.Vertex,
            vertexLimits ?? LodGpuArenaPolicy.VertexLimits(ceilingBytes));
        indices = new LodGpuArena(
            backend,
            LodGpuArenaKind.Index,
            indexLimits ?? LodGpuArenaPolicy.IndexLimits(ceilingBytes));
        packed = new LodGpuArena(
            backend,
            LodGpuArenaKind.PackedQuad,
            packedLimits ?? LodGpuArenaPolicy.PackedLimits(ceilingBytes));
        clusteredPacked = new LodGpuArena(
            backend,
            LodGpuArenaKind.PackedCluster,
            clusteredPackedLimits ?? LodGpuArenaPolicy.PackedClusterLimits(ceilingBytes));
        this.verify = verify;
        this.regionShift = regionShift;
        this.singleRegion = singleRegion;
        this.retention = retention;
    }

    public static LodGpuGeometryRetention SelectRetention(bool packed, bool clustered) =>
        !packed ? LodGpuGeometryRetention.Expanded
        : clustered ? LodGpuGeometryRetention.ClusteredPacked
        : LodGpuGeometryRetention.Packed;

    /// <summary>
    /// Groups sections by level and by a coarse tile of section indices, so one region's
    /// pages hold terrain that is drawn together. Levels never share a region: their
    /// footprints differ by powers of two, and a later indirect draw batches per level.
    /// </summary>
    public static long RegionId(long sectionKey, int regionShift) => LodWorld.SectionKey(
        LodWorld.KeyLevel(sectionKey),
        LodWorld.KeySx(sectionKey) >> regionShift,
        LodWorld.KeySz(sectionKey) >> regionShift);

    public bool TryGet(long sectionKey, out MirroredSection section) =>
        sections.TryGetValue(sectionKey, out section);

    public IReadOnlyDictionary<long, MirroredSection> Sections => sections;

    /// <summary>
    /// Validation-fixture helper that mirrors and immediately commits one publication's
    /// opaque geometry, retiring any previous copy on failure. Production callers use
    /// <see cref="StageMirror"/> / <see cref="CommitStaged"/> / <see cref="RollbackStaged"/>
    /// through <see cref="LodRenderPathCoordinator.TryPublish"/>.
    /// </summary>
    public bool Mirror(in LodRenderPublication publication) =>
        TryMirror(publication, retainPreviousOnFailure: false, out _) == LodGpuMirrorOutcome.Mirrored;

    /// <summary>
    /// Stages and commits one publication in a single call. Distinguishes a valid empty
    /// opaque section (<see cref="LodGpuMirrorOutcome.ClearedEmpty"/>) from an allocation,
    /// upload or verification failure (<see cref="LodGpuMirrorOutcome.Failed"/>). When
    /// <paramref name="retainPreviousOnFailure"/> is true, a failed replacement discards only
    /// its newly staged spans and leaves the previous valid section live and drawable.
    /// </summary>
    public LodGpuMirrorOutcome TryMirror(
        in LodRenderPublication publication,
        bool retainPreviousOnFailure,
        out long uploadedBytes)
    {
        StagedMirror staged = StageMirror(publication);
        uploadedBytes = staged.TransferredBytes;
        if (staged.Outcome == LodGpuMirrorOutcome.Failed)
        {
            if (!retainPreviousOnFailure && staged.HadPrevious)
            {
                // Non-transactional validation callers already committed the replacement
                // visibly; retire the superseded spans so the mirror stays a subset of
                // the truth instead of holding a stale copy.
                sections.Remove(staged.Key);
                RetireSpans(staged.Previous);
            }
            return LodGpuMirrorOutcome.Failed;
        }

        CommitStaged(staged);
        return staged.Outcome;
    }

    /// <summary>
    /// Phase 1 of transactional mirroring: allocates, uploads and optionally verifies new
    /// spans WITHOUT mutating <see cref="sections"/> or retiring any previous spans. Callers
    /// must invoke either <see cref="CommitStaged"/> after visible state and identities have
    /// succeeded, or <see cref="RollbackStaged"/> if an earlier visible step throws.
    /// Failed newly allocated spans are abandoned immediately rather than fenced, because no
    /// draw has ever referenced them.
    /// </summary>
    /// <summary>
    /// Stages an expanded vertex/index stream (for example, cached water meshes) without
    /// mutating <see cref="sections"/> or retiring any previous span. Requires a mirror whose
    /// retention is <see cref="LodGpuGeometryRetention.Expanded"/>.
    /// </summary>
    public StagedMirror StageExpanded(
        LodRenderResourceIdentity identity,
        float[]? xyz,
        byte[]? rgba,
        int[]? indicesArray,
        int vertexCount,
        int indexCount)
    {
        if (!RetainsExpanded)
            throw new InvalidOperationException("expanded staging requires expanded retention");

        long key = identity.SectionKey;
        bool hadPrevious = sections.TryGetValue(key, out MirroredSection previous);
        if (indexCount <= 0)
        {
            return new StagedMirror(
                key, LodGpuMirrorOutcome.ClearedEmpty, default, hadPrevious, previous,
                liveBytes: 0, transferredBytes: 0);
        }

        if (xyz == null || rgba == null || indicesArray == null || vertexCount <= 0
            || xyz.Length < vertexCount * 3 || rgba.Length < vertexCount * 4
            || indicesArray.Length < indexCount)
        {
            SkippedSections++;
            return new StagedMirror(
                key, LodGpuMirrorOutcome.Failed, default, hadPrevious, previous, 0, 0,
                LodGpuMirrorFailureReason.InvalidFormat);
        }

        long region = singleRegion ? 0L : RegionId(key, regionShift);
        long vertexBytes = LodGpuGeometryFormat.VertexBytes(vertexCount);
        long indexBytes = LodGpuGeometryFormat.IndexBytes(indexCount);
        if (vertexBytes > int.MaxValue || indexBytes > int.MaxValue)
        {
            SkippedSections++;
            return new StagedMirror(
                key, LodGpuMirrorOutcome.Failed, default, hadPrevious, previous, 0, 0,
                LodGpuMirrorFailureReason.Oversize);
        }

        long prevBackendFailures = vertices.BackendFailures + indices.BackendFailures;
        long prevOversize = vertices.OversizeRejections + indices.OversizeRejections;
        if (!TryAllocatePair(region, vertexBytes, indexBytes,
                out long group, out LodGpuArenaRange vertexRange, out LodGpuArenaRange indexRange))
        {
            SkippedSections++;
            LodGpuMirrorFailureReason reason =
                (vertices.OversizeRejections + indices.OversizeRejections) > prevOversize
                    ? LodGpuMirrorFailureReason.Oversize
                    : (vertices.BackendFailures + indices.BackendFailures) > prevBackendFailures
                        ? LodGpuMirrorFailureReason.BackendAllocationFailed
                        : LodGpuMirrorFailureReason.CapacityExhausted;
            return new StagedMirror(
                key, LodGpuMirrorOutcome.Failed, default, hadPrevious, previous, 0, 0, reason);
        }

        long transferredBytes = 0;
        LodGpuMirrorFailureReason failure = LodGpuMirrorFailureReason.None;
        try
        {
            EnsureScratch(Math.Max(vertexBytes, indexBytes));
            LodGpuGeometryFormat.EncodeVertices(xyz, rgba, vertexCount, scratch);
            bool verticesUploaded = vertices.Upload(
                vertexRange, scratch.AsSpan(0, (int)vertexBytes));
            if (verticesUploaded)
                transferredBytes = SectionSnapshot.SaturatingAdd(transferredBytes, vertexBytes);

            if (!verticesUploaded)
            {
                failure = LodGpuMirrorFailureReason.UploadRejected;
            }
            else if (!Matches(vertices, vertexRange, scratch.AsSpan(0, (int)vertexBytes)))
            {
                failure = LodGpuMirrorFailureReason.VerificationMismatch;
            }
            else
            {
                LodGpuGeometryFormat.EncodeIndices(indicesArray, indexCount, scratch);
                bool indicesUploaded = indices.Upload(
                    indexRange, scratch.AsSpan(0, (int)indexBytes));
                if (indicesUploaded)
                    transferredBytes = SectionSnapshot.SaturatingAdd(transferredBytes, indexBytes);
                if (!indicesUploaded)
                    failure = LodGpuMirrorFailureReason.UploadRejected;
                else if (!Matches(indices, indexRange, scratch.AsSpan(0, (int)indexBytes)))
                    failure = LodGpuMirrorFailureReason.VerificationMismatch;
            }
        }
        catch
        {
            vertices.Abandon(vertexRange);
            indices.Abandon(indexRange);
            SkippedSections++;
            throw;
        }

        if (failure != LodGpuMirrorFailureReason.None)
        {
            vertices.Abandon(vertexRange);
            indices.Abandon(indexRange);
            SkippedSections++;
            return new StagedMirror(
                key, LodGpuMirrorOutcome.Failed, default, hadPrevious, previous,
                liveBytes: 0, transferredBytes, failure);
        }

        long liveBytes = SectionSnapshot.SaturatingAdd(vertexBytes, indexBytes);
        var nextSection = new MirroredSection(
            identity, region, group, vertexRange, indexRange, vertexCount, indexCount,
            LodGpuArenaRange.None, 0, LodGpuArenaRange.None, Array.Empty<LodPackedCluster>());
        return new StagedMirror(
            key, LodGpuMirrorOutcome.Mirrored, nextSection, hadPrevious, previous,
            liveBytes, transferredBytes);
    }

    public StagedMirror StageMirror(in LodRenderPublication publication)
    {
        if (retention == LodGpuGeometryRetention.Expanded)
        {
            return StageExpanded(
                publication.Identity,
                publication.OpaqueGeometry.Xyz,
                publication.OpaqueGeometry.Rgba,
                publication.OpaqueGeometry.Indices,
                publication.OpaqueVertices,
                publication.OpaqueIndices);
        }

        long key = publication.Identity.SectionKey;
        LodRenderGeometry geometry = publication.OpaqueGeometry;
        int vertexCount = publication.OpaqueVertices;
        int indexCount = publication.OpaqueIndices;
        bool hadPrevious = sections.TryGetValue(key, out MirroredSection previous);

        bool hasOpaque = indexCount > 0
            || geometry.PackedQuadCount > 0
            || geometry.HasClusteredInput;
        if (!hasOpaque)
        {
            return new StagedMirror(
                key, LodGpuMirrorOutcome.ClearedEmpty, default, hadPrevious, previous,
                liveBytes: 0, transferredBytes: 0);
        }

        long region = singleRegion ? 0L : RegionId(key, regionShift);
        bool expandedAvailable = geometry.Xyz != null && geometry.Rgba != null
            && geometry.Indices != null && vertexCount > 0 && indexCount > 0;
        long vertexBytes = expandedAvailable ? LodGpuGeometryFormat.VertexBytes(vertexCount) : 0;
        long indexBytes = expandedAvailable ? LodGpuGeometryFormat.IndexBytes(indexCount) : 0;
        LodGpuArenaRange vertexRange = LodGpuArenaRange.None;
        LodGpuArenaRange indexRange = LodGpuArenaRange.None;
        LodGpuArenaRange packedRange = LodGpuArenaRange.None;
        int packedCount = 0;
        uint[]? packedWords = geometry.PackedQuads;
        bool packedAvailable = packedWords != null
            && geometry.PackedQuadCount > 0
            && (long)geometry.PackedQuadCount * LodPackedQuadFormat.WordsPerQuad <= packedWords.Length
            && LodPackedQuadFormat.Bytes(geometry.PackedQuadCount) <= int.MaxValue;
        long packedBytes = packedAvailable
            ? LodPackedQuadFormat.Bytes(geometry.PackedQuadCount)
            : 0;

        LodGpuArenaRange clusteredPackedRange = LodGpuArenaRange.None;
        LodPackedCluster[] packedClusters = Array.Empty<LodPackedCluster>();
        uint[]? clusteredWords = geometry.ClusteredPackedQuads;
        LodPackedCluster[]? publishedClusters = geometry.PackedClusters;
        int clusteredQuadCount = geometry.LiveClusteredPackedQuadCount;
        bool clustersAvailable = clusteredWords != null
            && publishedClusters is { Length: > 0 }
            && clusteredQuadCount > 0
            && LodPackedQuadFormat.Bytes(clusteredQuadCount) <= int.MaxValue
            && ClustersDescribe(publishedClusters, clusteredQuadCount);
        long clusteredBytes = clustersAvailable
            ? LodPackedQuadFormat.Bytes(clusteredQuadCount)
            : 0;

        long liveBytes = 0;
        long transferredBytes = 0;
        long group;
        if (RetainsExpanded)
        {
            if (!expandedAvailable)
            {
                SkippedSections++;
                return new StagedMirror(
                    key, LodGpuMirrorOutcome.Failed, default, hadPrevious, previous, 0, 0,
                    LodGpuMirrorFailureReason.InvalidFormat);
            }
            long prevBackendFailures = vertices.BackendFailures + indices.BackendFailures;
            if (!TryAllocatePair(region, vertexBytes, indexBytes,
                    out group, out vertexRange, out indexRange))
            {
                SkippedSections++;
                LodGpuMirrorFailureReason reason =
                    (vertices.BackendFailures + indices.BackendFailures) > prevBackendFailures
                        ? LodGpuMirrorFailureReason.BackendAllocationFailed
                        : LodGpuMirrorFailureReason.CapacityExhausted;
                return new StagedMirror(
                    key, LodGpuMirrorOutcome.Failed, default, hadPrevious, previous, 0, 0, reason);
            }

            // Each half is compared while its own encoding is still in scratch, which is
            // the only point where the GPU bytes and the legacy upload input coexist.
            EnsureScratch(Math.Max(vertexBytes, indexBytes));
            LodGpuGeometryFormat.EncodeVertices(
                geometry.Xyz!, geometry.Rgba!, vertexCount, scratch);
            bool verticesUploaded = vertices.Upload(
                vertexRange, scratch.AsSpan(0, (int)vertexBytes));
            if (verticesUploaded)
                transferredBytes = SectionSnapshot.SaturatingAdd(transferredBytes, vertexBytes);

            LodGpuMirrorFailureReason failure = LodGpuMirrorFailureReason.None;
            if (!verticesUploaded)
            {
                failure = LodGpuMirrorFailureReason.UploadRejected;
            }
            else if (!Matches(vertices, vertexRange, scratch.AsSpan(0, (int)vertexBytes)))
            {
                failure = LodGpuMirrorFailureReason.VerificationMismatch;
            }
            else
            {
                LodGpuGeometryFormat.EncodeIndices(geometry.Indices!, indexCount, scratch);
                bool indicesUploaded = indices.Upload(
                    indexRange, scratch.AsSpan(0, (int)indexBytes));
                if (indicesUploaded)
                    transferredBytes = SectionSnapshot.SaturatingAdd(transferredBytes, indexBytes);
                if (!indicesUploaded)
                    failure = LodGpuMirrorFailureReason.UploadRejected;
                else if (!Matches(indices, indexRange, scratch.AsSpan(0, (int)indexBytes)))
                    failure = LodGpuMirrorFailureReason.VerificationMismatch;
            }

            if (failure != LodGpuMirrorFailureReason.None)
            {
                vertices.Abandon(vertexRange);
                indices.Abandon(indexRange);
                SkippedSections++;
                return new StagedMirror(
                    key, LodGpuMirrorOutcome.Failed, default, hadPrevious, previous,
                    liveBytes: 0, transferredBytes, failure);
            }

            liveBytes = SectionSnapshot.SaturatingAdd(vertexBytes, indexBytes);
        }
        else if (RetainsClusteredPacked)
        {
            if (!clustersAvailable)
            {
                ClusteredPackedSkippedSections++;
                SkippedSections++;
                return new StagedMirror(
                    key, LodGpuMirrorOutcome.Failed, default, hadPrevious, previous, 0, 0,
                    LodGpuMirrorFailureReason.InvalidFormat);
            }
            long prevBackendFailures = clusteredPacked.BackendFailures;
            if (!TryAllocateSingle(region, clusteredPacked, clusteredBytes,
                    out group, out clusteredPackedRange))
            {
                ClusteredPackedSkippedSections++;
                SkippedSections++;
                LodGpuMirrorFailureReason reason =
                    clusteredPacked.BackendFailures > prevBackendFailures
                        ? LodGpuMirrorFailureReason.BackendAllocationFailed
                        : LodGpuMirrorFailureReason.CapacityExhausted;
                return new StagedMirror(
                    key, LodGpuMirrorOutcome.Failed, default, hadPrevious, previous, 0, 0, reason);
            }

            ReadOnlySpan<byte> clusteredSpan = PackedQuadBytes(clusteredWords!, clusteredQuadCount);
            bool uploaded = clusteredPacked.Upload(clusteredPackedRange, clusteredSpan);
            if (uploaded)
                transferredBytes = SectionSnapshot.SaturatingAdd(transferredBytes, clusteredBytes);

            LodGpuMirrorFailureReason failure = !uploaded
                ? LodGpuMirrorFailureReason.UploadRejected
                : !Matches(clusteredPacked, clusteredPackedRange, clusteredSpan)
                    ? LodGpuMirrorFailureReason.VerificationMismatch
                    : LodGpuMirrorFailureReason.None;
            if (failure != LodGpuMirrorFailureReason.None)
            {
                clusteredPacked.Abandon(clusteredPackedRange);
                ClusteredPackedSkippedSections++;
                SkippedSections++;
                return new StagedMirror(
                    key, LodGpuMirrorOutcome.Failed, default, hadPrevious, previous,
                    liveBytes: 0, transferredBytes, failure);
            }

            packedClusters = geometry.TransferClusterOwnership
                ? publishedClusters!
                : (LodPackedCluster[])publishedClusters!.Clone();
            liveBytes = clusteredBytes;
        }
        else
        {
            if (!packedAvailable)
            {
                PackedSkippedSections++;
                SkippedSections++;
                return new StagedMirror(
                    key, LodGpuMirrorOutcome.Failed, default, hadPrevious, previous, 0, 0,
                    LodGpuMirrorFailureReason.InvalidFormat);
            }
            long prevBackendFailures = packed.BackendFailures;
            if (!TryAllocateSingle(region, packed, packedBytes,
                    out group, out packedRange))
            {
                PackedSkippedSections++;
                SkippedSections++;
                LodGpuMirrorFailureReason reason =
                    packed.BackendFailures > prevBackendFailures
                        ? LodGpuMirrorFailureReason.BackendAllocationFailed
                        : LodGpuMirrorFailureReason.CapacityExhausted;
                return new StagedMirror(
                    key, LodGpuMirrorOutcome.Failed, default, hadPrevious, previous, 0, 0, reason);
            }

            ReadOnlySpan<byte> packedSpan = PackedQuadBytes(packedWords!, geometry.PackedQuadCount);
            bool uploaded = packed.Upload(packedRange, packedSpan);
            if (uploaded)
                transferredBytes = SectionSnapshot.SaturatingAdd(transferredBytes, packedBytes);

            LodGpuMirrorFailureReason failure = !uploaded
                ? LodGpuMirrorFailureReason.UploadRejected
                : !Matches(packed, packedRange, packedSpan)
                    ? LodGpuMirrorFailureReason.VerificationMismatch
                    : LodGpuMirrorFailureReason.None;
            if (failure != LodGpuMirrorFailureReason.None)
            {
                packed.Abandon(packedRange);
                PackedSkippedSections++;
                SkippedSections++;
                return new StagedMirror(
                    key, LodGpuMirrorOutcome.Failed, default, hadPrevious, previous,
                    liveBytes: 0, transferredBytes, failure);
            }

            packedCount = geometry.PackedQuadCount;
            liveBytes = packedBytes;
        }

        // The all-representations mode remains available to pure validation fixtures. In
        // production exactly one format is retained, so these optional companions allocate
        // only when an expanded validation mirror selected the page group above.
        if (RetainsPacked && !packedRange.IsLive && packedAvailable)
        {
            if (packed.TryAllocate(group, packedBytes, out packedRange))
            {
                ReadOnlySpan<byte> packedSpan = PackedQuadBytes(
                    packedWords!, geometry.PackedQuadCount);
                bool uploaded = packed.Upload(packedRange, packedSpan);
                if (uploaded)
                    transferredBytes = SectionSnapshot.SaturatingAdd(transferredBytes, packedBytes);
                if (uploaded && Matches(packed, packedRange, packedSpan))
                {
                    packedCount = geometry.PackedQuadCount;
                }
                else
                {
                    packed.Abandon(packedRange);
                    packedRange = LodGpuArenaRange.None;
                    PackedSkippedSections++;
                }
            }
            else
            {
                PackedSkippedSections++;
            }
        }

        if (RetainsClusteredPacked && !clusteredPackedRange.IsLive && clustersAvailable)
        {
            if (clusteredPacked.TryAllocate(group, clusteredBytes, out clusteredPackedRange))
            {
                ReadOnlySpan<byte> clusteredSpan = PackedQuadBytes(
                    clusteredWords!, clusteredQuadCount);
                bool uploaded = clusteredPacked.Upload(clusteredPackedRange, clusteredSpan);
                if (uploaded)
                    transferredBytes = SectionSnapshot.SaturatingAdd(transferredBytes, clusteredBytes);
                if (uploaded && Matches(clusteredPacked, clusteredPackedRange, clusteredSpan))
                {
                    packedClusters = geometry.TransferClusterOwnership
                        ? publishedClusters!
                        : (LodPackedCluster[])publishedClusters!.Clone();
                }
                else
                {
                    clusteredPacked.Abandon(clusteredPackedRange);
                    clusteredPackedRange = LodGpuArenaRange.None;
                    ClusteredPackedSkippedSections++;
                }
            }
            else
            {
                ClusteredPackedSkippedSections++;
            }
        }
        else if (RetainsClusteredPacked && !clusteredPackedRange.IsLive
            && (geometry.HasClusteredInput || publishedClusters is { Length: > 0 }))
        {
            ClusteredPackedSkippedSections++;
        }

        var nextSection = new MirroredSection(
            publication.Identity, region, group, vertexRange, indexRange, vertexCount, indexCount,
            packedRange, packedCount, clusteredPackedRange, packedClusters);
        return new StagedMirror(
            key, LodGpuMirrorOutcome.Mirrored, nextSection, hadPrevious, previous,
            liveBytes, transferredBytes);
    }

    /// <summary>
    /// Phase 2 of transactional mirroring: installs the staged record and retires superseded
    /// spans (or removes the section on <see cref="LodGpuMirrorOutcome.ClearedEmpty"/>).
    /// </summary>
    public void CommitStaged(in StagedMirror staged)
    {
        if (staged.Outcome == LodGpuMirrorOutcome.ClearedEmpty)
        {
            Remove(staged.Key);
            return;
        }
        if (staged.Outcome != LodGpuMirrorOutcome.Mirrored) return;

        sections[staged.Key] = staged.NewSection;
        MirroredSections++;
        if (staged.NewSection.PackedQuads.IsLive) PackedMirroredSections++;
        if (staged.NewSection.ClusteredPackedQuads.IsLive) ClusteredPackedMirroredSections++;
        if (verify) VerifiedSections++;

        if (staged.HadPrevious)
        {
            RetireSpans(staged.Previous);
            Replacements++;
        }
    }

    /// <summary>
    /// Aborts a staged mirror before commit: abandons only newly allocated spans and leaves
    /// any previous live section completely untouched.
    /// </summary>
    public void RollbackStaged(in StagedMirror staged)
    {
        if (staged.Outcome != LodGpuMirrorOutcome.Mirrored) return;
        AbandonSpans(staged.NewSection);
    }

    public void Remove(long sectionKey)
    {
        if (!sections.Remove(sectionKey, out MirroredSection section)) return;
        RetireSpans(section);
    }

    /// <summary>Bounded reclamation for one frame. Never waits on a fence.</summary>
    public int Reclaim()
    {
        int reclaimed = vertices.Reclaim() + indices.Reclaim() + packed.Reclaim()
            + clusteredPacked.Reclaim();
        if (reclaimed > 0) CapacityReclaimedGeneration++;
        return reclaimed;
    }

    /// <summary>
    /// The model, the GPU buffers and the records that make them meaningful are one unit:
    /// a world change drops all three together rather than leaving pages committed against
    /// terrain that no longer exists.
    /// </summary>
    public void Clear()
    {
        sections.Clear();
        regionGroups.Clear();
        vertices.Clear();
        indices.Clear();
        packed.Clear();
        clusteredPacked.Clear();
        CapacityReclaimedGeneration++;
    }

    public void Dispose()
    {
        sections.Clear();
        regionGroups.Clear();
        vertices.Dispose();
        indices.Dispose();
        packed.Dispose();
        clusteredPacked.Dispose();
        scratch = [];
        readback = [];
    }

    /// <summary>
    /// Finds a page set in this region where both halves fit. Vertices and indices must
    /// land in the same set: an indirect batch binds one buffer of each, so a section split
    /// across two sets could never be drawn with the rest of its region. A half that is
    /// allocated while the other fails is abandoned outright rather than fenced, because
    /// nothing ever saw it.
    /// </summary>
    bool TryAllocatePair(
        long region,
        long vertexBytes,
        long indexBytes,
        out long group,
        out LodGpuArenaRange vertexRange,
        out LodGpuArenaRange indexRange)
    {
        if (!regionGroups.TryGetValue(region, out List<long>? candidates))
        {
            candidates = new List<long>();
            regionGroups[region] = candidates;
        }

        foreach (long candidate in candidates)
        {
            if (TryAllocateIn(candidate, vertexBytes, indexBytes, out vertexRange, out indexRange))
            {
                group = candidate;
                return true;
            }
        }

        long fresh = ++nextGroupId;
        if (TryAllocateIn(fresh, vertexBytes, indexBytes, out vertexRange, out indexRange))
        {
            candidates.Add(fresh);
            group = fresh;
            return true;
        }

        group = 0;
        return false;
    }

    bool TryAllocateSingle(
        long region,
        LodGpuArena arena,
        long bytes,
        out long group,
        out LodGpuArenaRange range)
    {
        if (!regionGroups.TryGetValue(region, out List<long>? candidates))
        {
            candidates = new List<long>();
            regionGroups[region] = candidates;
        }

        foreach (long candidate in candidates)
        {
            if (!arena.TryAllocate(candidate, bytes, out range)) continue;
            group = candidate;
            return true;
        }

        long fresh = ++nextGroupId;
        if (arena.TryAllocate(fresh, bytes, out range))
        {
            candidates.Add(fresh);
            group = fresh;
            return true;
        }

        group = 0;
        return false;
    }

    bool TryAllocateIn(
        long group,
        long vertexBytes,
        long indexBytes,
        out LodGpuArenaRange vertexRange,
        out LodGpuArenaRange indexRange)
    {
        indexRange = LodGpuArenaRange.None;
        if (!vertices.TryAllocate(group, vertexBytes, out vertexRange)) return false;
        try
        {
            if (indices.TryAllocate(group, indexBytes, out indexRange)) return true;
        }
        catch
        {
            vertices.Abandon(vertexRange);
            vertexRange = LodGpuArenaRange.None;
            throw;
        }

        vertices.Abandon(vertexRange);
        vertexRange = LodGpuArenaRange.None;
        return false;
    }

    void RetireSpans(in MirroredSection section)
    {
        if (section.Vertices.IsLive) vertices.Retire(section.Vertices);
        if (section.Indices.IsLive) indices.Retire(section.Indices);
        if (section.PackedQuads.IsLive) packed.Retire(section.PackedQuads);
        if (section.ClusteredPackedQuads.IsLive)
            clusteredPacked.Retire(section.ClusteredPackedQuads);
    }

    void AbandonSpans(in MirroredSection section)
    {
        if (section.Vertices.IsLive) vertices.Abandon(section.Vertices);
        if (section.Indices.IsLive) indices.Abandon(section.Indices);
        if (section.PackedQuads.IsLive) packed.Abandon(section.PackedQuads);
        if (section.ClusteredPackedQuads.IsLive)
            clusteredPacked.Abandon(section.ClusteredPackedQuads);
    }

    static bool ClustersDescribe(ReadOnlySpan<LodPackedCluster> clusters, int quadCount)
    {
        int next = 0;
        int previousCell = -1;
        foreach (LodPackedCluster cluster in clusters)
        {
            if (!cluster.HasGeometry
                || cluster.Cell <= previousCell
                || cluster.Cell >= LodPackedClusterBuilder.CellCount
                || cluster.FirstQuad != next
                || cluster.QuadCount > quadCount - next)
                return false;
            next += cluster.QuadCount;
            previousCell = cluster.Cell;
        }
        return next == quadCount;
    }

    /// <summary>
    /// Returns the packed-quad stream in the little-endian byte order GL reads. On little-endian
    /// hosts this views the pooled uint[] directly with zero copy and zero scratch allocation;
    /// big-endian hosts fall back to explicit little-endian encoding in scratch.
    /// </summary>
    ReadOnlySpan<byte> PackedQuadBytes(uint[] words, int quadCount)
    {
        int wordCount = checked(quadCount * LodPackedQuadFormat.WordsPerQuad);
        if (BitConverter.IsLittleEndian)
            return MemoryMarshal.AsBytes(words.AsSpan(0, wordCount));

        long bytes = LodPackedQuadFormat.Bytes(quadCount);
        EnsureScratch(bytes);
        LodPackedQuadFormat.EncodeBytes(words, quadCount, scratch);
        return scratch.AsSpan(0, (int)bytes);
    }

    /// <summary>
    /// Reads one stored span back and compares it with the exact bytes just uploaded.
    /// Opt-in: this is the Phase 2 content gate, and a readback is far too expensive to run
    /// as ordinary mirroring work.
    /// </summary>
    bool Matches(LodGpuArena arena, in LodGpuArenaRange range, ReadOnlySpan<byte> expected)
    {
        if (!verify) return true;
        int bytes = expected.Length;
        if (readback.Length < bytes) readback = new byte[bytes];

        bool matched = arena.TryRead(range, readback.AsSpan(0, bytes))
            && readback.AsSpan(0, bytes).SequenceEqual(expected);
        if (!matched) VerificationFailures++;
        return matched;
    }

    void EnsureScratch(long bytes)
    {
        if (bytes > int.MaxValue)
            throw new InvalidOperationException("a single section exceeded the arena scratch limit");
        if (scratch.Length >= bytes) return;
        scratch = new byte[Math.Max(bytes, Math.Min(scratch.Length * 2L, int.MaxValue))];
    }

    public string Describe() =>
        $"retaining {retention}; sections {sections.Count} live, {MirroredSections} mirrored, "
        + $"{Replacements} replaced, "
        + $"{SkippedSections} skipped | vertices {Describe(vertices)} | indices {Describe(indices)}"
        + $" | packed {Describe(packed)}, {PackedMirroredSections} mirrored, "
        + $"{PackedSkippedSections} skipped"
        + $" | clusters {Describe(clusteredPacked)}, {ClusteredPackedMirroredSections} mirrored, "
        + $"{ClusteredPackedSkippedSections} skipped"
        + (verify ? $" | verified {VerifiedSections}, {VerificationFailures} mismatched" : "");

    static string Describe(LodGpuArena arena) =>
        $"{arena.LiveBytes / (1024.0 * 1024.0):0.00}/{arena.CommittedBytes / (1024.0 * 1024.0):0.00} MiB "
        + $"in {arena.PageCount} pages, {arena.PendingRetireBytes / (1024.0 * 1024.0):0.00} MiB "
        + $"retiring in {arena.PendingRetireCount}, frag {arena.Fragmentation:0.00}, "
        + $"{arena.AllocationFailures} failures ({arena.CeilingRejections} ceiling)";
}
