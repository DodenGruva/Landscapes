using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using HarmonyLib;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.Client;
using Vintagestory.Client.NoObf;

namespace VintageHorizons;

/// <summary>A short opt-in capture of frame intervals, the engine CPU profiler, and GPU spans.
/// CPU and GPU clocks are separate. Both are attached to the frame that submitted the work.</summary>
internal sealed class LodFrameCapture(
    ICoreClientAPI api,
    ILogger logger,
    Func<LodTerrainRenderer.WaterCaptureSnapshot>? waterDiagnostics = null,
    Func<LodTerrainRenderer.TaaCaptureSnapshot>? taaDiagnostics = null)
{
    const string PatchId = "dodenslandscapes.framecapture";
    const int MaxFrames = 8192;
    static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;
    static readonly IReadOnlyDictionary<EnumRenderStage, string> StageNames =
        Enum.GetValues<EnumRenderStage>().Distinct().ToDictionary(stage => stage, stage => $"stage:{stage}");
    static readonly Dictionary<MethodBase, string> PassNames = new();
    static LodFrameCapture? active;
    static bool hooksInstalled;

    struct Frame
    {
        public long Started;
        public long? ProfileStart;
        public float IntervalMs;
        public float ProfilerIntervalMs;
        public float ProfiledMs;
        public float[]? Cpu;
        public float PollMs;
        public float StampMs;
        public LodFrameGpuQueries.Span[]? Gpu;
        public long GpuReadFrame;
        public bool HasTaa;
        public string? TaaVariant;
        public int TaaWidth;
        public int TaaHeight;
        public bool TaaActive;
        public bool TaaResolved;
        public long TaaResets;
        public long TaaPhase;
    }

    sealed class Run(string path, DateTimeOffset utc, int seconds, bool gpu, FrameProfilerUtil profiler)
    {
        public readonly string Path = path;
        public readonly DateTimeOffset Utc = utc;
        public readonly TimeSpan Duration = TimeSpan.FromSeconds(seconds);
        public readonly bool GpuRequested = gpu;
        public readonly FrameProfilerUtil Profiler = profiler;
        public readonly int Thread = Environment.CurrentManagedThreadId;
        public readonly Frame[] Frames = new Frame[MaxFrames];
        public readonly List<string> CpuNames = [];
        public readonly Dictionary<long, int> ProfileFrames = new(MaxFrames);
        public LodFrameGpuQueries? Queries = gpu ? new LodFrameGpuQueries(new LodOpenGlTimerApi()) : null;
        public string? GpuError;
        public int LostGpuFrames;
        public int LostGpuSpans;
        public int OmittedGpuSpans;
        public int PendingGpuFrames;
        public int Count;
        public int Writing = -1;
        public long Sequence;
        public long TailStart;
        public string? StopReason;
        public ProfileEntryRange? PreviousRoot;
        public LodTerrainRenderer.WaterCaptureSnapshot? WaterStart;
        public LodTerrainRenderer.WaterCaptureSnapshot? WaterEnd;
        public LodTerrainRenderer.TaaCaptureSnapshot? TaaStart;
        public LodTerrainRenderer.TaaCaptureSnapshot? TaaEnd;
    }

    Run? run;
    Task? writer;
    string? lastPath;

    internal static bool IsRecording => active?.run is { Writing: >= 0 };

    internal string Start(int seconds, bool gpu, bool hitchEnabled)
    {
        if (run != null) return Status();
        if (writer is { IsCompleted: false }) return "The previous frame capture is still saving.";
        if (!hitchEnabled || api.World.FrameProfiler is not { } profiler)
            return "Frame capture needs the hitch recorder. Use .dlhitch on first.";
        try
        {
            InstallHooks();
            var now = DateTimeOffset.UtcNow;
            string directory = api.GetOrCreateDataPath("Doden's Landscapes/frame-captures");
            string filename = $"frames-{now.ToString("yyyyMMdd-HHmmss-fffffff", CultureInfo.InvariantCulture)}Z.json";
            run = new Run(Path.Combine(directory, filename), now, seconds, gpu, profiler)
            {
                WaterStart = waterDiagnostics?.Invoke(),
                TaaStart = taaDiagnostics?.Invoke(),
            };
            active = this;
            return $"Recording frames for {seconds}s ({(gpu ? "CPU + GPU" : "CPU only")}). Use .dlframe stop to finish early.";
        }
        catch (Exception error)
        {
            return "Frame capture could not start. " + error.Message;
        }
    }

    internal string Status()
    {
        if (run is { } current)
            return current.StopReason == null
                ? $"Recording frames ({current.Count} so far)."
                : $"Finishing the capture ({current.Count} frames).";
        if (writer is { IsCompleted: false }) return "Saving the frame capture.";
        return lastPath == null ? "No frame capture in progress." : "Most recent frame capture " + lastPath;
    }

    internal string Stop()
    {
        if (run == null) return Status();
        run.StopReason ??= "stopped by player";
        return Status();
    }

    internal void Close(string reason)
    {
        if (run is not { } current) return;
        if (current.Thread == Environment.CurrentManagedThreadId)
        {
            Finish(current, reason);
            return;
        }
        // An abnormal shutdown can call mod disposal from a thread without the GL context.
        if (ReferenceEquals(active, this)) active = null;
        run = null;
    }

    void OpenFrame(Run current)
    {
        long now = Stopwatch.GetTimestamp();
        current.Sequence++;
        if (current.Count > 0)
        {
            ref Frame previous = ref current.Frames[current.Count - 1];
            if (previous.IntervalMs == 0)
                previous.IntervalMs = (float)((now - previous.Started) * MsPerTick);
        }
        if (current.Count == MaxFrames) current.StopReason ??= "frame limit";
        if (current.Count > 0 && Stopwatch.GetElapsedTime(current.Frames[0].Started, now) >= current.Duration)
            current.StopReason ??= "time limit";

        float pollMs = 0;
        if (current.Queries is { PendingCount: > 0 } queries)
        {
            long read = Stopwatch.GetTimestamp();
            try
            {
                if (queries.TryRead(current.Sequence, out int index, out var samples))
                {
                    current.Frames[index].Gpu = samples;
                    current.Frames[index].GpuReadFrame = current.Sequence;
                }
            }
            catch (Exception error) { StopGpu(current, error); }
            pollMs = (float)Stopwatch.GetElapsedTime(read).TotalMilliseconds;
        }
        if (current.StopReason != null)
        {
            if (current.TailStart == 0)
            {
                current.TailStart = current.Sequence;
                current.WaterEnd ??= waterDiagnostics?.Invoke();
                current.TaaEnd ??= taaDiagnostics?.Invoke();
            }
            long tailFrames = current.Sequence - current.TailStart;
            if ((tailFrames >= 2 && (current.Queries?.PendingCount ?? 0) == 0) || tailFrames >= 20)
                Finish(current, current.StopReason);
            return;
        }

        int writing = current.Count++;
        current.Writing = writing;
        current.PreviousRoot = current.Profiler.PrevRootEntry;
        current.Frames[writing].Started = now;
        current.Frames[writing].PollMs = pollMs;
        current.Queries?.BeginFrame(writing, current.Sequence);
    }

    static void SealFrame(Run current)
    {
        if (current.Writing < 0) return;
        ProfileEntryRange? root = current.Profiler.PrevRootEntry;
        if (root != null && !ReferenceEquals(root, current.PreviousRoot))
        {
            int index = current.Writing;
            current.Frames[index].ProfileStart = root.Start;
            current.ProfileFrames[root.Start] = index;
        }
        current.Queries?.EndFrame();
        current.Writing = -1;
        current.PreviousRoot = null;
    }

    internal static void RecordCpu(long profileStart, double periodMs, double profiledMs,
        List<string> names, double[] phases)
    {
        LodFrameCapture? owner = active;
        if (owner?.run is not { } current || !current.ProfileFrames.Remove(profileStart, out int index)) return;
        try
        {
            while (current.CpuNames.Count < names.Count)
                current.CpuNames.Add(names[current.CpuNames.Count]);
            var values = new float[names.Count];
            for (int i = 0; i < values.Length; i++) values[i] = (float)phases[i];
            ref Frame frame = ref current.Frames[index];
            frame.Cpu = values;
            frame.ProfiledMs = (float)profiledMs;
            frame.ProfilerIntervalMs = (float)periodMs;
        }
        catch (Exception error) { owner.Fail(current, error); }
    }

    void Finish(Run current, string reason)
    {
        if (ReferenceEquals(active, this)) active = null;
        run = null;
        current.WaterEnd ??= waterDiagnostics?.Invoke();
        current.TaaEnd ??= taaDiagnostics?.Invoke();
        StopGpu(current);
        if (current.Count == 0) return;
        writer = Task.Run(() => Save(current, reason));
    }

    void Fail(Run current, Exception error)
    {
        Finish(current, "capture stopped after an error");
        logger.Warning("[Landscapes] Frame capture stopped. {0}", error.Message);
    }

    static void StopGpu(Run current, Exception? error = null)
    {
        if (current.Queries is not { } queries) return;
        current.PendingGpuFrames += queries.PendingCount;
        current.LostGpuFrames += queries.DroppedFrames;
        current.LostGpuSpans += queries.DroppedSpans;
        current.OmittedGpuSpans += queries.OmittedSpans;
        current.GpuError = error?.Message;
        current.Queries = null;
        queries.Dispose();
    }

    void Save(Run current, string reason)
    {
        try
        {
            // Write on a worker and publish only the completed file.
            string partial = current.Path + ".partial";
            using (var stream = new FileStream(partial, FileMode.CreateNew, FileAccess.Write))
                Write(current, reason, stream);
            File.Move(partial, current.Path);
            lastPath = current.Path;
            logger.Notification("[Landscapes] Frame capture saved, {0} frames. {1}", current.Count, current.Path);
            string chatMessage = $"[Landscapes] Frame capture saved ({current.Count} frames).";
            try { api.Event.EnqueueMainThreadTask(() => api.ShowChatMessage(chatMessage), "dlframe-saved"); }
            catch { }
        }
        catch (Exception error)
        {
            logger.Warning("[Landscapes] Frame capture could not be saved. {0}", error.Message);
            string chatError = $"[Landscapes] Frame capture could not be saved: {error.Message}";
            try { api.Event.EnqueueMainThreadTask(() => api.ShowChatMessage(chatError), "dlframe-failed"); }
            catch { }
        }
    }

    static void Write(Run current, string reason, Stream stream)
    {
        using var json = new Utf8JsonWriter(stream);
        json.WriteStartObject();
        json.WriteNumber("format", 1);
        json.WriteString("startedUtc", current.Utc);
        json.WriteString("stopReason", reason);
        json.WriteBoolean("gpuRequested", current.GpuRequested);
        json.WriteNumber("gpuFramesDropped", current.LostGpuFrames);
        json.WriteNumber("gpuSpansDropped", current.LostGpuSpans);
        json.WriteNumber("gpuSpansOmitted", current.OmittedGpuSpans);
        json.WriteNumber("gpuFramesStillPending", current.PendingGpuFrames);
        if (current.GpuError != null) json.WriteString("gpuError", current.GpuError);
        if (current.WaterEnd is { } waterEnd)
        {
            LodTerrainRenderer.WaterCaptureSnapshot waterStart = current.WaterStart ?? waterEnd;
            json.WriteStartObject("waterDiagnostics");
            json.WriteString("depthUniformPath", waterEnd.DepthUniformPath ?? "unavailable");
            json.WriteString("indirectStatus", waterEnd.IndirectStatus ?? "unavailable");
            json.WriteNumber("indirectDepthBatches", waterEnd.IndirectDepthBatches);
            json.WriteNumber("indirectDepthCommands", waterEnd.IndirectDepthCommands);
            json.WriteNumber("indirectOitBatches", waterEnd.IndirectOitBatches);
            json.WriteNumber("indirectOitCommands", waterEnd.IndirectOitCommands);
            json.WriteNumber("indirectMirrorLiveBytes", waterEnd.IndirectMirrorLiveBytes);
            json.WriteNumber("indirectMirrorCommittedBytes", waterEnd.IndirectMirrorCommittedBytes);
            json.WriteNumber("indirectMirrorPages", waterEnd.IndirectMirrorPages);
            json.WriteNumber("candidatesWalkedDelta", waterEnd.CandidatesWalked - waterStart.CandidatesWalked);
            json.WriteNumber("oceanitySkippedOutOfReachDelta", waterEnd.OceanitySkippedOutOfReach - waterStart.OceanitySkippedOutOfReach);
            json.WriteNumber("oceanityLookupsDelta", waterEnd.OceanityLookups - waterStart.OceanityLookups);
            json.WriteNumber("oceanityHitsDelta", waterEnd.OceanityHits - waterStart.OceanityHits);
            json.WriteNumber("oceanityMissesDelta", waterEnd.OceanityMisses - waterStart.OceanityMisses);
            json.WriteNumber("oceanityNoRegionMissesDelta", waterEnd.OceanityNoRegionMisses - waterStart.OceanityNoRegionMisses);
            json.WriteNumber("oceanityEmptyMapMissesDelta", waterEnd.OceanityEmptyMapMisses - waterStart.OceanityEmptyMapMisses);
            json.WriteNumber("oceanityCooldownSuppressedDelta", waterEnd.OceanityCooldownSuppressed - waterStart.OceanityCooldownSuppressed);
            json.WriteNumber("oceanityExceptionsDelta", waterEnd.OceanityExceptions - waterStart.OceanityExceptions);
            json.WriteEndObject();
        }
        if (current.TaaEnd is { } taaEnd)
        {
            LodTerrainRenderer.TaaCaptureSnapshot taaStart = current.TaaStart ?? taaEnd;
            json.WriteStartObject("taaDiagnostics");
            json.WriteBoolean("enabled", taaEnd.Enabled);
            json.WriteString("variantStart", taaStart.Variant ?? "current");
            json.WriteString("variantEnd", taaEnd.Variant ?? "current");
            json.WriteNumber("width", taaEnd.Width);
            json.WriteNumber("height", taaEnd.Height);
            json.WriteNumber("reachNow", taaEnd.ReachNow);
            json.WriteNumber("effectiveSharpen", taaEnd.EffectiveDials.Sharpen);
            json.WriteNumber("effectiveBlend", taaEnd.EffectiveDials.Blend);
            json.WriteNumber("effectiveStill", taaEnd.EffectiveDials.Still);
            json.WriteNumber("effectiveNudge", taaEnd.EffectiveDials.Nudge);
            json.WriteNumber("effectiveNudgeX", taaEnd.EffectiveNudgeX);
            json.WriteNumber("effectiveNudgeY", taaEnd.EffectiveNudgeY);
            json.WriteNumber("effectiveClip", taaEnd.EffectiveDials.Clip);
            json.WriteNumber("framesResolvedDelta", taaEnd.FramesResolved - taaStart.FramesResolved);
            json.WriteNumber("historyResetsDelta", taaEnd.HistoryResets - taaStart.HistoryResets);
            json.WriteString("lastResetReason", taaEnd.LastResetReason ?? "");
            json.WriteString("failure", taaEnd.Failure ?? "");
            json.WriteEndObject();
        }
        json.WriteString("timingNotes", "Times are milliseconds. CPU phase values follow cpuPhaseNames. "
            + "GC is an overlay. GPU spans use a separate clock, can contain submission gaps and can nest. "
            + "gpuReadFrame is the later frame that collected the results. "
            + "A missing sample means unavailable. GPU polling and timestamp submission are CPU overhead.");
        json.WriteStartArray("cpuPhaseNames");
        foreach (string name in current.CpuNames) json.WriteStringValue(name);
        json.WriteEndArray();
        json.WriteStartArray("frames");
        long gpuOrigin = -1;
        for (int i = 0; i < current.Count; i++)
        {
            ref readonly Frame frame = ref current.Frames[i];
            json.WriteStartObject();
            json.WriteNumber("frame", i + 1);
            json.WriteNumber("startMs", (frame.Started - current.Frames[0].Started) * MsPerTick);
            if (frame.IntervalMs > 0) json.WriteNumber("frameMs", frame.IntervalMs);
            if (frame.ProfileStart.HasValue) json.WriteNumber("profileStartTicks", frame.ProfileStart.Value);
            if (frame.Cpu is { } cpu)
            {
                json.WriteNumber("profilerFrameMs", frame.ProfilerIntervalMs);
                json.WriteNumber("profiledMs", frame.ProfiledMs);
                json.WriteStartArray("cpuMs");
                foreach (float value in cpu) json.WriteNumberValue(value);
                json.WriteEndArray();
            }
            if (current.GpuRequested)
            {
                json.WriteNumber("gpuPollCpuMs", frame.PollMs);
                json.WriteNumber("gpuStampCpuMs", frame.StampMs);
            }
            if (frame.Gpu is { } spans)
            {
                json.WriteNumber("gpuReadFrame", frame.GpuReadFrame);
                json.WriteStartArray("gpu");
                foreach (var span in spans)
                {
                    if (gpuOrigin < 0) gpuOrigin = span.BeginNs;
                    json.WriteStartObject();
                    json.WriteString("name", span.Name);
                    json.WriteNumber("startMs", (span.BeginNs - gpuOrigin) / 1e6);
                    json.WriteNumber("ms", (span.EndNs - span.BeginNs) / 1e6);
                    json.WriteEndObject();
                }
                json.WriteEndArray();
            }
            if (frame.HasTaa)
            {
                json.WriteStartObject("taa");
                json.WriteString("variant", frame.TaaVariant ?? "current");
                json.WriteNumber("w", frame.TaaWidth);
                json.WriteNumber("h", frame.TaaHeight);
                json.WriteBoolean("active", frame.TaaActive);
                json.WriteBoolean("resolved", frame.TaaResolved);
                json.WriteNumber("resets", frame.TaaResets);
                json.WriteNumber("phase", frame.TaaPhase);
                json.WriteEndObject();
            }
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WriteEndObject();
    }

    internal readonly struct Scope(LodFrameCapture? owner, int frame, int index)
    {
        public bool IsActive => owner != null;

        public void End()
        {
            if (owner?.run is not { } current || current.Writing != frame) return;
            long start = Stopwatch.GetTimestamp();
            try { current.Queries?.End(index); }
            catch (Exception error) { StopGpu(current, error); }
            current.Frames[frame].StampMs += (float)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
    }

    internal static void RecordTaaFrame(string variant, int width, int height, bool activeThisFrame,
        bool resolved, long resets, long phase)
    {
        LodFrameCapture? owner = active;
        if (owner?.run is not { Writing: >= 0 } current) return;
        ref Frame frame = ref current.Frames[current.Writing];
        frame.HasTaa = true;
        frame.TaaVariant = variant;
        frame.TaaWidth = width;
        frame.TaaHeight = height;
        frame.TaaActive = activeThisFrame;
        frame.TaaResolved = resolved;
        frame.TaaResets = resets;
        frame.TaaPhase = phase;
    }

    internal static Scope BeginGpu(string name)
    {
        LodFrameCapture? owner = active;
        if (owner?.run is not { Writing: >= 0, Queries: { } queries } current) return default;
        int frame = current.Writing;
        long start = Stopwatch.GetTimestamp();
        try
        {
            int index = queries.Begin(name);
            return index >= 0 ? new Scope(owner, frame, index) : default;
        }
        catch (Exception error)
        {
            StopGpu(current, error);
            return default;
        }
        finally { current.Frames[frame].StampMs += (float)Stopwatch.GetElapsedTime(start).TotalMilliseconds; }
    }

    static void FramePrefix()
    {
        LodFrameCapture? owner = active;
        if (owner?.run is not { } current) return;
        try { owner.OpenFrame(current); }
        catch (Exception error) { owner.Fail(current, error); }
    }

    static void FramePostfix()
    {
        LodFrameCapture? owner = active;
        if (owner?.run is not { } current) return;
        try { SealFrame(current); }
        catch (Exception error) { owner.Fail(current, error); }
    }

    static void StagePrefix(EnumRenderStage __0, out LodHitchMarks.Scope __state) =>
        __state = IsRecording && StageNames.TryGetValue(__0, out string? name)
            ? LodHitchMarks.EnterPart("dl:between render passes", name) : default;

    static void PassPrefix(MethodBase __originalMethod, bool __runOriginal, out LodHitchMarks.Scope __state) =>
        __state = IsRecording && __runOriginal && PassNames.TryGetValue(__originalMethod, out string? name)
            ? LodHitchMarks.EnterPart("dl:between render passes", name) : default;

    static void PassPostfix(LodHitchMarks.Scope __state) => __state.Leave();

    internal static MethodInfo[] HookTargets()
    {
        Type platform = typeof(ClientPlatformWindows);
        var targets = new List<MethodInfo>
        {
            Find(platform, "window_RenderFrame"),
            Find(typeof(ClientEventManager), nameof(ClientEventManager.TriggerRenderStage), [typeof(EnumRenderStage), typeof(float)]),
            Find(typeof(ScreenManager), "Render", [typeof(float)]),
            Find(platform, nameof(ClientPlatformWindows.MergeTransparentRenderPass), Type.EmptyTypes),
            Find(platform, nameof(ClientPlatformWindows.RenderPostprocessingEffects), [typeof(float[])]),
            Find(platform, nameof(ClientPlatformWindows.RenderFinalComposition), Type.EmptyTypes),
            Find(platform, nameof(ClientPlatformWindows.BlitPrimaryToDefault), Type.EmptyTypes),
            Find(typeof(SystemRenderTerrain), "OnRenderBefore", [typeof(float)]),
            Find(typeof(SystemRenderTerrain), "OnRenderOpaque", [typeof(float)]),
            Find(typeof(SystemRenderTerrain), "OnRenderShadow", [typeof(float)]),
            Find(typeof(SystemRenderTerrain), "OnRenderOIT", [typeof(float)]),
            Find(typeof(SystemRenderTerrain), "OnRenderAfterOIT", [typeof(float)]),
            Find(typeof(SystemRenderParticles), "OnRenderFrame3D", [typeof(float)]),
            Find(typeof(SystemRenderParticles), "OnRenderFrame3DOIT", [typeof(float)]),
        };
        if (LodTerrainRenderer.ResolveOrderedWeatherTarget() is { } nativeClouds)
            targets.Add(nativeClouds);
        return targets.ToArray();

        static MethodInfo Find(Type type, string name, Type[]? args = null) =>
            AccessTools.DeclaredMethod(type, name, args) ?? throw new MissingMethodException(type.Name, name);
    }

    internal static void InstallHooks()
    {
        if (hooksInstalled) return;
        MethodInfo[] targets = HookTargets();
        var harmony = new Harmony(PatchId);
        PassNames.Clear();
        for (int i = 2; i < targets.Length; i++)
            PassNames.Add(targets[i], targets[i].DeclaringType!.Name + "." + targets[i].Name);
        try
        {
            harmony.Patch(targets[0], prefix: Patch(nameof(FramePrefix)), postfix: Patch(nameof(FramePostfix)));
            harmony.Patch(targets[1], prefix: Patch(nameof(StagePrefix)), postfix: Patch(nameof(PassPostfix)));
            for (int i = 2; i < targets.Length; i++)
                harmony.Patch(targets[i], prefix: Patch(nameof(PassPrefix)), postfix: Patch(nameof(PassPostfix)));
            hooksInstalled = true;
        }
        catch
        {
            foreach (MethodInfo target in targets) harmony.Unpatch(target, HarmonyPatchType.All, PatchId);
            throw;
        }
    }

    static HarmonyMethod Patch(string name) => new(AccessTools.DeclaredMethod(typeof(LodFrameCapture), name));
}
