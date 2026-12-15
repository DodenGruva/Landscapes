namespace VintageHorizons;

internal readonly record struct LodPipelineTickBudgets(
    int SnapshotsPerTick, long SnapshotMaxBytes, double SnapshotMaxMs,
    int MipPropagationsPerTick, int MipMaxBacklog,
    long DirectApplyMaxBytes, double DirectApplyMaxMs,
    long LoadInstallMaxBytes, double LoadInstallMaxMs)
{
    const long MiB = 1024 * 1024;

    public static readonly LodPipelineTickBudgets ClientDefault = new(
        LodPipeline.PersistenceSnapshotsPerTick, LodDrainBudget.DefaultMaxBytes, LodDrainBudget.DefaultMaxMilliseconds,
        LodPipeline.PropagationsPerTick, LodPipeline.MaxMipBacklog,
        LodDrainBudget.DefaultMaxBytes, LodDrainBudget.DefaultMaxMilliseconds,
        LodDrainBudget.DefaultMaxBytes, LodDrainBudget.DefaultMaxMilliseconds);

    public static readonly LodPipelineTickBudgets ServerLiveSingleplayer = new(
        8, 2 * MiB, 2.0,
        6, 24,
        2 * MiB, 2.0,
        2 * MiB, 2.0);

    public static readonly LodPipelineTickBudgets ServerLiveDedicated = new(
        16, 6 * MiB, 2.0,
        8, 24,
        4 * MiB, 2.0,
        6 * MiB, 2.0);

    public static readonly LodPipelineTickBudgets ServerPaused = new(
        16, 8 * MiB, 4.0,
        12, 32,
        6 * MiB, 4.0,
        8 * MiB, 4.0);
}
