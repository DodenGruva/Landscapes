using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.ServerMods;
using VintageHorizons.Silhouette;

namespace VintageHorizons.Net;

/// <summary>
/// Far climate for clients (0.5.3): the land's raw temperature and rainfall in map regions a client
/// has not been sent, so its far clouds, distant terrain tint and snow line follow the real land
/// instead of borrowing the nearest climate it knows.
///
/// <para>Two sources, the truer first. A map region the server holds answers from its own climate
/// map, exactly what a client would have been sent. A region never generated is worked out by the
/// world's own climate generator: the base game's (<c>GenMaps.climateGen</c>) or Watersheds' when it is
/// loaded (it replaces the game's map generation), with the padding and the forced climate around
/// story locations both of them apply. That second source answers only after it has reproduced real
/// regions the server holds: at least <see cref="MatchesNeeded"/> identical climate maps and four
/// matches for every mismatch. A world whose regions came from another generator, or a mod that
/// changes climate maps afterwards, keeps it switched off; the client then keeps borrowing.</para>
///
/// <para>Threading. The game's map layers run one thread at a time (decision 65, G306). Generation
/// runs on this class's own background thread, one region per lock: the base game's layers under
/// <see cref="EngineMapGate.MapLayers"/>, which the game's region generation takes too once the gate
/// is installed, and then the generator's own lock, which Algernon's sampler also takes; Watersheds'
/// under the generator's own lock, which its region generation takes. Everything that touches the
/// server's map regions or sends a packet runs on the main thread.</para>
/// </summary>
internal sealed class LodClimateServer : IDisposable
{
    internal const int MatchesNeeded = 3;

    /// <summary>The grid a reply uses only fits the game's own 512-block regions.</summary>
    internal const int SupportedRegionSize = 512;

    readonly ICoreServerAPI sapi;
    readonly ILogger log;
    readonly Source source;
    readonly int regionSize;
    readonly int regionsX, regionsZ;

    // Network thread -> main thread.
    readonly ConcurrentQueue<(IServerPlayer Player, long[] Regions)> incoming = new();
    readonly ConcurrentDictionary<string, int> held = new(StringComparer.Ordinal);

    // Main thread <-> worker.
    readonly BlockingCollection<Job> jobs = new(new ConcurrentQueue<Job>());
    readonly ConcurrentQueue<Answer> answers = new();
    readonly CancellationTokenSource stop = new();
    readonly Thread worker;

    // Verification, written by the worker, read by the main thread.
    int matches, mismatches;
    readonly HashSet<long> verifyTried = new();

    // Per-minute telemetry (main thread).
    long nextStatsMs;
    int servedHeld, servedGenerated, servedNotYet, servedUnknown;
    long generateTicks;

    sealed record Job(IServerPlayer? Player, long Key, int[]? StoredData, int StoredSize, int StoredPadding);

    internal readonly record struct Answer(IServerPlayer? Player, long Key, byte Status, byte[]? Cells);

    LodClimateServer(ICoreServerAPI sapi, ILogger log, Source source)
    {
        this.sapi = sapi;
        this.log = log;
        this.source = source;
        regionSize = sapi.WorldManager.RegionSize;
        regionsX = Math.Max(1, sapi.WorldManager.MapSizeX / regionSize);
        regionsZ = Math.Max(1, sapi.WorldManager.MapSizeZ / regionSize);
        worker = new Thread(Work) { IsBackground = true, Name = "dodenslandscapes-climate" };
        worker.Start();
    }

    /// <summary>Whether generated regions are answered: enough matches and few enough mismatches.</summary>
    internal static bool GenerationTrusted(int matches, int mismatches) =>
        matches >= MatchesNeeded && matches >= 4 * mismatches;

    /// <summary>Whether generated regions can never become trusted this session.</summary>
    internal static bool GenerationRefused(int matches, int mismatches) =>
        mismatches >= MatchesNeeded && 4 * mismatches > matches;

    bool Trusted => GenerationTrusted(Volatile.Read(ref matches), Volatile.Read(ref mismatches));
    bool Refused => GenerationRefused(Volatile.Read(ref matches), Volatile.Read(ref mismatches));

    internal string SourceName => source.Name;

    /// <summary>
    /// Starts the feature for this server, or returns null having said why in the server log. Called
    /// once the world runs, after the world generator has set up its layers.
    /// </summary>
    internal static LodClimateServer? TryStart(ICoreServerAPI sapi, ILogger log)
    {
        if (sapi.WorldManager.RegionSize != SupportedRegionSize)
        {
            log.Notification("[Landscapes] Far climate is not offered: this world's map regions are {0} blocks, "
                + "and it is built for {1}.", sapi.WorldManager.RegionSize, SupportedRegionSize);
            return null;
        }
        Source? source;
        string? reason;
        try
        {
            source = Source.Resolve(sapi, log, out reason);
        }
        catch (Exception e)
        {
            source = null;
            reason = e.Message;
        }
        if (source == null)
        {
            log.Notification("[Landscapes] Far climate is offered from regions the server holds only: {0}.", reason!);
            source = Source.HeldOnly(reason!);
        }
        log.Debug("[Landscapes] Far climate offered; generated regions from {0}.", source.Name);
        return new LodClimateServer(sapi, log, source);
    }

    /// <summary>Network thread: a request from a greeted client, checked before it becomes any work.</summary>
    internal void Request(IServerPlayer player, long[]? regions)
    {
        int count = regions?.Length ?? 0;
        if (count == 0 || count > LodAssist.MaxClimateRegionsPerRequest) return;
        incoming.Enqueue((player, regions!));
    }

    internal void Forget(string playerUid) => held.TryRemove(playerUid, out _);

    /// <summary>Main thread, every server tick of the assist system.</summary>
    internal void Tick()
    {
        long now = sapi.World.ElapsedMilliseconds;
        QueueVerification();

        while (incoming.TryDequeue(out (IServerPlayer Player, long[] Regions) request))
        {
            string uid = request.Player.PlayerUID;
            int already = held.GetOrAdd(uid, 0);
            int admitted = Math.Clamp(LodAssist.MaxClimateRegionsQueuedPerPlayer - already, 0, request.Regions.Length);
            if (admitted == 0) continue;
            held[uid] = already + admitted;
            for (int i = 0; i < admitted; i++) Route(request.Player, request.Regions[i]);
        }

        var replies = new Dictionary<IServerPlayer, List<Answer>>();
        while (answers.TryDequeue(out Answer answer))
        {
            if (answer.Player == null) continue;
            if (!replies.TryGetValue(answer.Player, out List<Answer>? list))
                replies[answer.Player] = list = new List<Answer>();
            list.Add(answer);
            if (held.TryGetValue(answer.Player.PlayerUID, out int count))
                held[answer.Player.PlayerUID] = Math.Max(0, count - 1);
            switch (answer.Status)
            {
                case AssistClimateReply.Known when answer.Cells != null: break;
                case AssistClimateReply.NotYet: servedNotYet++; break;
                default: servedUnknown++; break;
            }
        }
        foreach ((IServerPlayer player, List<Answer> list) in replies) Send(player, list);

        if (now >= nextStatsMs)
        {
            nextStatsMs = now + 60_000;
            if (servedHeld + servedGenerated + servedNotYet + servedUnknown > 0)
            {
                log.Debug("[Landscapes] far climate last minute: {0} regions from held maps, {1} generated "
                    + "({2:0.0} ms in all), {3} not yet, {4} unknown; generator {5}: {6} matching, {7} differing.",
                    servedHeld, servedGenerated, generateTicks * 1000.0 / Stopwatch.Frequency, servedNotYet,
                    servedUnknown, source.Name, Volatile.Read(ref matches), Volatile.Read(ref mismatches));
            }
            servedHeld = servedGenerated = servedNotYet = servedUnknown = 0;
            generateTicks = 0;
        }
    }

    /// <summary>Main thread: answers a region from the server's own map, or hands it to the worker.</summary>
    void Route(IServerPlayer player, long key)
    {
        int rx = LodAssist.ClimateRegionX(key);
        int rz = LodAssist.ClimateRegionZ(key);
        if (rx < 0 || rz < 0 || rx >= regionsX || rz >= regionsZ)
        {
            answers.Enqueue(new Answer(player, key, AssistClimateReply.Unknown, null));
            return;
        }

        IMapRegion? region = sapi.World.BlockAccessor.GetMapRegion(rx, rz);
        IntDataMap2D? map = region?.ClimateMap;
        if (map?.Data != null && map.InnerSize > 0)
        {
            var cells = new byte[LodAssist.ClimateBytesPerRegion];
            WriteCells(map, regionSize, cells, 0);
            servedHeld++;
            answers.Enqueue(new Answer(player, key, AssistClimateReply.Known, cells));
            return;
        }

        if (!source.CanGenerate || Refused)
            answers.Enqueue(new Answer(player, key, AssistClimateReply.Unknown, null));
        else if (!Trusted)
            answers.Enqueue(new Answer(player, key, AssistClimateReply.NotYet, null));
        else
            jobs.Add(new Job(player, key, null, 0, 0));
    }

    /// <summary>
    /// Main thread: the regions under and around every player are the ones the server is sure to
    /// hold, so they are what the generator is checked against, each once.
    /// </summary>
    void QueueVerification()
    {
        if (!source.CanGenerate || Trusted || Refused) return;
        foreach (IPlayer player in sapi.World.AllOnlinePlayers)
        {
            if (player.Entity == null) continue;
            int prx = (int)player.Entity.Pos.X / regionSize;
            int prz = (int)player.Entity.Pos.Z / regionSize;
            for (int dx = -1; dx <= 1; dx++)
            {
                for (int dz = -1; dz <= 1; dz++)
                {
                    int rx = prx + dx, rz = prz + dz;
                    if (rx < 0 || rz < 0 || rx >= regionsX || rz >= regionsZ) continue;
                    long key = LodAssist.ClimateRegionKey(rx, rz);
                    if (verifyTried.Contains(key)) continue;
                    IntDataMap2D? map = sapi.World.BlockAccessor.GetMapRegion(rx, rz)?.ClimateMap;
                    if (map?.Data == null || map.InnerSize <= 0) continue;
                    verifyTried.Add(key);
                    jobs.Add(new Job(null, key, (int[])map.Data.Clone(), map.Size, map.TopLeftPadding));
                }
            }
        }
    }

    void Work()
    {
        try
        {
            foreach (Job job in jobs.GetConsumingEnumerable(stop.Token))
            {
                int rx = LodAssist.ClimateRegionX(job.Key);
                int rz = LodAssist.ClimateRegionZ(job.Key);
                IntDataMap2D? map;
                long started = Stopwatch.GetTimestamp();
                try
                {
                    map = source.Generate(rx, rz);
                }
                catch (Exception e)
                {
                    map = null;
                    log.Debug("[Landscapes] far climate could not generate region {0},{1}: {2}", rx, rz, e.Message);
                }
                long ticks = Stopwatch.GetTimestamp() - started;

                if (job.StoredData != null)
                {
                    bool same = map != null && SameMap(map, job.StoredData, job.StoredSize, job.StoredPadding);
                    if (same) Interlocked.Increment(ref matches);
                    else
                    {
                        Interlocked.Increment(ref mismatches);
                        log.Debug("[Landscapes] far climate: the {0} generator does not reproduce the held region "
                            + "{1},{2} (region coordinates).", source.Name, rx, rz);
                    }
                    continue;
                }

                Interlocked.Add(ref generateTicks, ticks);
                if (map == null)
                {
                    answers.Enqueue(new Answer(job.Player, job.Key, AssistClimateReply.NotYet, null));
                    continue;
                }
                var cells = new byte[LodAssist.ClimateBytesPerRegion];
                WriteCells(map, regionSize, cells, 0);
                Interlocked.Increment(ref servedGenerated);
                answers.Enqueue(new Answer(job.Player, job.Key, AssistClimateReply.Known, cells));
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception e)
        {
            // Never let this thread take the server down; the feature simply stops answering.
            log.Error("[Landscapes] far climate's worker stopped: {0}", e);
        }
    }

    /// <summary>Main thread: one reply per player per tick, in bounded messages.</summary>
    void Send(IServerPlayer player, List<Answer> list)
    {
        for (int start = 0; start < list.Count; start += LodAssist.MaxClimateRegionsPerRequest)
        {
            int count = Math.Min(LodAssist.MaxClimateRegionsPerRequest, list.Count - start);
            AssistClimateReply reply = BuildReply(list.GetRange(start, count));
            sapi.Network.GetChannel(LodAssist.ChannelName).SendPacket(reply, player);
        }
    }

    internal static AssistClimateReply BuildReply(IReadOnlyList<Answer> list)
    {
        var regions = new long[list.Count];
        var status = new byte[list.Count];
        int known = 0;
        for (int i = 0; i < list.Count; i++)
        {
            regions[i] = list[i].Key;
            bool isKnown = list[i].Status == AssistClimateReply.Known && list[i].Cells?.Length == LodAssist.ClimateBytesPerRegion;
            status[i] = isKnown ? AssistClimateReply.Known
                : list[i].Status == AssistClimateReply.NotYet ? AssistClimateReply.NotYet : AssistClimateReply.Unknown;
            if (isKnown) known++;
        }
        var cells = new byte[known * LodAssist.ClimateBytesPerRegion];
        int at = 0;
        for (int i = 0; i < list.Count; i++)
        {
            if (status[i] != AssistClimateReply.Known) continue;
            Array.Copy(list[i].Cells!, 0, cells, at, LodAssist.ClimateBytesPerRegion);
            at += LodAssist.ClimateBytesPerRegion;
        }
        return new AssistClimateReply { Regions = regions, Status = status, Cells = cells };
    }

    /// <summary>For the checks: an answer for <see cref="BuildReply"/>.</summary>
    internal static Answer AnswerFor(long key, byte status, byte[]? cells) => new(null, key, status, cells);

    /// <summary>
    /// The region's cells as a client reads its own map region: the climate map interpolated at each
    /// 64-block cell's centre with <c>GetColorLerpedCorrectly</c>, the position worked out with the same
    /// float arithmetic as <c>ClientWorldMap.GetClimate</c>. Temperature then rainfall, X fastest.
    /// </summary>
    internal static void WriteCells(IntDataMap2D map, int regionSize, byte[] into, int offset)
    {
        int side = LodAssist.ClimateCellsPerRegionSide;
        int cell = regionSize / side;
        float inner = map.InnerSize;
        int at = offset;
        for (int cz = 0; cz < side; cz++)
        {
            for (int cx = 0; cx < side; cx++)
            {
                float x = (float)(cx * cell + cell / 2) / (float)regionSize * inner;
                float z = (float)(cz * cell + cell / 2) / (float)regionSize * inner;
                int color = map.GetColorLerpedCorrectly(x, z);
                into[at++] = (byte)((color >> 16) & 0xFF);
                into[at++] = (byte)((color >> 8) & 0xFF);
            }
        }
    }

    internal static bool SameMap(IntDataMap2D map, int[] stored, int size, int padding) =>
        map.Size == size && map.TopLeftPadding == padding && map.Data != null
        && map.Data.AsSpan().SequenceEqual(stored);

    /// <summary>What a status line says about the generator.</summary>
    internal string Describe() => !source.CanGenerate
        ? $"held regions only ({source.Name})"
        : Trusted ? $"held regions, and {source.Name} generation ({Volatile.Read(ref matches)} regions matched)"
        : Refused ? $"held regions only: {source.Name} generation did not reproduce {Volatile.Read(ref mismatches)} held regions"
        : $"held regions; {source.Name} generation is being checked ({Volatile.Read(ref matches)} of {MatchesNeeded} matched)";

    public void Dispose()
    {
        stop.Cancel();
        jobs.CompleteAdding();
        worker.Join(2000);
    }

    /// <summary>
    /// The world's climate generator, found by name: Watersheds' when it is loaded, the base game's
    /// otherwise. Everything private is looked up and type-checked before any of it is used.
    /// </summary>
    sealed class Source
    {
        internal string Name { get; }
        internal bool CanGenerate => climateGen != null;

        readonly MapLayerBase? climateGen;
        readonly int noiseSize;
        readonly object? gate;
        readonly Func<object?> forcedClimates;
        readonly Action<IntDataMap2D, int, int, object>? force;
        readonly int forcePadding;
        readonly int regionSize;

        Source(string name, MapLayerBase? climateGen, int noiseSize, object? gate,
            Func<object?> forcedClimates, Action<IntDataMap2D, int, int, object>? force, int regionSize)
        {
            Name = name;
            this.climateGen = climateGen;
            this.noiseSize = noiseSize;
            this.gate = gate;
            this.forcedClimates = forcedClimates;
            this.force = force;
            forcePadding = TerraGenConfig.landformMapPadding;
            this.regionSize = regionSize;
        }

        internal static Source HeldOnly(string reason) => new(reason, null, 0, null, () => null, null, 0);

        internal static Source? Resolve(ICoreServerAPI sapi, ILogger log, out string? reason)
        {
            if (sapi.ModLoader.IsModEnabled("watersheds"))
            {
                ModSystem? system = sapi.ModLoader.Systems.FirstOrDefault(s =>
                    s.GetType().FullName == "Watersheds.WorldGen.GenMapsReplacement.WatershedsGenMaps");
                return FromSystem(sapi, system, "Watersheds", gate: null, vanilla: false, out reason);
            }

            GenMaps? genMaps = sapi.ModLoader.GetModSystem<GenMaps>();
            if (genMaps == null)
            {
                reason = "the game's map generator is not loaded";
                return null;
            }
            // The game's region generation must take the same lock (decision 65).
            if (!EngineMapGate.Install(typeof(GenMaps), log))
            {
                reason = "the game's map generation could not be put behind the map-layer lock";
                return null;
            }
            return FromSystem(sapi, genMaps, "the game's", EngineMapGate.MapLayers, vanilla: true, out reason);
        }

        static Source? FromSystem(ICoreServerAPI sapi, ModSystem? system, string name, object? gate, bool vanilla,
            out string? reason)
        {
            reason = null;
            if (system == null)
            {
                reason = $"{name} map generator is not loaded";
                return null;
            }
            Type type = system.GetType();
            FieldInfo? gen = AccessTools.Field(type, "climateGen");
            FieldInfo? size = AccessTools.Field(type, "noiseSizeClimate");
            FieldInfo? forced = AccessTools.Field(type, "forceClimate");
            MethodInfo? forceMethod = AccessTools.GetDeclaredMethods(type)
                .FirstOrDefault(m => m.Name == "ForceClimate" && m.GetParameters().Length == 6
                    && m.GetParameters()[0].ParameterType == (vanilla ? typeof(IMapRegion) : typeof(IntDataMap2D)));
            if (gen == null || !typeof(MapLayerBase).IsAssignableFrom(gen.FieldType)) reason = $"{name} climate generator is missing";
            else if (size == null || size.FieldType != typeof(int)) reason = $"{name} climate map size is missing";
            else if (forced == null || !typeof(IEnumerable).IsAssignableFrom(forced.FieldType)) reason = $"{name} forced climates are missing";
            else if (forceMethod == null) reason = $"{name} forced-climate step is missing";
            if (reason != null) return null;

            if (gen!.GetValue(system) is not MapLayerBase climateGen)
            {
                reason = $"{name} climate generator has not started";
                return null;
            }
            int noiseSize = (int)size!.GetValue(system)!;
            Action<IntDataMap2D, int, int, object> force = vanilla
                ? (map, rx, rz, item) => forceMethod!.Invoke(system, new[] { ClimateOnlyRegion.For(map), rx, rz,
                    TerraGenConfig.landformMapPadding, sapi.WorldManager.RegionSize, item })
                : (map, rx, rz, item) => forceMethod!.Invoke(system, new[] { map, rx, rz,
                    TerraGenConfig.landformMapPadding, sapi.WorldManager.RegionSize, item });
            return new Source(name, climateGen, noiseSize, gate, () => forced!.GetValue(system), force,
                sapi.WorldManager.RegionSize);
        }

        /// <summary>Worker thread: the region's climate map exactly as its generation would store it.</summary>
        internal IntDataMap2D? Generate(int regionX, int regionZ)
        {
            if (climateGen == null) return null;
            const int padding = 2;
            int[] data;
            bool gated = false;
            try
            {
                if (gate != null) Monitor.Enter(gate, ref gated);
                lock (climateGen)
                {
                    data = climateGen.GenLayer(regionX * noiseSize - padding, regionZ * noiseSize - padding,
                        noiseSize + 2 * padding, noiseSize + 2 * padding);
                }
            }
            finally
            {
                if (gated) Monitor.Exit(gate!);
            }

            var map = new IntDataMap2D
            {
                Data = data,
                Size = noiseSize + 2 * padding,
                TopLeftPadding = padding,
                BottomRightPadding = padding,
            };

            // Story locations' forced climate, as region generation applies it after the layer. The
            // list is filled at world start; a copy is walked so a late addition cannot break this.
            if (force != null && forcedClimates() is IEnumerable list)
            {
                object[] items;
                lock (list) items = list.Cast<object>().ToArray();
                foreach (object item in items) force(map, regionX, regionZ, item);
            }
            return map;
        }
    }

    /// <summary>
    /// The base game's forced-climate step takes a whole map region but reads only its climate map;
    /// this stands in for the region with that one map.
    /// </summary>
    public class ClimateOnlyRegion : DispatchProxy
    {
        IntDataMap2D? map;

        internal static IMapRegion For(IntDataMap2D map)
        {
            IMapRegion proxy = Create<IMapRegion, ClimateOnlyRegion>();
            ((ClimateOnlyRegion)(object)proxy).map = map;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == "get_ClimateMap"
                ? map
                : throw new NotSupportedException($"far climate's stand-in region has no {targetMethod?.Name}");
    }
}
