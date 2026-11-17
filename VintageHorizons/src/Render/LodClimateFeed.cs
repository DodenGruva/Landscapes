using VintageHorizons.Net;

namespace VintageHorizons.Render;

/// <summary>
/// The client half of far climate (0.5.3): asks the server for the land's climate in map regions
/// this client has not been sent, inside the terrain climate field's window, and writes the answers
/// into <see cref="LodClimateMemory"/> as real cells. The field reads them on its next refresh, so
/// far clouds (through <see cref="CloudClimateSnapshot"/>), the distant terrain tint and the snow line
/// all follow the real land there instead of the nearest climate the client knows.
///
/// <para>Rules. A cell the client can read from its own map regions is never written, nor one the
/// memory already holds: the client's own reading is the authority and the server's only fills what
/// it lacks. A patch is written only after the store has answered for it this session, so saving it
/// cannot replace cells an earlier session stored. One request is in flight at a time, at most
/// <see cref="LodAssist.MaxClimateRegionsPerRequest"/> regions, nearest first; "not yet" is asked
/// again after <see cref="RetryMs"/>, "unknown" not again this session.</para>
///
/// Main thread only, like the memory and the field.
/// </summary>
internal sealed class LodClimateFeed
{
    internal const int CellsPerRegion = LodAssist.ClimateCellsPerRegionSide;
    internal const long RetryMs = 30_000;
    internal const long ReplyTimeoutMs = 15_000;

    readonly HashSet<long> unknown = new();
    readonly HashSet<long> complete = new();
    readonly Dictionary<long, long> retryAt = new();
    readonly HashSet<long> inFlight = new();
    long inFlightSince = -1;

    internal int Requests { get; private set; }
    internal int RegionsReceived { get; private set; }
    internal int CellsLearned { get; private set; }
    internal int RepliesRejected { get; private set; }
    internal int NotYetAnswers { get; private set; }
    internal int UnknownRegions => unknown.Count;

    /// <summary>What the feed needs from the client each pass.</summary>
    internal readonly record struct Inputs(
        LodClimateMemory Memory,
        int MinCellX, int MinCellZ, int CapacityCells,
        int CameraX, int CameraZ,
        Func<int, int, bool> ClientHolds,
        Action<long>? LoadPatch,
        long NowMs);

    /// <summary>Leaving a world: nothing here is valid in the next one.</summary>
    internal void Reset()
    {
        unknown.Clear();
        complete.Clear();
        retryAt.Clear();
        inFlight.Clear();
        inFlightSince = -1;
        Requests = RegionsReceived = CellsLearned = RepliesRejected = NotYetAnswers = 0;
    }

    /// <summary>
    /// One pass: takes the replies that arrived, then, when nothing is in flight, picks the next
    /// regions to ask for. Returns them, or an empty array when there is nothing to ask.
    /// </summary>
    internal long[] Pass(in Inputs input, IEnumerable<AssistClimateReply> replies)
    {
        foreach (AssistClimateReply reply in replies) Take(input, reply);

        if (inFlight.Count > 0)
        {
            if (input.NowMs - inFlightSince < ReplyTimeoutMs) return Array.Empty<long>();
            // No answer: ask again later rather than wait for ever.
            foreach (long key in inFlight) retryAt[key] = input.NowMs + RetryMs;
            inFlight.Clear();
        }

        long[] next = Choose(input);
        if (next.Length > 0)
        {
            foreach (long key in next) inFlight.Add(key);
            inFlightSince = input.NowMs;
            Requests++;
        }
        return next;
    }

    /// <summary>The nearest regions in the field's window that the client lacks, up to one request's worth.</summary>
    internal long[] Choose(in Inputs input)
    {
        if (input.CapacityCells <= 0) return Array.Empty<long>();
        int minRx = FloorDiv(input.MinCellX, CellsPerRegion);
        int minRz = FloorDiv(input.MinCellZ, CellsPerRegion);
        int maxRx = FloorDiv(input.MinCellX + input.CapacityCells - 1, CellsPerRegion);
        int maxRz = FloorDiv(input.MinCellZ + input.CapacityCells - 1, CellsPerRegion);
        int regionBlocks = CellsPerRegion * LodClimateField.CellBlocks;

        var candidates = new List<(long Key, long Distance)>();
        for (int rx = minRx; rx <= maxRx; rx++)
        {
            for (int rz = minRz; rz <= maxRz; rz++)
            {
                if (rx < 0 || rz < 0) continue;
                long key = LodAssist.ClimateRegionKey(rx, rz);
                if (unknown.Contains(key) || complete.Contains(key) || inFlight.Contains(key)) continue;
                if (retryAt.TryGetValue(key, out long at) && input.NowMs < at) continue;

                int centreX = rx * regionBlocks + regionBlocks / 2;
                int centreZ = rz * regionBlocks + regionBlocks / 2;
                if (input.ClientHolds(centreX, centreZ)) continue;

                // A region is one 8 x 8 corner of one 32 x 32 patch, so one patch decides it.
                long patch = LodClimateMemory.PatchKey(
                    LodClimateMemory.PatchOf(rx * CellsPerRegion), LodClimateMemory.PatchOf(rz * CellsPerRegion));
                if (input.LoadPatch != null && !input.Memory.IsLoaded(patch))
                {
                    if (input.Memory.NeedsLoad(patch)) input.LoadPatch(patch);
                    continue;
                }
                if (AllKnown(input.Memory, rx, rz))
                {
                    complete.Add(key);
                    continue;
                }

                long dx = centreX - input.CameraX, dz = centreZ - input.CameraZ;
                candidates.Add((key, dx * dx + dz * dz));
            }
        }
        return candidates.OrderBy(c => c.Distance).ThenBy(c => c.Key)
            .Take(LodAssist.MaxClimateRegionsPerRequest).Select(c => c.Key).ToArray();
    }

    /// <summary>
    /// Takes one reply. A reply that does not add up - lengths that disagree, more regions than one
    /// request carries, a region nobody asked for, or cells for fewer regions than it calls known -
    /// is dropped whole: a confident wrong climate would sit in the memory for good.
    /// </summary>
    internal void Take(in Inputs input, AssistClimateReply reply)
    {
        long[] regions = reply.Regions ?? Array.Empty<long>();
        byte[] status = reply.Status ?? Array.Empty<byte>();
        byte[] cells = reply.Cells ?? Array.Empty<byte>();
        if (!Valid(regions, status, cells) || regions.Any(key => !inFlight.Contains(key)))
        {
            RepliesRejected++;
            return;
        }

        int at = 0;
        for (int i = 0; i < regions.Length; i++)
        {
            long key = regions[i];
            inFlight.Remove(key);
            switch (status[i])
            {
                case AssistClimateReply.Known:
                    CellsLearned += Learn(input, key, cells, at);
                    at += LodAssist.ClimateBytesPerRegion;
                    RegionsReceived++;
                    retryAt.Remove(key);
                    break;
                case AssistClimateReply.NotYet:
                    NotYetAnswers++;
                    retryAt[key] = input.NowMs + RetryMs;
                    break;
                default:
                    unknown.Add(key);
                    break;
            }
        }
    }

    /// <summary>Whether a reply's three arrays agree with each other and with the limits.</summary>
    internal static bool Valid(long[] regions, byte[] status, byte[] cells)
    {
        if (regions.Length == 0 || regions.Length > LodAssist.MaxClimateRegionsPerRequest) return false;
        if (status.Length != regions.Length) return false;
        int known = 0;
        foreach (byte s in status)
        {
            if (s > AssistClimateReply.NotYet) return false;
            if (s == AssistClimateReply.Known) known++;
        }
        return cells.Length == known * LodAssist.ClimateBytesPerRegion;
    }

    /// <summary>Writes one region's cells, skipping any the client reads itself or already holds.</summary>
    static int Learn(in Inputs input, long key, byte[] cells, int offset)
    {
        int rx = LodAssist.ClimateRegionX(key);
        int rz = LodAssist.ClimateRegionZ(key);
        int learned = 0;
        int at = offset;
        for (int cz = 0; cz < CellsPerRegion; cz++)
        {
            for (int cx = 0; cx < CellsPerRegion; cx++, at += 2)
            {
                int cellX = rx * CellsPerRegion + cx;
                int cellZ = rz * CellsPerRegion + cz;
                if (input.Memory.TryGet(cellX, cellZ, out _, out _)) continue;
                int blockX = cellX * LodClimateField.CellBlocks + LodClimateField.CellBlocks / 2;
                int blockZ = cellZ * LodClimateField.CellBlocks + LodClimateField.CellBlocks / 2;
                if (input.ClientHolds(blockX, blockZ)) continue;
                input.Memory.Learn(cellX, cellZ, ClientTemperature(cells[at]), cells[at + 1]);
                learned++;
            }
        }
        return learned;
    }

    /// <summary>
    /// The temperature the client stores when it reads a region itself (LodClimateProbe.TryRawClimate):
    /// the game's scale to degrees and back truncates, so a raw byte can come back one lower. Server
    /// cells are stored the same way, so a cell reads the same whoever answered it.
    /// </summary>
    internal static byte ClientTemperature(byte raw) => (byte)Math.Clamp(
        Vintagestory.API.Common.Climate.DescaleTemperature(
            Vintagestory.API.Common.Climate.GetScaledAdjustedTemperatureFloatClient(raw, 0)), 0, 255);

    static bool AllKnown(LodClimateMemory memory, int rx, int rz)
    {
        for (int cz = 0; cz < CellsPerRegion; cz++)
        {
            for (int cx = 0; cx < CellsPerRegion; cx++)
            {
                if (!memory.TryGet(rx * CellsPerRegion + cx, rz * CellsPerRegion + cz, out _, out _)) return false;
            }
        }
        return true;
    }

    static int FloorDiv(int a, int b) => (int)Math.Floor((double)a / b);

    /// <summary>The status words for `.dlclouds`.</summary>
    internal string Describe() =>
        $"{RegionsReceived} regions received ({CellsLearned} new cells), {NotYetAnswers} 'not yet', "
        + $"{UnknownRegions} unknown, {Requests} requests"
        + (RepliesRejected > 0 ? $", {RepliesRejected} replies rejected" : "");
}
