using System.Reflection;
using HarmonyLib;
using VintageHorizons.Net;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace VintageHorizons.Checks;

/// <summary>
/// The server's fruit tree state watch (0.5.4-dev.39). The two game methods it hooks must still
/// exist, Harmony must accept the hooks and remove them by exact id, and a loaded tree whose look
/// changes on the server must queue its column once: not when its look stays the same, not on a
/// client, and never at the cost of the game's own tree.
/// </summary>
public static class FruitTreeStateWatchChecks
{
    public static void Run(Check c)
    {
        FindsTheGameMethods(c);
        InstallsAndRemovesByExactId(c);
        QueuesOnlyAServerLookChange(c);
        QueuesACrownThatCatchesUpOnLoad(c);
        FailsOpen(c);
        ServerInstallsIt(c);
    }

    static void ServerInstallsIt(Check c)
    {
        string source = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Net",
            "LodServerCaptureSystem.cs"));
        int dirty = source.IndexOf("sapi.Event.ChunkDirty += OnChunkDirty;", StringComparison.Ordinal);
        int watch = source.IndexOf("FruitTreeStateWatch.Install(Mod.Logger, QueueAt);", StringComparison.Ordinal);
        c.True(dirty > 0 && watch > dirty && watch - dirty < 600,
            "the server installs the watch where it starts capturing from loads and edits");
        c.True(source.Contains("FruitTreeStateWatch.Uninstall(Mod.Logger);", StringComparison.Ordinal),
            "and removes it when it goes away");
    }

    /// <summary>
    /// A stand-in for the game's API: every interface it is asked for is another stand-in,
    /// every block is air, and the side is the one the check chooses.
    /// </summary>
    public class FakeApi : DispatchProxy
    {
        EnumAppSide side;
        BlockEntity? entity;

        /// <param name="entity">What every block-entity lookup answers, if anything.</param>
        public static ICoreAPI Create(EnumAppSide side, BlockEntity? entity = null) =>
            (ICoreAPI)Make(typeof(ICoreAPI), side, entity);

        static object Make(Type type, EnumAppSide side, BlockEntity? entity)
        {
            MethodInfo create = typeof(DispatchProxy).GetMethods()
                .First(m => m.Name == nameof(DispatchProxy.Create) && m.IsGenericMethodDefinition)
                .MakeGenericMethod(type, typeof(FakeApi));
            object proxy = create.Invoke(null, null)!;
            ((FakeApi)proxy).side = side;
            ((FakeApi)proxy).entity = entity;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Type? result = targetMethod?.ReturnType;
            if (targetMethod?.Name == "get_Side") return side;
            if (targetMethod?.Name == "GetBlockEntity" && entity != null && result != null
                && result.IsInstanceOfType(entity)) return entity;
            if (result == null || result == typeof(void)) return null;
            if (result == typeof(Block)) return new Block();
            if (result.IsInterface) return Make(result, side, entity);
            return result.IsValueType ? Activator.CreateInstance(result) : null;
        }
    }

    static BlockEntityFruitTreeFoliage Foliage(EnumAppSide side, EnumFoliageState state) => new()
    {
        Api = FakeApi.Create(side),
        Pos = new BlockPos(1000, 110, 2000),
        FoliageState = state,
        TreeType = "cherry",
    };

    static void FindsTheGameMethods(Check c)
    {
        MethodInfo?[] targets = FruitTreeStateWatch.Targets();
        c.True(targets.Length == 3 && targets.All(t => t != null),
            "the installed game still has the fruit tree part's season change, harvest and root setup methods");
        c.True(targets.All(t => t?.DeclaringType == typeof(BlockEntityFruitTreePart)),
            "both on the part every fruit tree block entity shares");
    }

    static void InstallsAndRemovesByExactId(Check c)
    {
        var log = new CaptureLogger();
        bool installed = false;
        c.NoThrow(() => installed = FruitTreeStateWatch.Install(log, _ => { }),
            "the watch installs against the current game assembly");
        c.True(installed && FruitTreeStateWatch.Installed, "Harmony accepts both hooks");
        foreach (MethodInfo? target in FruitTreeStateWatch.Targets())
        {
            Patches? info = target == null ? null : Harmony.GetPatchInfo(target);
            c.True(info != null && info.Prefixes.Any(p => p.owner == FruitTreeStateWatch.HarmonyId)
                    && info.Postfixes.Any(p => p.owner == FruitTreeStateWatch.HarmonyId),
                $"{target?.Name} carries the watch's prefix and postfix under its own id");
        }
        c.NoThrow(() => FruitTreeStateWatch.Uninstall(log), "the watch removes cleanly");
        c.False(FruitTreeStateWatch.Installed, "and says it is removed");
        c.False(FruitTreeStateWatch.Targets().Any(t => t != null
                && Harmony.GetPatchInfo(t)?.Owners.Contains(FruitTreeStateWatch.HarmonyId) == true),
            "no game method keeps the watch's owner");
        c.NoThrow(() => FruitTreeStateWatch.Uninstall(log), "removal is idempotent");
    }

    static void QueuesOnlyAServerLookChange(Check c)
    {
        var queued = new List<BlockPos>();
        FruitTreeStateWatch.Install(new CaptureLogger(), pos => queued.Add(pos.Copy()));
        try
        {
            MethodInfo season = FruitTreeStateWatch.Targets()[0]!;

            var tree = Foliage(EnumAppSide.Server, EnumFoliageState.Plain);
            season.Invoke(tree, new object[] { EnumFruitTreeState.Dormant });
            c.Eq(EnumFoliageState.DormantNoLeaves, tree.FoliageState, "the game's own method still ran: the tree is bare");
            c.Eq(1, queued.Count, "a loaded tree going bare on the server queues its column once");
            c.True(queued.Count == 1 && queued[0].X == 1000 && queued[0].Z == 2000,
                "at the tree's own position");

            season.Invoke(tree, new object[] { EnumFruitTreeState.DormantVernalized });
            c.Eq(1, queued.Count, "a step that keeps the same look queues nothing");

            var client = Foliage(EnumAppSide.Client, EnumFoliageState.Plain);
            season.Invoke(client, new object[] { EnumFruitTreeState.Flowering });
            c.Eq(EnumFoliageState.Flowering, client.FoliageState, "on a client the game still changes the tree");
            c.Eq(1, queued.Count, "but the server's watch queues nothing there");

            MethodInfo harvest = FruitTreeStateWatch.Targets()[1]!;
            var unripe = Foliage(EnumAppSide.Server, EnumFoliageState.Flowering);
            harvest.Invoke(unripe, new object?[] { 2f, null, null });
            c.Eq(1, queued.Count, "trying to pick a tree with no ripe fruit queues nothing");

            // Picking ripe fruit hands the player items through the world, which no stand-in
            // holds, so the hook's own halves are driven directly around the change.
            var ripe = Foliage(EnumAppSide.Server, EnumFoliageState.Ripe);
            FruitTreeStateWatch.Before(ripe, out EnumFoliageState before);
            ripe.FoliageState = EnumFoliageState.Plain;
            FruitTreeStateWatch.After(ripe, before);
            c.Eq(2, queued.Count, "picking ripe fruit queues the column");
        }
        finally
        {
            FruitTreeStateWatch.Uninstall();
        }
    }

    /// <summary>
    /// A crown saved leafy, loaded beside a root that has gone dormant: the game copies the
    /// root's state in at setup, a second after the chunk arrives, and saves nothing for it
    /// (Sol, round 12). Root in one column, crown in the next.
    /// </summary>
    static void QueuesACrownThatCatchesUpOnLoad(Check c)
    {
        var queued = new List<BlockPos>();
        FruitTreeStateWatch.Install(new CaptureLogger(), pos => queued.Add(pos.Copy()));
        try
        {
            MethodInfo setup = FruitTreeStateWatch.Targets()[2]!;
            (BlockEntityFruitTreeFoliage Crown, FruitTreeProperties Props) Tree(EnumFoliageState crownState)
            {
                var root = new BlockEntityFruitTreeBranch { Pos = new BlockPos(31, 110, 2000) };
                var rootBh = new FruitTreeRootBH(root, null!);
                var props = new FruitTreeProperties { State = EnumFruitTreeState.Dormant };
                rootBh.propsByType["cherry"] = props;
                root.Behaviors.Add(rootBh);
                var crown = new BlockEntityFruitTreeFoliage
                {
                    Api = FakeApi.Create(EnumAppSide.Server, root),
                    Pos = new BlockPos(32, 110, 2000),
                    RootOff = new Vec3i(-1, 0, 0),
                    FoliageState = crownState,
                    TreeType = "cherry",
                };
                return (crown, props);
            }

            var (stale, props) = Tree(EnumFoliageState.Plain);
            c.True((bool)setup.Invoke(stale, null)!, "the game's setup finds the root in the next column");
            c.Eq(EnumFoliageState.DormantNoLeaves, stale.FoliageState, "and turns the leafy crown bare");
            c.True(queued.Count == 1 && queued[0].X == 32 && queued[0].Z == 2000,
                "which queues the crown's own column, not the root's");

            props.State = EnumFruitTreeState.Flowering;
            c.Eq(EnumFoliageState.Flowering, stale.FoliageState, "the root's next season reaches the crown");
            c.Eq(2, queued.Count, "and queues it again");

            var current = Tree(EnumFoliageState.DormantNoLeaves).Crown;
            setup.Invoke(current, null);
            c.Eq(2, queued.Count, "a crown that already matches its root queues nothing at setup");
        }
        finally
        {
            FruitTreeStateWatch.Uninstall();
        }
    }

    static void FailsOpen(Check c)
    {
        FruitTreeStateWatch.Install(new CaptureLogger(), _ => throw new InvalidOperationException("broken on purpose"));
        try
        {
            var tree = Foliage(EnumAppSide.Server, EnumFoliageState.Plain);
            c.NoThrow(() => FruitTreeStateWatch.Targets()[0]!.Invoke(tree, new object[] { EnumFruitTreeState.Dead }),
                "a failure in the mod's bookkeeping never reaches the game's tree");
            c.Eq(EnumFoliageState.Dead, tree.FoliageState, "and the tree still changes");
        }
        finally
        {
            FruitTreeStateWatch.Uninstall();
        }
    }
}
