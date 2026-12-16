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

    public bool ObserveCamera(bool playerReady, double camX, double camZ, out double jumpDistanceBlocks)
    {
        jumpDistanceBlocks = 0;
        if (!playerReady || !double.IsFinite(camX) || !double.IsFinite(camZ)) return false;

        if (!HasValidAnchor)
        {
            HasValidAnchor = true;
            AnchorX = camX;
            AnchorZ = camZ;
            return false;
        }

        double dx = camX - AnchorX;
        double dz = camZ - AnchorZ;
        double distSq = dx * dx + dz * dz;
        AnchorX = camX;
        AnchorZ = camZ;

        if (distSq >= LodTravelDemandPolicy.LargeJumpThresholdSq)
        {
            DemandGeneration++;
            LargeJumpCount++;
            jumpDistanceBlocks = Math.Sqrt(distSq);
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
    }
}
