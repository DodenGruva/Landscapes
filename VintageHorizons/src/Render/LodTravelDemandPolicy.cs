namespace VintageHorizons;

/// <summary>
/// Tracks large horizontal camera displacements (teleports) independently of world epochs
/// and content revisions, and evaluates conservative destination eligibility with a 1.15x
/// transition margin so obsolete speculative work from the departure site can be cancelled
/// or discarded without disturbing normal movement, overlapping coarse gates, or A-B-A returns.
/// </summary>
internal static class LodTravelDemandPolicy
{
    internal const double LargeJumpThresholdBlocks = 2048.0;
    internal const double LargeJumpThresholdSq = LargeJumpThresholdBlocks * LargeJumpThresholdBlocks;
    // Matches LodHitchRecorder / TAA: a single-frame step of >= 64 blocks is a teleport step
    // (or sub-tick teleport interpolation), never normal walking or flight.
    internal const double TeleportStepThresholdBlocks = 64.0;
    internal const double TeleportStepThresholdSq = TeleportStepThresholdBlocks * TeleportStepThresholdBlocks;
    internal const double TransitionMargin = 1.15;
    internal const double TransitionMarginSq = TransitionMargin * TransitionMargin;

    /// <summary>
    /// Conservative destination keep-check for speculative loads and in-flight mesh jobs
    /// started before the latest large jump. Uses nearest distance to the section footprint
    /// (and its immediate parent, so children of a descending parent gate are never dropped)
    /// against a 1.15x transition margin and the effective view-distance cap.
    /// </summary>
    internal static bool ShouldKeepKey(
        long key, double camX, double camZ, int farViewDistanceCap, int foundationRadius)
    {
        if (!double.IsFinite(camX) || !double.IsFinite(camZ)) return true;

        double distSq = LodWorld.NearestDistanceSqTo(key, camX, camZ);
        if (farViewDistanceCap > 0)
        {
            double effectiveRange = Math.Max(farViewDistanceCap, Math.Max(0, foundationRadius))
                * TransitionMargin + LodSection.SectionBlocks;
            if (distSq > effectiveRange * effectiveRange) return false;
        }

        int level = LodWorld.KeyLevel(key);
        if (level >= LodWorld.MaxLevel) return true;

        // Include the parent's near edge so all four immediate children of a descending parent
        // gate stay eligible even when one child's near edge sits slightly past the margin.
        double parentDistSq = LodWorld.NearestDistanceSqTo(LodWorld.ParentKey(key), camX, camZ);
        double effectiveDistSq = Math.Min(distSq, parentDistSq);
        int conservativeWanted = LodWorld.WantedLevelForSq(effectiveDistSq / TransitionMarginSq);
        return level >= conservativeWanted;
    }
}

/// <summary>
/// Owning-thread tracker for consecutive valid camera poses and large-jump demand generations.
/// Frame-1 placeholder poses (<paramref name="playerReady"/> false or non-finite) are ignored.
/// </summary>
internal struct LodTravelDemandState
{
    public bool HasValidAnchor { get; private set; }
    public double AnchorX { get; private set; }
    public double AnchorZ { get; private set; }
    public long DemandGeneration { get; private set; }
    public long LargeJumpCount { get; private set; }
    bool hasBurstOrigin;
    double burstOriginX;
    double burstOriginZ;

    public bool ObserveCamera(bool playerReady, double camX, double camZ, out double jumpDistanceBlocks)
    {
        jumpDistanceBlocks = 0;
        if (!playerReady || !double.IsFinite(camX) || !double.IsFinite(camZ)) return false;

        if (!HasValidAnchor)
        {
            HasValidAnchor = true;
            AnchorX = camX;
            AnchorZ = camZ;
            hasBurstOrigin = false;
            return false;
        }

        double prevX = AnchorX;
        double prevZ = AnchorZ;
        double dx = camX - prevX;
        double dz = camZ - prevZ;
        double stepSq = dx * dx + dz * dz;
        AnchorX = camX;
        AnchorZ = camZ;

        // Normal walking/flight moves far less than 64 blocks per frame: clear any burst origin
        // so sustained travel never accumulates into a false teleport.
        if (stepSq < LodTravelDemandPolicy.TeleportStepThresholdSq)
        {
            hasBurstOrigin = false;
            return false;
        }

        // Consecutive teleport-scale steps (>= 64 blocks/frame) accumulate from the pre-jump
        // origin so sub-tick camera interpolation across 2-4 frames still detects >= 2048-block jumps.
        if (!hasBurstOrigin)
        {
            hasBurstOrigin = true;
            burstOriginX = prevX;
            burstOriginZ = prevZ;
        }

        double bdx = camX - burstOriginX;
        double bdz = camZ - burstOriginZ;
        double burstDistSq = bdx * bdx + bdz * bdz;
        if (burstDistSq >= LodTravelDemandPolicy.LargeJumpThresholdSq)
        {
            DemandGeneration++;
            LargeJumpCount++;
            jumpDistanceBlocks = Math.Sqrt(burstDistSq);
            hasBurstOrigin = false;
            return true;
        }

        return false;
    }

    public void Reset()
    {
        HasValidAnchor = false;
        AnchorX = 0;
        AnchorZ = 0;
        DemandGeneration = 0;
        LargeJumpCount = 0;
        hasBurstOrigin = false;
        burstOriginX = 0;
        burstOriginZ = 0;
    }
}
