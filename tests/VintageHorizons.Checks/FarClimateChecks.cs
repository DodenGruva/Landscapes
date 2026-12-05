using ProtoBuf;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using VintageHorizons.Net;
using VintageHorizons.Render;

namespace VintageHorizons.Checks;

/// <summary>
/// Far climate (0.5.3): the server's answer for a region is the raw climate a client would read from
/// that region itself, the messages survive the wire and are refused when they do not add up, the
/// client asks nearest first and never overwrites what it reads itself, and stored climate merges
/// under what was learned before the store answered.
/// </summary>
public static class FarClimateChecks
{
    public static void Run(Check c)
    {
        Protocol(c);
        RawValuesRoundTrip(c);
        CellsMatchTheClientsReading(c);
        ReplyPacking(c);
        Validation(c);
        FeedChoosesAndLearns(c);
        MemoryMergesStoredUnderLearned(c);
        GenerationTrust(c);
        StandInRegion(c);
    }

    static void Protocol(Check c)
    {
        foreach ((int x, int z) in new[] { (0, 0), (5, 9), (2047, 13), (-1, 3), (4, -7) })
        {
            long key = LodAssist.ClimateRegionKey(x, z);
            c.True(LodAssist.ClimateRegionX(key) == x && LodAssist.ClimateRegionZ(key) == z,
                $"region key {x},{z} round-trips");
        }
        c.Eq(128, LodAssist.ClimateBytesPerRegion, "a region is 8 x 8 cells of two bytes");
        c.Eq(8, LodAssist.FeatureFarClimate, "far climate is feature bit 3, after the silhouette bit");
        c.True(LodAssist.FarClimateAvailable(1, LodAssist.FeatureFarClimate), "offered with protocol 1 and the bit");
        c.False(LodAssist.FarClimateAvailable(1, LodAssist.FeatureSilhouetteTiles), "an older server without the bit is never asked");
        c.False(LodAssist.FarClimateAvailable(0, LodAssist.FeatureFarClimate), "nor one without a usable protocol");

        var request = RoundTrip(new AssistClimateRequest { Regions = new[] { LodAssist.ClimateRegionKey(3, 4), 77L } });
        c.True(request.Regions.SequenceEqual(new[] { LodAssist.ClimateRegionKey(3, 4), 77L }), "a request survives the wire");
        var reply = RoundTrip(new AssistClimateReply
        {
            Regions = new[] { 1L, 2L },
            Status = new[] { AssistClimateReply.Known, AssistClimateReply.NotYet },
            Cells = Enumerable.Range(0, 128).Select(i => (byte)i).ToArray(),
        });
        c.True(reply.Regions.SequenceEqual(new[] { 1L, 2L }) && reply.Status[1] == AssistClimateReply.NotYet
                && reply.Cells.Length == 128 && reply.Cells[127] == 127,
            "a reply survives the wire");
        var empty = RoundTrip(new AssistClimateReply());
        c.True(empty.Regions != null && empty.Status != null && empty.Cells != null
                && !LodClimateFeed.Valid(empty.Regions, empty.Status, empty.Cells),
            "an empty reply arrives with empty arrays and is refused");
    }

    /// <summary>
    /// The client stores raw values recovered from its own climate reads (LodClimateProbe.TryRawClimate);
    /// the server sends the raw bytes. They agree only if the recovery is exact.
    /// </summary>
    static void RawValuesRoundTrip(Check c)
    {
        int badTemperature = -1, offByOne = 0;
        for (int t = 0; t < 256; t++)
        {
            // What the client stores reading the region itself, against what it stores from the server.
            float scaled = Climate.GetScaledAdjustedTemperatureFloatClient(t, 0);
            int own = (int)MathF.Round(Climate.DescaleTemperature(scaled));
            if (own != LodClimateFeed.ClientTemperature((byte)t)) { badTemperature = t; break; }
            if (own != t) offByOne += Math.Abs(own - t) == 1 ? 1 : 1000;
        }
        c.Eq(-1, badTemperature, "a server temperature is stored exactly as the client stores its own reading");
        c.True(offByOne < 1000, $"the client's own reading is at most one off the raw byte ({offByOne} temperatures one lower)");

        int seaLevel = Climate.Sealevel;
        int badRain = -1, refused = 0;
        for (int r = 0; r < 256; r++)
        {
            float sampled = Climate.GetRainFall(r, seaLevel) / 255f * 255f;
            if (!LodClimateMath.TryRawRainfall(sampled, seaLevel, Climate.Sealevel, out float raw)) { refused++; continue; }
            if ((int)MathF.Round(raw) != r) { badRain = r; break; }
        }
        c.Eq(-1, badRain, "every raw rainfall the client accepts comes back exactly");
        c.True(refused < 64, $"the client refuses only saturated rainfall ({refused} of 256); the server's byte fills those");
    }

    /// <summary>The server's cells are the client's own GetColorLerpedCorrectly reading at each cell centre.</summary>
    static void CellsMatchTheClientsReading(Check c)
    {
        var rand = new Random(1234);
        const int inner = 16, pad = 2, size = inner + 2 * pad, regionSize = 512;
        var map = new IntDataMap2D
        {
            Data = Enumerable.Range(0, size * size).Select(_ => rand.Next(0, 1 << 24)).ToArray(),
            Size = size,
            TopLeftPadding = pad,
            BottomRightPadding = pad,
        };
        var cells = new byte[LodAssist.ClimateBytesPerRegion];
        LodClimateServer.WriteCells(map, regionSize, cells, 0);

        bool same = true;
        int regionX = 7, regionZ = 3;
        for (int cz = 0; cz < 8 && same; cz++)
        {
            for (int cx = 0; cx < 8; cx++)
            {
                // ClientWorldMap.GetClimate at the cell centre the climate field samples.
                int posX = (regionX * 8 + cx) * LodClimateField.CellBlocks + LodClimateField.CellBlocks / 2;
                int posZ = (regionZ * 8 + cz) * LodClimateField.CellBlocks + LodClimateField.CellBlocks / 2;
                float x = (float)(posX % regionSize) / (float)regionSize * (float)map.InnerSize;
                float z = (float)(posZ % regionSize) / (float)regionSize * (float)map.InnerSize;
                int color = map.GetColorLerpedCorrectly(x, z);
                int at = (cz * 8 + cx) * 2;
                if (cells[at] != ((color >> 16) & 0xFF) || cells[at + 1] != ((color >> 8) & 0xFF)) { same = false; break; }
            }
        }
        c.True(same, "each cell is the client's own reading of that region at the cell's centre");

        // The season display reads the client's map the same way (LodClimateProbe.TryRawMapClimate,
        // 0.5.4-dev.40): the same bytes at every cell centre, and a wet cell answered, not refused.
        IBlockAccessor Holding(IntDataMap2D? held) => FarCloudsChecks.FakeGame.Make<IBlockAccessor>(
            ("get_RegionSize", regionSize), ("get_MapSizeX", 1 << 20), ("get_MapSizeZ", 1 << 20),
            ("GetMapRegion", held == null ? null : FarCloudsChecks.FakeGame.Make<IMapRegion>(("get_ClimateMap", held))));
        IBlockAccessor blocks = Holding(map);
        bool probeSame = true;
        for (int cz = 0; cz < 8 && probeSame; cz++)
        {
            for (int cx = 0; cx < 8; cx++)
            {
                int posX = (regionX * 8 + cx) * LodClimateField.CellBlocks + LodClimateField.CellBlocks / 2;
                int posZ = (regionZ * 8 + cz) * LodClimateField.CellBlocks + LodClimateField.CellBlocks / 2;
                int at = (cz * 8 + cx) * 2;
                if (!LodClimateProbe.TryRawMapClimate(blocks, posX, posZ, out byte t, out byte r)
                    || t != cells[at] || r != cells[at + 1]) { probeSame = false; break; }
            }
        }
        c.True(probeSame, "the season display's map reading is the same at every cell centre");
        var wet = new IntDataMap2D
        {
            Data = Enumerable.Repeat((120 << 16) | (230 << 8), size * size).ToArray(),
            Size = size, TopLeftPadding = pad, BottomRightPadding = pad,
        };
        c.True(LodClimateProbe.TryRawMapClimate(Holding(wet), 3000, 2000, out byte wetT, out byte wetR)
                && wetT == 120 && wetR == 230,
            $"a wet cell whose sea-level rainfall the engine clamps is still read ({wetT}, {wetR})");
        c.False(LodClimateProbe.TryRawMapClimate(Holding(null), 3000, 2000, out _, out _), "and no region held is no climate");
        c.True(LodClimateServer.SameMap(map, (int[])map.Data.Clone(), size, pad), "a map matches its own copy");
        int[] changed = (int[])map.Data.Clone();
        changed[size * pad + pad] ^= 1;
        c.False(LodClimateServer.SameMap(map, changed, size, pad), "one changed value is a mismatch");
        c.False(LodClimateServer.SameMap(map, (int[])map.Data.Clone(), size, pad + 1), "so is another padding");
    }

    static void ReplyPacking(Check c)
    {
        byte[] a = Enumerable.Repeat((byte)11, 128).ToArray();
        byte[] b = Enumerable.Repeat((byte)22, 128).ToArray();
        AssistClimateReply reply = LodClimateServer.BuildReply(new[]
        {
            LodClimateServer.AnswerFor(10, AssistClimateReply.Known, a),
            LodClimateServer.AnswerFor(11, AssistClimateReply.NotYet, null),
            LodClimateServer.AnswerFor(12, AssistClimateReply.Unknown, null),
            LodClimateServer.AnswerFor(13, AssistClimateReply.Known, b),
            LodClimateServer.AnswerFor(14, AssistClimateReply.Known, new byte[5]),
        });
        c.True(reply.Regions.SequenceEqual(new long[] { 10, 11, 12, 13, 14 }), "regions in answer order");
        c.True(reply.Status.SequenceEqual(new[] { AssistClimateReply.Known, AssistClimateReply.NotYet,
                AssistClimateReply.Unknown, AssistClimateReply.Known, AssistClimateReply.Unknown }),
            "a known answer without a whole region's cells goes out as unknown");
        c.True(reply.Cells.Length == 256 && reply.Cells[0] == 11 && reply.Cells[128] == 22,
            "cells only for known regions, in their order");
        c.True(LodClimateFeed.Valid(reply.Regions, reply.Status, reply.Cells), "what the server builds, the client accepts");
    }

    static void Validation(Check c)
    {
        long[] two = { 1, 2 };
        c.True(LodClimateFeed.Valid(two, new byte[] { 1, 0 }, new byte[128]), "one known, one unknown, one region of cells");
        c.False(LodClimateFeed.Valid(two, new byte[] { 1, 1 }, new byte[128]), "too few cells");
        c.False(LodClimateFeed.Valid(two, new byte[] { 0, 0 }, new byte[128]), "cells for no known region");
        c.False(LodClimateFeed.Valid(two, new byte[] { 1 }, new byte[128]), "a status missing");
        c.False(LodClimateFeed.Valid(two, new byte[] { 1, 7 }, new byte[128]), "a status nobody defined");
        c.False(LodClimateFeed.Valid(new long[33], new byte[33], Array.Empty<byte>()), "more regions than one request asks");
    }

    static void FeedChoosesAndLearns(Check c)
    {
        var memory = new LodClimateMemory();
        var feed = new LodClimateFeed();
        var loads = new List<long>();
        // The client holds region (1,1) itself; the window covers regions 0..3 in both axes.
        System.Func<int, int, bool> holds = (x, z) => x / 512 == 1 && z / 512 == 1;
        LodClimateFeed.Inputs Input(long now) => new(memory, 0, 0, 32, 600, 600, holds, loads.Add, now);

        long[] first = feed.Pass(Input(0), Array.Empty<AssistClimateReply>());
        c.Eq(0, first.Length, "nothing is asked before the store has answered for the patch");
        c.Eq(1, loads.Count, "the patch is asked of the store once");
        c.False(memory.NeedsLoad(loads[0]), "and not again while that load is pending");
        memory.AcceptEmpty(loads[0]);

        long[] asked = feed.Pass(Input(1000), Array.Empty<AssistClimateReply>());
        c.Eq(15, asked.Length, "every region in the window but the one the client holds");
        c.False(asked.Contains(LodAssist.ClimateRegionKey(1, 1)), "the client's own region is not asked for");
        c.True(asked[0] == LodAssist.ClimateRegionKey(1, 0) || asked[0] == LodAssist.ClimateRegionKey(0, 1),
            "nearest first: a neighbour of the camera's region");
        c.Eq(LodAssist.ClimateRegionKey(3, 3), asked[^1], "and the far corner last");
        c.Eq(0, feed.Pass(Input(2000), Array.Empty<AssistClimateReply>()).Length, "one request in flight at a time");

        // Cell (0,0) is already known; the client reads nothing in region (0,0).
        memory.Learn(0, 0, 200, 201);
        byte[] cells = new byte[128];
        for (int i = 0; i < 64; i++) { cells[2 * i] = 50; cells[2 * i + 1] = 60; }
        long r00 = LodAssist.ClimateRegionKey(0, 0);
        long r20 = LodAssist.ClimateRegionKey(2, 0);
        long r30 = LodAssist.ClimateRegionKey(3, 0);
        var reply = new AssistClimateReply
        {
            Regions = new[] { r00, r20, r30 },
            Status = new[] { AssistClimateReply.Known, AssistClimateReply.NotYet, AssistClimateReply.Unknown },
            Cells = cells,
        };
        feed.Take(Input(3000), reply);
        c.True(memory.TryGet(0, 0, out byte t0, out byte r0) && t0 == 200 && r0 == 201, "a cell the memory held is kept");
        c.True(memory.TryGet(7, 7, out byte t1, out byte r1) && t1 == LodClimateFeed.ClientTemperature(50) && r1 == 60,
            "an unknown cell takes the server's answer, read as the client reads its own");
        c.Eq(63, feed.CellsLearned, "63 new cells from that region");

        var stray = new AssistClimateReply { Regions = new[] { LodAssist.ClimateRegionKey(9, 9) }, Status = new[] { AssistClimateReply.Unknown } };
        feed.Take(Input(3000), stray);
        c.Eq(1, feed.RepliesRejected, "a reply for a region nobody asked for is refused");

        // The rest of the request times out; then region (2,0) waits out its retry, (3,0) never returns.
        long[] later = feed.Pass(Input(3000 + LodClimateFeed.ReplyTimeoutMs + 1), Array.Empty<AssistClimateReply>());
        c.False(later.Contains(r00), "a region learned whole is not asked again");
        c.False(later.Contains(r20), "a 'not yet' region waits");
        c.False(later.Contains(r30), "an unknown region is not asked again this session");
        feed.Take(Input(20000), new AssistClimateReply
        {
            Regions = later, Status = later.Select(_ => AssistClimateReply.Unknown).ToArray(),
        });
        long[] retried = feed.Pass(Input(3000 + LodClimateFeed.RetryMs + 1), Array.Empty<AssistClimateReply>());
        c.True(retried.Contains(r20), "a 'not yet' region is asked again after the retry wait");
    }

    static void MemoryMergesStoredUnderLearned(Check c)
    {
        var stored = new LodClimateMemory();
        stored.Learn(0, 0, 10, 11);
        stored.Learn(1, 0, 12, 13);
        long key = LodClimateMemory.PatchKey(0, 0);
        byte[] blob = stored.Encode(key)!;

        var memory = new LodClimateMemory();
        c.True(memory.NeedsLoad(key), "a patch not yet loaded is asked for");
        memory.Learn(0, 0, 99, 98);
        c.False(memory.IsLoaded(key), "learning a cell does not count as loading the patch");
        memory.Accept(key, blob);
        c.True(memory.IsLoaded(key), "the store's answer does");
        c.True(memory.TryGet(0, 0, out byte t0, out byte r0) && t0 == 99 && r0 == 98, "a cell learned first stays");
        c.True(memory.TryGet(1, 0, out byte t1, out byte r1) && t1 == 12 && r1 == 13, "a stored cell fills the rest");
        c.False(memory.NeedsLoad(key), "a loaded patch is not asked for again");
    }

    static void GenerationTrust(Check c)
    {
        c.False(LodClimateServer.GenerationTrusted(2, 0), "two matches are not enough");
        c.True(LodClimateServer.GenerationTrusted(3, 0), "three matches with none differing are");
        c.True(LodClimateServer.GenerationTrusted(8, 2), "an old region or two from another generator is tolerated");
        c.False(LodClimateServer.GenerationTrusted(4, 2), "but not many");
        c.True(LodClimateServer.GenerationRefused(0, 3), "a generator that reproduces nothing is refused");
        c.False(LodClimateServer.GenerationRefused(12, 3), "one that mostly matches is not");
    }

    static void StandInRegion(Check c)
    {
        var map = new IntDataMap2D { Data = new int[4], Size = 2 };
        IMapRegion? region = null;
        c.NoThrow(() => region = LodClimateServer.ClimateOnlyRegion.For(map), "the stand-in region can be made");
        c.True(ReferenceEquals(region?.ClimateMap, map), "it answers its climate map");
        bool refused = false;
        try { _ = region!.LandformMap; } catch (NotSupportedException) { refused = true; }
        c.True(refused, "and refuses anything else rather than invent it");
    }

    static T RoundTrip<T>(T value)
    {
        using var buffer = new MemoryStream();
        Serializer.Serialize(buffer, value);
        buffer.Position = 0;
        return Serializer.Deserialize<T>(buffer);
    }
}
