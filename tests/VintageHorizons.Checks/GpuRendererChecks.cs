namespace VintageHorizons.Checks;

public static class GpuRendererChecks
{
    public static void Run(Check c)
    {
        CapabilityPolicy(c);
        DepthConvention(c);
        RuntimeEntryPoints(c);
        GlErrorIsolation(c);
        DepthCopyPolicy(c);
        ProbeRetryPolicy(c);
        RenderPathPolicy(c);
        RenderPathLifecycle(c);
        TransactionalPackedPublication(c);
        GlStateOwnership(c);
        DelayedTimerRing(c);
        DelayedTimestampRing(c);
        FrameTimestampCorrelation(c);
        BenchmarkWiring(c);
        FailureInjectionPolicy(c);
        DiscardedTimingNeverReachesTheTotal(c);
    }

    static void FailureInjectionPolicy(Check c)
    {
        c.Eq(LodGpuFailureStage.None, LodGpuFailureInjection.Parse(null).Stage,
            "no Phase 9 failure injection is the ordinary default");
        c.Eq(LodGpuFailureStage.ArenaSetup, LodGpuFailureInjection.Parse(" ARENA ").Stage,
            "arena injection is trimmed and case-insensitive");
        c.Eq(LodGpuFailureStage.FastShaders, LodGpuFailureInjection.Parse("shader").Stage,
            "the fast-shader failure has one explicit name");
        c.Eq(LodGpuFailureStage.DepthCopy, LodGpuFailureInjection.Parse("depth-copy").Stage,
            "the private depth-copy failure has one explicit name");
        c.Eq(LodGpuFailureStage.IndirectDraw, LodGpuFailureInjection.Parse("draw").Stage,
            "the indirect draw failure has one explicit name");
        c.Eq(LodGpuFailureStage.Invalid, LodGpuFailureInjection.Parse("surprise").Stage,
            "an unknown injection fails closed instead of selecting a nearby stage");

        LodGpuFailureInjection injection = LodGpuFailureInjection.Parse("draw");
        c.True(injection.Armed, "a valid requested injection starts armed");
        c.False(injection.Take(LodGpuFailureStage.DepthCopy),
            "asking the wrong boundary cannot consume the injection");
        c.True(injection.Take(LodGpuFailureStage.IndirectDraw),
            "the named boundary consumes the injection once");
        c.False(injection.Armed, "a consumed injection is visibly disarmed");
        c.False(injection.Take(LodGpuFailureStage.IndirectDraw),
            "the artificial failure cannot repeat every frame");
    }

    static void DepthCopyPolicy(Check c)
    {
        c.Eq(1, LodGpuDepthCopyProbe.CalculateMipLevels(1, 1),
            "a 1x1 private depth texture has one mip");
        c.Eq(11, LodGpuDepthCopyProbe.CalculateMipLevels(1920, 1080),
            "a non-power-of-two frame allocates through a 1x1 mip");
        c.Eq(12, LodGpuDepthCopyProbe.CalculateMipLevels(2048, 1),
            "mip allocation follows the largest frame dimension");
        c.Eq(0, LodGpuDepthCopyProbe.CalculateMipLevels(0, 1080),
            "an empty frame cannot allocate a private depth chain");
        c.True(LodGpuDepthCopyProbe.IsSupportedDepthFormat(0x8CAC),
            "32-bit floating-point depth is accepted for an exact-format private copy");
        c.False(LodGpuDepthCopyProbe.IsSupportedDepthFormat(0x88F0),
            "depth/stencil sources fail closed until their copy semantics are validated");

        LodGpuDepthCopySizeDecision windowViewport = LodGpuDepthCopyProbe.EvaluateCopySize(
            new LodGpuDepthCopyDimensions(
                1920, 1080,
                0, 0, 2560, 1440,
                1920, 1080));
        c.True(windowViewport.Succeeded,
            "a window-sized 2560x1440 viewport cannot reject a 1920x1080 rendered frame and texture");
        (int selectedWidth, int selectedHeight) = LodGpuFrameSizePolicy.Select(
            apiFrameWidth: 2560,
            apiFrameHeight: 1440,
            primaryFramebufferWidth: 1920,
            primaryFramebufferHeight: 1080);
        c.Eq(1920, selectedWidth,
            "the concrete primary framebuffer overrides the API's window-sized width");
        c.Eq(1080, selectedHeight,
            "the concrete primary framebuffer overrides the API's window-sized height");

        (selectedWidth, selectedHeight) = LodGpuFrameSizePolicy.Select(
            apiFrameWidth: 2560,
            apiFrameHeight: 1440,
            primaryFramebufferWidth: 0,
            primaryFramebufferHeight: 0);
        c.Eq(2560, selectedWidth,
            "the documented API frame width remains the fallback before a primary framebuffer exists");
        c.Eq(1440, selectedHeight,
            "the documented API frame height remains the fallback before a primary framebuffer exists");

        LodGpuDepthCopySizeDecision undersizedTexture = LodGpuDepthCopyProbe.EvaluateCopySize(
            new LodGpuDepthCopyDimensions(
                2560, 1440,
                0, 0, 2560, 1440,
                1920, 1080));
        c.False(undersizedTexture.Succeeded,
            "a rendered frame larger than its depth texture is rejected");
        c.True(undersizedTexture.Retryable,
            "a frame/texture resize race remains retryable");
        c.True(undersizedTexture.FailureReason.Contains(
                "frame 2560x1440, viewport 0,0 2560x1440, depth texture 1920x1080",
                StringComparison.Ordinal),
            "a size failure records frame, viewport, and texture dimensions together");

        LodGpuDepthCopySizeDecision emptyFrame = LodGpuDepthCopyProbe.EvaluateCopySize(
            new LodGpuDepthCopyDimensions(0, 0, 0, 0, 0, 0, 0, 0));
        c.False(emptyFrame.Succeeded,
            "a zero-area rendered frame is not validated");
        c.True(emptyFrame.Retryable,
            "a zero-area rendered frame waits for a later visible frame");
    }

    static void ProbeRetryPolicy(Check c)
    {
        c.True(LodGpuProbeRetryPolicy.ShouldRetry(retryable: true, attempts: 1),
            "the first transient depth-size failure is retried");
        c.True(LodGpuProbeRetryPolicy.ShouldRetry(
                retryable: true, attempts: LodGpuProbeRetryPolicy.MaximumAttempts - 1),
            "the final allowed retry remains reachable");
        c.False(LodGpuProbeRetryPolicy.ShouldRetry(
                retryable: true, attempts: LodGpuProbeRetryPolicy.MaximumAttempts),
            "a transient failure becomes final after the bounded attempt count");
        c.False(LodGpuProbeRetryPolicy.ShouldRetry(retryable: false, attempts: 1),
            "a real capability failure latches immediately");

        const long frequency = 1_000;
        const long now = 10_000;
        long next = LodGpuProbeRetryPolicy.NextAttemptTimestamp(now, frequency);
        c.Eq(now + LodGpuProbeRetryPolicy.RetryDelayMilliseconds, next,
            "retry delay uses monotonic timestamp units");
        c.False(LodGpuProbeRetryPolicy.IsAttemptDue(next - 1, next),
            "consecutive frames cannot burn through every retry");
        c.True(LodGpuProbeRetryPolicy.IsAttemptDue(next, next),
            "a retry becomes due at its monotonic deadline");
        c.False(LodGpuProbeRetryPolicy.NeedsManualRecheck(
                validationRequested: true,
                probeFinalized: true,
                runtimeSucceeded: true,
                depthCopySucceeded: true),
            "a completely validated GPU path does not re-run its disposable probes");
        c.True(LodGpuProbeRetryPolicy.NeedsManualRecheck(
                validationRequested: true,
                probeFinalized: true,
                runtimeSucceeded: true,
                depthCopySucceeded: false),
            ".dlgpu on re-arms a finalized depth-copy failure even when compute already passed");
        c.True(LodGpuProbeRetryPolicy.NeedsManualRecheck(
                validationRequested: true,
                probeFinalized: true,
                runtimeSucceeded: false,
                depthCopySucceeded: false),
            ".dlgpu on can explicitly re-check a permanent capability failure");

        string renderer = File.ReadAllText(Path.Combine(
            GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render", "LodTerrainRenderer.cs"));
        c.True(renderer.Contains("ShowChatMessage", StringComparison.Ordinal)
            && renderer.Contains("Run .dlgpu on to re-check", StringComparison.Ordinal),
            "a final GPU-path failure gives the player the explicit re-check command");
    }

    static void RuntimeEntryPoints(Check c)
    {
        string[] required = LodGpuRuntimeProbe.RequiredEntryPoints;
        IntPtr[] loaded = Enumerable.Repeat(new IntPtr(1), required.Length).ToArray();
        c.True(LodGpuRuntimeProbe.ValidateEntryPoints(required, loaded, out string missing),
            "all required advanced entry points validate");
        c.Eq("", missing,
            "successful advanced entry-point validation has no missing name");

        loaded[Array.IndexOf(required, "glMultiDrawElementsIndirect")] = IntPtr.Zero;
        c.False(LodGpuRuntimeProbe.ValidateEntryPoints(required, loaded, out missing),
            "a null multi-draw entry point rejects runtime validation");
        c.Eq("glMultiDrawElementsIndirect", missing,
            "entry-point failure identifies multi-draw precisely");

        c.False(LodGpuRuntimeProbe.ValidateEntryPoints(required, loaded[..^1], out missing),
            "mismatched OpenTK binding tables reject runtime validation");
    }

    static void GlErrorIsolation(Check c)
    {
        var errors = new Queue<int>([
            0x0501, // GL_INVALID_VALUE
            0x0502, // GL_INVALID_OPERATION
            0,
        ]);
        c.True(LodGlErrorIsolation.TryEstablishBaseline(
                errors.Dequeue, out string advisory, out string failure),
            "stale OpenGL flags are drained before an isolated runtime probe");
        c.Eq("", failure,
            "a drained OpenGL baseline has no failure");
        c.True(advisory.Contains("2 pre-existing", StringComparison.Ordinal)
                && advisory.Contains("InvalidValue", StringComparison.Ordinal)
                && advisory.Contains("InvalidOperation", StringComparison.Ordinal),
            "the clean baseline reports every stale OpenGL flag it consumed");

        int reads = 0;
        c.False(LodGlErrorIsolation.TryEstablishBaseline(
                () =>
                {
                    reads++;
                    return 0x0501;
                },
                out advisory, out failure),
            "an OpenGL error state that cannot be cleared still rejects validation");
        c.Eq(LodGlErrorIsolation.MaxPreexistingErrors + 1, reads,
            "the error baseline drain has a strict bound");
        c.True(failure.Contains("did not clear", StringComparison.Ordinal),
            "a saturated error state explains why validation was rejected");

        // Hot-path DrainPending: 0 reads past NoError on clean frames, bounded drain + warn once on stale flags.
        bool reported = false;
        var warnings = new List<string>();
        int cleanReads = 0;
        c.Eq(0, LodGlErrorIsolation.DrainPending(() => { cleanReads++; return 0; }, ref reported, warnings.Add, "before test"),
            "DrainPending returns 0 when no GL error is pending");
        c.Eq(1, cleanReads, "clean DrainPending issues exactly one GL.GetError read");
        c.False(reported, "clean DrainPending does not latch the warning flag");
        c.Eq(0, warnings.Count, "clean DrainPending logs no warning");

        var pending = new Queue<int>([0x0502, 0x0502, 0]);
        c.Eq(2, LodGlErrorIsolation.DrainPending(pending.Dequeue, ref reported, warnings.Add, "before packed frame upload"),
            "DrainPending consumes every queued pre-existing error flag");
        c.True(reported && warnings.Count == 1
                && warnings[0].Contains("InvalidOperation", StringComparison.Ordinal)
                && warnings[0].Contains("(+1 more)", StringComparison.Ordinal)
                && warnings[0].Contains("before packed frame upload", StringComparison.Ordinal),
            "DrainPending logs the first error, extra count and pass boundary once");

        var secondBatch = new Queue<int>([0x0501, 0]);
        c.Eq(1, LodGlErrorIsolation.DrainPending(secondBatch.Dequeue, ref reported, warnings.Add, "before packed frame upload"),
            "subsequent DrainPending calls still drain queued flags");
        c.Eq(1, warnings.Count, "subsequent DrainPending calls suppress duplicate warnings");

        int stuckReads = 0;
        c.Eq(LodGlErrorIsolation.MaxPreexistingErrors + 1,
            LodGlErrorIsolation.DrainPending(() => { stuckReads++; return 0x0502; }, ref reported, warnings.Add, "before stuck", out LodGlDrainStatus stuckStatus),
            "DrainPending caps reads on a stuck GL error state");
        c.Eq(LodGlErrorIsolation.MaxPreexistingErrors + 1, stuckReads,
            "DrainPending never loops past MaxPreexistingErrors + 1");
        c.Eq(LodGlDrainStatus.Exhausted, stuckStatus,
            "DrainPending reports Exhausted when the cap runs out without observing GL_NO_ERROR");

        // Exact cap (16 errors followed by GL_NO_ERROR on the 17th read) establishes a clean baseline.
        {
            var exactCap = new Queue<int>(Enumerable.Repeat(0x0502, LodGlErrorIsolation.MaxPreexistingErrors).Append(0));
            bool exactReported = false;
            var exactWarnings = new List<string>();
            int drained = LodGlErrorIsolation.DrainPending(
                exactCap.Dequeue, ref exactReported, exactWarnings.Add, "before exact-cap", out LodGlDrainStatus exactStatus);
            c.Eq(LodGlErrorIsolation.MaxPreexistingErrors, drained,
                "DrainPending clears MaxPreexistingErrors queued flags when GL_NO_ERROR follows");
            c.Eq(LodGlDrainStatus.Clean, exactStatus,
                "DrainPending reports Clean when GL_NO_ERROR is observed at the cap boundary");
        }

        // GL_CONTEXT_LOST (0x0507) aborts immediately on both DrainPending and TryEstablishBaseline.
        {
            int lostReads = 0;
            bool lostReported = false;
            var lostWarnings = new List<string>();
            int drained = LodGlErrorIsolation.DrainPending(
                () => { lostReads++; return LodGlErrorIsolation.ContextLostError; },
                ref lostReported, lostWarnings.Add, "before lost-context", out LodGlDrainStatus lostStatus);
            c.Eq(1, lostReads, "DrainPending stops immediately on first GL_CONTEXT_LOST read");
            c.Eq(1, drained, "DrainPending reports 1 drained flag on immediate GL_CONTEXT_LOST");
            c.Eq(LodGlDrainStatus.ContextLost, lostStatus, "DrainPending reports ContextLost on 0x0507");
            c.True(lostWarnings.Count == 1 && lostWarnings[0].Contains("ContextLost", StringComparison.Ordinal),
                "DrainPending names ContextLost in its one-shot warning");

            var midLost = new Queue<int>([0x0502, LodGlErrorIsolation.ContextLostError, 0x0502]);
            int midDrained = LodGlErrorIsolation.DrainPending(
                midLost.Dequeue, ref lostReported, lostWarnings.Add, "before mid-lost", out LodGlDrainStatus midStatus);
            c.Eq(2, midDrained, "DrainPending stops as soon as GL_CONTEXT_LOST appears mid-queue");
            c.Eq(LodGlDrainStatus.ContextLost, midStatus, "DrainPending reports ContextLost when seen mid-queue");

            int baselineLostReads = 0;
            bool baseOk = LodGlErrorIsolation.TryEstablishBaseline(
                () => { baselineLostReads++; return LodGlErrorIsolation.ContextLostError; },
                out string lostAdvisory, out string lostFailure);
            c.False(baseOk, "TryEstablishBaseline fails immediately on GL_CONTEXT_LOST");
            c.Eq(1, baselineLostReads, "TryEstablishBaseline stops after 1 read on GL_CONTEXT_LOST");
            c.True(lostFailure.Contains("ContextLost", StringComparison.Ordinal)
                    && lostAdvisory.Contains("ContextLost", StringComparison.Ordinal),
                "TryEstablishBaseline reports ContextLost in both advisory and failure");
        }

        // LodGpuCullPass.WillCheckErrors: independent single-pass vs two-pass warm-up budgets and
        // diagnostic telemetry due prediction (including int.MaxValue reset without overflow).
        {
            const System.Reflection.BindingFlags Priv =
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            using var cull = new LodGpuCullPass(_ => { });
            c.False(cull.WillCheckErrors(twoPass: false, LodGpuCullBucket.General),
                "uncreated cull pass does not arm error checks");
            c.False(cull.WillCheckErrors(twoPass: true, LodGpuCullBucket.SplitNear),
                "uncreated two-pass cull does not arm error checks");

            typeof(LodGpuCullPass).GetField("program", Priv)!.SetValue(cull, 1);
            typeof(LodGpuCullPass).GetField("twoPassProgram", Priv)!.SetValue(cull, 2);
            c.True(cull.WillCheckErrors(twoPass: false, LodGpuCullBucket.General),
                "fresh single-pass cull pass arms checks during its 4-dispatch warm-up");
            c.True(cull.WillCheckErrors(twoPass: true, LodGpuCullBucket.SplitNear),
                "fresh two-pass cull pass arms checks during its independent 4-dispatch warm-up");

            // Exhausting single-pass warm-up leaves two-pass warm-up armed, and vice versa.
            typeof(LodGpuCullPass).GetField("singlePassErrorChecksRemaining", Priv)!.SetValue(cull, 0);
            c.False(cull.WillCheckErrors(twoPass: false, LodGpuCullBucket.General),
                "warmed single-pass cull pass is silent on steady frames when CountersWanted is off");
            c.True(cull.WillCheckErrors(twoPass: true, LodGpuCullBucket.SplitNear),
                "two-pass cull warm-up stays armed even after single-pass warm-up completes");

            typeof(LodGpuCullPass).GetField("twoPassErrorChecksRemaining", Priv)!.SetValue(cull, 0);
            c.False(cull.WillCheckErrors(twoPass: true, LodGpuCullBucket.SplitNear),
                "warmed two-pass cull pass is silent on steady frames when CountersWanted is off");

            // Telemetry due check handles initial int.MaxValue without overflow and respects the 30-frame cadence.
            cull.CountersWanted = true;
            c.True(cull.WillCheckErrors(twoPass: false, LodGpuCullBucket.General),
                "cull pass arms drain when diagnostic CountersWanted is enabled and first sample is due (int.MaxValue)");
            int[] framesSince = (int[])typeof(LodGpuCullPass).GetField("framesSinceTelemetry", Priv)!.GetValue(cull)!;
            framesSince[(int)LodGpuCullBucket.General] = 0;
            c.False(cull.WillCheckErrors(twoPass: false, LodGpuCullBucket.General),
                "cull pass stays silent between diagnostic telemetry samples");
            framesSince[(int)LodGpuCullBucket.General] = 28;
            c.False(cull.WillCheckErrors(twoPass: false, LodGpuCullBucket.General),
                "cull pass stays silent at frame 28 of 30-frame telemetry interval");
            framesSince[(int)LodGpuCullBucket.General] = 29;
            c.True(cull.WillCheckErrors(twoPass: false, LodGpuCullBucket.General),
                "cull pass arms drain on frame 29 (next increment hits 30-frame telemetry interval)");
        }

        // WillCheckErrors & IsWarmingUp gating: drawer reports true before Create / during warm-up /
        // on buffer growth, false on steady-state frames and empty submissions, keeping steady frames
        // free of glGetError syncs (G373).
        {
            const System.Reflection.BindingFlags Priv =
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;

            var probeBackend = new ErrorCheckProbeBackend();
            var probeDrawer = new LodGpuIndirectDrawer(probeBackend, _ => { });
            c.True(probeDrawer.IsWarmingUp, "drawer reports warming up before Create()");
            c.True(probeDrawer.WillCheckErrors(40, 64), "drawer arms error drain before Create()");
            c.False(probeDrawer.WillCheckErrors(0, 0), "empty upload never arms error drain");

            // Once created, drawer delegates directly to backend.IsWarmingUp / WillCheckErrors.
            typeof(LodGpuIndirectDrawer).GetField("created", Priv)!.SetValue(probeDrawer, true);
            probeBackend.WarmingUp = true;
            c.True(probeDrawer.IsWarmingUp, "drawer forwards backend IsWarmingUp=true");
            probeBackend.WarmingUp = false;
            c.False(probeDrawer.IsWarmingUp, "drawer forwards backend IsWarmingUp=false after warm-up");
            probeBackend.ChecksArmed = true;
            c.True(probeDrawer.WillCheckErrors(40, 64), "drawer forwards backend checks-armed=true");
            probeBackend.ChecksArmed = false;
            c.False(probeDrawer.WillCheckErrors(40, 64), "drawer forwards backend checks-armed=false on steady frames");

            // Warmed real packed backend + real populated packed builder (non-empty Boxes):
            // 3D LOD shadow map calls WillCheckErrors(builder, withCull: false, twoPass: false)
            // with boxCapacity == 0 and must return false once warmed and capacities fit.
            var arenaBackend = new TransactionalFakeArenaBackend();
            using var packedMirror = new LodGpuGeometryMirror(arenaBackend, 4L * 1024 * 1024);
            long k1 = LodWorld.SectionKey(0, 0, 0);
            var xyz = new float[4 * 4 * 3];
            var rgba = new byte[4 * 4 * 4];
            var idx = new int[4 * 6];
            for (int i = 0; i < idx.Length; i++) idx[i] = i % 16;
            var packedWords = new uint[LodPackedQuadFormat.WordsPerQuad * 4];
            for (int q = 0; q < 4; q++)
            {
                LodPackedQuadFormat.Encode(
                    packedWords.AsSpan(q * LodPackedQuadFormat.WordsPerQuad),
                    LodPackedFace.Top, 0, 1, q, q, 0, 1, q, (byte)(q & 63));
            }
            var pub = new LodRenderPublication(
                new LodRenderResourceIdentity(1, k1, k1, k1 * 2, 0),
                null, null,
                16, 24, 0, 0, 0,
                new LodRenderGeometry(
                    xyz, rgba, idx,
                    packedWords, 4, packedWords,
                    [new LodPackedCluster(0, 0, 4, 0, 0, 0, 4, 1, 4)]));
            packedMirror.Mirror(pub);
            packedMirror.TryGet(k1, out LodGpuGeometryMirror.MirroredSection packedSec);
            var packedBuilder = new LodGpuIndirectBuilder(packed: true);
            packedBuilder.Begin();
            packedBuilder.Add(packedSec, new LodGpuSectionFacts(k1, 0, 0, 0, 64, 0, 0, 1, 0, 0, 0));
            packedBuilder.End(packedMirror);
            c.True(packedBuilder.CommandCount > 0 && packedBuilder.Boxes.Length > 0,
                "populated packed builder produces non-empty commands and cull boxes");

            var probePacked = new LodGpuOpenGlPackedDrawBackend(_ => { });
            var packedDrawer = new LodGpuIndirectDrawer(probePacked, _ => { });
            c.True(probePacked.IsWarmingUp, "uninitialized packed backend reports IsWarmingUp");
            c.True(probePacked.WillCheckErrors(20, 64, 32, 4, twoPass: false),
                "uninitialized packed backend reports checks armed");

            // Simulate post-warm-up packed backend used by a non-culled pass (boxCapacity == 0).
            typeof(LodGpuIndirectDrawer).GetField("created", Priv)!.SetValue(packedDrawer, true);
            typeof(LodGpuOpenGlPackedDrawBackend).GetField("vertexArray", Priv)!.SetValue(probePacked, 1);
            typeof(LodGpuOpenGlPackedDrawBackend).GetField("errorChecksRemaining", Priv)!.SetValue(probePacked, 0);
            typeof(LodGpuOpenGlPackedDrawBackend).GetField("commandCapacity", Priv)!.SetValue(probePacked, packedBuilder.Commands.Length);
            typeof(LodGpuOpenGlPackedDrawBackend).GetField("recordCapacity", Priv)!.SetValue(probePacked, packedBuilder.Records.Length);
            typeof(LodGpuOpenGlPackedDrawBackend).GetField("sharedIndexQuads", Priv)!.SetValue(probePacked, packedBuilder.MaxQuadsPerCommand);
            typeof(LodGpuOpenGlPackedDrawBackend).GetField("boxCapacity", Priv)!.SetValue(probePacked, 0);
            typeof(LodGpuOpenGlPackedDrawBackend).GetField("pass2CommandCapacity", Priv)!.SetValue(probePacked, 0);

            c.False(packedDrawer.IsWarmingUp, "warmed packed drawer reports IsWarmingUp=false");
            c.False(packedDrawer.WillCheckErrors(packedBuilder, withCull: false, twoPass: false),
                "warmed non-culled packed pass (e.g. 3D LOD shadow map) does not arm drain when boxCapacity==0");
            c.True(packedDrawer.WillCheckErrors(packedBuilder, withCull: true, twoPass: false),
                "culled packed pass arms drain when boxes exceed boxCapacity");
            c.True(packedDrawer.WillCheckErrors(packedBuilder, withCull: false, twoPass: true),
                "two-pass packed pass arms drain when pass2CommandCapacity/boxCapacity need growth");

            // Once cull & pass2 capacities fit, all modes go quiet until an upload actually grows.
            typeof(LodGpuOpenGlPackedDrawBackend).GetField("boxCapacity", Priv)!.SetValue(probePacked, packedBuilder.Boxes.Length);
            typeof(LodGpuOpenGlPackedDrawBackend).GetField("pass2CommandCapacity", Priv)!.SetValue(probePacked, packedBuilder.Commands.Length);
            c.False(packedDrawer.WillCheckErrors(packedBuilder, withCull: true, twoPass: false),
                "warmed culled packed pass is silent when all capacities fit");
            c.False(packedDrawer.WillCheckErrors(packedBuilder, withCull: false, twoPass: true),
                "warmed two-pass packed pass is silent when all capacities fit");
            c.True(probePacked.WillCheckErrors(packedBuilder.Commands.Length + 20, packedBuilder.Records.Length,
                packedBuilder.Boxes.Length, packedBuilder.MaxQuadsPerCommand, twoPass: false),
                "warmed packed backend arms drain when command buffer grows");
            c.True(probePacked.WillCheckErrors(packedBuilder.Commands.Length, packedBuilder.Records.Length,
                packedBuilder.Boxes.Length, packedBuilder.MaxQuadsPerCommand + 1, twoPass: false),
                "warmed packed backend arms drain when shared index pattern grows");

            // Per-submission opaque drain predicate (ShouldDrainOpaqueSubmission):
            // 1. Ineligible cull (e.g. depth pyramid failed / Allocated==false / Built==false) with
            //    available fresh cull pass + warmed drawer must NOT drain on steady frames (G373).
            using var subCull = new LodGpuCullPass(_ => { });
            typeof(LodGpuCullPass).GetField("program", Priv)!.SetValue(subCull, 1);
            typeof(LodGpuCullPass).GetField("twoPassProgram", Priv)!.SetValue(subCull, 2);
            typeof(LodGpuOpenGlPackedDrawBackend).GetField("boxCapacity", Priv)!.SetValue(probePacked, 0);
            typeof(LodGpuOpenGlPackedDrawBackend).GetField("pass2CommandCapacity", Priv)!.SetValue(probePacked, 0);

            c.False(LodTerrainRenderer.ShouldDrainOpaqueSubmission(
                    alreadyDrainedThisFrame: false, packedBuilder, packedDrawer, subCull,
                    cullWanted: false, twoPass: false, LodGpuCullBucket.General),
                "ineligible cull (failed/unbuilt depth pyramid) never arms steady-state drain even with fresh cullPass and boxCapacity==0");
            c.False(LodTerrainRenderer.ShouldDrainOpaqueSubmission(
                    alreadyDrainedThisFrame: false, packedBuilder, packedDrawer, subCull,
                    cullWanted: false, twoPass: true, LodGpuCullBucket.SplitNear),
                "ineligible two-pass cull (no prevHzbValid) never arms steady-state drain");

            // 2. Empty builder never arms drain even when cull is eligible and fresh.
            var emptyBuilder = new LodGpuIndirectBuilder(packed: true);
            c.False(LodTerrainRenderer.ShouldDrainOpaqueSubmission(
                    alreadyDrainedThisFrame: false, emptyBuilder, packedDrawer, subCull,
                    cullWanted: true, twoPass: false, LodGpuCullBucket.General),
                "empty command bucket never arms drain even when cull pass is fresh");

            // 3. Late cull enable or mid-frame pyramid refresh making split-far eligible arms drain
            //    when not yet drained this frame, and stays suppressed once already drained.
            c.True(LodTerrainRenderer.ShouldDrainOpaqueSubmission(
                    alreadyDrainedThisFrame: false, packedBuilder, packedDrawer, subCull,
                    cullWanted: true, twoPass: false, LodGpuCullBucket.SplitFar),
                "eligible cull after mid-frame pyramid refresh or late enable arms drain before submission");
            c.False(LodTerrainRenderer.ShouldDrainOpaqueSubmission(
                    alreadyDrainedThisFrame: true, packedBuilder, packedDrawer, subCull,
                    cullWanted: true, twoPass: false, LodGpuCullBucket.SplitFar),
                "submission skips redundant drain once the frame already drained");

            // 4. Two-pass Pass 1 and Pass 2 have separate exact-request gates: once Pass 1 and
            //    the drawer are warmed, Pass 2's single-pass warm-up never arms the Pass-1 drain
            //    (avoiding recurring drains when midpoint pyramid builds alternate pass/fail);
            //    instead ShouldDrainPass2Cull arms strictly when Pass 2's fresh request is Wanted.
            typeof(LodGpuOpenGlPackedDrawBackend).GetField("boxCapacity", Priv)!.SetValue(probePacked, packedBuilder.Boxes.Length);
            typeof(LodGpuOpenGlPackedDrawBackend).GetField("pass2CommandCapacity", Priv)!.SetValue(probePacked, packedBuilder.Commands.Length);
            typeof(LodGpuCullPass).GetField("twoPassErrorChecksRemaining", Priv)!.SetValue(subCull, 0);
            c.False(LodTerrainRenderer.ShouldDrainOpaqueSubmission(
                    alreadyDrainedThisFrame: false, packedBuilder, packedDrawer, subCull,
                    cullWanted: true, twoPass: true, LodGpuCullBucket.SplitNear),
                "warmed Pass-1 two-pass submission does not pre-drain for Pass 2 before the midpoint pyramid rebuild");
            c.False(LodTerrainRenderer.ShouldDrainPass2Cull(packedBuilder, subCull, pass2CullWanted: false),
                "Pass-2 gate stays silent when midpoint pyramid build failed (alternating pass/fail does not drain)");
            c.True(LodTerrainRenderer.ShouldDrainPass2Cull(packedBuilder, subCull, pass2CullWanted: true),
                "Pass-2 gate arms drain once the rebuilt pyramid makes Pass 2 eligible while its warm-up is active");
            c.False(LodTerrainRenderer.ShouldDrainPass2Cull(emptyBuilder, subCull, pass2CullWanted: true),
                "Pass-2 gate stays silent on an empty command bucket");
            typeof(LodGpuCullPass).GetField("singlePassErrorChecksRemaining", Priv)!.SetValue(subCull, 0);
            c.False(LodTerrainRenderer.ShouldDrainPass2Cull(packedBuilder, subCull, pass2CullWanted: true),
                "warmed Pass-2 gate is silent on steady frames (zero glGetError syncs)");
            c.False(LodTerrainRenderer.ShouldDrainOpaqueSubmission(
                    alreadyDrainedThisFrame: false, packedBuilder, packedDrawer, subCull,
                    cullWanted: true, twoPass: true, LodGpuCullBucket.SplitNear),
                "warmed two-pass submission with fitting capacities is silent (zero glGetError syncs)");
            c.False(LodTerrainRenderer.ShouldDrainOpaqueSubmission(
                    alreadyDrainedThisFrame: false, packedBuilder, packedDrawer, subCull,
                    cullWanted: true, twoPass: false, LodGpuCullBucket.General),
                "warmed single-pass submission with fitting capacities is silent (zero glGetError syncs)");

            // Warmed real expanded backend + real populated expanded builder (water pass):
            // returns false once warmed and exact built commands/records fit, true on growth.
            using var waterMirror = new LodGpuGeometryMirror(arenaBackend, 4L * 1024 * 1024);
            waterMirror.Mirror(pub);
            waterMirror.TryGet(k1, out LodGpuGeometryMirror.MirroredSection waterSec);
            var waterBuilder = new LodGpuIndirectBuilder(packed: false, clustered: false, preserveOrder: true);
            waterBuilder.Begin();
            waterBuilder.Add(waterSec, new LodGpuSectionFacts(k1, 0, 0, 0, 64, 0, 0, 1, 0, 0, 0));
            waterBuilder.End(waterMirror.VertexArena, waterMirror.IndexArena);
            c.True(waterBuilder.CommandCount > 0 && waterBuilder.Boxes.Length > 0,
                "populated expanded water builder produces non-empty commands and boxes");

            var probeExpanded = new LodGpuOpenGlDrawBackend(_ => { });
            var expandedDrawer = new LodGpuIndirectDrawer(probeExpanded, _ => { });
            c.True(probeExpanded.IsWarmingUp, "uninitialized expanded backend reports IsWarmingUp");
            c.True(probeExpanded.WillCheckErrors(20, 64, 32, 0, twoPass: false),
                "uninitialized expanded backend reports checks armed");

            typeof(LodGpuIndirectDrawer).GetField("created", Priv)!.SetValue(expandedDrawer, true);
            typeof(LodGpuOpenGlDrawBackend).GetField("vertexArray", Priv)!.SetValue(probeExpanded, 1);
            typeof(LodGpuOpenGlDrawBackend).GetField("errorChecksRemaining", Priv)!.SetValue(probeExpanded, 0);
            typeof(LodGpuOpenGlDrawBackend).GetField("commandCapacity", Priv)!.SetValue(probeExpanded, waterBuilder.Commands.Length);
            typeof(LodGpuOpenGlDrawBackend).GetField("recordCapacity", Priv)!.SetValue(probeExpanded, waterBuilder.Records.Length);
            typeof(LodGpuOpenGlDrawBackend).GetField("boxCapacity", Priv)!.SetValue(probeExpanded, 0);

            c.False(expandedDrawer.IsWarmingUp, "warmed expanded drawer reports IsWarmingUp=false");
            c.False(expandedDrawer.WillCheckErrors(waterBuilder, withCull: false, twoPass: false),
                "warmed non-culled water drawer is silent when exact built commands/records fit");
            c.True(probeExpanded.WillCheckErrors(waterBuilder.Commands.Length + 20, waterBuilder.Records.Length, 0, 0, twoPass: false),
                "warmed expanded backend arms drain when command buffer grows");
            c.True(probeExpanded.WillCheckErrors(waterBuilder.Commands.Length, waterBuilder.Records.Length + 64, 0, 0, twoPass: false),
                "warmed expanded backend arms drain when record buffer grows");
        }

        // Order-aware static wiring check: backends must not drain internally (which would swallow caller
        // setup errors), while every outer pass drains strictly BEFORE its first GL setup and ONLY when
        // gated on an upcoming error check (never unconditionally every frame, G373).
        string renderDir = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render");
        foreach (string backendFile in new[] { "LodGpuPackedDrawBackend.cs", "LodGpuDrawBackend.cs" })
        {
            string src = File.ReadAllText(Path.Combine(renderDir, "Gpu", backendFile));
            c.False(src.Contains("DrainPending", StringComparison.Ordinal)
                    || src.Contains("TryEstablishBaseline", StringComparison.Ordinal),
                $"{backendFile} does not drain GL errors internally (caller owns pass-boundary isolation)");
        }

        static string SliceMethod(string src, string startMarker, string? endMarker)
        {
            int start = src.IndexOf(startMarker, StringComparison.Ordinal);
            if (start < 0) return "";
            if (endMarker == null) return src[start..];
            int end = src.IndexOf(endMarker, start + startMarker.Length, StringComparison.Ordinal);
            return end > start ? src[start..end] : "";
        }

        void AssertGatedPreSetupDrain(string methodBody, string gateToken, string drainToken, string firstSetupToken, string label)
        {
            int gate = methodBody.IndexOf(gateToken, StringComparison.Ordinal);
            int drain = methodBody.IndexOf(drainToken, StringComparison.Ordinal);
            int setup = methodBody.IndexOf(firstSetupToken, StringComparison.Ordinal);
            c.True(gate >= 0 && drain > gate && setup > drain,
                $"{label} gates its outer GL error drain ({gateToken}) strictly before setup ({firstSetupToken})");
        }

        string rendererSrc = File.ReadAllText(Path.Combine(renderDir, "LodTerrainRenderer.cs"));
        AssertGatedPreSetupDrain(
            SliceMethod(rendererSrc, "void RenderFrame(", "void UploadOwnTexture("),
            "ActiveDrawer is { IsWarmingUp: true }",
            "DrainPendingGlErrors(\"before cached opaque terrain pass\"",
            "BeginTaaFrame();",
            "RenderFrame warm-up");
        AssertGatedPreSetupDrain(
            SliceMethod(rendererSrc, "void DrawTwoPassIndirectOpaque()", "void DrawSplitIndirectOpaque()"),
            "ShouldDrainOpaqueSubmission(",
            "DrainPendingGlErrors(\"before cached opaque terrain pass\"",
            "drawer.DrawTwoPass(",
            "DrawTwoPassIndirectOpaque");
        AssertGatedPreSetupDrain(
            SliceMethod(rendererSrc, "void DrawIndirectBucket(", "LodGpuCullRequest BuildCullRequest("),
            "ShouldDrainOpaqueSubmission(",
            "DrainPendingGlErrors(\"before cached opaque terrain pass\"",
            "drawer.DrawCustom(",
            "DrawIndirectBucket");

        string waterDepthSrc = File.ReadAllText(Path.Combine(renderDir, "LodTerrainRenderer.WaterDepth.cs"));
        string waterDepthBody = SliceMethod(waterDepthSrc, "void DrawWaterDepthBefore(", "void DrawWaterDepthMeshes(");
        int depthTry = waterDepthBody.IndexOf("try\n        {", StringComparison.Ordinal);
        if (depthTry < 0) depthTry = waterDepthBody.IndexOf("try\r\n        {", StringComparison.Ordinal);
        int depthPrebuild = waterDepthBody.IndexOf("PrepareWaterDepthIndirectMeshes(", StringComparison.Ordinal);
        int depthWillCheck = waterDepthBody.IndexOf("waterIndirectDrawer!.WillCheckErrors(waterIndirectBuilder!, withCull: false, twoPass: false)", StringComparison.Ordinal);
        c.True(depthTry >= 0 && depthPrebuild > depthTry && depthWillCheck > depthPrebuild,
            "DrawWaterDepthBefore prebuilds exact indirect water commands inside its outer try/catch before checking WillCheckErrors");
        AssertGatedPreSetupDrain(
            waterDepthBody,
            "waterIndirectDrawer!.WillCheckErrors(waterIndirectBuilder!, withCull: false, twoPass: false)",
            "DrainPendingGlErrors(\"before water-depth pass\"",
            "LodGlStateGuard.Capture(",
            "DrawWaterDepthBefore");

        string waterOitSrc = File.ReadAllText(Path.Combine(renderDir, "LodTerrainRenderer.WaterOit.cs"));
        string waterOitBody = SliceMethod(waterOitSrc, "void DrawWaterOit(", "PreparedWaterIndirect PrepareWaterOitIndirectMeshes(");
        int oitTry = waterOitBody.IndexOf("try\n        {", StringComparison.Ordinal);
        if (oitTry < 0) oitTry = waterOitBody.IndexOf("try\r\n        {", StringComparison.Ordinal);
        int oitPrebuild = waterOitBody.IndexOf("PrepareWaterOitIndirectMeshes(", StringComparison.Ordinal);
        int oitWillCheck = waterOitBody.IndexOf("waterIndirectDrawer!.WillCheckErrors(waterIndirectBuilder!, withCull: false, twoPass: false)", StringComparison.Ordinal);
        c.True(oitTry >= 0 && oitPrebuild > oitTry && oitWillCheck > oitPrebuild,
            "DrawWaterOit prebuilds exact indirect water commands inside its outer try/catch before checking WillCheckErrors");
        AssertGatedPreSetupDrain(
            waterOitBody,
            "waterIndirectDrawer!.WillCheckErrors(waterIndirectBuilder!, withCull: false, twoPass: false)",
            "DrainPendingGlErrors(\"before water OIT\"",
            "CaptureWaterOitRevealage(",
            "DrawWaterOit");

        string lodShadowSrc = File.ReadAllText(Path.Combine(renderDir, "LodTerrainRenderer.LodShadowMap.cs"));
        AssertGatedPreSetupDrain(
            SliceMethod(lodShadowSrc, "void RenderLodShadowMapPass(", null),
            "LodShadowMapBuilds == 0 || lodShadowDrawer!.WillCheckErrors(lodShadowBuilder!, withCull: false, twoPass: false)",
            "DrainPendingGlErrors(\"before 3D LOD shadow map build\"",
            "LodGlStateGuard.Capture(",
            "RenderLodShadowMapPass");

        string horizonSrc = File.ReadAllText(Path.Combine(renderDir, "LodTerrainRenderer.HorizonShadowMap.cs"));
        AssertGatedPreSetupDrain(
            SliceMethod(horizonSrc, "void RenderHorizonShadowMapPass(", "void EnsureHorizonShadowTarget("),
            "if (HorizonShadowMapBuilds == 0)",
            "DrainPendingGlErrors(\"before horizon mountain shadow map build\"",
            "LodGlStateGuard.Capture(",
            "RenderHorizonShadowMapPass");

        string cloudProjSrc = File.ReadAllText(Path.Combine(renderDir, "LodTerrainRenderer.CloudShadowProjection.cs"));
        AssertGatedPreSetupDrain(
            SliceMethod(cloudProjSrc, "void DrawCloudShadowProjection(", "void EnsureCloudShadowProjectionTarget("),
            "bool checkErrors = cloudShadowProjectionErrorChecksLeft > 0 || size != cloudShadowProjectionSize;",
            "DrainPendingGlErrors(\"before cloud shadow projection\"",
            "LodGlStateGuard.Capture(",
            "DrawCloudShadowProjection");

        // Post-dev.66 regression wiring checks: arena, cull lazy-create/cleanup, TAA, HZB pyramid,
        // seam fog check placement, weather rain-fold noise, linear samplers, 3D noise LUT, UploadMesh,
        // HZB classifier, sky verify, and exhaustive executable GL.GetError() site inventory.
        string arenaSrc = File.ReadAllText(Path.Combine(renderDir, "Gpu", "LodGpuArenaBackend.cs"));
        AssertGatedPreSetupDrain(
            SliceMethod(arenaSrc, "public int CreatePage(", "public unsafe bool Upload("),
            "if (bytes <= 0 || bytes > int.MaxValue) return 0;",
            "DrainPendingErrors(\"before GPU arena page allocation\");",
            "WithCopyWriteBinding(",
            "LodGpuOpenGlArenaBackend.CreatePage");
        AssertGatedPreSetupDrain(
            SliceMethod(arenaSrc, "public unsafe bool Upload(", "public unsafe bool TryRead("),
            "if (page == 0 || data.Length == 0 || offset < 0) return false;",
            "DrainPendingErrors(\"before GPU arena upload\");",
            "WithCopyWriteBinding(",
            "LodGpuOpenGlArenaBackend.Upload");
        AssertGatedPreSetupDrain(
            SliceMethod(arenaSrc, "public unsafe bool TryRead(", "public void DeletePage("),
            "if (page == 0 || destination.Length == 0 || offset < 0) return false;",
            "DrainPendingErrors(\"before GPU arena verification readback\");",
            "WithCopyWriteBinding(",
            "LodGpuOpenGlArenaBackend.TryRead");

        string twoPassBody = SliceMethod(rendererSrc, "void DrawTwoPassIndirectOpaque()", "void DrawSplitIndirectOpaque()");
        int twoPassTryCreateAt = twoPassBody.IndexOf("cullPass.TryCreate()", StringComparison.Ordinal);
        int twoPassBuildAt = twoPassBody.IndexOf("BuildTwoPassCullRequest()", StringComparison.Ordinal);
        int twoPassGateAt = twoPassBody.IndexOf("ShouldDrainOpaqueSubmission(", StringComparison.Ordinal);
        int twoPassDrawAt = twoPassBody.IndexOf("drawer.DrawTwoPass(", StringComparison.Ordinal);
        int pass2GateAt = twoPassBody.IndexOf("ShouldDrainPass2Cull(", StringComparison.Ordinal);
        int pass2DrainAt = twoPassBody.IndexOf("DrainPendingGlErrors(\"before two-pass HZB rescue cull\"", StringComparison.Ordinal);
        c.True(twoPassTryCreateAt > 0 && twoPassBuildAt > twoPassTryCreateAt
                && twoPassGateAt > twoPassBuildAt && twoPassDrawAt > twoPassGateAt
                && pass2GateAt > twoPassDrawAt && pass2DrainAt > pass2GateAt,
            "DrawTwoPassIndirectOpaque gates Pass 1 before DrawTwoPass and gates Pass 2 inside buildPass2Cull after the midpoint rebuild");

        string bucketBody = SliceMethod(rendererSrc, "void DrawIndirectBucket(", "LodGpuCullRequest BuildCullRequest(");
        int bucketBuildAt = bucketBody.IndexOf("BuildCullRequest(cullBucket)", StringComparison.Ordinal);
        int bucketGateAt = bucketBody.IndexOf("ShouldDrainOpaqueSubmission(", StringComparison.Ordinal);
        int bucketDrawAt = bucketBody.IndexOf("drawer.DrawCustom(", StringComparison.Ordinal);
        c.True(bucketBuildAt > 0 && bucketGateAt > bucketBuildAt && bucketDrawAt > bucketGateAt,
            "DrawIndirectBucket builds the actual cull request (resolving TryCreate + pyramid eligibility) and gates draining before DrawCustom");

        string skySrc = File.ReadAllText(Path.Combine(renderDir, "LodTerrainRenderer.SkyWitness.cs"));
        string skyVerifyBody = SliceMethod(skySrc, "void VerifySkyMaskUpload(", null);
        c.True(skyVerifyBody.Contains("PackSkipRows", StringComparison.Ordinal)
                && skyVerifyBody.Contains("PackSkipPixels", StringComparison.Ordinal)
                && skyVerifyBody.Contains("readbackError = GL.GetError();", StringComparison.Ordinal),
            "VerifySkyMaskUpload guards PackSkipRows/PackSkipPixels in finally and reports readback errors separately");

        string renderFrameBody = SliceMethod(rendererSrc, "void RenderFrame(", "void UploadOwnTexture(");
        int prewarmSamplersAt = renderFrameBody.IndexOf("EnsureLinearSamplers();", StringComparison.Ordinal);
        int prewarmLutAt = renderFrameBody.IndexOf("EnsureNoiseLut3d();", StringComparison.Ordinal);
        int prewarmClimateAt = renderFrameBody.IndexOf("UploadClimateTables();", StringComparison.Ordinal);
        int warmDrainAt = renderFrameBody.IndexOf("DrainPendingGlErrors(\"before cached opaque terrain pass\"", StringComparison.Ordinal);
        c.True(prewarmSamplersAt > 0 && prewarmLutAt > 0 && prewarmClimateAt > 0
                && warmDrainAt > prewarmSamplersAt && warmDrainAt > prewarmLutAt && warmDrainAt > prewarmClimateAt,
            "RenderFrame pre-warms one-shot samplers, 3D noise LUT, and climate tables ahead of the opaque pass");

        string linearSamplersBody = SliceMethod(rendererSrc, "void EnsureLinearSamplers()", "static void DrainGlErrorsBounded()");
        int linearDrainAt = linearSamplersBody.IndexOf("DrainPendingGlErrors(\"before linear sampler setup\"", StringComparison.Ordinal);
        int linearGenAt = linearSamplersBody.IndexOf("GL.GenSampler()", StringComparison.Ordinal);
        c.True(linearDrainAt > 0 && linearGenAt > linearDrainAt,
            "EnsureLinearSamplers drains pending GL errors before creating sampler objects");

        string noiseLutBody = SliceMethod(rendererSrc, "void EnsureNoiseLut3d()", "void BindNoiseLut3d(");
        c.False(noiseLutBody.Contains("while (GL.GetError()", StringComparison.Ordinal),
            "EnsureNoiseLut3d never uses an unbounded while(GL.GetError()) drain loop");
        c.True(noiseLutBody.Contains("DrainPendingGlErrors(\"before 3D noise LUT creation\"", StringComparison.Ordinal)
                && noiseLutBody.Contains("LodGlPixelUnpackGuard.CaptureAndReset(alignment: 1, include3D: true)", StringComparison.Ordinal)
                && noiseLutBody.Contains("unpackGuard.Restore();", StringComparison.Ordinal),
            "EnsureNoiseLut3d uses bounded error draining and 3D pixel-unpack state protection");

        string waterUploadBody = SliceMethod(rendererSrc, "MeshRef Upload(", "float ApprovedViewDistance()");
        AssertGatedPreSetupDrain(
            waterUploadBody,
            "if (ClientSettings.GlErrorChecking)",
            "DrainPendingGlErrors(\"before engine water mesh upload\"",
            "capi.Render.UploadMesh(mesh)",
            "LodTerrainRenderer.Upload (water)");

        string silhouetteSrc = File.ReadAllText(Path.Combine(renderDir, "LodTerrainRenderer.Silhouette.cs"));
        AssertGatedPreSetupDrain(
            SliceMethod(silhouetteSrc, "void UploadSilhouetteMeshes(", "static ulong SilhouetteFogHeightHash("),
            "ClientSettings.GlErrorChecking",
            "DrainPendingGlErrors(\"before engine silhouette mesh upload\"",
            "UploadSilhouetteMesh(",
            "UploadSilhouetteMeshes");

        string taaSrc = File.ReadAllText(Path.Combine(renderDir, "LodTerrainRenderer.Taa.cs"));
        AssertGatedPreSetupDrain(
            SliceMethod(taaSrc, "void BeginTaaFrame()", "void ResolveTaa()"),
            "bool needsAlloc = NeedsTaaResourceAllocation(primary);",
            "DrainPendingGlErrors(\"before the anti-aliasing depth snapshot\"",
            "EnsureTaaResources(primary);",
            "BeginTaaFrame");

        string pyramidSrc = File.ReadAllText(Path.Combine(renderDir, "Gpu", "LodGpuDepthPyramid.cs"));
        AssertGatedPreSetupDrain(
            SliceMethod(pyramidSrc, "public LodHzbBuildResult Build(", "bool NeedsStorageCheck("),
            "bool needsStorage = NeedsStorageCheck(depth, frameWidth, frameHeight);",
            "LodGlErrorIsolation.DrainPending(",
            "TryEnsureStorage(",
            "LodGpuDepthPyramid.Build");

        string fogSrc = File.ReadAllText(Path.Combine(renderDir, "LodTerrainRenderer.SilhouetteFog.cs"));
        string fogDrawBody = SliceMethod(fogSrc, "void DrawSilhouetteFogVolume(", "void StopSilhouetteFog(");
        int fogDrainAt = fogDrawBody.IndexOf("DrainPendingGlErrors(", StringComparison.Ordinal);
        int fogVaoAt = fogDrawBody.IndexOf("GL.GenVertexArray()", StringComparison.Ordinal);
        int fogRestoreAt = fogDrawBody.IndexOf("LodGlStateGuard.TryRestore(silhouetteFogStateApi, state", StringComparison.Ordinal);
        int fogCheckAt = fogDrawBody.IndexOf("ErrorCode error = GL.GetError();", StringComparison.Ordinal);
        int fogIncomingUseAt = fogDrawBody.IndexOf("incoming.Use();", StringComparison.Ordinal);
        c.True(fogDrainAt > 0 && fogVaoAt > fogDrainAt,
            "DrawSilhouetteFogVolume establishes its error baseline before lazy VAO allocation");
        c.True(fogRestoreAt > 0 && fogCheckAt > fogRestoreAt && fogIncomingUseAt > fogCheckAt,
            "DrawSilhouetteFogVolume checks GL.GetError() after raw GL restore and strictly before incoming.Use()");

        string precipSrc = File.ReadAllText(Path.Combine(renderDir, "LodTerrainRenderer.PrecipitationVolume.cs"));
        string precipDrawBody = SliceMethod(precipSrc, "if (weatherGroupsSize != boundsGroups", "UploadRainTable(field)");
        c.True(precipDrawBody.Contains("rainFoldNoiseTexture == 0", StringComparison.Ordinal)
                && precipDrawBody.Contains("DrainPendingGlErrors(\"before ordered weather pass\"", StringComparison.Ordinal),
            "PrecipitationVolume arms its outer error drain when rainFoldNoiseTexture needs creation");

        string rainFoldSrc = File.ReadAllText(Path.Combine(renderDir, "LodTerrainRenderer.RainFoldNoise.cs"));
        string rainFoldBody = SliceMethod(rainFoldSrc, "static int UploadRainFoldNoise()", "static float RainCurtainLatticeHash(");
        c.True(rainFoldBody.Contains("LodGlPixelUnpackGuard.CaptureAndReset(alignment: 4, include3D: true)", StringComparison.Ordinal)
                && rainFoldBody.Contains("unpackGuard.Restore();", StringComparison.Ordinal),
            "UploadRainFoldNoise guards 3D pixel-unpack state");

        string classifierSrc = File.ReadAllText(Path.Combine(renderDir, "Gpu", "LodHzbClassifier.cs"));
        AssertGatedPreSetupDrain(
            SliceMethod(classifierSrc, "public void Classify(", "void ReadPending()"),
            "if (!willWork) return;",
            "LodGlErrorIsolation.DrainPending(",
            "LodGlStateGuard.Capture(",
            "LodHzbClassifier.Classify");

        string packedSrc = File.ReadAllText(Path.Combine(renderDir, "Gpu", "LodGpuPackedDrawBackend.cs"));
        string expandedSrc = File.ReadAllText(Path.Combine(renderDir, "Gpu", "LodGpuDrawBackend.cs"));
        c.True(packedSrc.Contains("AbortCull(\"packed cull pass\")", StringComparison.Ordinal)
                && packedSrc.Contains("AbortCull(\"two-pass cull pass\")", StringComparison.Ordinal)
                && packedSrc.Contains("AbortCull(\"pass-2 cull pass\")", StringComparison.Ordinal)
                && packedSrc.Contains("if (!Restore(cullState, \"packed cull pass\"))", StringComparison.Ordinal)
                && packedSrc.Contains("if (!Restore(cullState, \"two-pass cull pass\"))", StringComparison.Ordinal)
                && expandedSrc.Contains("AbortCull(\"cull pass\")", StringComparison.Ordinal)
                && expandedSrc.Contains("if (!Restore(cullState, \"cull pass\"))", StringComparison.Ordinal),
            "Both indirect draw backends unconditionally clear inCull and restore SSBO state on BeginCull/EndCull errors");

        // Executable GL.GetError() site inventory: every file under VintageHorizons/src/ containing
        // an executable GL.GetError() call must be explicitly listed here so new checked GL sites
        // cannot be added without reviewing their error-isolation boundary.
        string srcRoot = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src");
        var expectedGlErrorFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Render/Gpu/LodGpuArenaBackend.cs",
            "Render/Gpu/LodGpuCullPass.cs",
            "Render/Gpu/LodGpuDepthCopyProbe.cs",
            "Render/Gpu/LodGpuDepthPyramid.cs",
            "Render/Gpu/LodGpuDrawBackend.cs",
            "Render/Gpu/LodGpuPackedDrawBackend.cs",
            "Render/Gpu/LodGpuRuntimeProbe.cs",
            "Render/Gpu/LodHzbClassifier.cs",
            "Render/LodTerrainRenderer.CloudShadowProjection.cs",
            "Render/LodTerrainRenderer.HorizonShadowMap.cs",
            "Render/LodTerrainRenderer.LodShadowMap.cs",
            "Render/LodTerrainRenderer.PrecipitationVolume.cs",
            "Render/LodTerrainRenderer.RainFoldNoise.cs",
            "Render/LodTerrainRenderer.RainShafts.cs",
            "Render/LodTerrainRenderer.SilhouetteFog.cs",
            "Render/LodTerrainRenderer.SkyWitness.cs",
            "Render/LodTerrainRenderer.Taa.cs",
            "Render/LodTerrainRenderer.WaterDepth.cs",
            "Render/LodTerrainRenderer.WaterOit.cs",
            "Render/LodTerrainRenderer.WaterRepair.cs",
            "Render/LodTerrainRenderer.cs",
        };
        var actualGlErrorFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string path in Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(srcRoot, path).Replace('\\', '/');
            foreach (string rawLine in File.ReadLines(path))
            {
                int commentAt = rawLine.IndexOf("//", StringComparison.Ordinal);
                string code = commentAt >= 0 ? rawLine[..commentAt] : rawLine;
                if (code.Contains("GL.GetError()", StringComparison.Ordinal))
                {
                    actualGlErrorFiles.Add(rel);
                    break;
                }
            }
        }
        var unexpectedFiles = actualGlErrorFiles.Except(expectedGlErrorFiles).OrderBy(x => x).ToList();
        c.Eq(0, unexpectedFiles.Count,
            "every source file with executable GL.GetError() is explicitly classified for error isolation"
            + (unexpectedFiles.Count > 0 ? " (unclassified: " + string.Join(", ", unexpectedFiles) + ")" : ""));
    }

    sealed class ErrorCheckProbeBackend : ILodGpuDrawBackend
    {
        public bool WarmingUp;
        public bool ChecksArmed;
        public bool IsWarmingUp => WarmingUp;
        public bool Create() => true;
        public bool UploadFrame(ReadOnlySpan<byte> commands, ReadOnlySpan<byte> records) => true;
        public bool BeginCull(ReadOnlySpan<byte> boxes) => true;
        public bool EndCull() => true;
        public bool BeginDraw() => true;
        public bool DrawBatch(int vertexPage, int indexPage, int firstCommand, int commandCount) => true;
        public bool EndDraw() => true;
        public bool WillCheckErrors(int commandBytes, int recordBytes, int boxBytes, int requiredQuads, bool twoPass) => ChecksArmed;
        public void Dispose() { }
    }

    static void BenchmarkWiring(Check c)
    {
        string runner = File.ReadAllText(Path.Combine(
            GameAssemblies.RepoRoot, "scripts", "bench-windows.ps1"));
        c.True(runner.Contains("[switch]$GpuStats", StringComparison.Ordinal)
            && runner.Contains("VINTAGEHORIZONS_GPU_STATS = if ($GpuStats)",
                StringComparison.Ordinal)
            && runner.Contains("gpuStatsEnabled = [bool]$GpuStats", StringComparison.Ordinal)
            && runner.Contains("autoCommand = if ($AutoCommand)", StringComparison.Ordinal)
            && runner.Contains("gpuRender = $gpuRenderRecord", StringComparison.Ordinal)
            && runner.Contains("Seed files require -SandboxProfile", StringComparison.Ordinal)
            && runner.Contains("seedFiles = $seedRecords", StringComparison.Ordinal)
            && runner.Contains("[switch]$SeedOnly", StringComparison.Ordinal)
            && runner.Contains("VINTAGEHORIZONS_GPU_RENDERER = $GpuRenderer", StringComparison.Ordinal)
            && runner.Contains("VINTAGEHORIZONS_GPU_ARENA = $GpuArena", StringComparison.Ordinal)
            && runner.Contains("[string]$GpuFailure", StringComparison.Ordinal)
            && runner.Contains("VINTAGEHORIZONS_GPU_INJECT_FAILURE = $GpuFailure",
                StringComparison.Ordinal)
            && runner.Contains("gpuFailure = if ($GpuFailure)", StringComparison.Ordinal)
            && runner.Contains("splitNearP95Microseconds", StringComparison.Ordinal)
            && runner.Contains("splitFarP95Microseconds", StringComparison.Ordinal)
            && runner.Contains("cullTimerSamples", StringComparison.Ordinal)
            && runner.Contains("splitFarCullP95Microseconds", StringComparison.Ordinal)
            && runner.Contains("uploadP95Microseconds", StringComparison.Ordinal)
            && runner.Contains("vertexLiveMiB", StringComparison.Ordinal)
            && runner.Contains("packedLiveMiB", StringComparison.Ordinal)
            && runner.Contains("clusterLiveMiB", StringComparison.Ordinal)
            && runner.Contains("gpuRenderer = if ($GpuRenderer)", StringComparison.Ordinal)
            && runner.Contains("gpuArena = if ($GpuArena)", StringComparison.Ordinal),
            "the Windows runner pins renderer controls and records split GPU timing, upload cost, and arena memory");
    }

    static void CapabilityPolicy(Check c)
    {
        LodGpuCapabilityFacts advertised = FullCapabilities(
            entryPointsValidated: false, computeValidated: false);
        LodGpuDepthFacts observedDepth = ConventionalDepth(copyValidated: false);
        LodGpuPathDecision proposed = LodGpuCapabilityPolicy.Evaluate(advertised, observedDepth);

        c.True(proposed.TimerQueriesAvailable, "GL 4.3 advertises delayed timer queries");
        c.True(proposed.RegionalIndirectAdvertised,
            "SSBO and multi-draw facts advertise the regional path");
        c.True(proposed.HierarchicalDepthAdvertised,
            "compute, image load/store and a known depth convention advertise HZB");
        c.False(proposed.Tier1RuntimeValidated,
            "advertised features alone never select the fast path");

        LodGpuPathDecision validated = LodGpuCapabilityPolicy.Evaluate(
            FullCapabilities(entryPointsValidated: true, computeValidated: true),
            ConventionalDepth(copyValidated: true));
        c.True(validated.Tier1RuntimeValidated,
            "Tier 1 becomes eligible only after compute and depth-copy validation");

        LodGpuCapabilityFacts withoutMdi = advertised with { MultiDrawIndirectAdvertised = false };
        c.False(LodGpuCapabilityPolicy.Evaluate(withoutMdi, observedDepth)
                .RegionalIndirectAdvertised,
            "missing multi-draw support rejects regional indirect drawing independently");

        LodGpuCapabilityFacts smallSsbo = advertised with
        {
            MaxShaderStorageBlockBytes = LodGpuCapabilityPolicy.MinimumShaderStorageBlockBytes - 1
        };
        c.False(LodGpuCapabilityPolicy.Evaluate(smallSsbo, observedDepth)
                .RegionalIndirectAdvertised,
            "an advertised SSBO path with an insufficient limit remains unavailable");

        LodGpuDepthFacts unknownDepth = observedDepth with
        {
            Convention = LodGpuDepthConvention.Unknown
        };
        c.False(LodGpuCapabilityPolicy.Evaluate(advertised, unknownDepth)
                .HierarchicalDepthAdvertised,
            "an unknown depth convention rejects HZB without rejecting regional MDI");
    }

    static void RenderPathPolicy(Check c)
    {
        LodGpuPathDecision validated = LodGpuCapabilityPolicy.Evaluate(
            FullCapabilities(entryPointsValidated: true, computeValidated: true),
            ConventionalDepth(copyValidated: true));
        LodGpuPathDecision unavailable = LodGpuCapabilityPolicy.Evaluate(
            FullCapabilities(entryPointsValidated: false, computeValidated: false),
            ConventionalDepth(copyValidated: false));

        LodRenderPathSelection off = LodRenderPathPolicy.Evaluate(null, validated);
        c.Eq(LodRenderPathSelection.LegacyPath, off.VisiblePath,
            "the default Phase 1 visible renderer is legacy");
        c.False(off.ShadowEnabled,
            "the default Phase 1 policy does not activate even the metadata shadow");

        LodRenderPathSelection shadow = LodRenderPathPolicy.Evaluate("shadow", validated);
        c.True(shadow.ShadowEnabled,
            "an explicit shadow request activates only after Tier 1 runtime validation");
        c.Eq(LodRenderPathSelection.LegacyPath, shadow.VisiblePath,
            "a validated shadow request still cannot select a visible fast path");
        c.False(LodRenderPathPolicy.Evaluate("shadow", unavailable).ShadowEnabled,
            "a shadow request fails closed when runtime validation is incomplete");
        c.False(LodRenderPathPolicy.Evaluate("future-fast-path", validated).ShadowEnabled,
            "an unknown renderer value fails closed to legacy");
        c.True(LodRenderPathPolicy.RequestsRuntimeValidation("auto"),
            "auto requests the disposable runtime probes");
        c.False(LodRenderPathPolicy.RequestsRuntimeValidation("off"),
            "off does not request advanced runtime probes");
    }

    static void RenderPathLifecycle(Check c)
    {
        var identities = new LodRenderIdentityTracker();
        LodRenderResourceIdentity first = identities.PreparePublication(
            4, 99, hasOpaque: true, hasWater: false);
        identities.Commit(first);
        LodRenderResourceIdentity replacement = identities.PreparePublication(
            4, 99, hasOpaque: true, hasWater: true);
        identities.Commit(replacement);
        c.False(identities.IsCurrent(first),
            "a replaced render identity becomes stale immediately");
        c.True(identities.IsCurrent(replacement),
            "the complete replacement identity becomes current");
        c.True(replacement.SectionRenderGeneration > first.SectionRenderGeneration,
            "section render generations increase across replacements");
        c.True(replacement.OpaqueResourceGeneration > first.OpaqueResourceGeneration
            && replacement.WaterResourceGeneration > replacement.OpaqueResourceGeneration,
            "opaque and water resources receive distinct monotonic generations");
        identities.Clear(4);
        c.Eq(0, identities.Count,
            "an explicit clear removes identities even when the world epoch is unchanged");
        identities.Commit(identities.PreparePublication(
            4, 99, hasOpaque: true, hasWater: true));
        identities.BeginWorld(5);
        c.Eq(0, identities.Count,
            "a world epoch transition rejects every prior section identity as a unit");
        c.False(identities.IsCurrent(replacement),
            "an identity from the previous world cannot become current again");
        c.Throws<InvalidOperationException>(() => identities.PreparePublication(
                4, 99, hasOpaque: true, hasWater: true),
            "a delayed publication cannot move identity ownership back to an old world");

        var legacy = new FakeRenderPath("legacy", ownsGlResources: true);
        var shadow = new LodGpuShadowRenderPath();
        var warnings = new List<string>();
        using (var coordinator = new LodRenderPathCoordinator(
            legacy, shadow, warnings.Add))
        {
            coordinator.Configure(new LodRenderPathSelection(
                LodRenderPathPreference.Shadow, true,
                LodRenderPathSelection.LegacyPath, "test"));
            LodRenderResourceIdentity published = coordinator.Publish(
                7, 123, null, null, 12, 18, 4, 6, 0);
            coordinator.PrepareFrame(new LodRenderFrame(7, 10, 1, 500));
            coordinator.DrawOpaque();
            coordinator.DrawWater();

            c.Eq(1, legacy.Publications,
                "the visible legacy path owns the real publication");
            c.True(shadow.TryGet(123, out LodGpuShadowRenderPath.ShadowSection mirrored)
                && mirrored.Identity == published
                && mirrored.OpaqueIndices == 18
                && mirrored.WaterIndices == 6,
                "the GPU shadow mirrors identity and counts without retaining mesh resources");
            c.False(shadow.OwnsGlResources,
                "the Phase 1 shadow declares no GL resource ownership");
            c.Eq(2, legacy.DrawCalls,
                "opaque and water drawing both stay on legacy");
            c.Eq(0L, shadow.DrawCalls,
                "the coordinator has no Phase 1 route to shadow draw methods");
            c.Eq(0, warnings.Count,
                "a healthy shadow lifecycle does not emit a warning");
        }

        // The in-game switch may turn mirroring on and off after selection, but it may not
        // overrule capability validation, and turning it off must release what it held.
        var switchable = new LodGpuShadowRenderPath();
        legacy = new FakeRenderPath("legacy", ownsGlResources: true);
        warnings.Clear();
        using (var coordinator = new LodRenderPathCoordinator(
            legacy, switchable, warnings.Add))
        {
            var refused = new LodRenderPathSelection(
                LodRenderPathPreference.Shadow, false,
                LodRenderPathSelection.LegacyPath, "driver did not validate");
            var allowed = new LodRenderPathSelection(
                LodRenderPathPreference.Shadow, true,
                LodRenderPathSelection.LegacyPath, "validated");

            coordinator.Configure(refused);
            c.False(coordinator.ShadowEnabled, "an unvalidated driver starts with no shadow");
            c.False(coordinator.SetShadowEnabled(true, refused),
                "the in-game switch cannot enable a shadow the driver did not validate");
            c.False(coordinator.ShadowEnabled,
                "a refused switch leaves mirroring off rather than half on");

            c.True(coordinator.SetShadowEnabled(true, allowed),
                "a validated driver accepts the in-game switch");
            coordinator.Publish(13, 77, null, null, 4, 6, 0, 0, 0);
            c.Eq(1, switchable.Count, "mirroring resumes for publications after the switch");

            c.True(coordinator.SetShadowEnabled(false, allowed),
                "the in-game switch turns mirroring back off");
            c.Eq(0, switchable.Count, "switching off clears everything the shadow held");
            coordinator.Publish(13, 78, null, null, 4, 6, 0, 0, 0);
            c.Eq(0, switchable.Count, "a disabled shadow receives no further publication");
            c.Eq(2, legacy.Publications,
                "the visible path published both sections regardless of the switch");
            c.Eq(0, warnings.Count, "switching the shadow on and off warns about nothing");
        }

        // A shadow that owns real GL resources - the Phase 2 regional arenas - is admitted,
        // and the coordinator still has no route to its draw methods. Only the visible path
        // may be legacy, so a second legacy path cannot be smuggled in as the shadow.
        var resourceShadow = new FakeRenderPath("gpu-shadow", ownsGlResources: true);
        legacy = new FakeRenderPath("legacy", ownsGlResources: true);
        using (var coordinator = new LodRenderPathCoordinator(
            legacy, resourceShadow, warnings.Add))
        {
            coordinator.Configure(new LodRenderPathSelection(
                LodRenderPathPreference.Shadow, true,
                LodRenderPathSelection.LegacyPath, "test"));
            coordinator.PrepareFrame(new LodRenderFrame(11, 1, 1, 500));
            coordinator.DrawOpaque();
            coordinator.DrawWater();
            c.Eq(0, resourceShadow.DrawCalls,
                "a shadow owning GL resources still receives no draw call");
            c.Eq(2, legacy.DrawCalls, "every visible draw stays on legacy");
        }

        c.Throws<ArgumentException>(
            () => new LodRenderPathCoordinator(
                new FakeRenderPath("legacy", ownsGlResources: true),
                new FakeRenderPath("legacy", ownsGlResources: false),
                warnings.Add),
            "a second path claiming the legacy name cannot be installed as the shadow");
        c.Throws<ArgumentException>(
            () => new LodRenderPathCoordinator(
                new FakeRenderPath("gpu-shadow", ownsGlResources: true),
                new FakeRenderPath("legacy", ownsGlResources: false),
                warnings.Add),
            "the visible path cannot be anything but legacy");

        var faultingShadow = new FakeRenderPath(
            "gpu-shadow", ownsGlResources: false) { ThrowOnPublish = true };
        legacy = new FakeRenderPath("legacy", ownsGlResources: true);
        warnings.Clear();
        using (var coordinator = new LodRenderPathCoordinator(
            legacy, faultingShadow, warnings.Add))
        {
            coordinator.Configure(new LodRenderPathSelection(
                LodRenderPathPreference.Shadow, true,
                LodRenderPathSelection.LegacyPath, "test"));
            coordinator.Publish(9, 456, null, null, 1, 3, 0, 0, 0);
            c.Eq(1, legacy.Publications,
                "a shadow publication fault cannot roll back the visible legacy publication");
            c.False(coordinator.ShadowEnabled,
                "the first shadow fault permanently disables mirroring");
            c.Eq(1, warnings.Count,
                "a shadow fault is reported once while legacy continues");
        }
    }

    /// <summary>
    /// Step 1A transactional packed publication:
    /// - stages & verifies packed upload before committing visible readiness or identity;
    /// - valid empty opaque + water-only section clears opaque spans while preserving water;
    /// - failed replacement allocation retains the previous valid mirrored section & identity;
    /// - disabled shadow withholds opaque readiness while allowing water publication.
    /// </summary>
    static void TransactionalPackedPublication(Check c)
    {
        long keyA = LodWorld.SectionKey(0, 0, 0);
        long keyB = LodWorld.SectionKey(0, 1, 0);
        long keyC = LodWorld.SectionKey(0, 2, 0);
        MeshJob jobA = Fixtures.Job(Fixtures.SolidSection(yTop: 64, yBottom: 4), keyA);
        jobA.OpaqueOutput = LodGpuGeometryRetention.ClusteredPacked;
        MeshResult meshA = LodMesher.BuildMesh(jobA);

        MeshJob jobB = Fixtures.Job(Fixtures.SolidSection(yTop: 64, yBottom: 4), keyB);
        jobB.OpaqueOutput = LodGpuGeometryRetention.ClusteredPacked;
        MeshResult meshB = LodMesher.BuildMesh(jobB);

        MeshJob expandedOnlyJob = Fixtures.Job(Fixtures.SolidSection(yTop: 64, yBottom: 4), keyA);
        expandedOnlyJob.OpaqueOutput = LodGpuGeometryRetention.Expanded;
        MeshResult expandedOnly = LodMesher.BuildMesh(expandedOnlyJob);

        long singleSectionBytes = meshA.EstimatedClusteredPackedOpaqueBytes;
        long pageBytes = singleSectionBytes;
        long ceilingBytes = pageBytes * 2;
        var backend = new TransactionalFakeArenaBackend();
        LodGpuArenaLimits tight = new(pageBytes, ceilingBytes, 16);
        using var mirror = new LodGpuGeometryMirror(
            backend, ceilingBytes,
            vertexLimits: tight, indexLimits: tight,
            packedLimits: tight, clusteredPackedLimits: tight,
            retention: LodGpuGeometryRetention.ClusteredPacked);

        var legacy = new FakeRenderPath("legacy", ownsGlResources: true);
        var shadow = new LodGpuShadowRenderPath();
        shadow.AttachMirror(mirror);
        var warnings = new List<string>();
        using var coordinator = new LodRenderPathCoordinator(legacy, shadow, warnings.Add);
        var allowed = new LodRenderPathSelection(
            LodRenderPathPreference.Shadow, true, LodRenderPathSelection.LegacyPath, "validated");
        coordinator.Configure(allowed);

        // 1. Initial publish & ceiling refusal.
        bool okA = coordinator.TryPublish(
            worldEpoch: 1, sectionKey: keyA, opaque: null, water: null,
            meshA.VertexCount, meshA.IndexCount, 0, 0, 0,
            out LodRenderResourceIdentity idA, out long bytesA,
            new LodRenderGeometry(null, null, null, null, 0,
                meshA.ClusteredPackedOpaqueQuads, meshA.PackedOpaqueClusters),
            meshA.Heights, meshA.HasTextureSlots, meshA.OpaqueGroundCoverage);
        c.True(okA, "transactional packed publication succeeds without expanded arrays");
        c.Eq(singleSectionBytes, bytesA, "transactional publish reports exact clustered upload bytes");
        c.Eq(1, legacy.Publications, "visible path commits after packed staging succeeds");
        c.True(legacy.LastPublication.HasOpaque, "committed publication marks opaque ready");
        c.False(legacy.LastPublication.OpaqueWithheld, "live publication does not set OpaqueWithheld");
        c.Eq(singleSectionBytes, legacy.LastPublication.OpaqueBytes,
            "committed publication carries actual packed opaque byte count");
        c.True(coordinator.Identities.IsCurrent(idA), "identity commits after upload succeeds");
        c.True(mirror.TryGet(keyA, out LodGpuGeometryMirror.MirroredSection mirroredA),
            "packed section is live in the regional mirror");

        // 2. Wrong-format input (Expanded-only into ClusteredPacked mirror) fails and retains A.
        bool wrongFormat = coordinator.TryPublish(
            1, keyA, null, null, expandedOnly.VertexCount, expandedOnly.IndexCount, 0, 0, 0,
            out _, out long wrongFormatBytes,
            new LodRenderGeometry(expandedOnly.Xyz, expandedOnly.Rgba, expandedOnly.Indices));
        c.False(wrongFormat, "expanded-only input into a clustered mirror fails cleanly");
        c.Eq(LodGpuMirrorFailureReason.InvalidFormat, coordinator.LastFailureReason,
            "wrong-format failure is classified as InvalidFormat");
        c.Eq(0L, wrongFormatBytes, "wrong-format rejection transfers zero bytes");
        c.Eq(1, legacy.Publications, "wrong-format rejection does not commit to visible path");
        c.True(coordinator.Identities.IsCurrent(idA), "wrong-format rejection retains prior identity");
        c.True(mirror.TryGet(keyA, out LodGpuGeometryMirror.MirroredSection stillAfterWrongFormat)
            && stillAfterWrongFormat.Identity == mirroredA.Identity
            && stillAfterWrongFormat.ClusteredPackedQuads == mirroredA.ClusteredPackedQuads,
            "wrong-format rejection retains previous mirrored spans");

        // 2b. Driver page-allocation refusal (CreatePage == 0) is classified as
        // BackendAllocationFailed rather than CapacityExhausted so it retries without waiting
        // on an unrelated reclaim.
        backend.RejectCreatePage = true;
        bool pageRefused = coordinator.TryPublish(
            1, keyB, null, null, meshB.VertexCount, meshB.IndexCount, 0, 0, 0,
            out _, out long pageRefusedBytes,
            new LodRenderGeometry(null, null, null, null, 0,
                meshB.ClusteredPackedOpaqueQuads, meshB.PackedOpaqueClusters));
        backend.RejectCreatePage = false;
        c.False(pageRefused, "driver CreatePage==0 refusal fails publication cleanly");
        c.Eq(LodGpuMirrorFailureReason.BackendAllocationFailed, coordinator.LastFailureReason,
            "driver page refusal is classified as BackendAllocationFailed, not CapacityExhausted");
        c.Eq(0L, pageRefusedBytes, "driver page refusal transfers zero bytes");

        // 3. Upload refusal abandons unpublished spans immediately (zero pending retirements).
        backend.RejectUpload = true;
        bool uploadRefused = coordinator.TryPublish(
            1, keyB, null, null, meshB.VertexCount, meshB.IndexCount, 0, 0, 0,
            out _, out long refusedBytes,
            new LodRenderGeometry(null, null, null, null, 0,
                meshB.ClusteredPackedOpaqueQuads, meshB.PackedOpaqueClusters));
        backend.RejectUpload = false;
        c.False(uploadRefused, "backend upload refusal fails publication cleanly");
        c.Eq(LodGpuMirrorFailureReason.UploadRejected, coordinator.LastFailureReason,
            "backend upload refusal is classified as UploadRejected");
        c.Eq(0L, refusedBytes, "rejected upload transfers zero bytes");
        c.Eq(0, mirror.ClusteredPackedArena.PendingRetireCount,
            "failed unpublished upload abandons its span instead of fencing it");
        c.Eq(singleSectionBytes, mirror.ClusteredPackedLiveBytes,
            "failed unpublished upload leaves arena occupancy unchanged");

        // 4. Visible commit throw rolls back newly staged spans and preserves prior spans & identity.
        legacy.ThrowOnPublish = true;
        c.Throws<InvalidOperationException>(() => coordinator.TryPublish(
            1, keyA, null, null, meshA.VertexCount, meshA.IndexCount, 0, 0, 0,
            out _, out _,
            new LodRenderGeometry(null, null, null, null, 0,
                meshA.ClusteredPackedOpaqueQuads, meshA.PackedOpaqueClusters)),
            "visible publication exception propagates to caller for water disposal");
        legacy.ThrowOnPublish = false;
        c.Eq(0, mirror.ClusteredPackedArena.PendingRetireCount,
            "rolled-back replacement abandons new span without retiring the previous span");
        c.True(coordinator.Identities.IsCurrent(idA),
            "visible throw leaves previous identity committed");
        c.True(mirror.TryGet(keyA, out LodGpuGeometryMirror.MirroredSection stillAfterThrow)
            && stillAfterThrow.Identity == mirroredA.Identity
            && stillAfterThrow.ClusteredPackedQuads == mirroredA.ClusteredPackedQuads,
            "visible throw preserves previous live mirrored spans untouched");

        // 5. Fill ceiling, verify refusal + CapacityReclaimedGeneration gating on Remove + Reclaim.
        bool okB = coordinator.TryPublish(
            1, keyB, null, null, meshB.VertexCount, meshB.IndexCount, 0, 0, 0,
            out _, out _,
            new LodRenderGeometry(null, null, null, null, 0,
                meshB.ClusteredPackedOpaqueQuads, meshB.PackedOpaqueClusters));
        c.True(okB, "second section fills the tight arena ceiling");

        long reclaimGenBefore = mirror.CapacityReclaimedGeneration;
        int pubsBeforeFull = legacy.Publications;
        bool failedReplace = coordinator.TryPublish(
            1, keyA, null, null, meshA.VertexCount, meshA.IndexCount, 0, 0, 0,
            out _, out long failedBytes,
            new LodRenderGeometry(null, null, null, null, 0,
                meshA.ClusteredPackedOpaqueQuads, meshA.PackedOpaqueClusters));
        c.False(failedReplace, "replacement over a full arena fails cleanly");
        c.Eq(LodGpuMirrorFailureReason.CapacityExhausted, coordinator.LastFailureReason,
            "ceiling refusal is classified as CapacityExhausted");
        c.Eq(0L, failedBytes, "allocation refusal reports zero transferred bytes");
        c.Eq(reclaimGenBefore, mirror.CapacityReclaimedGeneration,
            "failed allocation does not spuriously advance capacity-reclaimed generation");
        c.Eq(pubsBeforeFull, legacy.Publications, "failed replacement does not commit to the visible path");
        c.True(coordinator.Identities.IsCurrent(idA),
            "failed replacement preserves the previous valid identity");
        c.True(mirror.TryGet(keyA, out LodGpuGeometryMirror.MirroredSection stillA)
            && stillA.Identity == mirroredA.Identity
            && stillA.ClusteredPackedQuads == mirroredA.ClusteredPackedQuads,
            "failed replacement retains the previous valid mirrored spans live");

        // Remove fences B's span; until fences signal and Reclaim runs, generation stays put.
        coordinator.Remove(1, keyB);
        c.Eq(0, mirror.Reclaim(), "unsignaled fences reclaim nothing");
        c.Eq(reclaimGenBefore, mirror.CapacityReclaimedGeneration,
            "unsignaled reclaim does not advance capacity-reclaimed generation");
        backend.SignalFences = true;
        c.True(mirror.Reclaim() > 0, "signaled fence reclaims B's retired span");
        c.True(mirror.CapacityReclaimedGeneration > reclaimGenBefore,
            "reclaiming retired spans advances capacity-reclaimed generation");
        backend.SignalFences = false;

        bool okCAfterReclaim = coordinator.TryPublish(
            1, keyC, null, null, meshB.VertexCount, meshB.IndexCount, 0, 0, 0,
            out _, out _,
            new LodRenderGeometry(null, null, null, null, 0,
                meshB.ClusteredPackedOpaqueQuads, meshB.PackedOpaqueClusters));
        c.True(okCAfterReclaim, "previously blocked upload succeeds after Remove + Reclaim frees capacity");

        // 6. Valid empty opaque + water-only (both null water and real water MeshRef).
        bool okWaterNull = coordinator.TryPublish(
            1, keyA, opaque: null, water: null,
            opaqueVertices: 0, opaqueIndices: 0, waterVertices: 4, waterIndices: 6, 0,
            out LodRenderResourceIdentity idWaterNull, out long waterOnlyOpaqueBytes);
        c.True(okWaterNull, "valid empty opaque + water-only counts publish cleanly");
        c.Eq(0L, waterOnlyOpaqueBytes, "water-only section uploads zero opaque bytes");
        c.Eq(0L, idWaterNull.WaterResourceGeneration,
            "null water MeshRef explicitly records zero WaterResourceGeneration");
        c.False(mirror.TryGet(keyA, out _), "empty opaque result retires previous opaque mirror entry");
        c.False(legacy.LastPublication.HasOpaque, "water-only publication clears opaque readiness");
        c.Eq(6, legacy.LastPublication.WaterIndices, "water-only publication keeps water geometry intact");
        c.True(coordinator.Identities.IsCurrent(idWaterNull), "water-only publication commits its identity");

        // 7. Off -> on -> verify lifecycle with live opaque + water + seam repair mask.
        backend.SignalFences = true;
        mirror.Reclaim();
        backend.SignalFences = false;
        var liveWaterA = new FakeMeshRef();
        bool okMixedA = coordinator.TryPublish(
            1, keyA, opaque: null, water: liveWaterA,
            meshA.VertexCount, meshA.IndexCount, waterVertices: 4, waterIndices: 6,
            assumedCoveredSides: 0b0101,
            out LodRenderResourceIdentity idMixedA, out _,
            new LodRenderGeometry(null, null, null, null, 0,
                meshA.ClusteredPackedOpaqueQuads, meshA.PackedOpaqueClusters),
            meshA.Heights, meshA.HasTextureSlots, meshA.OpaqueGroundCoverage);
        c.True(okMixedA, "mixed opaque + water section publishes cleanly");
        c.True(idMixedA.OpaqueResourceGeneration > 0 && idMixedA.WaterResourceGeneration > 0,
            "mixed section allocates both opaque and water resource generations");
        c.Eq((byte)0b0101, legacy.LastPublication.AssumedCoveredSides,
            "mixed section preserves assumedCoveredSides seam mask");

        c.True(coordinator.SetShadowEnabled(false, allowed), "shadow disables cleanly");
        coordinator.InvalidateOpaqueIdentities();
        c.False(coordinator.Identities.TryGet(keyC, out _),
            "opaque-only section identity is cleared on arena teardown");
        c.True(coordinator.Identities.TryGet(keyA, out LodRenderResourceIdentity idWaterPreserved)
            && idWaterPreserved.OpaqueResourceGeneration == 0
            && idWaterPreserved.WaterResourceGeneration == idMixedA.WaterResourceGeneration,
            "mixed section clears opaque identity while preserving live water identity");

        bool okWhileOff = coordinator.TryPublish(
            1, keyA, opaque: null, water: liveWaterA,
            meshA.VertexCount, meshA.IndexCount, waterVertices: 4, waterIndices: 6,
            assumedCoveredSides: 0b1010,
            out LodRenderResourceIdentity idOffWater, out long offBytes,
            new LodRenderGeometry(null, null, null, null, 0,
                meshA.ClusteredPackedOpaqueQuads, meshA.PackedOpaqueClusters),
            meshA.Heights, meshA.HasTextureSlots, meshA.OpaqueGroundCoverage);
        c.True(okWhileOff, "publication while shadow is off still admits water");
        c.Eq(0L, offBytes, "disabled shadow uploads zero opaque bytes");
        c.False(legacy.LastPublication.HasOpaque, "disabled shadow withholds opaque readiness");
        c.True(legacy.LastPublication.OpaqueWithheld, "disabled shadow marks OpaqueWithheld for targeted backfill");
        c.Eq(0, legacy.LastPublication.OpaqueIndices, "disabled shadow clears opaque index count");
        c.Eq(default(LodMeshGroundCoverage), legacy.LastPublication.OpaqueGroundCoverage,
            "disabled shadow claims no opaque ground coverage");
        c.Eq(6, legacy.LastPublication.WaterIndices, "disabled shadow preserves water publication");
        c.True(idOffWater.WaterResourceGeneration > 0, "disabled shadow preserves water resource identity");
        c.Eq((byte)0b1010, legacy.LastPublication.AssumedCoveredSides,
            "disabled shadow preserves water AssumedCoveredSides seam-repair mask");

        // 8. Re-attach in verify mode, test verification mismatch & backend exception fault path.
        var verifyBackend = new TransactionalFakeArenaBackend();
        using var verifyMirror = new LodGpuGeometryMirror(
            verifyBackend, ceilingBytes, verify: true,
            vertexLimits: tight, indexLimits: tight,
            packedLimits: tight, clusteredPackedLimits: tight,
            retention: LodGpuGeometryRetention.ClusteredPacked);
        c.True(coordinator.SetShadowEnabled(true, allowed), "shadow re-enables cleanly");
        shadow.AttachMirror(verifyMirror);

        bool okVerifyA = coordinator.TryPublish(
            1, keyA, opaque: null, water: liveWaterA,
            meshA.VertexCount, meshA.IndexCount, waterVertices: 4, waterIndices: 6, 0b0011,
            out LodRenderResourceIdentity idVerifyA, out long verifyBytesA,
            new LodRenderGeometry(null, null, null, null, 0,
                meshA.ClusteredPackedOpaqueQuads, meshA.PackedOpaqueClusters));
        c.True(okVerifyA, "re-enabled verify mirror publishes and verifies cleanly");
        c.Eq(singleSectionBytes, verifyBytesA, "verified publish reports exact uploaded bytes");
        c.Eq(1L, verifyMirror.VerifiedSections, "verify mirror increments verified section count");

        verifyBackend.CorruptReadback = true;
        long verifyReclaimGen = verifyMirror.CapacityReclaimedGeneration;
        bool verifyMismatch = coordinator.TryPublish(
            1, keyA, opaque: null, water: liveWaterA,
            meshA.VertexCount, meshA.IndexCount, waterVertices: 4, waterIndices: 6, 0b0011,
            out _, out long mismatchTransferredBytes,
            new LodRenderGeometry(null, null, null, null, 0,
                meshA.ClusteredPackedOpaqueQuads, meshA.PackedOpaqueClusters));
        verifyBackend.CorruptReadback = false;
        c.False(verifyMismatch, "corrupted readback fails verification cleanly");
        c.Eq(LodGpuMirrorFailureReason.VerificationMismatch, coordinator.LastFailureReason,
            "readback mismatch is classified as VerificationMismatch");
        c.Eq(singleSectionBytes, mismatchTransferredBytes,
            "verification-failed upload still reports transferred bytes for telemetry");
        c.Eq(1L, verifyMirror.VerificationFailures, "verification failure counter increments");
        c.Eq(0, verifyMirror.ClusteredPackedArena.PendingRetireCount,
            "verification-failed span is abandoned immediately rather than fenced");
        c.Eq(singleSectionBytes, verifyMirror.ClusteredPackedLiveBytes,
            "verification-failed bytes are excluded from live occupancy");
        c.True(coordinator.Identities.IsCurrent(idVerifyA),
            "verification failure retains previous valid identity");

        // Recovery on an idle mirror: without any Remove or Reclaim, a transient verification
        // mismatch succeeds on retry because the failed span was immediately abandoned.
        bool recoveredAfterMismatch = coordinator.TryPublish(
            1, keyA, opaque: null, water: liveWaterA,
            meshA.VertexCount, meshA.IndexCount, waterVertices: 4, waterIndices: 6, 0b0011,
            out LodRenderResourceIdentity idRecoveredA, out _,
            new LodRenderGeometry(null, null, null, null, 0,
                meshA.ClusteredPackedOpaqueQuads, meshA.PackedOpaqueClusters));
        c.True(recoveredAfterMismatch, "transient verification mismatch recovers on retry without reclaim");
        c.Eq(verifyReclaimGen, verifyMirror.CapacityReclaimedGeneration,
            "recovery succeeded without needing an unrelated reclaim");
        c.True(coordinator.Identities.IsCurrent(idRecoveredA),
            "recovered publication commits its new identity");
        c.Eq(0, warnings.Count, "expected transactional lifecycle and verification mismatch emit no warnings");

        int pubsBeforeFault = legacy.Publications;
        verifyBackend.SignalFences = true;
        verifyMirror.Reclaim();
        verifyBackend.SignalFences = false;
        verifyBackend.ThrowOnUpload = true;
        bool faultResult = coordinator.TryPublish(
            1, keyB, opaque: null, water: null,
            meshB.VertexCount, meshB.IndexCount, 0, 0, 0,
            out _, out _,
            new LodRenderGeometry(null, null, null, null, 0,
                meshB.ClusteredPackedOpaqueQuads, meshB.PackedOpaqueClusters));
        verifyBackend.ThrowOnUpload = false;
        c.False(faultResult, "backend Upload exception returns false cleanly");
        c.False(coordinator.ShadowEnabled, "backend Upload exception disables ShadowEnabled");
        c.Eq(pubsBeforeFault, legacy.Publications, "backend exception makes no visible publication");
        c.Eq(1, warnings.Count, "backend exception logs a single warning");

        bool nextAfterFault = coordinator.TryPublish(
            1, keyB, opaque: null, water: liveWaterA,
            meshB.VertexCount, meshB.IndexCount, waterVertices: 4, waterIndices: 6, 0b0100,
            out _, out long afterFaultBytes,
            new LodRenderGeometry(null, null, null, null, 0,
                meshB.ClusteredPackedOpaqueQuads, meshB.PackedOpaqueClusters));
        c.True(nextAfterFault, "next call after shadow fault routes through the withheld branch");
        c.Eq(0L, afterFaultBytes, "withheld branch after fault uploads zero opaque bytes");
        c.False(legacy.LastPublication.HasOpaque, "withheld branch after fault withholds opaque readiness");
        c.True(legacy.LastPublication.OpaqueWithheld, "withheld branch after fault marks OpaqueWithheld");
        c.Eq((byte)0b0100, legacy.LastPublication.AssumedCoveredSides,
            "withheld branch after fault preserves water seam-repair mask");

        // 9. Behavioral check: while the GPU path is unavailable, withheld dry sections
        // become terminal for radial demand so they never remesh in a loop and never
        // starve farther water waves; re-enabling shadow clears the terminal gate.
        var planner = new LodRadialDemandPlanner(outstandingLimit: 2, requestsPerFrame: 1);
        long nearDry = LodWorld.SectionKey(0, 0, 0);
        long farWater = LodWorld.SectionKey(0, 2, 0);
        var available = new HashSet<long> { nearDry, farWater };
        var liveOpaque = new HashSet<long>();
        var liveWater = new HashSet<long>();
        var withheld = new HashSet<long>();
        var requested = new List<long>();
        var offShadow = new LodGpuShadowRenderPath();
        var trackedLegacy = new LodLegacyRenderPath(
            publish: pub =>
            {
                long k = pub.Identity.SectionKey;
                if (pub.OpaqueWithheld) withheld.Add(k);
                else withheld.Remove(k);
                if (pub.HasOpaque) liveOpaque.Add(k);
                else liveOpaque.Remove(k);
                if (pub.Water != null) liveWater.Add(k);
                else liveWater.Remove(k);
            },
            remove: (_, _) => { },
            prepareFrame: _ => { },
            drawOpaque: () => { },
            drawWater: () => { },
            clear: _ => { });
        using var offCoord = new LodRenderPathCoordinator(trackedLegacy, offShadow, _ => { });
        offCoord.Configure(new LodRenderPathSelection(
            LodRenderPathPreference.Off, false, LodRenderPathSelection.LegacyPath, "off"));
        Predicate<long> isReady = k => liveOpaque.Contains(k) || liveWater.Contains(k);
        Predicate<long> isTerminal = k => withheld.Contains(k) && !offCoord.ShadowEnabled;

        planner.Pump(available, 1, 1, 32, 32, 0, 512, isReady, _ => false, isTerminal, k =>
        {
            requested.Add(k);
            offCoord.TryPublish(1, k, null, null, meshA.VertexCount, meshA.IndexCount, 0, 0, 0,
                out _, out _, new LodRenderGeometry(null, null, null, null, 0,
                    meshA.ClusteredPackedOpaqueQuads, meshA.PackedOpaqueClusters));
            return true;
        });
        c.Eq(1, requested.Count, "first pump requests the nearest dry section once");
        c.Eq(nearDry, requested[0], "nearest dry section is admitted first");
        c.True(withheld.Contains(nearDry), "dry section published while shadow is off enters opaqueWithheld");

        planner.Pump(available, 1, 1, 32, 32, 0, 512, isReady, _ => false, isTerminal, k =>
        {
            requested.Add(k);
            offCoord.TryPublish(1, k, null, liveWaterA, 0, 0, 4, 6, 0, out _, out _);
            return true;
        });
        c.Eq(2, requested.Count, "second pump advances past withheld dry section instead of looping on it");
        c.Eq(farWater, requested[1], "farther water section is admitted once near dry section is withheld");
        c.True(liveWater.Contains(farWater), "farther water section publishes cleanly while shadow is off");
    }

    sealed class FakeMeshRef : Vintagestory.API.Client.MeshRef
    {
        public override bool Initialized => true;
        public override void Dispose() { }
    }

    sealed class TransactionalFakeArenaBackend : ILodGpuArenaBackend
    {
        int nextPage = 1;
        long nextFence = 1;
        readonly Dictionary<(LodGpuArenaKind, int), byte[]> pages = new();

        public bool RejectCreatePage { get; set; }
        public bool RejectUpload { get; set; }
        public bool CorruptReadback { get; set; }
        public bool ThrowOnUpload { get; set; }
        public bool SignalFences { get; set; }

        public int CreatePage(LodGpuArenaKind kind, long bytes)
        {
            if (RejectCreatePage) return 0;
            int id = nextPage++;
            pages[(kind, id)] = new byte[bytes];
            return id;
        }

        public bool Upload(LodGpuArenaKind kind, int page, long offset, ReadOnlySpan<byte> data)
        {
            if (ThrowOnUpload) throw new InvalidOperationException("injected backend upload fault");
            if (RejectUpload) return false;
            if (!pages.TryGetValue((kind, page), out byte[]? buffer)) return false;
            data.CopyTo(buffer.AsSpan((int)offset, data.Length));
            return true;
        }

        public bool TryRead(LodGpuArenaKind kind, int page, long offset, Span<byte> destination)
        {
            if (!pages.TryGetValue((kind, page), out byte[]? buffer)) return false;
            buffer.AsSpan((int)offset, destination.Length).CopyTo(destination);
            if (CorruptReadback && destination.Length > 0) destination[0] ^= 0xFF;
            return true;
        }

        public void DeletePage(LodGpuArenaKind kind, int page) => pages.Remove((kind, page));
        public long CreateFence() => nextFence++;
        public bool FenceSignaled(long fence) => SignalFences;
        public void DeleteFence(long fence) { }
    }

    static void GlStateOwnership(Check c)
    {
        var api = new FakeGlStateApi
        {
            Program = 7,
            GenericSsbo = 11,
            IndexedSsbo = 13,
            IndexedSsbo1 = 37,
            IndexedSsbo2 = 41,
            IndexedSsbo3 = 43,
            DrawFramebuffer = 17,
            ReadFramebuffer = 19,
            ActiveTexture = LodGlStateGuard.Texture0 + 3,
            CopyWriteBuffer = 31,
        };
        api.Textures[LodGlStateGuard.Texture0] = 23;
        api.Textures[api.ActiveTexture] = 29;
        LodGlStateSnapshot incoming = LodGlStateGuard.Capture(
            api,
            LodGlStateMask.Program
            | LodGlStateMask.ShaderStorageBuffer
            | LodGlStateMask.Framebuffers
            | LodGlStateMask.Texture2DUnit0
            | LodGlStateMask.CopyWriteBuffer);

        api.Program = 101;
        api.GenericSsbo = 103;
        api.IndexedSsbo = 107;
        api.IndexedSsbo1 = 109;
        api.IndexedSsbo2 = 111;
        api.IndexedSsbo3 = 113;
        api.DrawFramebuffer = 109;
        api.ReadFramebuffer = 113;
        api.ActiveTexture = LodGlStateGuard.Texture0 + 1;
        api.Textures[LodGlStateGuard.Texture0] = 127;
        api.CopyWriteBuffer = 131;
        api.Operations.Clear();
        api.ReadbackCount = 0;

        c.True(LodGlStateGuard.TryRestore(api, incoming, out string failure, verify: false),
            "the shared GL guard restores every requested state group exactly");
        c.Eq(0, api.ReadbackCount,
            "steady-frame GL state restore issues zero verification readback queries");
        c.Eq("", failure, "an exact GL state restore has no failure reason");
        c.Eq(7, api.Program, "the incoming shader program is restored");
        c.Eq(11, api.GenericSsbo,
            "the incoming generic SSBO binding survives indexed restoration");
        c.Eq(13, api.IndexedSsbo, "the incoming indexed SSBO binding is restored");

        // Slot 1 as well as slot 0. Both compute passes bind two buffers, and only slot 0
        // used to be put back, so slot 1 kept pointing into a mod-owned buffer for the rest
        // of the frame. The cull pass makes that a second site, and the buffer it leaves
        // bound there is the one the driver reads draw commands from.
        c.Eq(37, api.IndexedSsbo1, "the incoming indexed SSBO binding at slot one is restored");
        c.Eq(41, api.IndexedSsbo2,
            "the incoming indexed SSBO binding at slot two is restored for live counters");
        c.Eq(43, api.IndexedSsbo3,
            "the incoming indexed SSBO binding at slot three is restored for flicker capture");
        c.Eq(17, api.DrawFramebuffer, "the incoming draw framebuffer is restored");
        c.Eq(19, api.ReadFramebuffer, "the incoming read framebuffer is restored");
        c.Eq(LodGlStateGuard.Texture0 + 3, api.ActiveTexture,
            "the incoming active texture unit is restored");
        c.Eq(23, api.Textures[LodGlStateGuard.Texture0],
            "texture unit zero's 2D binding is restored independently");
        c.Eq(31, api.CopyWriteBuffer,
            "the copy-write binding the arenas transfer through is restored exactly");
        c.True(api.Operations.IndexOf("indexed-ssbo")
            < api.Operations.IndexOf("generic-ssbo"),
            "indexed SSBO restoration occurs before generic restoration");
        c.True(api.Operations.IndexOf("indexed-ssbo-1")
            < api.Operations.IndexOf("generic-ssbo"),
            "and so does slot one, since binding it also moves the generic binding");

        // Explicit verification mode reads bindings back and reports driver mismatches.
        api.ReadbackCount = 0;
        c.True(LodGlStateGuard.TryRestore(api, incoming, out string verifyOk, verify: true),
            "verified GL state restore succeeds when bindings match");
        c.Eq("", verifyOk, "verified GL state restore has no failure reason");
        c.True(api.ReadbackCount > 0, "verified GL state restore performs driver readbacks");
        api.Program = 999;
        api.IgnoreUseProgram = true;
        c.False(LodGlStateGuard.TryRestore(api, incoming, out string mismatchFailure, verify: true),
            "verified GL state restore detects when a binding failed to restore");
        c.True(mismatchFailure.Contains("program binding", StringComparison.Ordinal),
            "verified GL state restore names the mismatched binding");
        api.IgnoreUseProgram = false;
    }

    static void DepthConvention(Check c)
    {
        c.Eq(LodGpuDepthConvention.Conventional,
            LodGpuCapabilityPolicy.ClassifyDepthConvention("Lequal", 1.0),
            "less-or-equal with a far clear value is conventional depth");
        c.Eq(LodGpuDepthConvention.Reversed,
            LodGpuCapabilityPolicy.ClassifyDepthConvention("Greater", 0.0),
            "greater with a near clear value is reversed depth");
        c.Eq(LodGpuDepthConvention.Unknown,
            LodGpuCapabilityPolicy.ClassifyDepthConvention("Lequal", 0.0),
            "a contradictory comparison and clear value fails closed to unknown");
        c.Eq(LodGpuDepthConvention.Unknown,
            LodGpuCapabilityPolicy.ClassifyDepthConvention("Always", 1.0),
            "a non-occluding depth function is not guessed");

        // Pure depth-facts cache reuse policy: rejects GL handle reuse on a rebuilt
        // framebuffer object, live depth-convention changes, resizes, and overrides.
        var primaryA = new object();
        var primaryB = new object();
        c.True(LodGpuDepthCachePolicy.CanReuse(
            probeEveryFrame: false, cacheValid: true,
            primaryA, primaryA, primaryDisposed: false,
            cachedDrawFbo: 1, activeDrawFbo: 1, primaryFboId: 1,
            cachedDepthTexture: 4, primaryDepthTexture: 4,
            cachedWidth: 1920, cachedHeight: 1080, frameWidth: 1920, frameHeight: 1080,
            cachedDepthFunc: 513, liveDepthFunc: 513,
            cachedClearDepth: 1.0, liveClearDepth: 1.0),
            "matching framebuffer object, IDs, size, and depth convention reuse cached depth facts");
        c.False(LodGpuDepthCachePolicy.CanReuse(
            probeEveryFrame: false, cacheValid: true,
            primaryA, primaryB, primaryDisposed: false,
            cachedDrawFbo: 1, activeDrawFbo: 1, primaryFboId: 1,
            cachedDepthTexture: 4, primaryDepthTexture: 4,
            cachedWidth: 1920, cachedHeight: 1080, frameWidth: 1920, frameHeight: 1080,
            cachedDepthFunc: 513, liveDepthFunc: 513,
            cachedClearDepth: 1.0, liveClearDepth: 1.0),
            "reused GL FBO and texture IDs on a new FrameBufferRef object force a fresh probe");
        c.False(LodGpuDepthCachePolicy.CanReuse(
            probeEveryFrame: true, cacheValid: true,
            primaryA, primaryA, primaryDisposed: false,
            cachedDrawFbo: 1, activeDrawFbo: 1, primaryFboId: 1,
            cachedDepthTexture: 4, primaryDepthTexture: 4,
            cachedWidth: 1920, cachedHeight: 1080, frameWidth: 1920, frameHeight: 1080,
            cachedDepthFunc: 513, liveDepthFunc: 513,
            cachedClearDepth: 1.0, liveClearDepth: 1.0),
            "probeEveryFrame override disables depth-facts cache reuse");
        c.False(LodGpuDepthCachePolicy.CanReuse(
            probeEveryFrame: false, cacheValid: true,
            primaryA, primaryA, primaryDisposed: false,
            cachedDrawFbo: 1, activeDrawFbo: 1, primaryFboId: 1,
            cachedDepthTexture: 4, primaryDepthTexture: 4,
            cachedWidth: 1920, cachedHeight: 1080, frameWidth: 1920, frameHeight: 1080,
            cachedDepthFunc: 513, liveDepthFunc: 516,
            cachedClearDepth: 1.0, liveClearDepth: 1.0),
            "live DepthFunc change invalidates cached depth facts");
        c.False(LodGpuDepthCachePolicy.CanReuse(
            probeEveryFrame: false, cacheValid: true,
            primaryA, primaryA, primaryDisposed: false,
            cachedDrawFbo: 1, activeDrawFbo: 1, primaryFboId: 1,
            cachedDepthTexture: 4, primaryDepthTexture: 4,
            cachedWidth: 1920, cachedHeight: 1080, frameWidth: 1920, frameHeight: 1080,
            cachedDepthFunc: 513, liveDepthFunc: 513,
            cachedClearDepth: 1.0, liveClearDepth: 0.0),
            "live ClearDepth change invalidates cached depth facts");
        c.False(LodGpuDepthCachePolicy.CanReuse(
            probeEveryFrame: false, cacheValid: true,
            primaryA, primaryA, primaryDisposed: false,
            cachedDrawFbo: 1, activeDrawFbo: 2, primaryFboId: 2,
            cachedDepthTexture: 4, primaryDepthTexture: 4,
            cachedWidth: 1920, cachedHeight: 1080, frameWidth: 1920, frameHeight: 1080,
            cachedDepthFunc: 513, liveDepthFunc: 513,
            cachedClearDepth: 1.0, liveClearDepth: 1.0),
            "active draw framebuffer mismatch invalidates cached depth facts");
        c.False(LodGpuDepthCachePolicy.CanReuse(
            probeEveryFrame: false, cacheValid: false,
            primaryA, primaryA, primaryDisposed: false,
            cachedDrawFbo: 1, activeDrawFbo: 1, primaryFboId: 1,
            cachedDepthTexture: 4, primaryDepthTexture: 4,
            cachedWidth: 1920, cachedHeight: 1080, frameWidth: 1920, frameHeight: 1080,
            cachedDepthFunc: 513, liveDepthFunc: 513,
            cachedClearDepth: 1.0, liveClearDepth: 1.0),
            "invalid cache flag forces a fresh probe");
        c.False(LodGpuDepthCachePolicy.CanReuse(
            probeEveryFrame: false, cacheValid: true,
            null, null, primaryDisposed: false,
            cachedDrawFbo: 1, activeDrawFbo: 1, primaryFboId: 1,
            cachedDepthTexture: 4, primaryDepthTexture: 4,
            cachedWidth: 1920, cachedHeight: 1080, frameWidth: 1920, frameHeight: 1080,
            cachedDepthFunc: 513, liveDepthFunc: 513,
            cachedClearDepth: 1.0, liveClearDepth: 1.0),
            "null primary framebuffer forces a fresh probe");
        c.False(LodGpuDepthCachePolicy.CanReuse(
            probeEveryFrame: false, cacheValid: true,
            primaryA, primaryA, primaryDisposed: true,
            cachedDrawFbo: 1, activeDrawFbo: 1, primaryFboId: 1,
            cachedDepthTexture: 4, primaryDepthTexture: 4,
            cachedWidth: 1920, cachedHeight: 1080, frameWidth: 1920, frameHeight: 1080,
            cachedDepthFunc: 513, liveDepthFunc: 513,
            cachedClearDepth: 1.0, liveClearDepth: 1.0),
            "disposed primary framebuffer forces a fresh probe");
        c.False(LodGpuDepthCachePolicy.CanReuse(
            probeEveryFrame: false, cacheValid: true,
            primaryA, primaryA, primaryDisposed: false,
            cachedDrawFbo: 1, activeDrawFbo: 1, primaryFboId: 2,
            cachedDepthTexture: 4, primaryDepthTexture: 4,
            cachedWidth: 1920, cachedHeight: 1080, frameWidth: 1920, frameHeight: 1080,
            cachedDepthFunc: 513, liveDepthFunc: 513,
            cachedClearDepth: 1.0, liveClearDepth: 1.0),
            "primary FBO ID mismatch alone invalidates cached depth facts");
        c.False(LodGpuDepthCachePolicy.CanReuse(
            probeEveryFrame: false, cacheValid: true,
            primaryA, primaryA, primaryDisposed: false,
            cachedDrawFbo: 0, activeDrawFbo: 0, primaryFboId: 0,
            cachedDepthTexture: 4, primaryDepthTexture: 4,
            cachedWidth: 1920, cachedHeight: 1080, frameWidth: 1920, frameHeight: 1080,
            cachedDepthFunc: 513, liveDepthFunc: 513,
            cachedClearDepth: 1.0, liveClearDepth: 1.0),
            "zero draw FBO handle never reuses cached depth facts");
        c.False(LodGpuDepthCachePolicy.CanReuse(
            probeEveryFrame: false, cacheValid: true,
            primaryA, primaryA, primaryDisposed: false,
            cachedDrawFbo: 1, activeDrawFbo: 1, primaryFboId: 1,
            cachedDepthTexture: 0, primaryDepthTexture: 0,
            cachedWidth: 1920, cachedHeight: 1080, frameWidth: 1920, frameHeight: 1080,
            cachedDepthFunc: 513, liveDepthFunc: 513,
            cachedClearDepth: 1.0, liveClearDepth: 1.0),
            "zero depth texture handle never reuses cached depth facts");
        c.False(LodGpuDepthCachePolicy.CanReuse(
            probeEveryFrame: false, cacheValid: true,
            primaryA, primaryA, primaryDisposed: false,
            cachedDrawFbo: 1, activeDrawFbo: 1, primaryFboId: 1,
            cachedDepthTexture: 4, primaryDepthTexture: 5,
            cachedWidth: 1920, cachedHeight: 1080, frameWidth: 1920, frameHeight: 1080,
            cachedDepthFunc: 513, liveDepthFunc: 513,
            cachedClearDepth: 1.0, liveClearDepth: 1.0),
            "changed depth texture ID on same FrameBufferRef invalidates cache");
        c.False(LodGpuDepthCachePolicy.CanReuse(
            probeEveryFrame: false, cacheValid: true,
            primaryA, primaryA, primaryDisposed: false,
            cachedDrawFbo: 1, activeDrawFbo: 1, primaryFboId: 1,
            cachedDepthTexture: 4, primaryDepthTexture: 4,
            cachedWidth: 1920, cachedHeight: 1080, frameWidth: 2560, frameHeight: 1080,
            cachedDepthFunc: 513, liveDepthFunc: 513,
            cachedClearDepth: 1.0, liveClearDepth: 1.0),
            "width-only resize invalidates cached depth facts");
        c.False(LodGpuDepthCachePolicy.CanReuse(
            probeEveryFrame: false, cacheValid: true,
            primaryA, primaryA, primaryDisposed: false,
            cachedDrawFbo: 1, activeDrawFbo: 1, primaryFboId: 1,
            cachedDepthTexture: 4, primaryDepthTexture: 4,
            cachedWidth: 1920, cachedHeight: 1080, frameWidth: 1920, frameHeight: 1440,
            cachedDepthFunc: 513, liveDepthFunc: 513,
            cachedClearDepth: 1.0, liveClearDepth: 1.0),
            "height-only resize invalidates cached depth facts");
    }

    static void DelayedTimerRing(Check c)
    {
        var api = new FakeGpuTimerApi();
        using var ring = new LodGpuTimerRing(api, slotCount: 2);
        var cost = new LodPhaseCost();

        c.True(ring.TryBegin(), "an empty delayed timer slot begins");
        ring.End();
        c.Eq(1, ring.PendingCount, "ending a timer publishes one pending result");

        ring.Poll(ref cost);
        c.Eq(0, cost.Calls, "an unavailable GPU result is not consumed");
        c.Eq(0, api.ResultReads, "availability is checked before reading a timer result");

        api.MakeAllAvailable(1_000_000);
        ring.Poll(ref cost);
        c.Eq(1, cost.Calls, "an available delayed result becomes one sample");
        c.True(cost.MaxUs >= 999 && cost.MaxUs <= 1001,
            "GPU nanoseconds convert to the existing microsecond histogram scale");

        c.True(ring.TryBegin(), "the second ring slot begins");
        ring.End();
        c.True(ring.TryBegin(), "the first slot can be reused after its result is consumed");
        ring.End();
        c.False(ring.TryBegin(), "a full pending ring skips timing instead of waiting");
        c.Eq(1, ring.UnavailableSlots, "ring-full timing skips are observable");

        ring.ResetInterval();
        api.MakeAllAvailable(2_000_000);
        ring.Poll(ref cost);
        c.Eq(1, cost.Calls,
            "results issued before an interval reset cannot enter the new interval");

        api.TargetFree = false;
        c.False(ring.TryBegin(), "an occupied time-elapsed target is left untouched");
        c.Eq(1, ring.TargetBusy, "time-query target conflicts are observable");
    }

    static void DelayedTimestampRing(Check c)
    {
        var api = new FakeGpuTimestampApi();
        using var ring = new LodGpuTimestampRing(api, slotCount: 2);
        var cost = new LodPhaseCost();

        api.NextTimestamp = 1_000_000;
        c.True(ring.TryBegin(), "an empty timestamp-pair slot begins inside another timer");
        api.NextTimestamp = 1_125_000;
        ring.End();
        c.Eq(1, ring.PendingCount, "ending a timestamp pair publishes one pending result");

        ring.Poll(ref cost);
        c.Eq(0L, cost.Calls, "an unavailable timestamp pair is not consumed");
        api.ResultsAvailable = true;
        ring.Poll(ref cost);
        c.Eq(1L, cost.Calls, "an available timestamp pair becomes one sample");
        c.True(cost.MaxUs >= 124 && cost.MaxUs <= 126,
            "the timestamp difference, not either absolute timestamp, enters the histogram");

        api.NextTimestamp = 2_000_000;
        c.True(ring.TryBegin(), "a timestamp slot begins for a discarded dispatch");
        api.NextTimestamp = 2_001_000;
        ring.Discard();
        ring.Poll(ref cost);
        c.Eq(1L, cost.Calls, "a dispatch that never ran cannot dilute live cull timing");

        api.ResultsAvailable = false;
        c.True(ring.TryBegin(), "the first pair can be pending");
        ring.End();
        c.True(ring.TryBegin(), "the second pair can be pending");
        ring.End();
        c.False(ring.TryBegin(), "a full timestamp ring skips timing instead of waiting");
        c.Eq(1, ring.UnavailableSlots, "timestamp ring-full skips are observable");
    }

    static void FrameTimestampCorrelation(Check c)
    {
        var api = new FakeGpuTimestampApi();
        using var ring = new LodFrameGpuQueries(api);
        ring.BeginFrame(17, 21);
        api.NextTimestamp = 100;
        int oit = ring.Begin("OIT");
        api.NextTimestamp = 130;
        int rain = ring.Begin("rain");
        api.NextTimestamp = 180;
        ring.End(rain);
        api.NextTimestamp = 300;
        ring.End(oit);
        ring.EndFrame();

        c.False(ring.TryRead(23, out _, out _), "two frames are too soon to poll GPU work");
        c.False(ring.TryRead(24, out _, out _), "an unavailable result stays pending");
        api.ResultsAvailable = true;
        c.True(ring.TryRead(25, out int frame, out var spans), "the delayed GPU read succeeds");
        c.Eq(17, frame, "results belong to the frame that issued the commands");
        c.SeqEq(new[] { new LodFrameGpuQueries.Span("OIT", 100, 300), new("rain", 130, 180) },
            spans, "nested spans keep their own start and end");

        for (int i = 0; i < 13; i++)
        {
            ring.BeginFrame(i, 30 + i);
            ring.EndFrame();
        }
        c.Eq(1, ring.DroppedFrames, "a full frame ring drops the new sample without waiting");
        for (int i = 0; i < 12; i++)
        {
            c.True(ring.TryRead(50, out frame, out _), "every queued slot retires in order");
            c.Eq(i, frame, "slot reuse preserves frame identity");
        }
        ring.BeginFrame(99, 51);
        for (int i = 0; i < LodFrameGpuQueries.MaxSpans; i++) ring.End(ring.Begin("busy"));
        c.Eq(-1, ring.Begin("overflow"), "excess GPU marks are skipped");
        c.Eq(1, ring.DroppedSpans, "the capture can report a truncated GPU sample");
        ring.EndFrame();
        c.True(ring.TryRead(54, out frame, out spans), "retired slots can be reused");
        c.Eq(99, frame, "reused timestamps have the new frame identity");
        c.Eq(LodFrameGpuQueries.MaxSpans, spans.Length, "all in-budget spans survive");

        // Unclosed or reversed timestamp pairs must be counted in OmittedSpans rather than silently lost
        ring.BeginFrame(100, 55);
        api.NextTimestamp = 100;
        ring.Begin("unclosed");
        int reversed = ring.Begin("reversed");
        api.NextTimestamp = 50;
        ring.End(reversed);
        ring.EndFrame();
        c.True(ring.TryRead(58, out frame, out spans), "frame with omitted spans still retires");
        c.Eq(0, spans.Length, "unclosed and reversed spans are excluded from samples");
        c.Eq(2, ring.OmittedSpans, "OmittedSpans explicitly counts unclosed and malformed pairs");
    }

    static LodGpuCapabilityFacts FullCapabilities(
        bool entryPointsValidated, bool computeValidated) => new(
        "test vendor", "test renderer", "4.6", "4.60", 4, 6,
        TimerQueryAdvertised: true,
        ComputeShaderAdvertised: true,
        ShaderStorageAdvertised: true,
        MultiDrawIndirectAdvertised: true,
        ImageLoadStoreAdvertised: true,
        MaxTextureSize: 16_384,
        MaxShaderStorageBlockBytes: 128L * 1024 * 1024,
        MaxShaderStorageBindings: 16,
        MaxComputeWorkGroupInvocations: 1024,
        RequiredEntryPointsValidated: entryPointsValidated,
        MinimalComputeValidated: computeValidated);

    static LodGpuDepthFacts ConventionalDepth(bool copyValidated) => new(
        2, 2, "Texture", 9, 32, 1, "Lequal", 1.0,
        LodGpuDepthConvention.Conventional, copyValidated, "");

    sealed class FakeGpuTimerApi : ILodGpuTimerApi
    {
        readonly Dictionary<int, (bool Available, long Nanoseconds)> results = new();
        int nextId = 1;

        public bool TargetFree = true;
        public int ResultReads { get; private set; }

        public int CreateQuery()
        {
            int id = nextId++;
            results.Add(id, (false, 0));
            return id;
        }

        public bool TimeElapsedTargetIsFree() => TargetFree;
        public void BeginTimeElapsed(int queryId) { }
        public void EndTimeElapsed() { }
        public void RecordTimestamp(int queryId) { }

        public bool TryGetResultNanoseconds(int queryId, out long nanoseconds)
        {
            (bool available, long value) = results[queryId];
            if (!available)
            {
                nanoseconds = 0;
                return false;
            }

            ResultReads++;
            nanoseconds = value;
            return true;
        }

        public void DeleteQuery(int queryId) => results.Remove(queryId);

        public void MakeAllAvailable(long nanoseconds)
        {
            foreach (int id in results.Keys.ToArray()) results[id] = (true, nanoseconds);
        }
    }

    sealed class FakeGpuTimestampApi : ILodGpuTimerApi
    {
        readonly Dictionary<int, long> results = new();
        int nextId = 1;

        public long NextTimestamp { get; set; }
        public bool ResultsAvailable { get; set; }

        public int CreateQuery() => nextId++;
        public bool TimeElapsedTargetIsFree() => true;
        public void BeginTimeElapsed(int queryId) { }
        public void EndTimeElapsed() { }
        public void RecordTimestamp(int queryId) => results[queryId] = NextTimestamp;
        public bool TryGetResultNanoseconds(int queryId, out long nanoseconds)
        {
            nanoseconds = ResultsAvailable ? results[queryId] : 0;
            return ResultsAvailable;
        }
        public void DeleteQuery(int queryId) => results.Remove(queryId);
    }

    sealed class FakeRenderPath : ILodRenderPath
    {
        public string Name { get; }
        public bool OwnsGlResources { get; }
        public int Publications { get; private set; }
        public int DrawCalls { get; private set; }
        public bool ThrowOnPublish { get; set; }
        public LodRenderPublication LastPublication { get; private set; }

        public FakeRenderPath(string name, bool ownsGlResources)
        {
            Name = name;
            OwnsGlResources = ownsGlResources;
        }

        public void Publish(in LodRenderPublication publication)
        {
            Publications++;
            LastPublication = publication;
            if (ThrowOnPublish) throw new InvalidOperationException("test shadow fault");
        }
        public void Remove(long worldEpoch, long sectionKey) { }
        public void PrepareFrame(in LodRenderFrame frame) { }
        public void DrawOpaque() => DrawCalls++;
        public void DrawWater() => DrawCalls++;
        public void Clear(long worldEpoch) { }
        public void Dispose() { }
    }

    sealed class FakeGlStateApi : ILodGlStateApi
    {
        public int Program;
        public int GenericSsbo;
        public int IndexedSsbo;
        public int IndexedSsbo1;
        public int IndexedSsbo2;
        public int IndexedSsbo3;
        public int DrawFramebuffer;
        public int ReadFramebuffer;
        public int ActiveTexture;
        public int CopyWriteBuffer;
        public int VertexArray;
        public int DrawIndirectBuffer;
        public readonly Dictionary<int, int> Textures = new();
        public readonly List<string> Operations = new();
        public int ReadbackCount;
        public bool IgnoreUseProgram;

        int CountRead(int value) { ReadbackCount++; return value; }
        public int GetProgram() => CountRead(Program);
        public void UseProgram(int value) { if (!IgnoreUseProgram) Program = value; Operations.Add("program"); }
        public int GetGenericShaderStorageBuffer() => CountRead(GenericSsbo);
        public int GetIndexedShaderStorageBuffer0() => CountRead(IndexedSsbo);
        public void BindIndexedShaderStorageBuffer0(int value)
        {
            IndexedSsbo = value;
            GenericSsbo = value;
            Operations.Add("indexed-ssbo");
        }
        public int GetIndexedShaderStorageBuffer1() => CountRead(IndexedSsbo1);
        public void BindIndexedShaderStorageBuffer1(int value)
        {
            IndexedSsbo1 = value;
            GenericSsbo = value;
            Operations.Add("indexed-ssbo-1");
        }
        public int GetIndexedShaderStorageBuffer2() => CountRead(IndexedSsbo2);
        public void BindIndexedShaderStorageBuffer2(int value)
        {
            IndexedSsbo2 = value;
            GenericSsbo = value;
            Operations.Add("indexed-ssbo-2");
        }
        public int GetIndexedShaderStorageBuffer3() => CountRead(IndexedSsbo3);
        public void BindIndexedShaderStorageBuffer3(int value)
        {
            IndexedSsbo3 = value;
            GenericSsbo = value;
            Operations.Add("indexed-ssbo-3");
        }
        public void BindGenericShaderStorageBuffer(int value)
        {
            GenericSsbo = value;
            Operations.Add("generic-ssbo");
        }
        public int GetDrawFramebuffer() => CountRead(DrawFramebuffer);
        public int GetReadFramebuffer() => CountRead(ReadFramebuffer);
        public void BindDrawFramebuffer(int value)
        {
            DrawFramebuffer = value;
            Operations.Add("draw-fbo");
        }
        public void BindReadFramebuffer(int value)
        {
            ReadFramebuffer = value;
            Operations.Add("read-fbo");
        }
        public int GetActiveTexture() => CountRead(ActiveTexture);
        public void SetActiveTexture(int value)
        {
            ActiveTexture = value;
            Operations.Add("active-texture");
        }
        public int GetTexture2D() => CountRead(Textures.GetValueOrDefault(ActiveTexture));
        public void BindTexture2D(int value)
        {
            Textures[ActiveTexture] = value;
            Operations.Add("texture-2d");
        }
        public int GetCopyWriteBuffer() => CountRead(CopyWriteBuffer);
        public void BindCopyWriteBuffer(int value)
        {
            CopyWriteBuffer = value;
            Operations.Add("copy-write-buffer");
        }
        public int GetVertexArray() => CountRead(VertexArray);
        public void BindVertexArray(int value)
        {
            VertexArray = value;
            Operations.Add("vertex-array");
        }
        public int GetDrawIndirectBuffer() => CountRead(DrawIndirectBuffer);
        public void BindDrawIndirectBuffer(int value)
        {
            DrawIndirectBuffer = value;
            Operations.Add("draw-indirect-buffer");
        }
    }

    /// <summary>
    /// A timed pass that then did not happen must leave no trace in the average.
    ///
    /// The 2026-08-24 log reported the depth pyramid at 4.8us over 256,368 timed builds when
    /// 50,733 builds had actually run; the rest were frames with the window minimised, each
    /// contributing a near-zero sample, and they dragged a genuine 24us figure down fivefold.
    /// The gate for the whole phase is that number, so a sample that means nothing is worse
    /// than a missing one.
    /// </summary>
    static void DiscardedTimingNeverReachesTheTotal(Check c)
    {
        var api = new FakeTimerApi();
        var ring = new LodGpuTimerRing(api, slotCount: 4);
        LodPhaseCost cost = default;

        // One real sample, so there is something to dilute.
        c.True(ring.TryBegin(), "a free ring starts a query");
        api.NextResultNanoseconds = 24_000;
        ring.End();
        ring.Poll(ref cost);
        c.Eq(1L, cost.Calls, "the real build is counted");

        // Then several that were timed and abandoned.
        for (int i = 0; i < 3; i++)
        {
            c.True(ring.TryBegin(), "a discarded query still opens normally");
            api.NextResultNanoseconds = 5;
            ring.Discard();
            ring.Poll(ref cost);
        }

        c.Eq(1L, cost.Calls,
            "discarded builds add no samples, so the average stays an average of real work");

        // And the slots they used are released rather than leaked, or the ring would stop
        // timing altogether after a handful of minimised frames.
        c.Eq(0, ring.PendingCount, "discarded slots are freed by the poll like any other");
        c.True(ring.TryBegin(), "the ring still accepts work after discards");
        api.NextResultNanoseconds = 30_000;
        ring.End();
        ring.Poll(ref cost);
        c.Eq(2L, cost.Calls, "a later real build is still counted");
    }

    sealed class FakeTimerApi : ILodGpuTimerApi
    {
        int next = 1;
        readonly Dictionary<int, long> results = new();
        public long NextResultNanoseconds { get; set; } = 1000;

        public int CreateQuery() => next++;
        public bool TimeElapsedTargetIsFree() => true;
        public void BeginTimeElapsed(int queryId) { }
        public void EndTimeElapsed() { }
        public void RecordTimestamp(int queryId) { }

        public bool TryGetResultNanoseconds(int queryId, out long nanoseconds)
        {
            if (!results.ContainsKey(queryId)) results[queryId] = NextResultNanoseconds;
            nanoseconds = results[queryId];
            results.Remove(queryId);
            return true;
        }

        public void DeleteQuery(int queryId) => results.Remove(queryId);
    }
}
