namespace VintageHorizons.Checks;

/// <summary>
/// The game-tick install fallback. Frames own ready-load installs while they pump (or yield);
/// the tick takes over only once no frame pump has run or yielded for the fallback window, so
/// back-to-back catch-up ticks after a long frame can never pull a cold install onto the tick.
/// </summary>
public static class TickAllowanceChecks
{
    public static void Run(Check c)
    {
        CatchUpTicksCannotHijackInstalls(c);
        HitchTickAfterPumpSkipsViaLatch(c);
    }

    /// <summary>
    /// A 300 ms hitch frame right after a pump pushes the clock past the window, but the very next
    /// tick still skips via the one-shot latch; only the following tick with no pump falls back.
    /// </summary>
    static void HitchTickAfterPumpSkipsViaLatch(Check c)
    {
        var api = LoadingCorrectnessChecks.CheckBlockApi.Create((10, "game:rock-granite"));
        var pipeline = new LodPipeline(api, new CaptureLogger(), (_, _, _, _) => (0, 0),
            tintSlotFor: _ => (byte)1, stableColorFor: _ => 0x00111111);
        long nowMs = 1000;
        pipeline.FrameInstallPumpClockMs = () => nowMs;

        using var store = new LodStore(new CaptureLogger());
        long key = LodWorld.SectionKey(0, 40, 3);
        var section = Deferred();
        using var storage = new LodStorageThread(store, _ => { });
        storage.SetLoader(_ => section);
        pipeline.AttachStorageForChecks(store, storage);

        pipeline.PumpReadyLoadInstalls(LodFrameLoadingBudget.DefaultInstallMaxBytes,
            LodFrameLoadingBudget.DefaultInstallMaxMilliseconds, LodFrameLoadingBudget.DefaultInstallMaxItems);
        storage.RequestLoad(key);
        WaitForResults(storage, 1);

        nowMs = 1300;
        c.False(pipeline.TickInstallFallbackAllowed, "hitch: the latch holds the tick off even past the window");
        pipeline.Tick(scheduleLiveCaptures: false);
        c.Eq(1, storage.PendingLoadResults, "hitch: the tick right after a pump skips via the one-shot latch");
        c.False(pipeline.World.Sections.ContainsKey(key), "hitch: nothing installed on the latch tick");
        c.True(pipeline.TickInstallFallbackAllowed, "hitch: the first tick consumed the latch after the window expired");

        nowMs = 1350;
        c.True(pipeline.TickInstallFallbackAllowed, "hitch: latch consumed and window lapsed");
        pipeline.Tick(scheduleLiveCaptures: false);
        c.True(pipeline.World.Sections.ContainsKey(key), "hitch: the next tick with no pump runs the fallback");
        c.Eq(0, storage.PendingLoadResults, "hitch: the fallback drains the queue");
    }

    static LodSection Deferred()
    {
        var s = new LodSection();
        s.FindOrAddPaletteEntry(blockId: 0, color: 0, flags: 0, tintSlot: 0);
        s.SetColumn(0, new[] { LodSection.PackRun(0, 10, 0) });
        s.PendingPaletteCodes = new[] { "game:rock-granite" };
        return s;
    }

    static void WaitForResults(LodStorageThread storage, int count)
    {
        if (!SpinWait.SpinUntil(() => storage.PendingLoadResults == count, 5000))
            throw new TimeoutException($"tick fallback fixture: expected {count} queued results");
    }

    static void CatchUpTicksCannotHijackInstalls(Check c)
    {
        var api = LoadingCorrectnessChecks.CheckBlockApi.Create((10, "game:rock-granite"));
        var pipeline = new LodPipeline(api, new CaptureLogger(), (_, _, _, _) => (0, 0),
            tintSlotFor: _ => (byte)1, stableColorFor: _ => 0x00111111);
        long nowMs = 10_000;
        pipeline.FrameInstallPumpClockMs = () => nowMs;

        using var store = new LodStore(new CaptureLogger());
        var sections = new Dictionary<long, LodSection>();
        long[] keys = new long[6];
        for (int i = 0; i < keys.Length; i++)
        {
            keys[i] = LodWorld.SectionKey(0, 20 + i, 3);
            sections[keys[i]] = Deferred();
        }
        using var storage = new LodStorageThread(store, _ => { });
        storage.SetLoader(key => sections[key]);
        pipeline.AttachStorageForChecks(store, storage);

        // Never pumped: a headless or never-rendered client installs on the tick at once.
        c.True(pipeline.TickInstallFallbackAllowed, "tick guard: with no frame pump yet the fallback is allowed");
        storage.RequestLoad(keys[0]);
        WaitForResults(storage, 1);
        pipeline.Tick(scheduleLiveCaptures: false);
        c.True(pipeline.World.Sections.ContainsKey(keys[0]), "tick guard: the first tick installs when no frame has pumped");

        // A frame pump ran (here with nothing ready); two catch-up ticks right behind it hold off.
        pipeline.PumpReadyLoadInstalls(LodFrameLoadingBudget.DefaultInstallMaxBytes,
            LodFrameLoadingBudget.DefaultInstallMaxMilliseconds, LodFrameLoadingBudget.DefaultInstallMaxItems);
        storage.RequestLoad(keys[1]);
        storage.RequestLoad(keys[2]);
        WaitForResults(storage, 2);
        pipeline.Tick(scheduleLiveCaptures: false);
        nowMs += 1;
        pipeline.Tick(scheduleLiveCaptures: false);
        c.Eq(2, storage.PendingLoadResults, "tick guard: back-to-back catch-up ticks after a frame pump install nothing");
        nowMs += LodPipeline.FrameInstallPumpFallbackMs - 1;
        pipeline.Tick(scheduleLiveCaptures: false);
        c.Eq(2, storage.PendingLoadResults, "tick guard: still nothing at exactly the fallback window");
        c.False(pipeline.World.Sections.ContainsKey(keys[1]), "tick guard: the frame keeps ownership inside the window");

        // Frames stopped (minimized, paused): past the window the tick takes over cleanly.
        nowMs += 1;
        c.True(pipeline.TickInstallFallbackAllowed, "tick guard: past the window the fallback is allowed again");
        pipeline.Tick(scheduleLiveCaptures: false);
        c.True(pipeline.World.Sections.ContainsKey(keys[1]) && pipeline.World.Sections.ContainsKey(keys[2]),
            "tick guard: once frames stop pumping the tick installs the waiting sections");
        c.Eq(0, storage.PendingLoadResults, "tick guard: and drains the queue");

        // A deliberate frame yield (overrun debt) holds the tick off the same way.
        pipeline.MarkFrameInstallPumpSkipped();
        storage.RequestLoad(keys[3]);
        WaitForResults(storage, 1);
        pipeline.Tick(scheduleLiveCaptures: false);
        nowMs += 50;
        pipeline.Tick(scheduleLiveCaptures: false);
        nowMs += 50;
        pipeline.Tick(scheduleLiveCaptures: false);
        c.Eq(1, storage.PendingLoadResults, "tick guard: catch-up ticks after a frame yield install nothing");

        // Yields repeated each frame keep refreshing ownership, however many ticks pass.
        for (int frame = 0; frame < 10; frame++)
        {
            nowMs += 100;
            pipeline.MarkFrameInstallPumpSkipped();
            pipeline.Tick(scheduleLiveCaptures: false);
        }
        c.Eq(1, storage.PendingLoadResults, "tick guard: a frame that keeps yielding keeps ownership");

        nowMs += LodPipeline.FrameInstallPumpFallbackMs + 1;
        pipeline.Tick(scheduleLiveCaptures: false);
        c.True(pipeline.World.Sections.ContainsKey(keys[3]), "tick guard: after the yields stop the tick resumes installs");
    }
}
