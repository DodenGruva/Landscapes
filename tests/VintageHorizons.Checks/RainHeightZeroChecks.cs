using System.Reflection;
using Vintagestory.API.Common;
using Func3 = System.Func<int, int, int, bool>;
using VintageHorizons.Net;

namespace VintageHorizons.Checks;

/// <summary>
/// Columns whose rain height is 0: genuinely empty air (captured as a zero-run column) versus
/// terrain the rain map failed to see (recovered by scanning the stack) versus an incomplete
/// stack (never taken for air). Also the downstream round trip of a zero-run captured column.
/// </summary>
public static class RainHeightZeroChecks
{
    const int Rock = 1, Water = 2;
    const int Grid = 32;

    public static void Run(Check c)
    {
        AllAir(c);
        MixedPartialZero(c);
        HiddenTerrain(c);
        IncompleteLiveStack(c);
        DisposedMidScanPreservesTerrain(c);
        RoundTrip(c);
    }

    // ---- fixtures ----

    static LodDecodedLayer Layer(int id, Func3 at)
    {
        var planes = new int[LodDecodedLayer.PlaneInts];
        for (int y = 0; y < 32; y++)
        for (int z = 0; z < 32; z++)
        for (int x = 0; x < 32; x++)
        {
            if (!at(x, y, z)) continue;
            int i = (y * 32 + z) * 32 + x;
            planes[i >> 5] |= 1 << (i & 31);
        }
        return new LodDecodedLayer(new[] { 0, id }, 1, planes);
    }

    /// <summary>Two vertical chunks (y 0..63); solid/fluid are asked with the world y.</summary>
    static LodDecodedColumn Column(Func3 solid, Func3 fluid,
        System.Func<int, int, int> rain, int cx = 0, int cz = 0)
    {
        var chunks = new LodDecodedChunk[2];
        for (int cy = 0; cy < 2; cy++)
        {
            int baseY = cy * 32;
            LodDecodedLayer? blocks = Layer(Rock, (x, y, z) => solid(x, baseY + y, z));
            LodDecodedLayer? fluids = Layer(Water, (x, y, z) => fluid(x, baseY + y, z));
            chunks[cy] = new LodDecodedChunk
            {
                Blocks = HasAny(blocks) ? blocks : null,
                Fluids = HasAny(fluids) ? fluids : null,
            };
        }
        var rainMap = new ushort[32 * 32];
        for (int z = 0; z < 32; z++)
        for (int x = 0; x < 32; x++)
            rainMap[z * 32 + x] = (ushort)rain(x, z);
        return new LodDecodedColumn { Cx = cx, Cz = cz, ChunksY = 2, RainHeights = rainMap, Chunks = chunks };
    }

    static bool HasAny(LodDecodedLayer layer)
    {
        for (int i = 0; i < 32768; i++) if (layer.Get(i) != 0) return true;
        return false;
    }

    static ulong[]?[] Runs(CaptureResult result) => result.RunsByColumn;

    static ulong[]? ColumnOf(CaptureResult r, int x, int z) => r.RunsByColumn[LodSection.ColumnIndex(x, z)];

    static bool Complete(CaptureResult r)
    {
        for (int z = 0; z < 32; z++)
        for (int x = 0; x < 32; x++)
            if (ColumnOf(r, x, z) == null) return false;
        return true;
    }

    static LodPipeline NewPipeline() => new(DirectImportChecks.TestApi.Create(null), new CaptureLogger(), (_, _, _, _) => (0, 0))
    {
        TrackLiveOwnership = true,
    };

    static void ApplyImport(LodPipeline pipeline, CaptureResult result)
    {
        pipeline.ApplyDirectImportGroup(result.SectionKey, new[] { result },
            new[] { new LodColumnClaim(result.Cx, result.Cz, 1, 1) });
    }

    // ---- tests ----

    static void AllAir(Check c)
    {
        LodDecodedColumn col = Column((_, _, _) => false, (_, _, _) => false, (_, _) => 0);
        CaptureResult? result = LodWorker.Capture(SavegameDecoderChecks.ImportJob(col));
        c.True(result != null, "all-air: a Done column with rain height 0 everywhere captures");
        if (result == null) return;
        c.True(Complete(result), "all-air: coverage is complete");
        int empty = 0;
        for (int z = 0; z < 32; z++)
        for (int x = 0; x < 32; x++)
            if (ColumnOf(result, x, z) is { Length: 0 }) empty++;
        c.Eq(1024, empty, "all-air: every column is a zero-run column");
        c.True(result.BlockLight == null, "all-air: no light was read for empty columns");

        LodPipeline pipeline = NewPipeline();
        ApplyImport(pipeline, result);
        LodSection section = pipeline.World.Sections[LodWorld.SectionKey(0, 0, 0)];
        bool all = true, covered = false;
        for (int z = 0; z < 32; z++)
        for (int x = 0; x < 32; x++)
        {
            int i = LodSection.ColumnIndex(x, z);
            all &= section.Captured[i] && section.IsSnowStateObserved(i);
            covered |= section.IsSnowCovered(i);
        }
        c.True(all, "all-air: Captured and snow-state observed on every column");
        c.False(covered, "all-air: no column is snow covered");
        c.True(LodWorldGenSections.HasAuthoritativeColumns(section, 0, 0), "all-air: HasAuthoritativeColumns");
    }

    static void MixedPartialZero(Check c)
    {
        LodDecodedColumn col = Column((x, y, _) => x < 16 && y >= 1 && y <= 40, (_, _, _) => false,
            (x, _) => x < 16 ? 40 : 0);
        CaptureResult? r = LodWorker.Capture(SavegameDecoderChecks.ImportJob(col));
        c.True(r != null && Complete(r), "mixed: terrain and empty columns give complete coverage");
        if (r == null) return;
        c.True(ColumnOf(r, 3, 5)!.SequenceEqual(new[] { LodSection.PackRun(Rock, 41, 1) }),
            "mixed: a terrain column keeps its run");
        c.Eq(0, ColumnOf(r, 20, 5)!.Length, "mixed: an air column is a zero-run column");
    }

    static void HiddenTerrain(Check c)
    {
        // rain height 0 everywhere, though blocks stand: solid, fluid-only, and a y == 0 floor.
        LodDecodedColumn col = Column(
            (x, y, _) => (x < 8 && y >= 1 && y <= 30) || (x >= 16 && x < 24 && y == 0),
            (x, y, _) => x >= 8 && x < 16 && y >= 20 && y <= 25,
            (_, _) => 0);
        CaptureResult? r = LodWorker.Capture(SavegameDecoderChecks.ImportJob(col));
        c.True(r != null && Complete(r), "hidden: coverage is complete");
        if (r == null) return;
        c.True(ColumnOf(r, 2, 2)!.SequenceEqual(new[] { LodSection.PackRun(Rock, 31, 1) }),
            "hidden: solid terrain under rain height 0 is recovered");
        c.True(ColumnOf(r, 10, 2)!.SequenceEqual(new[] { LodSection.PackRun(Water, 26, 20) }),
            "hidden: fluid-only terrain is recovered");
        c.Eq(0, ColumnOf(r, 18, 2)!.Length, "hidden: a y == 0-only block still produces no run");
    }

    static void IncompleteLiveStack(Check c)
    {
        var chunks = new IWorldChunk?[]
        {
            ReedCaptureChecks.LayeredChunk.Create(0, (_, y) => y >= 1 && y <= 20 ? Rock : 0, (_, _) => 0),
            null,
        };
        CaptureResult? r = LodWorker.Capture(new CaptureJob
        {
            Epoch = 1,
            SnowStateObserved = true,
            Chunks = chunks,
            RainMap = new ushort[32 * 32],
        });
        c.True(r == null, "incomplete live stack: nothing is marked empty or captured");

        var full = new IWorldChunk?[]
        {
            ReedCaptureChecks.LayeredChunk.Create(0, (_, y) => y >= 1 && y <= 20 ? Rock : 0, (_, _) => 0),
            ReedCaptureChecks.LayeredChunk.Create(1, (_, _) => 0, (_, _) => 0),
        };
        r = LodWorker.Capture(new CaptureJob
        {
            Epoch = 1, SnowStateObserved = true, Chunks = full, RainMap = new ushort[32 * 32],
        });
        c.True(r != null && ColumnOf(r, 0, 0)!.SequenceEqual(new[] { LodSection.PackRun(Rock, 21, 1) }),
            "complete live stack: hidden terrain under rain height 0 is recovered");
    }

    static void DisposedMidScanPreservesTerrain(Check c)
    {
        // A: last chunk disposes (Disposed = true, Empty = true, returning air) mid-scan during block read.
        (IWorldChunk topA, _) = DisposingChunk.Create(1, empty: true);
        (IWorldChunk botA, DisposingChunk botProxyA) = DisposingChunk.Create(0, empty: false);
        botProxyA.OnBlockRead = (_, _, _) => { botProxyA.Disposed = true; botProxyA.Empty = true; };
        CaptureResult? rA = LodWorker.Capture(new CaptureJob
        {
            Epoch = 1, SnowStateObserved = true, Chunks = new[] { botA, topA }, RainMap = new ushort[32 * 32],
        });
        c.True(rA == null, "disposed mid-scan (block read): never declared empty air");

        // B: chunk disposes between the !Disposed check and reading chunk.Empty.
        (IWorldChunk topB, _) = DisposingChunk.Create(1, empty: true);
        (IWorldChunk botB, DisposingChunk botProxyB) = DisposingChunk.Create(0, empty: false);
        botProxyB.OnEmptyRead = () => { botProxyB.Disposed = true; botProxyB.Empty = true; };
        CaptureResult? rB = LodWorker.Capture(new CaptureJob
        {
            Epoch = 1, SnowStateObserved = true, Chunks = new[] { botB, topB }, RainMap = new ushort[32 * 32],
        });
        c.True(rB == null, "disposed mid-scan (Empty read): never declared empty air");

        // C: upper chunk disposes while the lower chunk is scanning all-air (caught by post-scan re-check).
        (IWorldChunk topC, DisposingChunk topProxyC) = DisposingChunk.Create(1, empty: true);
        (IWorldChunk botC, DisposingChunk botProxyC) = DisposingChunk.Create(0, empty: false);
        botProxyC.OnBlockRead = (_, _, _) => { topProxyC.Disposed = true; topProxyC.Empty = true; };
        CaptureResult? rC = LodWorker.Capture(new CaptureJob
        {
            Epoch = 1, SnowStateObserved = true, Chunks = new[] { botC, topC }, RainMap = new ushort[32 * 32],
        });
        c.True(rC == null, "disposed mid-scan (upper chunk): post-scan check prevents empty-air claim");

        // D: mixed live capture where (0,0) captures normally before (1,0) hits disposal on the last chunk;
        // applying the partial capture to a pipeline must leave cached terrain at (1,0) intact.
        LodPipeline pipeline = NewPipeline();
        LodDecodedColumn seeded = Column((_, y, _) => y >= 1 && y <= 25, (_, _, _) => false, (_, _) => 25);
        ApplyImport(pipeline, LodWorker.Capture(SavegameDecoderChecks.ImportJob(seeded))!);
        long key = LodWorld.SectionKey(0, 0, 0);
        int col1 = LodSection.ColumnIndex(1, 0);
        ulong[] beforeRuns = pipeline.World.Sections[key].ColumnRuns(col1).ToArray();
        c.Eq(1, beforeRuns.Length, "disposed mid-scan: seeded terrain is present at (1,0)");

        (IWorldChunk topD, _) = DisposingChunk.Create(1, empty: true);
        (IWorldChunk botD, DisposingChunk botProxyD) = DisposingChunk.Create(0, empty: false,
            solidAt: (lx, y) => lx == 0 && y >= 1 && y <= 20 ? Rock : 0);
        botProxyD.OnBlockRead = (lx, _, _) =>
        {
            if (lx == 1) { botProxyD.Disposed = true; botProxyD.Empty = true; }
        };
        var rainD = new ushort[32 * 32];
        rainD[0] = 20; // (0,0) has rain height 20; (1,0) has rain height 0 and triggers disposal mid-scan.
        CaptureResult? rD = LodWorker.Capture(new CaptureJob
        {
            Cx = 0,
            Cz = 0,
            Epoch = pipeline.WorldEpoch,
            SnowStateObserved = true,
            Chunks = new[] { botD, topD },
            RainMap = rainD,
        });
        c.True(rD != null, "disposed mid-scan: earlier column (0,0) still yields a live capture");
        if (rD == null) return;
        c.True(ColumnOf(rD, 0, 0) != null, "disposed mid-scan: (0,0) captured normally");
        c.True(ColumnOf(rD, 1, 0) == null, "disposed mid-scan: (1,0) stays null rather than empty air");

        MethodInfo apply = typeof(LodPipeline).GetMethod("ApplyOneCaptureResult", BindingFlags.NonPublic | BindingFlags.Instance)!;
        apply.Invoke(pipeline, new object[] { rD });
        LodSection after = pipeline.World.Sections[key];
        c.True(after.ColumnRuns(col1).SequenceEqual(beforeRuns),
            "disposed mid-scan: existing cached terrain at (1,0) survives the partial live capture");
        pipeline.Dispose();
    }

    public class DisposingChunk : DispatchProxy
    {
        int chunkY;
        System.Func<int, int, int>? solidAt;
        public bool Disposed;
        public bool Empty;
        public Action? OnEmptyRead;
        public Action<int, int, int>? OnBlockRead;

        public static (IWorldChunk Chunk, DisposingChunk Control) Create(int chunkY, bool empty,
            System.Func<int, int, int>? solidAt = null)
        {
            IWorldChunk chunk = DispatchProxy.Create<IWorldChunk, DisposingChunk>();
            var proxy = (DisposingChunk)(object)chunk;
            proxy.chunkY = chunkY;
            proxy.Empty = empty;
            proxy.solidAt = solidAt ?? ((_, _) => 0);
            return (chunk, proxy);
        }

        int Read(int index)
        {
            int lx = index % 32, lz = (index / 32) % 32, y = chunkY * 32 + index / (32 * 32);
            OnBlockRead?.Invoke(lx, y, lz);
            return Disposed ? 0 : solidAt!(lx, y);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(IWorldChunk.UnpackAndReadBlock) => Read((int)args![0]!),
            nameof(IWorldChunk.Unpack_AndReadLight) => ChiselStandInChecks.ProxyChunk.NoLight(args!),
            "get_" + nameof(IWorldChunk.Disposed) => Disposed,
            "get_" + nameof(IWorldChunk.Empty) => ReadEmpty(),
            _ => throw new NotSupportedException("capture reached for IWorldChunk." + targetMethod?.Name),
        };

        bool ReadEmpty()
        {
            OnEmptyRead?.Invoke();
            return Empty;
        }
    }

    static void RoundTrip(Check c)
    {
        LodDecodedColumn terrain = Column((x, y, _) => x < 16 && y >= 1 && y <= 40, (_, _, _) => false,
            (x, _) => x < 16 ? 40 : 0);
        LodPipeline pipeline = NewPipeline();
        ApplyImport(pipeline, LodWorker.Capture(SavegameDecoderChecks.ImportJob(terrain))!);
        long key = LodWorld.SectionKey(0, 0, 0);
        LodSection section = pipeline.World.Sections[key];
        int empty = LodSection.ColumnIndex(20, 5), solid = LodSection.ColumnIndex(3, 5);
        c.True(section.Captured[empty] && section.ColumnRuns(empty).Length == 0, "round trip: empty column held");
        c.Eq(1, section.ColumnRuns(solid).Length, "round trip: terrain column held");

        foreach (bool v5 in new[] { false, true })
        {
            string tag = v5 ? "v5" : "v4";
            LodSaveSnapshot snap = Fixtures.Snapshot(section);
            byte[]? blob = v5 ? LodStore.SerializeV5(snap) : LodStore.SerializeV4(snap);
            c.True(blob != null, tag + ": serializes");
            LodSection? back = blob == null ? null : new LodStore(null!).DeserializeForeign(blob, null);
            c.True(back != null && back.Captured[empty] && back.ColumnRuns(empty).Length == 0
                    && back.ColumnRuns(solid).SequenceEqual(section.ColumnRuns(solid).ToArray())
                    && back.IsSnowStateObserved(empty),
                tag + ": empty and terrain columns survive the store");
        }

        // Mip: the four-quadrant parent still gets terrain from the section with empty columns.
        var parent = new LodSection();
        LodMip.DownsampleIntoParent(section, parent, 0, 0);
        c.True(parent.Captured[LodSection.ColumnIndex(0, 0)], "mip: a terrain-bearing parent column is captured");

        // Mesher: builds without throwing and draws something for the terrain half.
        var count = section.Palette.Count;
        var snapshot = new SectionSnapshot
        {
            Runs = (ulong[])section.Runs.Clone(),
            ColumnStart = (int[])section.ColumnStart.Clone(),
            Captured = (bool[])section.Captured.Clone(),
            PaletteColors = section.Palette.Select(p => p.Color).ToArray(),
            PaletteFlags = section.Palette.Select(p => p.Flags).ToArray(),
            PaletteTintSlots = new byte[count],
            PaletteTextureSlots = new ushort[count],
        };
        MeshResult mesh = LodMesher.BuildMesh(new MeshJob
        {
            Key = key, Self = snapshot, Neighbors = new SectionSnapshot?[8],
        });
        c.True(mesh.VertexCount > 0, "mesh: the terrain half draws");

        // Reloading an all-air capture over stored terrain clears the old runs, still authoritative.
        LodDecodedColumn air = Column((_, _, _) => false, (_, _, _) => false, (_, _) => 0);
        ApplyImport(pipeline, LodWorker.Capture(SavegameDecoderChecks.ImportJob(air))!);
        section = pipeline.World.Sections[key];
        c.Eq(0, section.ColumnRuns(solid).Length, "reload: the old terrain runs are cleared");
        c.True(LodWorldGenSections.HasAuthoritativeColumns(section, 0, 0), "reload: still authoritative");
    }
}
