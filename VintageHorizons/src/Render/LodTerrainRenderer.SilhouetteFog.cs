using System.Diagnostics;
using OpenTK.Graphics.OpenGL4;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using VintageHorizons.Silhouette;

namespace VintageHorizons;

public partial class LodTerrainRenderer
{
    /// <summary>
    /// A finished field build. <see cref="Residual"/> carries the fog shown when it began onto
    /// its lattice, weighted as of <see cref="Started"/> (a Stopwatch timestamp).
    /// </summary>
    readonly record struct SilhouetteFogBuildOutcome(
        long Revision, LodSilhouetteFogFieldArrays? Field, LodSilhouetteFogResidual? Residual,
        long Started, float ReachBlocks, bool Globe, bool Curtain, string Failure, bool Cancelled);

    readonly record struct PendingSilhouetteFogRequest(
        float ReachBlocks, Func<int, int, float> HeightAtGrid, bool Globe, bool Curtain,
        bool FollowsTerrain);

    /// <summary>One allocated Rgba16f fog texture and its physical backing capacity.</summary>
    internal readonly record struct SilhouetteFogTextureSlot(
        int Handle, int CapWidth, int CapHeight, long RetiredFrame = long.MinValue)
    {
        public bool IsValid => Handle != 0;
        public long Bytes => (long)CapWidth * CapHeight * 8L;
    }

    /// <summary>
    /// 2-slot FIFO pool of bucket-sized Rgba16f fog textures for TexSubImage2D reuse (0.5.4-dev.16).
    /// Bucketed storage avoids fresh TexImage2D/DeleteTexture churn as tightly cropped seam-fog
    /// bounds jitter during join and flight. Enforcing a minimum frame age before reuse guarantees
    /// a retired or dissolved texture is never overwritten while still in flight on the GPU (G341).
    /// </summary>
    internal sealed class SilhouetteFogTexturePool
    {
        internal const int MaxSpares = 4;
        internal const int BucketGranularity = 256;
        internal const long MinReuseAgeFrames = 4;
        internal const long MinSpareBudgetBytes = 18L * 1024 * 1024;
        internal const long MaxSpareBudgetBytes = 64L * 1024 * 1024;

        readonly List<SilhouetteFogTextureSlot> spares = new(MaxSpares + 1);

        public int SpareCount => spares.Count;

        public long SpareBytes
        {
            get
            {
                long total = 0;
                for (int i = 0; i < spares.Count; i++) total += spares[i].Bytes;
                return total;
            }
        }

        internal static long SpareByteBudget(long liveBytes) =>
            Math.Clamp(liveBytes * 2L, MinSpareBudgetBytes, MaxSpareBudgetBytes);

        internal static int BucketEdge(int size)
        {
            int clamped = Math.Clamp(size, 2, LodSilhouetteFogVolume.MaxFieldTextureEdge);
            int rounded = (clamped + BucketGranularity - 1) & ~(BucketGranularity - 1);
            return Math.Min(LodSilhouetteFogVolume.MaxFieldTextureEdge, rounded);
        }

        internal static bool FitsBucket(int capWidth, int capHeight, int width, int height)
        {
            if (capWidth < width || capHeight < height) return false;
            int bucketW = BucketEdge(width);
            int bucketH = BucketEdge(height);
            return capWidth <= bucketW * 2 && capHeight <= bucketH * 2;
        }

        public bool ContainsHandle(int handle)
        {
            if (handle == 0) return false;
            for (int i = 0; i < spares.Count; i++)
                if (spares[i].Handle == handle) return true;
            return false;
        }

        /// <summary>Takes the oldest spare aged at least MinReuseAgeFrames whose capacity fits (width, height).</summary>
        public bool TryTakeMatching(int width, int height, long currentFrame, out SilhouetteFogTextureSlot slot)
        {
            for (int i = 0; i < spares.Count; i++)
            {
                SilhouetteFogTextureSlot candidate = spares[i];
                if (candidate.RetiredFrame != long.MinValue
                    && currentFrame - candidate.RetiredFrame < MinReuseAgeFrames)
                    continue;
                if (FitsBucket(candidate.CapWidth, candidate.CapHeight, width, height))
                {
                    spares.RemoveAt(i);
                    slot = candidate;
                    return true;
                }
            }
            slot = default;
            return false;
        }

        /// <summary>
        /// Returns a retired texture to the tail of the FIFO pool, bounding both spare count and
        /// total spare bytes. Trims existing spares to <paramref name="maxSpareBytes"/> first and
        /// rejects any single oversized retiree larger than the budget without evicting smaller spares.
        /// </summary>
        public void Return(
            SilhouetteFogTextureSlot slot, long retiredFrame, Action<int> deleteTexture,
            long maxSpareBytes = MaxSpareBudgetBytes)
        {
            if (!slot.IsValid) return;
            if (ContainsHandle(slot.Handle))
                throw new InvalidOperationException(
                    $"seam-fog texture handle {slot.Handle} returned to pool while already pooled");
            long capBytes = Math.Max(0L, maxSpareBytes);
            TrimToBudget(capBytes, deleteTexture);
            if (slot.Bytes > capBytes)
            {
                deleteTexture(slot.Handle);
                return;
            }
            spares.Add(slot with { RetiredFrame = retiredFrame });
            TrimToBudget(capBytes, deleteTexture);
        }

        void TrimToBudget(long capBytes, Action<int> deleteTexture)
        {
            while (spares.Count > MaxSpares || (spares.Count > 0 && SpareBytes > capBytes))
            {
                SilhouetteFogTextureSlot evicted = spares[0];
                spares.RemoveAt(0);
                deleteTexture(evicted.Handle);
            }
        }

        public void Clear(Action<int> deleteTexture)
        {
            for (int i = 0; i < spares.Count; i++)
                if (spares[i].IsValid) deleteTexture(spares[i].Handle);
            spares.Clear();
        }
    }

    /// <summary>
    /// Coalescing revision gate for seam-fog field builds (0.5.4-dev.16). While one background
    /// build is running, newer seam-mask changes overwrite the pending request without running
    /// Prepare synchronously every frame; Prepare runs once when the worker slot opens. Mode
    /// switches drop/cancel only work owned by the outgoing mode without stranding the incoming one.
    /// </summary>
    internal struct SilhouetteFogBuildGate
    {
        public long BuildRevision { get; private set; }
        public long PendingRevision { get; private set; }
        public bool HasPending { get; private set; }
        public bool PendingFollowsTerrain { get; private set; }
        public bool BuildRunning { get; private set; }
        public bool RunningFollowsTerrain { get; private set; }

        /// <summary>Records a newer mask/settings request; returns true if an unstarted request was coalesced.</summary>
        public bool Queue(bool followsTerrain)
        {
            bool coalesced = HasPending;
            BuildRevision++;
            PendingRevision = BuildRevision;
            HasPending = true;
            PendingFollowsTerrain = followsTerrain;
            return coalesced;
        }

        /// <summary>Claims the pending request when the worker slot is free.</summary>
        public bool TryTakePendingForStart(out long revision)
        {
            if (BuildRunning || !HasPending)
            {
                revision = 0;
                return false;
            }
            HasPending = false;
            BuildRunning = true;
            RunningFollowsTerrain = PendingFollowsTerrain;
            revision = PendingRevision;
            return true;
        }

        /// <summary>Releases the worker slot and returns true only when this outcome is still newest.</summary>
        public bool CompleteRunning(long outcomeRevision)
        {
            BuildRunning = false;
            return outcomeRevision == BuildRevision && !HasPending;
        }

        /// <summary>
        /// Drops pending work owned by the outgoing mode only, and returns true if the running
        /// build also belongs to the outgoing mode (caller cancels its token while keeping the
        /// task until harvested so scratch stays single-owner). Re-stamps PendingRevision when
        /// work for the incoming mode is already pending so bumping BuildRevision never strands it.
        /// </summary>
        public bool DropForMode(bool outgoingFollowsTerrain, out bool droppedPending)
        {
            droppedPending = HasPending && PendingFollowsTerrain == outgoingFollowsTerrain;
            if (droppedPending) HasPending = false;
            bool cancelRunning = BuildRunning && RunningFollowsTerrain == outgoingFollowsTerrain;
            if (cancelRunning)
            {
                BuildRevision++;
                if (HasPending) PendingRevision = BuildRevision;
            }
            return cancelRunning;
        }

        /// <summary>Invalidates any running or pending build.</summary>
        public void Cancel()
        {
            BuildRevision++;
            HasPending = false;
            BuildRunning = false;
        }
    }

    internal const double SilhouetteFogAfterOitOrder = 1.0;

    /// <summary>
    /// Ground speed of the billows at drift speed one. The pattern is anchored to the world, so
    /// this is real blocks per second. 0.4.109 and earlier moved it by 0.006 noise units per
    /// second, which at any usable billow size is under a block per second and invisible; the
    /// only motion anyone ever saw was the pattern jumping as the dial itself moved.
    /// </summary>
    internal const float SilhouetteFogDriftBlocksPerSecond = 6f;

    /// <summary>One frame may not teleport the billows after a pause, a load or an alt-tab.</summary>
    internal const float SilhouetteFogMaxDriftStepSeconds = 0.25f;

    /// <summary>Wrapped so a long session cannot erode the noise interpolation's precision.</summary>
    internal const float SilhouetteFogDriftWrapBlocks = 1 << 20;

    /// <summary>
    /// How fast the curtain's tendrils flow over the lip and down the wall at drift speed one
    /// (0.4.149; 8 since 0.4.150, when 5 read as standing still), in blocks per second. The
    /// drift dial sets both, so drift 0 still holds the fog still.
    /// </summary>
    internal const float SilhouetteFogFallBlocksPerSecond = 8f;
    BeforeStageRenderer? silhouetteFogStageRenderer;
    IShaderProgram? silhouetteFogVolumeProg;
    IShaderProgram? silhouetteFogUpsampleProg;
    IShaderProgram? silhouetteFogCompositeProg;
    IShaderProgram? silhouetteFogMaskProg;
    int silhouetteFogFieldTexture;
    int silhouetteFogFieldCapWidth;
    int silhouetteFogFieldCapHeight;
    int silhouetteFogVao;
    bool silhouetteFogVolumeFailed;
    int silhouetteFogFieldOriginX;
    int silhouetteFogFieldOriginZ;
    int silhouetteFogFieldWidth;
    int silhouetteFogFieldHeight;
    float silhouetteFogFieldTexelBlocks;
    float silhouetteFogMinGroundY;
    float silhouetteFogMaxGroundY;
    int silhouetteFogBoundaryEdges;
    int silhouetteFogFramebuffer;
    int silhouetteFogAttachedColor;
    bool silhouetteFogGeometryDirty;
    Task<SilhouetteFogBuildOutcome>? silhouetteFogBuildTask;
    CancellationTokenSource? silhouetteFogBuildCancellation;
    SilhouetteFogBuildGate silhouetteFogBuildGate;
    PendingSilhouetteFogRequest? silhouetteFogPendingRequest;
    readonly SilhouetteFogTexturePool silhouetteFogTexturePool = new();
    long silhouetteFogLastPublishFrame = -1;
    /// <summary>A/B switch (<c>.dlfog upload pool|fresh</c>): reuse bucketed fog textures via TexSubImage2D (default) or allocate fresh textures each publish.</summary>
    public bool SilhouetteFogUseTexturePool { get; set; } = true;
    internal long SilhouetteFogPublishes { get; private set; }
    internal int SilhouetteFogLastUploadBytes { get; private set; }
    internal bool SilhouetteFogLastHadResidual { get; private set; }
    internal long SilhouetteFogPrepareRuns { get; private set; }
    internal long SilhouetteFogQueueCoalesced { get; private set; }
    internal long SilhouetteFogStaleDiscarded { get; private set; }
    internal long SilhouetteFogTextureAllocations { get; private set; }
    internal long SilhouetteFogTextureReuses { get; private set; }
    internal long SilhouetteFogPeakTextureBytes { get; private set; }
    int silhouetteFogErrorChecksLeft = 240;
    bool silhouetteFogReportedPendingError;
    float silhouetteFogDriftBlocks;
    float silhouetteFogFallBlocks;
    int silhouetteFogNoiseTexture;
    int silhouetteFogNoiseProgram;
    int silhouetteFogNoiseLocation = -1;
    float silhouetteFogCoreBlocks = LodSilhouetteFogVolume.MinCoreBlocks;
    float silhouetteFogStaircaseDeviation;

    // What the queued field was built for: how far it reaches, and whether it follows Farseer's
    // globe curve. Without Farseer the fog follows the cached terrain's edge, which is not lowered.
    float silhouetteFogReachBlocks = 1f;
    bool silhouetteFogGlobe = true;

    // Whether the queued field's edge has empty sky beyond it, so a curtain hangs down its wall:
    // the cached terrain's own edge, not Farseer's seam (0.4.149).
    bool silhouetteFogCurtain;

    // The dissolving previous fog (0.4.125). The shown layer is the published field's texels,
    // which the next build carries on; the residual is on the published field's lattice, and
    // its weights wear down from silhouetteFogResidualStarted at one per fade duration.
    LodSilhouetteFogLayer? silhouetteFogShownLayer;
    LodSilhouetteFogLayer? silhouetteFogResidualLayer;

    // Storage reused between builds (0.4.131). The scratch is taken whole by one build at a
    // time; a cancelled build still finishing keeps it, and the next allocates as before. The
    // half-float arrays come back only when a newer field has been published, the one moment
    // nothing can read them: the build that read them as its shown and fading layers is done,
    // and the next has not started.
    LodSilhouetteFogVolume.Scratch? silhouetteFogScratch = new();
    readonly LodSilhouetteFogVolume.HalfPool silhouetteFogHalves = new();
    int silhouetteFogResidualTexture;
    int silhouetteFogResidualCapWidth;
    int silhouetteFogResidualCapHeight;
    long silhouetteFogResidualStarted;
    float silhouetteFogResidualMaxWeight;

    /// <summary>
    /// How long a build takes from its snapshot to its publication, smoothed. The fog shown
    /// until then gets that much head start, so it does not dip at the moment it is replaced.
    /// </summary>
    float silhouetteFogBuildSeconds = 0.05f;

    // The half-resolution march targets: premultiplied fog, and the length of the ray each
    // block marched with which texel it was, which the full-resolution upsample compares against
    // the scene's depth. A sparse frame marches one checkerboard half of the march's tiles and
    // the other half keep their rays (0.5.3-dev.76).
    int silhouetteFogLowFramebuffer;
    int silhouetteFogLowFog;
    int silhouetteFogLowDistance;
    // The march's size in blocks.
    int silhouetteFogLowWidth;
    int silhouetteFogLowHeight;

    // No fog, for clearing the fog's result texture; read only.
    static readonly float[] SilhouetteFogNoFog = new float[4];

    // Which tiles of the screen any fog can reach (lodsilhouettefogmask.fsh), so the upsample
    // can pass over fog-free pixels with one read (0.5.3-dev.75).
    int silhouetteFogMaskFramebuffer;
    int silhouetteFogMaskTexture;
    int silhouetteFogMaskWidth;
    int silhouetteFogMaskHeight;

    /// <summary>A mask tile's side in marched blocks: 8 screen pixels at half resolution.</summary>
    internal const int SilhouetteFogMaskTileBlocks = 4;

    /// <summary>
    /// Diagnostic, session-only (`.dlfog fullres` / `halfres`): march every screen pixel instead
    /// of one ray per 2x2 block, at about four times the cost, to see which of the fog's edge
    /// artefacts come from the half-resolution grid.
    /// </summary>
    public bool SilhouetteFogFullResolution { get; set; }

    /// <summary>Screen pixels per marched pixel along each axis.</summary>
    int SilhouetteFogResolutionScale => SilhouetteFogFullResolution ? 1 : 2;

    /// <summary>
    /// The fog's memory (0.5.3-dev.71), session switch `.dlfog memory on|off` for comparison.
    /// On, the upsample blends each frame with where the same surface was in the last one, and
    /// one-surface blocks march a different texel each frame. Off, it is the fog as it was: no
    /// history is read and the march takes the farthest or nearest texel everywhere.
    /// </summary>
    public bool SilhouetteFogMemory { get; set; } = true;

    /// <summary>
    /// How much of the memory a pixel keeps each frame: where its own ray was marched this
    /// frame, and where it was filled in from its neighbours. At 300 frames a second 0.9 holds
    /// about ten frames, more than the eight positions distant anti-aliasing nudges through.
    /// </summary>
    internal const float SilhouetteFogMemoryExact = 0.75f;
    internal const float SilhouetteFogMemoryFilled = 0.9f;

    /// <summary>Screen pixels a surface moves in one frame by which the memory is halved.</summary>
    internal const float SilhouetteFogMemoryFastPixels = 24f;

    /// <summary>The order one-surface blocks visit their texels (x + 2y): diagonals first.</summary>
    static readonly int[] SilhouetteFogSampleCorners = { 0, 3, 1, 2 };

    /// <summary>
    /// Half the march (0.5.3-dev.74), session switch `.dlfog sparse on|off` for comparison: with
    /// the memory on, only one checkerboard half of the blocks march each frame and the other
    /// half keep last frame's ray, so the march - most of the fog's cost - does half the work.
    /// Each half then visits its four texels over eight frames instead of four.
    /// </summary>
    public bool SilhouetteFogSparse { get; set; } = true;

    /// <summary>
    /// The size of the sparse march's tiles in blocks, as both fog shaders declare it
    /// (SparseTileBlocks). Since 0.5.3-dev.77 a sparse frame draws only its half of the tiles.
    /// </summary>
    internal const int SilhouetteFogSparseTileBlocks = 8;

    /// <summary>
    /// A timing diagnostic for the fog's upsample (`.dlfog probe`, 0.5.3-dev.77, session-only).
    /// Empty: every pixel is thrown away before any read, so the pass's cost with no work shows.
    /// Tiny: the pass draws one pixel, so only what drawing it at all costs shows. Either way the
    /// fog is not drawn. March (0.5.3-dev.78): the march draws one pixel, so the part of its cost
    /// that does not depend on how many rays it marches shows; the fog keeps its last rays.
    /// </summary>
    public enum SilhouetteFogProbeMode { Off, Empty, Tiny, March }

    public SilhouetteFogProbeMode SilhouetteFogProbe { get; set; }

    /// <summary>The march's step budget per ray, as the shader declares it (MaxFogSteps).</summary>
    internal const int SilhouetteFogMaxSteps = 192;

    /// <summary>
    /// A timing test (`.dlfog steps &lt;n&gt;`, 0.5.3-dev.79, session-only): every ray stops after this
    /// many steps. At <see cref="SilhouetteFogMaxSteps"/> nothing changes.
    /// </summary>
    public int SilhouetteFogStepLimit { get; set; } = SilhouetteFogMaxSteps;

    /// <summary>Set when the march targets were made afresh: they hold no ray worth keeping.</summary>
    bool silhouetteFogLowRecreated;

    // The full-resolution result, which is also next frame's memory: two textures taken in turn,
    // each with its own framebuffer, so one is read while the other is written.
    readonly int[] silhouetteFogHistoryTexture = new int[2];
    readonly int[] silhouetteFogHistoryFramebuffer = new int[2];
    int silhouetteFogHistoryWidth;
    int silhouetteFogHistoryHeight;
    int silhouetteFogHistoryCurrent;
    bool silhouetteFogHistoryValid;
    long silhouetteFogHistoryFrame;
    int silhouetteFogSampleTurn;
    double silhouetteFogPrevCamX;
    double silhouetteFogPrevCamY;
    double silhouetteFogPrevCamZ;
    readonly float[] silhouetteFogPrevView = new float[16];
    readonly float[] silhouetteFogPrevProjection = new float[16];
    readonly float[] silhouetteFogPrevViewProjection = new float[16];
    readonly Vec3f silhouetteFogCameraDelta = new();

    /// <summary>
    /// The player's seam-fog switch. Off draws no fog pass and builds no fog field, so the
    /// difference in frame time is the fog's whole cost; Farseer is then not held for a field.
    /// </summary>
    internal bool SilhouetteFogEnabled = true;
    internal float SilhouetteFogCoreBlocks => silhouetteFogCoreBlocks;
    internal float SilhouetteFogStaircaseDeviation => silhouetteFogStaircaseDeviation;
    /// <summary>When the player entered the world, while the login hold lasts; 0 when none applies.</summary>
    long silhouetteFogLoginStarted;

    /// <summary>
    /// The player has just entered a world: hold the seam fog back, then fade it in
    /// (<see cref="LodSilhouetteFogVolume.LoginFade"/>). Its field still builds meanwhile.
    /// </summary>
    public void HoldSilhouetteFogForLogin() => silhouetteFogLoginStarted = Stopwatch.GetTimestamp();

    internal float SilhouetteFogStrength = LodSilhouetteFogVolume.DefaultStrength;
    internal float SilhouetteFogSeamStrength = LodSilhouetteFogVolume.DefaultSeamStrength;
    internal float SilhouetteFogCoverage = LodSilhouetteFogVolume.DefaultCoverage;
    internal float SilhouetteFogSpillBlocks = LodSilhouetteFogVolume.DefaultSpillBlocks;
    internal float SilhouetteFogHeightBlocks = LodSilhouetteFogVolume.DefaultHeightBlocks;
    internal float SilhouetteFogFloorDepthBlocks = LodSilhouetteFogVolume.DefaultFloorDepthBlocks;
    internal float SilhouetteFogBillowSizeBlocks = LodSilhouetteFogVolume.DefaultBillowSizeBlocks;
    internal float SilhouetteFogDriftSpeed = LodSilhouetteFogVolume.DefaultDriftSpeed;
    internal float SilhouetteFogLayerDetail = LodSilhouetteFogVolume.DefaultLayerDetail;
    /// <summary>The Terrain shade dial (dev.100): how much of the ground's cloud and mountain shade the fog takes.</summary>
    internal float SilhouetteFogTerrainShade = LodSilhouetteFogVolume.DefaultTerrainShade;
    internal float SilhouetteFogEdgeSoftness = LodSilhouetteFogVolume.DefaultEdgeSoftness;
    internal float SilhouetteFogStripHeightBlocks = LodSilhouetteFogVolume.DefaultStripHeightBlocks;
    internal float SilhouetteFogFadeSeconds = LodSilhouetteFogVolume.DefaultFadeSeconds;
    internal float SilhouetteFogStripHalfBlocks =>
        LodSilhouetteFogVolume.StripHalfWidth(silhouetteFogStaircaseDeviation);
    readonly LodOpenGlStateApi silhouetteFogStateApi = new();
    readonly int[] silhouetteFogViewport = new int[4];
    readonly bool[] silhouetteFogColorMask = new bool[4];
    readonly float[] silhouetteFogInvProjection = new float[16];
    readonly float[] silhouetteFogInvView = new float[16];

    // The seam fog's colour, reused each frame: the game's fog colour with the weather and cave
    // darkening at the player's position taken only in part (LodSteadyFogColour).
    readonly Vec4f silhouetteFogColour = new(1f, 1f, 1f, 1f);

    /// <summary>The colour the seam fog was last drawn in, for `.dlfog stats`.</summary>
    internal Vec4f SilhouetteFogColour => silhouetteFogColour;

    /// <summary>
    /// The seam fog's share of the ground's shade (dev.100; owner: "naturally lit and shaded like
    /// normal terrain"): the same cloud shadow projection, cloud shadow depth, local weather, horizon
    /// mountain shadow map and steady ramp cached terrain is given in its frame values, on units 5-7.
    /// Each part is read only when terrain itself would read it.
    /// </summary>
    void ApplyFogTerrainShade(IShaderProgram p, Vec3d cam)
    {
        float dial = Math.Clamp(SilhouetteFogTerrainShade, 0f, 1f);
        p.Uniform("fogTerrainShade", dial);
        bool clouds = dial > 0f && cloudShadow.On && CloudShadowProjectionReady;
        p.Uniform("vhCloudShadeReady", clouds ? 1 : 0);
        p.Uniform("vhCloudShadowBoundsReady", clouds && CloudShadowBoundsReady ? 1 : 0);
        if (clouds)
        {
            p.BindTexture2D("vhCloudShadowProjection", cloudShadowProjectionTexture, 5);
            if (CloudShadowBoundsReady)
                p.BindTexture2D("vhCloudShadowBounds", weatherBoundsTexture, 6);
            p.Uniform("vhCloudProjection", projectedCloudSlopeX, projectedCloudSlopeZ,
                2f / cloudShadowProjectionSize, (float)CloudShadowProjectionPadding);
            // The shadow frame was placed against the terrain's camera; the same frame's, but say it exactly.
            p.Uniform("vhCloudOrigin", (float)(cloudShadow.OriginX + (camPos.X - cam.X)),
                (float)(cloudShadow.OriginZ + (camPos.Z - cam.Z)));
            p.Uniform("vhCloudLevel", cloudShadow.CloudLevel);
            p.Uniform("vhCloudTileSize", cloudShadow.TileSize);
            p.Uniform("vhCloudShadowDepth", Render.FarCloudShadows.Depth);
            p.Uniform("vhCloudSunFade", cloudSunFade);
            p.Uniform("vhCloudWeatherLoss", cloudWeatherLoss);
            p.Uniform("vhLocalWeatherDim", effectiveLocalWeatherDim);
        }
        bool mountains = dial > 0f && TerrainShadowsDrawable && HorizonShadowMapReady;
        p.Uniform("vhHorizonShadowReady", mountains ? 1 : 0);
        // The fog reads the full layer through the shared sun-disc helper; the array (or its zeroed fallback)
        // is always bound so the sampler2DArray never meets a 2D texture.
        BindHorizonSunDisc(p, 7, mountains);
        p.Uniform("vhTerrainShadowStrength", mountains ? TerrainShadowStrength : 0f);
        if (mountains)
        {
            LodShadowHeightField.Shape coarse = LodShadowHeightField.Coarse;
            p.Uniform("vhShadowWrap", (float)RainWrap(cam.X, coarse.SpanBlocks), (float)RainWrap(cam.Z, coarse.SpanBlocks));
            p.Uniform("vhShadowSpan", (float)coarse.SpanBlocks);
            p.Uniform("vhShadowReach", coarse.ReachBlocks);
            p.Uniform("vhSeamTerrainShadow", SeamTerrainShadow(capi.World.Calendar.SunPositionNormalized));
            p.Uniform("vhFarShadowFade", LowSunFarShadowFade());
        }
        p.Uniform("vhSteadyFrom", ApprovedViewDistance());
        p.Uniform("vhSteadySpan", SteadyLightBlendBlocks);
    }

    void RegisterSilhouetteFogStage()
    {
        silhouetteFogStageRenderer = new BeforeStageRenderer(
            DrawSilhouetteFogVolumeTimed, SilhouetteFogAfterOitOrder, "silhouettefog");
        capi.Event.RegisterRenderer(silhouetteFogStageRenderer, EnumRenderStage.AfterOIT,
            "dodenslandscapes-silhouettefog");
    }

    void UnregisterSilhouetteFogStage()
    {
        if (silhouetteFogStageRenderer == null) return;
        capi.Event.UnregisterRenderer(silhouetteFogStageRenderer, EnumRenderStage.AfterOIT);
        silhouetteFogStageRenderer = null;
    }

    /// <param name="reachBlocks">How far the fog's field reaches: Farseer's reach, or the cached
    /// terrain's far distance when the fog follows the cached terrain's own edge.</param>
    /// <param name="heightAtGrid">The ground height at a 32-block grid point.</param>
    /// <param name="globe">Whether the fog sinks with Farseer's globe curve. Only Farseer's
    /// terrain is lowered by it; the cached terrain's edge is not.</param>
    /// <param name="curtain">Whether empty sky lies beyond the edge, so mist hangs down the
    /// cached terrain's wall there. Farseer's ground hides that wall.</param>
    void QueueSilhouetteFogVolume(float reachBlocks, Func<int, int, float> heightAtGrid,
        bool globe = true, bool curtain = false)
    {
        if (!SilhouetteFogEnabled || !silhouetteSeamMask.HasEdges)
        {
            ClearSilhouetteFogField();
            return;
        }

        // Mode/reach metadata is carried on the request and applied only when its field publishes
        // so the field currently on screen never draws with the incoming mode's settings.
        bool followsTerrain = curtain;
        if (silhouetteFogBuildGate.Queue(followsTerrain)) SilhouetteFogQueueCoalesced++;
        silhouetteFogPendingRequest = new PendingSilhouetteFogRequest(
            reachBlocks, heightAtGrid, globe, curtain, followsTerrain);
        silhouetteFogGeometryDirty = false;
        // One transform at a time. While a build is running, newer seam-mask updates coalesce
        // without tracing paths synchronously every frame; Prepare runs once the worker slot opens.
        TryStartPendingSilhouetteFogBuild();
    }

    void DropPendingSilhouetteFogRequest(bool outgoingFollowsTerrain)
    {
        bool cancelRunning = silhouetteFogBuildGate.DropForMode(
            outgoingFollowsTerrain, out bool droppedPending);
        if (droppedPending)
        {
            silhouetteFogPendingRequest = null;
            if (!silhouetteFogBuildGate.HasPending) silhouetteFogGeometryDirty = true;
        }
        if (cancelRunning)
        {
            // Cancel the obsolete worker token while keeping silhouetteFogBuildTask until harvest
            // so silhouetteFogScratch stays strictly single-owner.
            try { silhouetteFogBuildCancellation?.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    void TryStartPendingSilhouetteFogBuild()
    {
        // Stagger by 1 frame after a publish so a single frame never stacks fogupload + fogswap + fogprep.
        if (!silhouetteFogBuildGate.HasPending || silhouetteFogBuildTask != null
            || frameCounter == silhouetteFogLastPublishFrame)
            return;
        try { StartPendingSilhouetteFogBuild(); }
        catch (Exception e) { StopSilhouetteFog(e.Message); }
    }

    void StartPendingSilhouetteFogBuild()
    {
        if (!silhouetteFogBuildGate.HasPending || silhouetteFogBuildTask != null) return;
        if (!SilhouetteFogEnabled || !silhouetteSeamMask.HasEdges)
        {
            ClearSilhouetteFogField();
            return;
        }
        PendingSilhouetteFogRequest? pending = silhouetteFogPendingRequest;
        if (pending == null || !silhouetteFogBuildGate.TryTakePendingForStart(out long revision)) return;
        silhouetteFogPendingRequest = null;
        PendingSilhouetteFogRequest request = pending.Value;
        if (request.FollowsTerrain) terrainFogHeights.Clear();
        LodSilhouetteFogVolume.Prepared prepared;
        LodHitchMarks.Scope prepPart = LodHitchMarks.EnterPart(
            HitchPrepareFarseerOther, HitchPrepareFarseerFogPrep, timeGpu: false);
        try
        {
            // Read reach from the queued request (not silhouetteFogReachBlocks, which updates at publish).
            prepared = LodSilhouetteFogVolume.Prepare(
                silhouetteSeamMask, request.HeightAtGrid, SilhouetteFogSpillBlocks,
                LodSilhouetteFogVolume.TexelBlocksForReach(
                    request.ReachBlocks, SilhouetteFogSpillBlocks));
            SilhouetteFogPrepareRuns++;
        }
        finally { prepPart.Leave(); }
        silhouetteFogBuildCancellation = new CancellationTokenSource();
        CancellationToken token = silhouetteFogBuildCancellation.Token;
        // What is on screen now is what the new field must let dissolve. Nothing is published
        // while this build runs, so this is exactly the fog the new field replaces.
        long started = Stopwatch.GetTimestamp();
        float fadeSeconds = SilhouetteFogFadeSeconds;
        LodSilhouetteFogLayer? shown = fadeSeconds > 0f ? silhouetteFogShownLayer : null;
        float fadingElapsed = SilhouetteFogResidualElapsed(started);
        LodSilhouetteFogLayer? fading = fadeSeconds > 0f
            && fadingElapsed < silhouetteFogResidualMaxWeight ? silhouetteFogResidualLayer : null;
        float headStart = fadeSeconds > 0f ? silhouetteFogBuildSeconds / fadeSeconds : 0f;
        LodSilhouetteFogVolume.HalfPool halves = silhouetteFogHalves;
        float requestReach = request.ReachBlocks;
        bool requestGlobe = request.Globe;
        bool requestCurtain = request.Curtain;
        silhouetteFogBuildTask = Task.Run(() =>
        {
            long allocationStart = LodHitchActivity.StartJob();
            LodSilhouetteFogVolume.Scratch? scratch = Interlocked.Exchange(ref silhouetteFogScratch, null);
            LodSilhouetteFogFieldArrays? field = null;
            try
            {
                // Bake the noise here, once, so the render thread only ever uploads it.
                _ = LodSilhouetteFogNoise.Texels;
                field = LodSilhouetteFogVolume.Build(
                    prepared, token, scratch, halves);
                LodSilhouetteFogResidual? residual = LodSilhouetteFogVolume.BuildResidual(
                    field, shown, fading, fadingElapsed, headStart, prepared.SpillBlocks, token,
                    halves);
                // The float texels live in the scratch, which the next build overwrites.
                // Nothing reads them after this; make a later reader fail loudly, not quietly.
                if (scratch != null) field.Texels = Array.Empty<float>();
                return new SilhouetteFogBuildOutcome(
                    revision, field, residual, started, requestReach, requestGlobe, requestCurtain,
                    "", false);
            }
            catch (OperationCanceledException)
            {
                halves.Return(field?.HalfTexels);
                return new SilhouetteFogBuildOutcome(
                    revision, null, null, started, requestReach, requestGlobe, requestCurtain,
                    "", true);
            }
            catch (Exception e)
            {
                halves.Return(field?.HalfTexels);
                return new SilhouetteFogBuildOutcome(
                    revision, null, null, started, requestReach, requestGlobe, requestCurtain,
                    e.Message, false);
            }
            finally
            {
                if (scratch != null) Interlocked.Exchange(ref silhouetteFogScratch, scratch);
                LodHitchActivity.EndJob("seam fog field build", allocationStart);
            }
        });
    }

    /// <summary>A build's arrays that were never shown go straight back.</summary>
    void ReturnUnshownSilhouetteFogArrays(SilhouetteFogBuildOutcome outcome)
    {
        silhouetteFogHalves.Return(outcome.Field?.HalfTexels);
        silhouetteFogHalves.Return(outcome.Residual?.Layer.HalfTexels);
    }

    /// <summary>
    /// Main/render thread. Harvests a finished background build and publishes it only if it is
    /// still the newest revision. Starting any queued next build waits until after this frame's
    /// seam-mask check so a mask update on the same frame supersedes an older pending request.
    /// </summary>
    bool PublishSilhouetteFogVolume()
    {
        Task<SilhouetteFogBuildOutcome>? task = silhouetteFogBuildTask;
        if (task == null || !task.IsCompleted) return true;

        SilhouetteFogBuildOutcome outcome = task.GetAwaiter().GetResult();
        silhouetteFogBuildCancellation?.Dispose();
        silhouetteFogBuildCancellation = null;
        silhouetteFogBuildTask = null;

        bool newest = silhouetteFogBuildGate.CompleteRunning(outcome.Revision);
        if (newest && !outcome.Cancelled && outcome.Field == null)
        {
            StopSilhouetteFog(outcome.Failure);
            return false;
        }
        if (newest && outcome.Field != null)
        {
            try
            {
                PublishSilhouetteFogField(outcome);
            }
            catch (Exception e)
            {
                StopSilhouetteFog(e.Message);
                return false;
            }
        }
        else
        {
            if (!outcome.Cancelled && outcome.Field != null) SilhouetteFogStaleDiscarded++;
            ReturnUnshownSilhouetteFogArrays(outcome);
        }
        return true;
    }

    void PublishSilhouetteFogField(SilhouetteFogBuildOutcome outcome)
    {
        LodSilhouetteFogFieldArrays arrays = outcome.Field!;
        LodSilhouetteFogResidual? residual = outcome.Residual;
        long started = outcome.Started;
        bool usePool = SilhouetteFogUseTexturePool;
        // What this publication takes off the screen. Read before anything is replaced.
        ushort[]? previousShown = silhouetteFogShownLayer?.HalfTexels;
        ushort[]? previousResidual = silhouetteFogResidualLayer?.HalfTexels;

        SilhouetteFogTextureSlot next = default;
        SilhouetteFogTextureSlot nextResidual = default;
        bool nextReused = false;
        bool residualReused = false;
        int newNoise = 0;

        LodHitchMarks.Scope uploadPart = LodHitchMarks.EnterPart(
            HitchPrepareFarseerOther, HitchPrepareFarseerFogUpload, timeGpu: false);
        try
        {
            UploadSilhouetteFogBatch(
                arrays, residual, usePool,
                out next, out nextReused, out nextResidual, out residualReused, out newNoise);
        }
        finally { uploadPart.Leave(); }

        LodHitchMarks.Scope swapPart = LodHitchMarks.EnterPart(
            HitchPrepareFarseerOther, HitchPrepareFarseerFogSwap, timeGpu: false);
        try
        {
            if (newNoise != 0) silhouetteFogNoiseTexture = newNoise;
            long now = Stopwatch.GetTimestamp();
            float buildSeconds = (float)((now - started) / (double)Stopwatch.Frequency);
            if (float.IsFinite(buildSeconds) && buildSeconds >= 0f)
                silhouetteFogBuildSeconds = MathF.Min(0.5f,
                    silhouetteFogBuildSeconds + (buildSeconds - silhouetteFogBuildSeconds) * 0.25f);

            var oldFieldSlot = new SilhouetteFogTextureSlot(
                silhouetteFogFieldTexture, silhouetteFogFieldCapWidth, silhouetteFogFieldCapHeight);
            var oldResidualSlot = new SilhouetteFogTextureSlot(
                silhouetteFogResidualTexture, silhouetteFogResidualCapWidth, silhouetteFogResidualCapHeight);

            silhouetteFogResidualTexture = residual != null ? nextResidual.Handle : 0;
            silhouetteFogResidualCapWidth = residual != null ? nextResidual.CapWidth : 0;
            silhouetteFogResidualCapHeight = residual != null ? nextResidual.CapHeight : 0;
            silhouetteFogResidualLayer = residual?.Layer;
            silhouetteFogResidualMaxWeight = residual?.MaxWeight ?? 0f;
            silhouetteFogResidualStarted = residual != null ? started : 0;

            silhouetteFogShownLayer = arrays.Layer;
            silhouetteFogFieldTexture = next.Handle;
            silhouetteFogFieldCapWidth = next.CapWidth;
            silhouetteFogFieldCapHeight = next.CapHeight;
            silhouetteFogReachBlocks = outcome.ReachBlocks;
            silhouetteFogGlobe = outcome.Globe;
            silhouetteFogCurtain = outcome.Curtain;
            silhouetteFogCoreBlocks = arrays.CoreBlocks;
            silhouetteFogStaircaseDeviation = arrays.StaircaseDeviationBlocks;
            silhouetteFogFieldOriginX = arrays.OriginBlockX;
            silhouetteFogFieldOriginZ = arrays.OriginBlockZ;
            silhouetteFogFieldWidth = arrays.Width;
            silhouetteFogFieldHeight = arrays.Height;
            silhouetteFogFieldTexelBlocks = arrays.TexelBlocks;
            silhouetteFogMinGroundY = arrays.MinGroundY;
            silhouetteFogMaxGroundY = arrays.MaxGroundY;
            silhouetteFogBoundaryEdges = arrays.BoundaryEdges;

            // Recycle or release replaced textures AFTER live handles are swapped so a handle
            // is never simultaneously live and pooled.
            RetireSilhouetteFogTexture(oldFieldSlot, usePool);
            RetireSilhouetteFogTexture(oldResidualSlot, usePool);
            if (!usePool && silhouetteFogTexturePool.SpareCount > 0)
                silhouetteFogTexturePool.Clear(GL.DeleteTexture);

            // The textures hold copies; the replaced arrays were last read by the build that just
            // finished, and the next build starts only after this returns.
            silhouetteFogHalves.Return(previousShown);
            silhouetteFogHalves.Return(previousResidual);

            silhouetteFogLastPublishFrame = frameCounter;
            SilhouetteFogPublishes++;
            long mainBytes = (long)arrays.Width * arrays.Height * 8L;
            long residualBytes = residual != null
                ? (long)residual.Layer.Width * residual.Layer.Height * 8L
                : 0L;
            SilhouetteFogLastUploadBytes = (int)Math.Min(int.MaxValue, mainBytes + residualBytes);
            SilhouetteFogLastHadResidual = residual != null;
            long liveBytes = next.Bytes + nextResidual.Bytes + silhouetteFogTexturePool.SpareBytes;
            if (liveBytes > SilhouetteFogPeakTextureBytes) SilhouetteFogPeakTextureBytes = liveBytes;
            if (!nextReused || (residual != null && !residualReused))
            {
                capi.Logger.Debug(
                    "[Landscapes] seam-fog field published {0}x{1} (backing {2}x{3}, {4:0.0} KiB){5}; "
                    + "pool {6} alloc / {7} reuse, peak {8:0.0} MiB.",
                    arrays.Width, arrays.Height, next.CapWidth, next.CapHeight, mainBytes / 1024.0,
                    residual != null
                        ? $" + residual {residual.Layer.Width}x{residual.Layer.Height} (backing {nextResidual.CapWidth}x{nextResidual.CapHeight}, {residualBytes / 1024.0:0.0} KiB)"
                        : "",
                    SilhouetteFogTextureAllocations, SilhouetteFogTextureReuses,
                    SilhouetteFogPeakTextureBytes / (1024.0 * 1024.0));
            }
        }
        finally { swapPart.Leave(); }
    }

    long LiveSilhouetteFogTextureBytes()
    {
        long total = 0L;
        if (silhouetteFogFieldTexture != 0)
            total += (long)silhouetteFogFieldCapWidth * silhouetteFogFieldCapHeight * 8L;
        if (silhouetteFogResidualTexture != 0)
            total += (long)silhouetteFogResidualCapWidth * silhouetteFogResidualCapHeight * 8L;
        return total;
    }

    void RetireSilhouetteFogTexture(SilhouetteFogTextureSlot slot, bool allowPool)
    {
        if (!slot.IsValid) return;
        if (allowPool)
            silhouetteFogTexturePool.Return(
                slot, frameCounter, GL.DeleteTexture,
                SilhouetteFogTexturePool.SpareByteBudget(LiveSilhouetteFogTextureBytes()));
        else GL.DeleteTexture(slot.Handle);
    }

    void CancelSilhouetteFogBuild()
    {
        silhouetteFogBuildGate.Cancel();
        silhouetteFogPendingRequest = null;
        silhouetteFogBuildCancellation?.Cancel();
        silhouetteFogBuildCancellation?.Dispose();
        silhouetteFogBuildCancellation = null;
        // Worker outcomes never fault; a cancelled transform can finish harmlessly after teardown.
        silhouetteFogBuildTask = null;
    }

    internal void SetSilhouetteFogSettings(bool enabled,
        float strength, float seamStrength, float coverage, float spillBlocks, float heightBlocks,
        float floorDepthBlocks, float billowSizeBlocks, float driftSpeed, float layerDetail,
        float edgeSoftness, float stripHeightBlocks, float fadeSeconds)
    {
        bool geometryChanged = SilhouetteFogSpillBlocks != spillBlocks
            || enabled && !SilhouetteFogEnabled;
        // Turning off releases the field in the next prepared frame, on the render thread.
        SilhouetteFogEnabled = enabled;
        SilhouetteFogStrength = strength;
        SilhouetteFogSeamStrength = seamStrength;
        SilhouetteFogCoverage = coverage;
        SilhouetteFogSpillBlocks = spillBlocks;
        SilhouetteFogHeightBlocks = heightBlocks;
        SilhouetteFogFloorDepthBlocks = floorDepthBlocks;
        SilhouetteFogBillowSizeBlocks = billowSizeBlocks;
        SilhouetteFogDriftSpeed = driftSpeed;
        SilhouetteFogLayerDetail = layerDetail;
        SilhouetteFogEdgeSoftness = edgeSoftness;
        SilhouetteFogStripHeightBlocks = stripHeightBlocks;
        SilhouetteFogFadeSeconds = fadeSeconds;
        silhouetteFogGeometryDirty |= geometryChanged;
    }

    /// <summary>
    /// Fade durations since the residual's weights were taken. A zero fade time has dissolved
    /// everything at once.
    /// </summary>
    float SilhouetteFogResidualElapsed(long now)
    {
        if (silhouetteFogResidualTexture == 0) return float.PositiveInfinity;
        float fadeSeconds = SilhouetteFogFadeSeconds;
        if (!(fadeSeconds > 0f)) return float.PositiveInfinity;
        double seconds = (now - silhouetteFogResidualStarted) / (double)Stopwatch.Frequency;
        return (float)Math.Max(0.0, seconds / fadeSeconds);
    }

    /// <summary>
    /// Uploads main field, optional residual, and one-time 3D noise inside a single isolated GL
    /// error check and state + pixel-unpack guard. Any failure rolls back borrowed/created textures
    /// without touching the live displayed fog textures (Decision 48).
    /// </summary>
    void UploadSilhouetteFogBatch(
        LodSilhouetteFogFieldArrays arrays, LodSilhouetteFogResidual? residual, bool usePool,
        out SilhouetteFogTextureSlot next, out bool nextReused,
        out SilhouetteFogTextureSlot nextResidual, out bool residualReused,
        out int newNoise)
    {
        next = default;
        nextReused = false;
        nextResidual = default;
        residualReused = false;
        newNoise = 0;

        if (!LodGlErrorIsolation.TryEstablishBaseline(
                () => (int)GL.GetError(), out string advisory, out string baselineFailure))
            throw new InvalidOperationException(baselineFailure);
        if (advisory.Length > 0 && !silhouetteFogReportedPendingError)
        {
            silhouetteFogReportedPendingError = true;
            capi.Logger.Warning(
                "[Landscapes] {0} before seam-fog field upload; those errors came from an "
                + "earlier renderer.", advisory);
        }

        LodGlStateSnapshot state = LodGlStateGuard.Capture(
            silhouetteFogStateApi, LodGlStateMask.Texture2DUnit0);
        int prevUnpackBuffer = GL.GetInteger(GetPName.PixelUnpackBufferBinding);
        int prevUnpackRowLength = GL.GetInteger(GetPName.UnpackRowLength);
        int prevUnpackSkipPixels = GL.GetInteger(GetPName.UnpackSkipPixels);
        int prevUnpackSkipRows = GL.GetInteger(GetPName.UnpackSkipRows);
        int prevUnpackAlignment = GL.GetInteger(GetPName.UnpackAlignment);
        Exception? failure = null;
        try
        {
            if (prevUnpackBuffer != 0) GL.BindBuffer(BufferTarget.PixelUnpackBuffer, 0);
            if (prevUnpackRowLength != 0) GL.PixelStore(PixelStoreParameter.UnpackRowLength, 0);
            if (prevUnpackSkipPixels != 0) GL.PixelStore(PixelStoreParameter.UnpackSkipPixels, 0);
            if (prevUnpackSkipRows != 0) GL.PixelStore(PixelStoreParameter.UnpackSkipRows, 0);
            if (prevUnpackAlignment != 4) GL.PixelStore(PixelStoreParameter.UnpackAlignment, 4);

            GL.ActiveTexture(TextureUnit.Texture0);
            next = UploadSilhouetteFogTextureSlot(
                arrays.HalfTexels, arrays.Width, arrays.Height, usePool, out nextReused);
            if (residual != null)
                nextResidual = UploadSilhouetteFogTextureSlot(
                    residual.Layer.HalfTexels, residual.Layer.Width, residual.Layer.Height,
                    usePool, out residualReused);
            if (silhouetteFogNoiseTexture == 0)
                newNoise = UploadSilhouetteFogNoiseBody();

            ErrorCode uploadError = GL.GetError();
            if (uploadError != ErrorCode.NoError)
                throw new InvalidOperationException(
                    "seam-fog field upload raised OpenGL " + uploadError);
        }
        catch (Exception e)
        {
            failure = e;
        }
        finally
        {
            if (prevUnpackAlignment != 4) GL.PixelStore(PixelStoreParameter.UnpackAlignment, prevUnpackAlignment);
            if (prevUnpackSkipRows != 0) GL.PixelStore(PixelStoreParameter.UnpackSkipRows, prevUnpackSkipRows);
            if (prevUnpackSkipPixels != 0) GL.PixelStore(PixelStoreParameter.UnpackSkipPixels, prevUnpackSkipPixels);
            if (prevUnpackRowLength != 0) GL.PixelStore(PixelStoreParameter.UnpackRowLength, prevUnpackRowLength);
            if (prevUnpackBuffer != 0) GL.BindBuffer(BufferTarget.PixelUnpackBuffer, prevUnpackBuffer);
            if (!LodGlStateGuard.TryRestore(
                    silhouetteFogStateApi, state, out string restoreFailure))
                failure ??= new InvalidOperationException(
                    "state restore after seam-fog field upload failed: " + restoreFailure);
        }

        if (failure == null) return;
        RollbackSilhouetteFogTexture(next, nextReused);
        RollbackSilhouetteFogTexture(nextResidual, residualReused);
        if (newNoise != 0) GL.DeleteTexture(newNoise);
        throw failure;
    }

    void RollbackSilhouetteFogTexture(SilhouetteFogTextureSlot slot, bool reused)
    {
        if (!slot.IsValid) return;
        if (reused)
            silhouetteFogTexturePool.Return(
                slot, slot.RetiredFrame, GL.DeleteTexture,
                SilhouetteFogTexturePool.SpareByteBudget(LiveSilhouetteFogTextureBytes()));
        else GL.DeleteTexture(slot.Handle);
    }

    /// <summary>
    /// Uploads one half-float RGBA field or residual into either a reused bucketed spare texture
    /// (via TexSubImage2D) or a newly allocated texture. Caller holds unit 0, pixel-unpack state,
    /// and the batch GL.GetError() validation.
    /// </summary>
    SilhouetteFogTextureSlot UploadSilhouetteFogTextureSlot(
        ushort[] halfTexels, int width, int height, bool usePool, out bool reused)
    {
        if (usePool && silhouetteFogTexturePool.TryTakeMatching(
                width, height, frameCounter, out SilhouetteFogTextureSlot spare))
        {
            reused = true;
            SilhouetteFogTextureReuses++;
            GL.BindTexture(TextureTarget.Texture2D, spare.Handle);
            GL.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, width, height,
                PixelFormat.Rgba, PixelType.HalfFloat, halfTexels);
            return spare;
        }

        reused = false;
        int capW = usePool ? SilhouetteFogTexturePool.BucketEdge(width) : width;
        int capH = usePool ? SilhouetteFogTexturePool.BucketEdge(height) : height;
        int texture = GL.GenTexture();
        if (texture == 0)
            throw new InvalidOperationException("the seam-fog field texture was not created");
        try
        {
            GL.BindTexture(TextureTarget.Texture2D, texture);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter,
                (int)TextureMinFilter.Linear);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter,
                (int)TextureMagFilter.Linear);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS,
                (int)TextureWrapMode.ClampToEdge);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT,
                (int)TextureWrapMode.ClampToEdge);
            // Half float keeps even the maximum bounded field compact. The worker already
            // converted it, so the render thread moves half the bytes and the driver converts
            // nothing.
            if (capW == width && capH == height)
            {
                GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba16f,
                    capW, capH, 0, PixelFormat.Rgba, PixelType.HalfFloat, halfTexels);
            }
            else
            {
                GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba16f,
                    capW, capH, 0, PixelFormat.Rgba, PixelType.HalfFloat, IntPtr.Zero);
                GL.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0, width, height,
                    PixelFormat.Rgba, PixelType.HalfFloat, halfTexels);
            }
            SilhouetteFogTextureAllocations++;
            return new SilhouetteFogTextureSlot(texture, capW, capH);
        }
        catch
        {
            GL.DeleteTexture(texture);
            throw;
        }
    }

    /// <summary>
    /// The baked tiling noise as a mipmapped 3D texture. Uploaded once inside the first field
    /// upload batch (unit 0 active, pixel-unpack state clean, and batch GL.GetError() follows).
    /// </summary>
    static int UploadSilhouetteFogNoiseBody()
    {
        byte[] texels = LodSilhouetteFogNoise.Texels;
        int size = LodSilhouetteFogNoise.Size;
        int previous = GL.GetInteger(GetPName.TextureBinding3D);
        int texture = 0;
        try
        {
            texture = GL.GenTexture();
            if (texture == 0)
                throw new InvalidOperationException("the seam-fog noise texture was not created");
            GL.BindTexture(TextureTarget.Texture3D, texture);
            GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapS,
                (int)TextureWrapMode.Repeat);
            GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapT,
                (int)TextureWrapMode.Repeat);
            GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureWrapR,
                (int)TextureWrapMode.Repeat);
            GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMinFilter,
                (int)TextureMinFilter.LinearMipmapLinear);
            GL.TexParameter(TextureTarget.Texture3D, TextureParameterName.TextureMagFilter,
                (int)TextureMagFilter.Linear);
            GL.TexImage3D(TextureTarget.Texture3D, 0, PixelInternalFormat.Rgba8,
                size, size, size, 0, PixelFormat.Rgba, PixelType.UnsignedByte, texels);
            GL.GenerateMipmap(GenerateMipmapTarget.Texture3D);
            return texture;
        }
        catch
        {
            if (texture != 0) GL.DeleteTexture(texture);
            throw;
        }
        finally
        {
            GL.BindTexture(TextureTarget.Texture3D, previous);
        }
    }

    float SilhouetteFogHeightAtGrid(int gridX, int gridZ)
    {
        int cells = LodSilhouetteField.CoverageCellsPerEdge;
        int tileX = FloorDiv(gridX, cells);
        int tileZ = FloorDiv(gridZ, cells);
        int localX = gridX - tileX * cells;
        int localZ = gridZ - tileZ * cells;
        int xCandidates = localX == 0 ? 2 : 1;
        int zCandidates = localZ == 0 ? 2 : 1;
        int stride = cells + 1;
        for (int dz = 0; dz < zCandidates; dz++)
        {
            for (int dx = 0; dx < xCandidates; dx++)
            {
                int candidateX = tileX - dx;
                int candidateZ = tileZ - dz;
                if (!silhouetteMeshes.TryGetValue(
                        LodSilhouetteTile.KeyOf(candidateX, candidateZ), out SilhouetteGpuMesh? mesh))
                    continue;
                int x = gridX - candidateX * cells;
                int z = gridZ - candidateZ * cells;
                if ((uint)x > (uint)cells || (uint)z > (uint)cells) continue;
                return mesh.FogHeightGrid[z * stride + x];
            }
        }
        return capi.World.SeaLevel;
    }

    static int FloorDiv(int value, int divisor)
    {
        int quotient = value / divisor;
        int remainder = value % divisor;
        return remainder < 0 ? quotient - 1 : quotient;
    }

    /// <summary>
    /// Integrate the drift, never elapsed time multiplied by the live speed: multiplying moves the
    /// whole pattern by the elapsed time every time the dial changes, so the fog lurches while the
    /// slider is dragged and then sits still. Integrating makes the dial a rate.
    /// </summary>
    void AdvanceSilhouetteFogDrift(float deltaSeconds)
    {
        if (!float.IsFinite(deltaSeconds) || deltaSeconds <= 0f) return;
        float seconds = MathF.Min(deltaSeconds, SilhouetteFogMaxDriftStepSeconds)
            * Math.Clamp(SilhouetteFogDriftSpeed,
                LodSilhouetteFogVolume.MinDriftSpeed, LodSilhouetteFogVolume.MaxDriftSpeed);
        silhouetteFogDriftBlocks = (silhouetteFogDriftBlocks
            + seconds * SilhouetteFogDriftBlocksPerSecond) % SilhouetteFogDriftWrapBlocks;
        silhouetteFogFallBlocks = (silhouetteFogFallBlocks
            + seconds * SilhouetteFogFallBlocksPerSecond) % SilhouetteFogDriftWrapBlocks;
    }

    /// <summary>The fog pass, its main-thread time noted for `.dlfog stats`.</summary>
    void DrawSilhouetteFogVolumeTimed(float deltaSeconds)
    {
        long started = Stopwatch.GetTimestamp();
        DrawSilhouetteFogVolume(deltaSeconds);
        NoteSilhouetteFogDraw(Stopwatch.GetTimestamp() - started);
    }

    void DrawSilhouetteFogVolume(float deltaSeconds)
    {
        AdvanceSilhouetteFogDrift(deltaSeconds);
        // Farseer need not be on: without it the fog follows the cached terrain's own edge.
        if (silhouetteFogVolumeFailed
            || !SilhouetteFogEnabled || silhouetteFogFieldTexture == 0
            || silhouetteFogNoiseTexture == 0 || silhouetteFogBoundaryEdges == 0
            || silhouetteFogVolumeProg == null || silhouetteFogVolumeProg.LoadError
            || silhouetteFogUpsampleProg == null || silhouetteFogUpsampleProg.LoadError
            || silhouetteFogCompositeProg == null || silhouetteFogCompositeProg.LoadError
            || silhouetteFogMaskProg == null || silhouetteFogMaskProg.LoadError
            || SilhouetteFogStrength <= 0f && SilhouetteFogSeamStrength <= 0f) return;
        float loginFade = 1f;
        if (silhouetteFogLoginStarted != 0)
        {
            loginFade = LodSilhouetteFogVolume.LoginFade(
                (Stopwatch.GetTimestamp() - silhouetteFogLoginStarted) / (double)Stopwatch.Frequency);
            if (loginFade <= 0f) return;
            if (loginFade >= 1f) silhouetteFogLoginStarted = 0;
        }
        FrameBufferRef? primary = PrimaryFrameBuffer();
        if (primary == null) return;

        float[] projection = capi.Render.CurrentProjectionMatrix;
        float[] view = capi.Render.CameraMatrixOriginf;
        if (Mat4f.Invert(silhouetteFogInvProjection, projection) == null
            || Mat4f.Invert(silhouetteFogInvView, view) == null)
            return;
        if (silhouetteFogVao == 0) silhouetteFogVao = GL.GenVertexArray();

        float residualElapsed = SilhouetteFogResidualElapsed(Stopwatch.GetTimestamp());
        // Fully dissolved: retire it (recycling to pool when enabled), so the march stops looking for it.
        if (silhouetteFogResidualTexture != 0 && residualElapsed >= silhouetteFogResidualMaxWeight)
            DisposeSilhouetteFogResidual(allowPool: SilhouetteFogUseTexturePool);
        bool residualActive = silhouetteFogResidualTexture != 0;

        bool checkErrors = silhouetteFogErrorChecksLeft > 0;
        string advisory = "";
        if (checkErrors && !LodGlErrorIsolation.TryEstablishBaseline(
                () => (int)GL.GetError(), out advisory, out string baselineFailure))
        {
            StopSilhouetteFog(baselineFailure);
            return;
        }
        if (checkErrors && advisory.Length > 0 && !silhouetteFogReportedPendingError)
        {
            silhouetteFogReportedPendingError = true;
            capi.Logger.Warning(
                "[Landscapes] {0} before volumetric seam fog; those errors came from an "
                + "earlier renderer.", advisory);
        }

        LodGlStateSnapshot state = LodGlStateGuard.Capture(silhouetteFogStateApi,
            LodGlStateMask.Program | LodGlStateMask.Framebuffers
            | LodGlStateMask.Texture2DUnit0 | LodGlStateMask.VertexArray);
        int activeTexture = GL.GetInteger(GetPName.ActiveTexture);
        GL.ActiveTexture(TextureUnit.Texture1);
        int textureUnit1 = GL.GetInteger(GetPName.TextureBinding2D);
        GL.ActiveTexture(TextureUnit.Texture2);
        int textureUnit2 = GL.GetInteger(GetPName.TextureBinding3D);
        int textureUnit2Flat = GL.GetInteger(GetPName.TextureBinding2D);
        GL.ActiveTexture(TextureUnit.Texture3);
        int textureUnit3 = GL.GetInteger(GetPName.TextureBinding2D);
        // The upsample reads the tile mask on unit 4.
        GL.ActiveTexture(TextureUnit.Texture4);
        int textureUnit4 = GL.GetInteger(GetPName.TextureBinding2D);
        // The march's terrain shade reads units 5-7 (dev.100).
        GL.ActiveTexture(TextureUnit.Texture5);
        int textureUnit5 = GL.GetInteger(GetPName.TextureBinding2D);
        GL.ActiveTexture(TextureUnit.Texture6);
        int textureUnit6 = GL.GetInteger(GetPName.TextureBinding2D);
        GL.ActiveTexture(TextureUnit.Texture7);
        int textureUnit7 = GL.GetInteger(GetPName.TextureBinding2D);
        int textureUnit7Array = GL.GetInteger(GetPName.TextureBinding2DArray);
        GL.ActiveTexture((TextureUnit)activeTexture);
        IShaderProgram? incoming = ShaderProgramBase.CurrentShaderProgram;
        bool depthTest = GL.IsEnabled(EnableCap.DepthTest);
        bool depthWrite = GL.GetBoolean(GetPName.DepthWritemask);
        bool blend = GL.IsEnabled(EnableCap.Blend);
        bool cull = GL.IsEnabled(EnableCap.CullFace);
        bool scissor = GL.IsEnabled(EnableCap.ScissorTest);
        int blendSrcRgb = GL.GetInteger(GetPName.BlendSrcRgb);
        int blendDstRgb = GL.GetInteger(GetPName.BlendDstRgb);
        int blendSrcAlpha = GL.GetInteger(GetPName.BlendSrcAlpha);
        int blendDstAlpha = GL.GetInteger(GetPName.BlendDstAlpha);
        int blendEquationRgb = GL.GetInteger(GetPName.BlendEquationRgb);
        int blendEquationAlpha = GL.GetInteger(GetPName.BlendEquationAlpha);
        GL.GetInteger(GetPName.Viewport, silhouetteFogViewport);
        GL.GetBoolean(GetPName.ColorWritemask, silhouetteFogColorMask);
        Exception? failure = null;
        try
        {
            incoming?.Stop();
            // Neither target has a depth attachment. Sampling the engine's depth texture keeps
            // it read-only and avoids attaching live engine storage to a second framebuffer,
            // which raised InvalidOperation every frame in 0.4.103.
            GL.Disable(EnableCap.DepthTest);
            GL.DepthMask(false);
            GL.Disable(EnableCap.CullFace);
            GL.Disable(EnableCap.ScissorTest);
            GL.BindVertexArray(silhouetteFogVao);

            // Whether last frame's result can be remembered: decided first, because with nothing
            // to remember every block must march.
            Vec3d cam = capi.World.Player.Entity.CameraPos;
            EnsureSilhouetteFogHistory(primary.Width, primary.Height);
            bool remember = SilhouetteFogMemory && SilhouetteFogHistoryUsable(projection, cam);

            // Pass one marches at half resolution, a quarter of the rays, or half of those when
            // sparse. The targets are never cleared: the half that does not march keeps its rays.
            EnsureSilhouetteFogLowTarget(primary.Width, primary.Height);
            GL.ColorMask(true, true, true, true);
            GL.Disable(EnableCap.Blend);
            bool sparse = remember && SilhouetteFogSparse && !silhouetteFogLowRecreated
                && SilhouetteFogResolutionScale == 2;
            silhouetteFogLowRecreated = false;
            // Sparse, each checkerboard half marches every other frame and steps through the
            // four texels at half the pace, so each half still visits all four.
            int sampleCorner = SilhouetteFogMemory
                ? SilhouetteFogSampleCorners[(sparse ? silhouetteFogSampleTurn >> 1 : silhouetteFogSampleTurn) & 3]
                : -1;
            int marchParity = sparse ? silhouetteFogSampleTurn & 1 : -1;

            IShaderProgram p = silhouetteFogVolumeProg;
            p.Use();
            p.UniformMatrix("invProjection", silhouetteFogInvProjection);
            p.UniformMatrix("invView", silhouetteFogInvView);
            p.Uniform("cameraInField", new Vec3f(
                (float)(cam.X - silhouetteFogFieldOriginX), (float)cam.Y,
                (float)(cam.Z - silhouetteFogFieldOriginZ)));
            p.Uniform("fieldWorldOriginX", (float)silhouetteFogFieldOriginX);
            p.Uniform("fieldWorldOriginZ", (float)silhouetteFogFieldOriginZ);
            p.Uniform("fieldWidth", (float)silhouetteFogFieldWidth);
            p.Uniform("fieldHeight", (float)silhouetteFogFieldHeight);
            p.Uniform("fieldTextureSize",
                (float)Math.Max(silhouetteFogFieldCapWidth, silhouetteFogFieldWidth),
                (float)Math.Max(silhouetteFogFieldCapHeight, silhouetteFogFieldHeight));
            p.Uniform("residualTextureSize",
                residualActive
                    ? (float)Math.Max(silhouetteFogResidualCapWidth, silhouetteFogFieldWidth)
                    : (float)Math.Max(silhouetteFogFieldCapWidth, silhouetteFogFieldWidth),
                residualActive
                    ? (float)Math.Max(silhouetteFogResidualCapHeight, silhouetteFogFieldHeight)
                    : (float)Math.Max(silhouetteFogFieldCapHeight, silhouetteFogFieldHeight));
            p.Uniform("fieldTexelBlocks", silhouetteFogFieldTexelBlocks);
            p.Uniform("fogResolutionScale", SilhouetteFogResolutionScale);
            p.Uniform("fogSampleCorner", sampleCorner);
            float reach = MathF.Max(1f, silhouetteFogReachBlocks);
            float globeEffect = silhouetteFogGlobe ? SilhouetteGlobeEffect : 0f;
            p.Uniform("farViewDistance", reach);
            p.Uniform("globeStart", EffectiveFarDistance);
            p.Uniform("globeEffect", globeEffect);
            float globeDrop = MathF.Max(0f, globeEffect) * reach;
            float globeRise = MathF.Max(0f, -globeEffect) * reach;
            float minGround = silhouetteFogMinGroundY, maxGround = silhouetteFogMaxGroundY;
            if (residualActive)
            {
                minGround = MathF.Min(minGround, silhouetteFogResidualLayer!.MinGroundY);
                maxGround = MathF.Max(maxGround, silhouetteFogResidualLayer.MaxGroundY);
            }
            // The strip may rest up to its anchor reach off the sampled ground.
            float anchor = LodSilhouetteFogVolume.StripAnchorReachBlocks;
            float fieldMinY = minGround - SilhouetteFogFloorDepthBlocks - anchor - globeDrop - 4f;
            // The curtain reaches down to the wall's foot and fades out a little below it.
            if (silhouetteFogCurtain)
                fieldMinY = MathF.Min(fieldMinY, TerrainFogWallFootY
                    - LodSilhouetteFogVolume.CurtainBottomFadeBlocks - 4f);
            p.Uniform("fieldMinY", fieldMinY);
            // The tallest bank top is 1.3 heights and its ceiling ends at 1.15 of that; the
            // strip's highest top is 1.44 of its depth and its profile ends at 1.35 of that.
            p.Uniform("fieldMaxY", maxGround + MathF.Max(SilhouetteFogHeightBlocks * 1.5f,
                anchor + SilhouetteFogStripHeightBlocks * 1.95f) + globeRise + 4f);
            // One marched pixel's width in blocks per block of distance, from the vertical
            // field of view and the half-resolution target's height.
            float focal = MathF.Abs(projection[5]);
            p.Uniform("fogPixelScale",
                focal > 1e-6f ? 2f / (focal * Math.Max(1, silhouetteFogLowHeight)) : 0.001f);
            p.Uniform("rgbaFogIn", LodSteadyFogColour.Blend(capi.Ambient.Base,
                capi.Ambient.CurrentModifiers, LodSteadyFogColour.LocalShare, silhouetteFogColour));
            p.Uniform("sunPosition", capi.World.Calendar.SunPositionNormalized);
            p.Uniform("sunColor", capi.World.Calendar.SunColor);
            p.Uniform("dayLight", Math.Max(0, capi.World.Calendar.DayLightStrength));
            p.Uniform("fogCoreBlocks", silhouetteFogCoreBlocks);
            p.Uniform("fogStripHalfBlocks", SilhouetteFogStripHalfBlocks);
            p.Uniform("fogStripHeightBlocks", SilhouetteFogStripHeightBlocks);
            p.Uniform("fogResidualActive", residualActive ? 1 : 0);
            p.Uniform("fogResidualElapsed", residualActive ? residualElapsed : 0f);
            p.Uniform("fogStrength", SilhouetteFogStrength * loginFade);
            p.Uniform("fogSeamStrength", SilhouetteFogSeamStrength * loginFade);
            p.Uniform("fogCoverage", SilhouetteFogCoverage);
            p.Uniform("fogSpillBlocks", SilhouetteFogSpillBlocks);
            p.Uniform("fogHeightBlocks", SilhouetteFogHeightBlocks);
            p.Uniform("fogFloorDepthBlocks", SilhouetteFogFloorDepthBlocks);
            p.Uniform("fogBillowSizeBlocks", SilhouetteFogBillowSizeBlocks);
            p.Uniform("fogEdgeSoftness", SilhouetteFogEdgeSoftness);
            p.Uniform("fogLayerDetail", SilhouetteFogLayerDetail);
            p.Uniform("fogDriftBlocks", silhouetteFogDriftBlocks);
            p.Uniform("fogCurtainActive", silhouetteFogCurtain ? 1 : 0);
            p.Uniform("fogCurtainFloorY", TerrainFogWallFootY);
            p.Uniform("fogFallBlocks", silhouetteFogFallBlocks);
            p.BindTexture2D("sceneDepth", primary.DepthTextureId, 0);
            p.BindTexture2D("fogField", silhouetteFogFieldTexture, 1);
            // Always bound, so the sampler is valid; read only while active.
            p.BindTexture2D("fogResidual",
                residualActive ? silhouetteFogResidualTexture : silhouetteFogFieldTexture, 3);
            // dev.99: cloud between the camera and the fog hides it (owner, from above the clouds).
            // Unit 4 is kept and given back with the others below.
            bool fogClouds = CloudMapThisFrame(cam, out VintageHorizons.Render.FarCloudShadows.Frame fogCloudFrame);
            p.Uniform("cloudHides", fogClouds ? 1 : 0);
            if (fogClouds)
            {
                p.Uniform("cloudOrigin", cloudMapOrigin);
                p.Uniform("cloudTileBlocks", fogCloudFrame.TileSize);
                p.Uniform("cloudLevel", fogCloudFrame.CloudLevel);
                p.BindTexture2D("cloudMap", fogCloudFrame.TextureId, 4);
            }
            ApplyFogTerrainShade(p, cam);
            // The engine's uniform collector has no sampler3D, so this unit is bound directly.
            if (silhouetteFogNoiseProgram != p.ProgramId)
            {
                silhouetteFogNoiseLocation = GL.GetUniformLocation(p.ProgramId, "fogNoise");
                silhouetteFogNoiseProgram = p.ProgramId;
            }
            if (silhouetteFogNoiseLocation < 0)
                throw new InvalidOperationException("the seam-fog shader has no fogNoise sampler");
            GL.ActiveTexture(TextureUnit.Texture2);
            GL.BindTexture(TextureTarget.Texture3D, silhouetteFogNoiseTexture);
            GL.Uniform1(silhouetteFogNoiseLocation, 2);
            GL.ActiveTexture(TextureUnit.Texture0);
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, silhouetteFogLowFramebuffer);
            GL.Viewport(0, 0, silhouetteFogLowWidth, silhouetteFogLowHeight);
            p.Uniform("fogMarchParity", marchParity);
            p.Uniform("fogStepLimit", Math.Clamp(SilhouetteFogStepLimit, 1, SilhouetteFogMaxSteps));
            p.Uniform("fogLowWidth", silhouetteFogLowWidth);
            p.Uniform("fogLowHeight", silhouetteFogLowHeight);
            // Sparse: one square per marching tile, the same number in every row (the vertex
            // shader collapses a row's missing last one); otherwise one full-screen triangle.
            int marchVertices = 3;
            if (marchParity >= 0)
            {
                int tilesX = (silhouetteFogLowWidth + SilhouetteFogSparseTileBlocks - 1) / SilhouetteFogSparseTileBlocks;
                int tilesY = (silhouetteFogLowHeight + SilhouetteFogSparseTileBlocks - 1) / SilhouetteFogSparseTileBlocks;
                marchVertices = 6 * tilesY * ((tilesX + 1) / 2);
            }
            // `.dlfog probe march`: one pixel, so the capture shows what the march costs that
            // does not depend on its rays.
            bool probeMarch = SilhouetteFogProbe == SilhouetteFogProbeMode.March;
            bool marchScissorWasOn = probeMarch && GL.IsEnabled(EnableCap.ScissorTest);
            if (probeMarch)
            {
                GL.Enable(EnableCap.ScissorTest);
                GL.Scissor(0, 0, 1, 1);
            }
            LodHitchMarks.Scope fogPart = SilhouetteFogCapturePart("vh:fog march");
            try { GL.DrawArrays(PrimitiveType.Triangles, 0, marchVertices); }
            finally
            {
                fogPart.Leave();
                if (probeMarch && !marchScissorWasOn) GL.Disable(EnableCap.ScissorTest);
            }
            p.Stop();

            // Which tiles any fog can reach, so the upsample can pass over the rest.
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, silhouetteFogMaskFramebuffer);
            GL.Viewport(0, 0, silhouetteFogMaskWidth, silhouetteFogMaskHeight);
            p = silhouetteFogMaskProg!;
            p.Use();
            p.Uniform("fogMaskTileBlocks", SilhouetteFogMaskTileBlocks);
            p.BindTexture2D("fogLow", silhouetteFogLowFog, 1);
            GL.ActiveTexture(TextureUnit.Texture0);
            fogPart = SilhouetteFogCapturePart("vh:fog mask");
            try { GL.DrawArrays(PrimitiveType.Triangles, 0, 3); }
            finally { fogPart.Leave(); }
            p.Stop();

            // Pass two rebuilds full resolution, depth-aware so fog does not spread across a
            // near object's edge, and blends it with the memory of the last frame. It writes
            // the fog's own result texture, which the next frame remembers.
            if (remember)
                Mat4f.Multiply(silhouetteFogPrevViewProjection, silhouetteFogPrevProjection,
                    silhouetteFogPrevView);
            silhouetteFogCameraDelta.X = (float)(cam.X - silhouetteFogPrevCamX);
            silhouetteFogCameraDelta.Y = (float)(cam.Y - silhouetteFogPrevCamY);
            silhouetteFogCameraDelta.Z = (float)(cam.Z - silhouetteFogPrevCamZ);
            int previousHistory = silhouetteFogHistoryCurrent;
            int nextHistory = previousHistory ^ 1;
            GL.BindFramebuffer(FramebufferTarget.Framebuffer,
                silhouetteFogHistoryFramebuffer[nextHistory]);
            GL.Viewport(0, 0, primary.Width, primary.Height);
            GL.ColorMask(true, true, true, true);
            GL.Disable(EnableCap.Blend);
            // Cleared to no fog, so the upsample writes only where there is fog to show: a clear
            // costs next to nothing, a full-screen pass of zeros did not (0.5.3-dev.76). This
            // clear leaves the game's clear colour alone.
            GL.ClearBuffer(ClearBuffer.Color, 0, SilhouetteFogNoFog);
            p = silhouetteFogUpsampleProg;
            p.Use();
            p.UniformMatrix("invProjection", silhouetteFogInvProjection);
            p.UniformMatrix("invView", silhouetteFogInvView);
            p.UniformMatrix("prevViewProjection", silhouetteFogPrevViewProjection);
            p.Uniform("cameraDelta", silhouetteFogCameraDelta);
            p.Uniform("fogResolutionScale", SilhouetteFogResolutionScale);
            p.Uniform("fogSampleCorner", sampleCorner);
            p.Uniform("fogHistoryValid", remember ? 1 : 0);
            p.Uniform("fogMemoryExact", SilhouetteFogMemoryExact);
            p.Uniform("fogMemoryFilled", SilhouetteFogMemoryFilled);
            p.Uniform("fogMemoryFastPixels", SilhouetteFogMemoryFastPixels);
            p.Uniform("fogMaskTileBlocks", SilhouetteFogMaskTileBlocks);
            p.Uniform("fogMarchParity", marchParity);
            p.Uniform("fogResolveProbe", SilhouetteFogProbe == SilhouetteFogProbeMode.Empty ? 1 : 0);
            p.Uniform("fogFullWidth", primary.Width);
            p.Uniform("fogFullHeight", primary.Height);
            p.BindTexture2D("sceneDepth", primary.DepthTextureId, 0);
            p.BindTexture2D("fogLow", silhouetteFogLowFog, 1);
            p.BindTexture2D("fogLowDistance", silhouetteFogLowDistance, 2);
            p.BindTexture2D("fogHistory", silhouetteFogHistoryTexture[previousHistory], 3);
            p.BindTexture2D("fogTileMask", silhouetteFogMaskTexture, 4);
            GL.ActiveTexture(TextureUnit.Texture0);
            // `.dlfog probe tiny`: one pixel, so the capture shows what drawing the pass costs.
            bool probeTiny = SilhouetteFogProbe == SilhouetteFogProbeMode.Tiny;
            bool scissorWasOn = probeTiny && GL.IsEnabled(EnableCap.ScissorTest);
            if (probeTiny)
            {
                GL.Enable(EnableCap.ScissorTest);
                GL.Scissor(0, 0, 1, 1);
            }
            // One square per tile of the mask; the vertex shader collapses those with no fog, so
            // no pixel of them is started (0.5.3-dev.78).
            int resolveVertices = 6 * silhouetteFogMaskWidth * silhouetteFogMaskHeight;
            fogPart = SilhouetteFogCapturePart("vh:fog resolve");
            try { GL.DrawArrays(PrimitiveType.Triangles, 0, resolveVertices); }
            finally
            {
                fogPart.Leave();
                if (probeTiny && !scissorWasOn) GL.Disable(EnableCap.ScissorTest);
            }
            p.Stop();

            // Pass three lays the result over the primary colour.
            AttachSilhouetteFogFramebuffer(primary);
            GL.Viewport(0, 0, primary.Width, primary.Height);
            // Primary alpha is owned by the later OIT/water composition. Fog changes RGB only.
            GL.ColorMask(true, true, true, false);
            // This framebuffer has only ColorAttachment0. The engine blend helper also
            // configures the SSAO attachments when SSAO is enabled, which is invalid here.
            GL.Enable(EnableCap.Blend);
            GL.BlendEquationSeparate(BlendEquationMode.FuncAdd, BlendEquationMode.FuncAdd);
            // The fog arrives premultiplied.
            GL.BlendFuncSeparate(
                BlendingFactorSrc.One,
                BlendingFactorDest.OneMinusSrcAlpha,
                BlendingFactorSrc.One,
                BlendingFactorDest.OneMinusSrcAlpha);
            p = silhouetteFogCompositeProg;
            p.Use();
            p.BindTexture2D("fogResolved", silhouetteFogHistoryTexture[nextHistory], 1);
            GL.ActiveTexture(TextureUnit.Texture0);
            fogPart = SilhouetteFogCapturePart("vh:fog composite");
            try { GL.DrawArrays(PrimitiveType.Triangles, 0, 3); }
            finally { fogPart.Leave(); }
            p.Stop();

            // What the next frame remembers, and from where it was seen.
            silhouetteFogHistoryCurrent = nextHistory;
            silhouetteFogHistoryValid = SilhouetteFogMemory;
            silhouetteFogHistoryFrame = frameCounter;
            Array.Copy(view, silhouetteFogPrevView, 16);
            Array.Copy(projection, silhouetteFogPrevProjection, 16);
            silhouetteFogPrevCamX = cam.X;
            silhouetteFogPrevCamY = cam.Y;
            silhouetteFogPrevCamZ = cam.Z;
            // Eight frames: sparse, two halves times four texels.
            silhouetteFogSampleTurn = (silhouetteFogSampleTurn + 1) & 7;
        }
        catch (Exception e)
        {
            failure = e;
        }
        finally
        {
            if (ShaderProgramBase.CurrentShaderProgram == silhouetteFogVolumeProg)
                silhouetteFogVolumeProg.Stop();
            if (ShaderProgramBase.CurrentShaderProgram == silhouetteFogUpsampleProg)
                silhouetteFogUpsampleProg!.Stop();
            if (ShaderProgramBase.CurrentShaderProgram == silhouetteFogCompositeProg)
                silhouetteFogCompositeProg!.Stop();
            if (ShaderProgramBase.CurrentShaderProgram == silhouetteFogMaskProg)
                silhouetteFogMaskProg!.Stop();
            GL.BlendEquationSeparate(
                (BlendEquationMode)blendEquationRgb, (BlendEquationMode)blendEquationAlpha);
            GL.BlendFuncSeparate(
                (BlendingFactorSrc)blendSrcRgb, (BlendingFactorDest)blendDstRgb,
                (BlendingFactorSrc)blendSrcAlpha, (BlendingFactorDest)blendDstAlpha);
            if (blend) GL.Enable(EnableCap.Blend); else GL.Disable(EnableCap.Blend);
            if (depthTest) GL.Enable(EnableCap.DepthTest); else GL.Disable(EnableCap.DepthTest);
            GL.DepthMask(depthWrite);
            if (cull) GL.Enable(EnableCap.CullFace); else GL.Disable(EnableCap.CullFace);
            if (scissor) GL.Enable(EnableCap.ScissorTest); else GL.Disable(EnableCap.ScissorTest);
            GL.Viewport(silhouetteFogViewport[0], silhouetteFogViewport[1],
                silhouetteFogViewport[2], silhouetteFogViewport[3]);
            GL.ColorMask(silhouetteFogColorMask[0], silhouetteFogColorMask[1],
                silhouetteFogColorMask[2], silhouetteFogColorMask[3]);
            GL.ActiveTexture(TextureUnit.Texture1);
            GL.BindTexture(TextureTarget.Texture2D, textureUnit1);
            GL.ActiveTexture(TextureUnit.Texture2);
            GL.BindTexture(TextureTarget.Texture3D, textureUnit2);
            GL.BindTexture(TextureTarget.Texture2D, textureUnit2Flat);
            GL.ActiveTexture(TextureUnit.Texture3);
            GL.BindTexture(TextureTarget.Texture2D, textureUnit3);
            GL.ActiveTexture(TextureUnit.Texture4);
            GL.BindTexture(TextureTarget.Texture2D, textureUnit4);
            GL.ActiveTexture(TextureUnit.Texture5);
            GL.BindTexture(TextureTarget.Texture2D, textureUnit5);
            GL.ActiveTexture(TextureUnit.Texture6);
            GL.BindTexture(TextureTarget.Texture2D, textureUnit6);
            GL.ActiveTexture(TextureUnit.Texture7);
            GL.BindTexture(TextureTarget.Texture2D, textureUnit7);
            GL.BindTexture(TextureTarget.Texture2DArray, textureUnit7Array);
            GL.ActiveTexture((TextureUnit)state.ActiveTexture);
            if (!LodGlStateGuard.TryRestore(silhouetteFogStateApi, state, out string restoreFailure))
                failure ??= new InvalidOperationException(
                    "state restore after volumetric seam fog failed: " + restoreFailure);
            if (incoming != null && ShaderProgramBase.CurrentShaderProgram != incoming)
            {
                incoming.Use();
                if (ReferenceEquals(incoming, prog)) RebindOwnSamplers(prog!);
            }
        }

        if (checkErrors)
        {
            silhouetteFogErrorChecksLeft--;
            ErrorCode error = GL.GetError();
            if (error != ErrorCode.NoError)
                failure ??= new InvalidOperationException(
                    "volumetric seam fog raised OpenGL " + error);
        }

        if (failure == null) return;
        StopSilhouetteFog(failure.Message);
    }

    /// <summary>
    /// A fog failure is a session failure, never a plausible no-fog fallback (settled decision
    /// 48). With Farseer on it takes Farseer with it, as before; without it, only the fog goes.
    /// </summary>
    void StopSilhouetteFog(string reason)
    {
        silhouetteFogVolumeFailed = true;
        LodSilhouetteClient? silhouettes = Silhouettes;
        bool farseer = silhouettes is { Enabled: true };
        capi.Logger.Error(farseer
            ? "[Landscapes] volumetric Farseer seam fog stopped; Farseer is off for this "
                + "session instead of corrupting later render stages: {0}"
            : "[Landscapes] volumetric seam fog stopped; it is off for this session instead of "
                + "corrupting later render stages: {0}", reason);
        silhouettes?.SetEnabled(false);
        ReleaseSilhouetteMeshes();
    }

    /// <summary>
    /// Render thread, inside the draw's state guard. Makes the march's target and the tile mask,
    /// again when the screen size or the march resolution changes. Binds nothing the caller relies
    /// on: each pass binds its own target.
    /// </summary>
    void EnsureSilhouetteFogLowTarget(int fullWidth, int fullHeight)
    {
        int scale = SilhouetteFogResolutionScale;
        int width = Math.Max(1, (fullWidth + scale - 1) / scale);
        int height = Math.Max(1, (fullHeight + scale - 1) / scale);
        if (silhouetteFogLowFog != 0 && width == silhouetteFogLowWidth
            && height == silhouetteFogLowHeight) return;

        DisposeSilhouetteFogLowTextures();
        int maskWidth = (width + SilhouetteFogMaskTileBlocks - 1) / SilhouetteFogMaskTileBlocks;
        int maskHeight = (height + SilhouetteFogMaskTileBlocks - 1) / SilhouetteFogMaskTileBlocks;
        GL.ActiveTexture(TextureUnit.Texture0);
        silhouetteFogLowFog = LowTexture(PixelInternalFormat.Rgba16f, PixelFormat.Rgba, width, height);
        // The ray's length, and which texel of its block it was.
        silhouetteFogLowDistance = LowTexture(PixelInternalFormat.Rg32f, PixelFormat.Rg, width, height);
        if (silhouetteFogLowFramebuffer == 0) silhouetteFogLowFramebuffer = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, silhouetteFogLowFramebuffer);
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, silhouetteFogLowFog, 0);
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment1,
            TextureTarget.Texture2D, silhouetteFogLowDistance, 0);
        GL.DrawBuffers(2, new[] { DrawBuffersEnum.ColorAttachment0, DrawBuffersEnum.ColorAttachment1 });
        FramebufferErrorCode status = GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        if (status != FramebufferErrorCode.FramebufferComplete)
            throw new InvalidOperationException("half-resolution seam fog target incomplete: " + status);

        silhouetteFogMaskTexture = LowTexture(PixelInternalFormat.R8, PixelFormat.Red, maskWidth, maskHeight);
        if (silhouetteFogMaskFramebuffer == 0) silhouetteFogMaskFramebuffer = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, silhouetteFogMaskFramebuffer);
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer, FramebufferAttachment.ColorAttachment0,
            TextureTarget.Texture2D, silhouetteFogMaskTexture, 0);
        GL.DrawBuffer(DrawBufferMode.ColorAttachment0);
        GL.ReadBuffer(ReadBufferMode.ColorAttachment0);
        FramebufferErrorCode maskStatus = GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        if (maskStatus != FramebufferErrorCode.FramebufferComplete)
            throw new InvalidOperationException("seam fog tile mask target incomplete: " + maskStatus);

        silhouetteFogLowWidth = width;
        silhouetteFogLowHeight = height;
        silhouetteFogMaskWidth = maskWidth;
        silhouetteFogMaskHeight = maskHeight;
        silhouetteFogLowRecreated = true;

        static int LowTexture(PixelInternalFormat internalFormat, PixelFormat format, int w, int h)
        {
            int texture = GL.GenTexture();
            if (texture == 0)
                throw new InvalidOperationException("a half-resolution seam fog texture was not created");
            GL.BindTexture(TextureTarget.Texture2D, texture);
            // Read with texelFetch only: nearest, and no mipmaps to leave the texture incomplete.
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter,
                (int)TextureMinFilter.Nearest);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter,
                (int)TextureMagFilter.Nearest);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS,
                (int)TextureWrapMode.ClampToEdge);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT,
                (int)TextureWrapMode.ClampToEdge);
            GL.TexImage2D(TextureTarget.Texture2D, 0, internalFormat, w, h, 0, format,
                PixelType.Float, IntPtr.Zero);
            return texture;
        }
    }

    /// <summary>
    /// One of the fog's three passes, timed on its own by `.dlframe` (0.5.3-dev.74), so a
    /// capture says which of them the fog's time goes to.
    /// </summary>
    static LodHitchMarks.Scope SilhouetteFogCapturePart(string part) =>
        LodFrameCapture.IsRecording ? LodHitchMarks.EnterPart("vh:fog between passes", part) : default;

    /// <summary>
    /// Render thread, inside the draw's state guard. The two full-resolution result textures
    /// the fog's memory takes in turn, recreated when the screen size changes; new ones hold
    /// nothing worth remembering.
    /// </summary>
    void EnsureSilhouetteFogHistory(int width, int height)
    {
        if (silhouetteFogHistoryTexture[0] != 0 && width == silhouetteFogHistoryWidth
            && height == silhouetteFogHistoryHeight) return;

        DisposeSilhouetteFogHistory();
        GL.ActiveTexture(TextureUnit.Texture0);
        for (int i = 0; i < 2; i++)
        {
            int texture = GL.GenTexture();
            if (texture == 0)
                throw new InvalidOperationException("a seam fog memory texture was not created");
            silhouetteFogHistoryTexture[i] = texture;
            GL.BindTexture(TextureTarget.Texture2D, texture);
            // Linear, so the memory can be read between texels where the view has moved.
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter,
                (int)TextureMinFilter.Linear);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter,
                (int)TextureMagFilter.Linear);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapS,
                (int)TextureWrapMode.ClampToEdge);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureWrapT,
                (int)TextureWrapMode.ClampToEdge);
            GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba16f, width, height,
                0, PixelFormat.Rgba, PixelType.Float, IntPtr.Zero);

            int framebuffer = GL.GenFramebuffer();
            silhouetteFogHistoryFramebuffer[i] = framebuffer;
            GL.BindFramebuffer(FramebufferTarget.Framebuffer, framebuffer);
            GL.FramebufferTexture2D(FramebufferTarget.Framebuffer,
                FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, texture, 0);
            GL.DrawBuffer(DrawBufferMode.ColorAttachment0);
            GL.ReadBuffer(ReadBufferMode.ColorAttachment0);
            FramebufferErrorCode status = GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
            if (status != FramebufferErrorCode.FramebufferComplete)
                throw new InvalidOperationException("seam fog memory target incomplete: " + status);
        }
        silhouetteFogHistoryWidth = width;
        silhouetteFogHistoryHeight = height;
        silhouetteFogHistoryCurrent = 0;
        silhouetteFogHistoryValid = false;
    }

    /// <summary>
    /// Whether last frame's result may be remembered: there was one, drawn a frame or two ago,
    /// through the same lens, from about the same place.
    /// </summary>
    bool SilhouetteFogHistoryUsable(float[] projection, Vec3d cam)
    {
        if (!silhouetteFogHistoryValid) return false;
        if (frameCounter - silhouetteFogHistoryFrame > 2) return false;
        if (Math.Abs(projection[0] - silhouetteFogPrevProjection[0]) > 1e-4f * Math.Abs(projection[0])
            || Math.Abs(projection[5] - silhouetteFogPrevProjection[5]) > 1e-4f * Math.Abs(projection[5]))
            return false;
        double dx = cam.X - silhouetteFogPrevCamX;
        double dy = cam.Y - silhouetteFogPrevCamY;
        double dz = cam.Z - silhouetteFogPrevCamZ;
        return dx * dx + dy * dy + dz * dz <= TaaMaxCameraStep * TaaMaxCameraStep;
    }

    void DisposeSilhouetteFogHistory()
    {
        for (int i = 0; i < 2; i++)
        {
            if (silhouetteFogHistoryTexture[i] != 0) GL.DeleteTexture(silhouetteFogHistoryTexture[i]);
            if (silhouetteFogHistoryFramebuffer[i] != 0)
                GL.DeleteFramebuffer(silhouetteFogHistoryFramebuffer[i]);
            silhouetteFogHistoryTexture[i] = 0;
            silhouetteFogHistoryFramebuffer[i] = 0;
        }
        silhouetteFogHistoryWidth = 0;
        silhouetteFogHistoryHeight = 0;
        silhouetteFogHistoryValid = false;
    }

    void DisposeSilhouetteFogLowTextures()
    {
        if (silhouetteFogLowFog != 0) GL.DeleteTexture(silhouetteFogLowFog);
        if (silhouetteFogLowDistance != 0) GL.DeleteTexture(silhouetteFogLowDistance);
        silhouetteFogLowFog = 0;
        silhouetteFogLowDistance = 0;
        if (silhouetteFogMaskTexture != 0) GL.DeleteTexture(silhouetteFogMaskTexture);
        silhouetteFogMaskTexture = 0;
        silhouetteFogLowWidth = 0;
        silhouetteFogLowHeight = 0;
        silhouetteFogMaskWidth = 0;
        silhouetteFogMaskHeight = 0;
    }

    void AttachSilhouetteFogFramebuffer(FrameBufferRef primary)
    {
        if (silhouetteFogFramebuffer == 0) silhouetteFogFramebuffer = GL.GenFramebuffer();
        GL.BindFramebuffer(FramebufferTarget.Framebuffer, silhouetteFogFramebuffer);
        int color = primary.ColorTextureIds[0];
        // Reattach every frame. The engine can delete and recreate a target with the same name;
        // an old FBO attachment does not follow a recycled integer name to the new texture.
        GL.FramebufferTexture2D(FramebufferTarget.Framebuffer,
            FramebufferAttachment.ColorAttachment0, TextureTarget.Texture2D, color, 0);
        if (silhouetteFogAttachedColor == color) return;
        GL.DrawBuffer(DrawBufferMode.ColorAttachment0);
        GL.ReadBuffer(ReadBufferMode.ColorAttachment0);
        FramebufferErrorCode status = GL.CheckFramebufferStatus(FramebufferTarget.Framebuffer);
        if (status != FramebufferErrorCode.FramebufferComplete)
            throw new InvalidOperationException("volumetric seam fog framebuffer incomplete: " + status);
        silhouetteFogAttachedColor = color;
    }

    void DisposeSilhouetteFogField()
    {
        if (silhouetteFogFieldTexture != 0) GL.DeleteTexture(silhouetteFogFieldTexture);
        silhouetteFogFieldTexture = 0;
        silhouetteFogFieldCapWidth = 0;
        silhouetteFogFieldCapHeight = 0;
        silhouetteFogBoundaryEdges = 0;
        silhouetteFogShownLayer = null;
        DisposeSilhouetteFogResidual(allowPool: false);
        silhouetteFogTexturePool.Clear(GL.DeleteTexture);
    }

    void DisposeSilhouetteFogResidual(bool allowPool = false)
    {
        var slot = new SilhouetteFogTextureSlot(
            silhouetteFogResidualTexture, silhouetteFogResidualCapWidth, silhouetteFogResidualCapHeight);
        silhouetteFogResidualTexture = 0;
        silhouetteFogResidualCapWidth = 0;
        silhouetteFogResidualCapHeight = 0;
        silhouetteFogResidualLayer = null;
        silhouetteFogResidualMaxWeight = 0f;
        RetireSilhouetteFogTexture(slot, allowPool);
    }

    void ClearSilhouetteFogField()
    {
        CancelSilhouetteFogBuild();
        DisposeSilhouetteFogField();
        // No fog, no retained storage: the switch off removes the memory too.
        silhouetteFogHalves.Clear();
        Volatile.Write(ref silhouetteFogScratch, new LodSilhouetteFogVolume.Scratch());
    }

    void ReleaseSilhouetteFogVolume()
    {
        try
        {
            ClearSilhouetteFogField();
            if (silhouetteFogVao != 0) GL.DeleteVertexArray(silhouetteFogVao);
            if (silhouetteFogFramebuffer != 0) GL.DeleteFramebuffer(silhouetteFogFramebuffer);
            if (silhouetteFogNoiseTexture != 0) GL.DeleteTexture(silhouetteFogNoiseTexture);
            DisposeSilhouetteFogLowTextures();
            if (silhouetteFogLowFramebuffer != 0) GL.DeleteFramebuffer(silhouetteFogLowFramebuffer);
            if (silhouetteFogMaskFramebuffer != 0) GL.DeleteFramebuffer(silhouetteFogMaskFramebuffer);
            DisposeSilhouetteFogHistory();
        }
        catch
        {
            // Teardown must continue over objects the driver already released.
        }
        Array.Clear(silhouetteFogHistoryTexture);
        Array.Clear(silhouetteFogHistoryFramebuffer);
        silhouetteFogHistoryValid = false;
        silhouetteFogLowFramebuffer = 0;
        silhouetteFogLowFog = 0;
        silhouetteFogLowDistance = 0;
        silhouetteFogMaskFramebuffer = 0;
        silhouetteFogMaskTexture = 0;
        silhouetteFogVao = 0;
        silhouetteFogFramebuffer = 0;
        silhouetteFogAttachedColor = 0;
        silhouetteFogNoiseTexture = 0;
        silhouetteFogNoiseProgram = 0;
        silhouetteFogNoiseLocation = -1;
        silhouetteFogFieldCapWidth = 0;
        silhouetteFogFieldCapHeight = 0;
        silhouetteFogResidualTexture = 0;
        silhouetteFogResidualCapWidth = 0;
        silhouetteFogResidualCapHeight = 0;
        silhouetteFogResidualLayer = null;
        silhouetteFogShownLayer = null;
        silhouetteFogPendingRequest = null;
        silhouetteFogLastPublishFrame = -1;
    }
}
