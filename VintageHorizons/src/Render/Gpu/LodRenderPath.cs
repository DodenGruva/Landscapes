using Vintagestory.API.Client;

namespace VintageHorizons;

internal enum LodRenderPathPreference
{
    Off,
    Shadow,
    Auto,
    Invalid,
}

internal readonly record struct LodRenderPathSelection(
    LodRenderPathPreference Preference,
    bool ShadowEnabled,
    string VisiblePath,
    string Reason)
{
    public const string LegacyPath = "legacy";
}

/// <summary>
/// The outer coordinator still owns resident resource lifecycle while that code is removed.
/// Visible opaque drawing is allowed only from validated regional packed resources; the
/// coordinator's per-section callback no longer submits opaque MeshRefs.
/// </summary>
internal static class LodRenderPathPolicy
{
    public static LodRenderPathPreference Parse(string? value) =>
        string.IsNullOrWhiteSpace(value) || value.Equals("off", StringComparison.OrdinalIgnoreCase)
            ? LodRenderPathPreference.Off
            : value.Equals("shadow", StringComparison.OrdinalIgnoreCase)
                ? LodRenderPathPreference.Shadow
                : value.Equals("auto", StringComparison.OrdinalIgnoreCase)
                    ? LodRenderPathPreference.Auto
                    : LodRenderPathPreference.Invalid;

    public static bool RequestsRuntimeValidation(string? value)
    {
        LodRenderPathPreference preference = Parse(value);
        return preference is LodRenderPathPreference.Shadow or LodRenderPathPreference.Auto;
    }

    public static LodRenderPathSelection Evaluate(
        string? value, LodGpuPathDecision capabilities)
    {
        LodRenderPathPreference preference = Parse(value);
        if (preference == LodRenderPathPreference.Invalid)
        {
            return new(preference, false, LodRenderPathSelection.LegacyPath,
                $"unknown VINTAGEHORIZONS_GPU_RENDERER value '{value}'; shadow disabled");
        }
        if (preference == LodRenderPathPreference.Off)
        {
            return new(preference, false, LodRenderPathSelection.LegacyPath,
                "GPU renderer shadow is off");
        }
        if (!capabilities.Tier1RuntimeValidated)
        {
            return new(preference, false, LodRenderPathSelection.LegacyPath,
                "GPU renderer shadow requested, but Tier 1 runtime validation did not pass");
        }

        return new(preference, true, LodRenderPathSelection.LegacyPath,
            "validated regional GPU resources enabled; visible packed rendering is required");
    }
}

internal readonly record struct LodRenderResourceIdentity(
    long WorldEpoch,
    long SectionKey,
    long SectionRenderGeneration,
    long OpaqueResourceGeneration,
    long WaterResourceGeneration);

internal sealed class LodRenderIdentityTracker
{
    readonly Dictionary<long, LodRenderResourceIdentity> current = new();
    long worldEpoch = long.MinValue;
    long nextSectionGeneration;
    long nextResourceGeneration;

    public long WorldEpoch => worldEpoch;
    public int Count => current.Count;

    public void BeginWorld(long epoch)
    {
        ValidateEpoch(epoch);
        if (worldEpoch == epoch) return;
        current.Clear();
        worldEpoch = epoch;
    }

    public void ValidateEpoch(long epoch)
    {
        if (worldEpoch != long.MinValue && epoch < worldEpoch)
            throw new InvalidOperationException("render operation belongs to a stale world epoch");
    }

    public LodRenderResourceIdentity PreparePublication(
        long epoch, long key, bool hasOpaque, bool hasWater)
    {
        BeginWorld(epoch);
        return new LodRenderResourceIdentity(
            epoch,
            key,
            ++nextSectionGeneration,
            hasOpaque ? ++nextResourceGeneration : 0,
            hasWater ? ++nextResourceGeneration : 0);
    }

    public void Commit(LodRenderResourceIdentity identity)
    {
        if (identity.WorldEpoch != worldEpoch)
            throw new InvalidOperationException("render publication belongs to a stale world epoch");
        current[identity.SectionKey] = identity;
    }

    public bool Remove(long epoch, long key)
    {
        BeginWorld(epoch);
        return current.Remove(key);
    }

    /// <summary>
    /// Clears opaque resource identities across all sections while preserving live
    /// water identities untouched (e.g. when the regional arena mirror is torn down or
    /// replaced). Sections that carried only opaque geometry are removed entirely.
    /// </summary>
    public void ClearOpaqueIdentities()
    {
        if (current.Count == 0) return;
        List<long>? removals = null;
        List<LodRenderResourceIdentity>? updates = null;
        foreach (var (key, id) in current)
        {
            if (id.OpaqueResourceGeneration == 0) continue;
            if (id.WaterResourceGeneration == 0)
            {
                (removals ??= new()).Add(key);
            }
            else
            {
                (updates ??= new()).Add(id with
                {
                    SectionRenderGeneration = ++nextSectionGeneration,
                    OpaqueResourceGeneration = 0,
                });
            }
        }
        if (removals != null)
        {
            foreach (long key in removals) current.Remove(key);
        }
        if (updates != null)
        {
            foreach (LodRenderResourceIdentity updated in updates)
                current[updated.SectionKey] = updated;
        }
    }

    public void Clear(long epoch)
    {
        ValidateEpoch(epoch);
        current.Clear();
        worldEpoch = epoch;
    }

    public bool IsCurrent(LodRenderResourceIdentity identity) =>
        identity.WorldEpoch == worldEpoch
        && current.TryGetValue(identity.SectionKey, out LodRenderResourceIdentity observed)
        && observed == identity;

    public bool TryGet(long key, out LodRenderResourceIdentity identity) =>
        current.TryGetValue(key, out identity);
}

/// <summary>
/// The CPU arrays the legacy upload was handed, borrowed for the duration of one
/// publication. A path that wants these bytes must copy them: the mesher's arrays are its
/// own, they can be larger than the live counts, and nothing may outlive the call.
/// </summary>
internal readonly record struct LodRenderGeometry(
    float[]? Xyz,
    byte[]? Rgba,
    int[]? Indices,
    uint[]? PackedQuads = null,
    int PackedQuadCount = 0,
    uint[]? ClusteredPackedQuads = null,
    LodPackedCluster[]? PackedClusters = null,
    int ClusteredPackedQuadCount = -1,
    bool TransferClusterOwnership = false)
{
    /// <summary>
    /// True when the caller supplied non-empty clustered packed quads (or a non-empty
    /// legacy exact array without an explicit quad count, so malformed lengths still
    /// reach format validation rather than looking empty).
    /// </summary>
    public bool HasClusteredInput =>
        ClusteredPackedQuadCount > 0
        || ClusteredPackedQuadCount < -1
        || (ClusteredPackedQuadCount == -1 && ClusteredPackedQuads is { Length: > 0 })
        || (PackedClusters is { Length: > 0 });

    /// <summary>
    /// Validated live clustered quad count: respects <see cref="ClusteredPackedQuadCount"/>
    /// when explicitly supplied (required for pooled arrays whose backing length is not
    /// divisible by <see cref="LodPackedQuadFormat.WordsPerQuad"/>), reserves length
    /// inference strictly for the -1 sentinel, and returns -1 for any malformed input.
    /// </summary>
    public int LiveClusteredPackedQuadCount
    {
        get
        {
            if (ClusteredPackedQuadCount < -1) return -1;
            if (ClusteredPackedQuadCount >= 0)
            {
                if (ClusteredPackedQuadCount == 0) return 0;
                if (ClusteredPackedQuads == null) return -1;
                long wordsNeeded = (long)ClusteredPackedQuadCount * LodPackedQuadFormat.WordsPerQuad;
                return wordsNeeded <= ClusteredPackedQuads.Length
                    ? ClusteredPackedQuadCount
                    : -1;
            }
            if (ClusteredPackedQuads == null) return 0;
            return ClusteredPackedQuads.Length % LodPackedQuadFormat.WordsPerQuad == 0
                ? ClusteredPackedQuads.Length / LodPackedQuadFormat.WordsPerQuad
                : -1;
        }
    }
}

internal readonly record struct LodRenderPublication(
    LodRenderResourceIdentity Identity,
    MeshRef? Opaque,
    MeshRef? Water,
    int OpaqueVertices,
    int OpaqueIndices,
    int WaterVertices,
    int WaterIndices,
    byte AssumedCoveredSides,
    LodRenderGeometry OpaqueGeometry = default,
    LodSectionHeights Heights = default,
    bool HasTextureSlots = false,
    LodMeshGroundCoverage OpaqueGroundCoverage = default,
    long OpaqueBytes = -1,
    bool OpaqueWithheld = false)
{
    /// <summary>Whether this publication carries live drawable opaque geometry.</summary>
    public bool HasOpaque => Opaque != null || Identity.OpaqueResourceGeneration != 0;
}

internal readonly record struct LodRenderFrame(
    long WorldEpoch,
    long FrameNumber,
    int SelectedSectionCount,
    float CullDistanceSquared);

/// <summary>Narrow lifecycle shared by the established renderer and later GPU paths.</summary>
internal interface ILodRenderPath : IDisposable
{
    string Name { get; }
    bool OwnsGlResources { get; }
    void Publish(in LodRenderPublication publication);
    void Remove(long worldEpoch, long sectionKey);
    void PrepareFrame(in LodRenderFrame frame);
    void DrawOpaque();
    void DrawWater();
    void Clear(long worldEpoch);
}

internal sealed class LodLegacyRenderPath : ILodRenderPath
{
    readonly Action<LodRenderPublication> publish;
    readonly Action<long, long> remove;
    readonly Action<LodRenderFrame> prepareFrame;
    readonly Action drawOpaque;
    readonly Action drawWater;
    readonly Action<long> clear;
    readonly Action dispose;

    public string Name => LodRenderPathSelection.LegacyPath;
    public bool OwnsGlResources => true;

    public LodLegacyRenderPath(
        Action<LodRenderPublication> publish,
        Action<long, long> remove,
        Action<LodRenderFrame> prepareFrame,
        Action drawOpaque,
        Action drawWater,
        Action<long> clear,
        Action? dispose = null)
    {
        this.publish = publish;
        this.remove = remove;
        this.prepareFrame = prepareFrame;
        this.drawOpaque = drawOpaque;
        this.drawWater = drawWater;
        this.clear = clear;
        this.dispose = dispose ?? (() => { });
    }

    public void Publish(in LodRenderPublication publication) => publish(publication);
    public void Remove(long worldEpoch, long sectionKey) => remove(worldEpoch, sectionKey);
    public void PrepareFrame(in LodRenderFrame frame) => prepareFrame(frame);
    public void DrawOpaque() => drawOpaque();
    public void DrawWater() => drawWater();
    public void Clear(long worldEpoch) => clear(worldEpoch);
    public void Dispose() => dispose();
}

/// <summary>
/// GPU-side publication path. It owns identities and immutable counts but never a MeshRef.
/// Its regional arena buffers supply the indirect drawers; its own draw methods remain no-ops
/// because frame submission is coordinated by <see cref="LodTerrainRenderer"/>.
/// </summary>
internal sealed class LodGpuShadowRenderPath : ILodRenderPath
{
    internal readonly record struct ShadowSection(
        LodRenderResourceIdentity Identity,
        int OpaqueVertices,
        int OpaqueIndices,
        int WaterVertices,
        int WaterIndices);

    readonly Dictionary<long, ShadowSection> sections = new();
    LodGpuGeometryMirror? mirror;

    public string Name => "gpu-shadow";
    public bool OwnsGlResources => mirror != null;
    public LodGpuGeometryMirror? Mirror => mirror;
    public int Count => sections.Count;
    public long PreparedFrames { get; private set; }
    public long DrawCalls { get; private set; }

    /// <summary>
    /// Attaches the regional arenas. Deferred until path selection because the arenas are
    /// real GL resources and must not exist before capability validation has passed.
    /// </summary>
    internal readonly struct StagedShadowPublish
    {
        public readonly bool Succeeded;
        public readonly bool HasMirrorStage;
        public readonly LodGpuGeometryMirror.StagedMirror MirrorStage;
        public readonly LodRenderPublication Publication;

        public long LiveBytes => HasMirrorStage ? MirrorStage.LiveBytes : 0;
        public long TransferredBytes => HasMirrorStage ? MirrorStage.TransferredBytes : 0;
        public LodGpuMirrorFailureReason FailureReason => HasMirrorStage
            ? MirrorStage.FailureReason : LodGpuMirrorFailureReason.None;

        public StagedShadowPublish(
            bool succeeded,
            bool hasMirrorStage,
            LodGpuGeometryMirror.StagedMirror mirrorStage,
            LodRenderPublication publication)
        {
            Succeeded = succeeded;
            HasMirrorStage = hasMirrorStage;
            MirrorStage = mirrorStage;
            Publication = publication;
        }
    }

    public void AttachMirror(LodGpuGeometryMirror value)
    {
        sections.Clear();
        mirror?.Dispose();
        mirror = value;
    }

    /// <summary>Releases the arenas and every buffer they hold.</summary>
    public void DetachMirror()
    {
        sections.Clear();
        mirror?.Dispose();
        mirror = null;
    }

    public void Publish(in LodRenderPublication publication)
    {
        sections[publication.Identity.SectionKey] = new ShadowSection(
            publication.Identity,
            publication.OpaqueVertices,
            publication.OpaqueIndices,
            publication.WaterVertices,
            publication.WaterIndices);
        mirror?.Mirror(publication);
    }

    /// <summary>
    /// Phase 1 of transactional publication: stages and validates the regional arena
    /// upload WITHOUT mutating shadow records or retiring previous spans.
    /// </summary>
    public bool StagePublish(
        in LodRenderPublication publication,
        out StagedShadowPublish staged)
    {
        if (mirror != null)
        {
            LodGpuGeometryMirror.StagedMirror mirrorStage = mirror.StageMirror(publication);
            bool ok = mirrorStage.Outcome != LodGpuMirrorOutcome.Failed;
            staged = new StagedShadowPublish(ok, hasMirrorStage: true, mirrorStage, publication);
            return ok;
        }

        staged = new StagedShadowPublish(true, hasMirrorStage: false, default, publication);
        return true;
    }

    /// <summary>
    /// Phase 2 of transactional publication: installs the staged mirror record, retires
    /// superseded spans, and updates shadow counts.
    /// </summary>
    public void CommitPublish(in StagedShadowPublish staged)
    {
        if (!staged.Succeeded) return;
        if (staged.HasMirrorStage) mirror?.CommitStaged(staged.MirrorStage);
        LodRenderPublication publication = staged.Publication;
        sections[publication.Identity.SectionKey] = new ShadowSection(
            publication.Identity,
            publication.OpaqueVertices,
            publication.OpaqueIndices,
            publication.WaterVertices,
            publication.WaterIndices);
    }

    /// <summary>
    /// Aborts a staged publication before commit: abandons newly allocated spans and
    /// preserves any previous live spans untouched.
    /// </summary>
    public void RollbackPublish(in StagedShadowPublish staged)
    {
        if (staged.HasMirrorStage) mirror?.RollbackStaged(staged.MirrorStage);
    }

    public bool TryPublish(
        in LodRenderPublication publication,
        bool retainPreviousOnFailure,
        out long uploadedBytes)
    {
        if (!StagePublish(publication, out StagedShadowPublish staged))
        {
            uploadedBytes = staged.TransferredBytes;
            if (!retainPreviousOnFailure && staged.HasMirrorStage && staged.MirrorStage.HadPrevious)
            {
                sections.Remove(publication.Identity.SectionKey);
                mirror?.Remove(publication.Identity.SectionKey);
            }
            return false;
        }
        CommitPublish(staged);
        uploadedBytes = staged.TransferredBytes;
        return true;
    }

    public void Remove(long worldEpoch, long sectionKey)
    {
        sections.Remove(sectionKey);
        mirror?.Remove(sectionKey);
    }

    public void PrepareFrame(in LodRenderFrame frame)
    {
        PreparedFrames++;
        mirror?.Reclaim();
    }

    public void DrawOpaque() => DrawCalls++;
    public void DrawWater() => DrawCalls++;

    public void Clear(long worldEpoch)
    {
        sections.Clear();
        mirror?.Clear();
    }

    public bool TryGet(long key, out ShadowSection section) => sections.TryGetValue(key, out section);

    public void Dispose()
    {
        sections.Clear();
        mirror?.Dispose();
        mirror = null;
    }
}

/// <summary>
/// The dual-path seam. Visible calls enter the established coordinator through
/// <see cref="DrawOpaque"/> and <see cref="DrawWater"/>. The opaque callback may submit
/// mirrored regional geometry indirectly, then draws every uncovered section through the
/// packed command path. Regional failures disable publication and therefore make cached
/// opaque terrain visibly absent; no per-section fallback is submitted.
/// </summary>
internal sealed class LodRenderPathCoordinator : IDisposable
{
    readonly ILodRenderPath visible;
    readonly ILodRenderPath shadow;
    readonly Action<string> warn;
    readonly LodRenderIdentityTracker identities = new();
    bool configured;
    bool disposed;

    public bool ShadowEnabled { get; private set; }
    public LodGpuMirrorFailureReason LastFailureReason { get; private set; }
    public string VisiblePath => visible.Name;
    public LodRenderIdentityTracker Identities => identities;

    public LodRenderPathCoordinator(
        ILodRenderPath visible, ILodRenderPath shadow, Action<string> warn)
    {
        this.visible = visible;
        this.shadow = shadow;
        this.warn = warn;
        if (visible.Name != LodRenderPathSelection.LegacyPath)
            throw new ArgumentException("the visible path must be legacy", nameof(visible));
        if (visible.Name == shadow.Name || ReferenceEquals(visible, shadow))
            throw new ArgumentException("the shadow path must be distinct from legacy", nameof(shadow));
    }

    public void Configure(LodRenderPathSelection selection)
    {
        if (configured) return;
        configured = true;
        ShadowEnabled = selection.ShadowEnabled;
    }

    /// <summary>
    /// Turns mirroring on or off after selection, for the in-game diagnostic switch. The
    /// selection still has to say the shadow is allowed, so a context that failed capability
    /// validation cannot be talked into mirroring by a chat command. This decides whether
    /// regional geometry is fed. Turning it off deliberately leaves cached opaque terrain absent.
    /// </summary>
    public bool SetShadowEnabled(bool enabled, LodRenderPathSelection selection)
    {
        if (enabled && !selection.ShadowEnabled) return false;
        if (ShadowEnabled == enabled) return true;

        ShadowEnabled = enabled;
        if (!enabled) TryClearShadow();
        return true;
    }

    void TryClearShadow()
    {
        try { shadow.Clear(identities.WorldEpoch); }
        catch (Exception e)
        {
            warn("[Landscapes] GPU regional resources did not clear cleanly; the required "
                + "packed renderer is unavailable: " + e.Message);
        }
    }

    public LodRenderResourceIdentity Publish(
        long worldEpoch,
        long sectionKey,
        MeshRef? opaque,
        MeshRef? water,
        int opaqueVertices,
        int opaqueIndices,
        int waterVertices,
        int waterIndices,
        byte assumedCoveredSides,
        LodRenderGeometry opaqueGeometry = default,
        LodSectionHeights heights = default,
        bool hasTextureSlots = false,
        LodMeshGroundCoverage opaqueGroundCoverage = default)
    {
        AdvanceWorld(worldEpoch);
        LodRenderResourceIdentity identity = identities.PreparePublication(
            worldEpoch, sectionKey, opaque != null, water != null);
        var publication = new LodRenderPublication(
            identity, opaque, water,
            opaqueVertices, opaqueIndices, waterVertices, waterIndices,
            assumedCoveredSides, opaqueGeometry, heights, hasTextureSlots,
            opaqueGroundCoverage);

        visible.Publish(publication);
        identities.Commit(identity);
        TryShadow(() => shadow.Publish(publication), "publication");
        return identity;
    }

    /// <summary>
    /// Transactional publication for the packed-only opaque path. Stages and validates the
    /// regional arena upload BEFORE committing identity or visible readiness:
    /// - A valid empty opaque result retires old opaque geometry and clears coverage claims.
    /// - A failed upload discards only staged spans, leaves any previous valid publication
    ///   intact and returns false so the caller can dispose staged water and requeue.
    /// - When the regional shadow is disabled or unattached, opaque readiness is withheld
    ///   while water still publishes normally.
    /// </summary>
    /// <summary>
    /// Clears opaque identities while keeping water identities live when the regional
    /// arena mirror is torn down or replaced.
    /// </summary>
    public void InvalidateOpaqueIdentities() => identities.ClearOpaqueIdentities();

    public bool TryPublish(
        long worldEpoch,
        long sectionKey,
        MeshRef? opaque,
        MeshRef? water,
        int opaqueVertices,
        int opaqueIndices,
        int waterVertices,
        int waterIndices,
        byte assumedCoveredSides,
        out LodRenderResourceIdentity identity,
        out long opaqueUploadBytes,
        LodRenderGeometry opaqueGeometry = default,
        LodSectionHeights heights = default,
        bool hasTextureSlots = false,
        LodMeshGroundCoverage opaqueGroundCoverage = default)
    {
        AdvanceWorld(worldEpoch);
        opaqueUploadBytes = 0;
        LastFailureReason = LodGpuMirrorFailureReason.None;

        bool hasOpaqueInput = opaque != null
            || opaqueIndices > 0
            || opaqueGeometry.PackedQuadCount > 0
            || opaqueGeometry.HasClusteredInput;

        if (ShadowEnabled && shadow is LodGpuShadowRenderPath gpuShadow && gpuShadow.Mirror != null)
        {
            identity = identities.PreparePublication(
                worldEpoch, sectionKey, hasOpaqueInput, water != null);
            var staged = new LodRenderPublication(
                identity, opaque, water,
                opaqueVertices, opaqueIndices, waterVertices, waterIndices,
                assumedCoveredSides, opaqueGeometry, heights, hasTextureSlots,
                opaqueGroundCoverage);

            LodGpuShadowRenderPath.StagedShadowPublish stagedShadow;
            bool stagedOk;
            try
            {
                stagedOk = gpuShadow.StagePublish(staged, out stagedShadow);
            }
            catch (Exception e)
            {
                ShadowEnabled = false;
                try { shadow.Clear(identities.WorldEpoch); }
                catch { /* The failed shadow has no visible authority or GL state. */ }
                warn("[Landscapes] GPU regional resources disabled after publication failed; "
                    + "cached opaque terrain will be suppressed: " + e.Message);
                identity = default;
                return false;
            }

            // Report bytes actually transferred to the backend even when verification
            // rejects the staged span, while excluding failed bytes from live occupancy.
            opaqueUploadBytes = stagedShadow.TransferredBytes;
            if (!stagedOk)
            {
                LastFailureReason = stagedShadow.FailureReason;
                identity = default;
                return false;
            }

            var committed = staged with { OpaqueBytes = stagedShadow.LiveBytes };
            try
            {
                visible.Publish(committed);
            }
            catch
            {
                gpuShadow.RollbackPublish(stagedShadow);
                identity = default;
                throw;
            }

            identities.Commit(identity);
            gpuShadow.CommitPublish(stagedShadow);
            return true;
        }

        bool allowOpaque = opaque != null;
        bool opaqueWithheld = !allowOpaque && hasOpaqueInput;
        bool hasAnyLive = allowOpaque || water != null;
        identity = identities.PreparePublication(
            worldEpoch, sectionKey, allowOpaque, water != null);
        var publication = new LodRenderPublication(
            identity, opaque, water,
            allowOpaque ? opaqueVertices : 0,
            allowOpaque ? opaqueIndices : 0,
            waterVertices, waterIndices,
            hasAnyLive ? assumedCoveredSides : (byte)0,
            allowOpaque ? opaqueGeometry : default,
            allowOpaque ? heights : new LodSectionHeights(LodHeightSpan.Empty, heights.Water),
            allowOpaque && hasTextureSlots,
            allowOpaque ? opaqueGroundCoverage : default,
            allowOpaque ? -1 : 0,
            opaqueWithheld);

        visible.Publish(publication);
        identities.Commit(identity);
        return true;
    }

    public void Remove(long worldEpoch, long sectionKey)
    {
        AdvanceWorld(worldEpoch);
        visible.Remove(worldEpoch, sectionKey);
        identities.Remove(worldEpoch, sectionKey);
        TryShadow(() => shadow.Remove(worldEpoch, sectionKey), "removal");
    }

    public void PrepareFrame(in LodRenderFrame frame)
    {
        long epoch = frame.WorldEpoch;
        AdvanceWorld(epoch);
        visible.PrepareFrame(frame);
        LodRenderFrame copy = frame;
        TryShadow(() => shadow.PrepareFrame(copy), "frame preparation");
    }

    public void DrawOpaque() => visible.DrawOpaque();
    public void DrawWater() => visible.DrawWater();

    public void Clear(long worldEpoch)
    {
        identities.ValidateEpoch(worldEpoch);
        visible.Clear(worldEpoch);
        identities.Clear(worldEpoch);
        TryShadow(() => shadow.Clear(worldEpoch), "clear");
    }

    void AdvanceWorld(long worldEpoch)
    {
        bool changed = identities.WorldEpoch != worldEpoch;
        identities.BeginWorld(worldEpoch);
        if (changed)
        {
            TryShadow(() => shadow.Clear(worldEpoch), "world transition");
        }
    }

    void TryShadow(Action action, string operation)
    {
        if (!ShadowEnabled) return;
        try { action(); }
        catch (Exception e)
        {
            ShadowEnabled = false;
            try { shadow.Clear(identities.WorldEpoch); }
            catch { /* The failed CPU-only shadow has no visible authority or GL state. */ }
            warn($"[Landscapes] GPU regional resources disabled after {operation} failed; "
                + "cached opaque terrain will be suppressed: " + e.Message);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { shadow.Dispose(); }
        finally { visible.Dispose(); }
        ShadowEnabled = false;
    }
}
