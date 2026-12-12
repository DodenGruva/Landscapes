namespace VintageHorizons;

/// <summary>
/// The GL operations one indirect opaque pass needs, behind an interface so the order and
/// the arguments can be pinned by ordinary checks. The real implementation is
/// <see cref="LodGpuOpenGlDrawBackend"/>; nothing else in the mod issues a draw.
/// </summary>
internal interface ILodGpuDrawBackend : IDisposable
{
    /// <summary>Creates the vertex array and the two per-frame buffers.</summary>
    bool Create();

    /// <summary>Replaces this frame's command and record buffers.</summary>
    bool UploadFrame(ReadOnlySpan<byte> commands, ReadOnlySpan<byte> records);

    /// <summary>
    /// Uploads this frame's cull boxes and binds them, with the command buffer, where a
    /// compute pass can reach them. The command buffer is the SAME buffer the multi-draw
    /// will source from - that is the whole point, since zeroing a slot is how a section is
    /// dropped - so this is the one place in the mod where a buffer is written by a shader
    /// and then read by the driver as commands.
    /// </summary>
    bool BeginCull(ReadOnlySpan<byte> boxes);

    /// <summary>
    /// Ends the cull and inserts the barrier that makes those writes visible to the
    /// multi-draw. Without it the driver is free to read command data it fetched before the
    /// compute pass ran, and the culling would appear to work intermittently - which is the
    /// worst way for it to fail.
    /// </summary>
    bool EndCull();

    /// <summary>Captures the GL state the pass disturbs and binds what every batch shares.</summary>
    bool BeginDraw();

    /// <summary>Binds one page set and issues its run of commands as a single multi-draw.</summary>
    bool DrawBatch(int vertexPage, int indexPage, int firstCommand, int commandCount);

    /// <summary>Puts the captured state back. Runs even if a batch failed.</summary>
    bool EndDraw();

    /// <summary>
    /// True before the backend has completed its initial creation and startup warm-up error checks.
    /// </summary>
    bool IsWarmingUp => false;

    /// <summary>
    /// True when the next draw with the given upload sizes will issue a <c>GL.GetError()</c> check
    /// (first-time setup, startup warm-up, or buffer growth). Callers use this at their outer pass
    /// entry to drain foreign pending GL errors only when a check is armed, avoiding steady-state
    /// per-frame <c>glGetError()</c> syncs (G373).
    /// </summary>
    bool WillCheckErrors(int commandBytes, int recordBytes, int boxBytes, int requiredQuads, bool twoPass) => false;
}

/// <summary>
/// Optional capability for two-pass temporal HZB culling. Holds a second indirect command
/// buffer populated by Pass 1's compute shader with every cluster Pass 1 skipped, then re-tested
/// by Pass 2's compute shader against the current frame's depth pyramid without re-uploading
/// boxes or records.
/// </summary>
internal interface ILodGpuTwoPassDrawBackend : ILodGpuDrawBackend
{
    bool BeginTwoPassCull(ReadOnlySpan<byte> boxes, int commandBytes);
    bool EndTwoPassCull();
    bool BeginPass2Cull();
    bool EndPass2Cull();
    bool BeginDrawPass2();
}

/// <summary>Pass 1 temporal cull request against the previous frame's depth pyramid.</summary>
internal readonly record struct LodGpuTwoPassCullRequest(
    ILodGpuCullDispatch? Pass,
    float[]? PrevViewProjection,
    float CameraDeltaX,
    float CameraDeltaY,
    float CameraDeltaZ,
    int PrevHzbTexture,
    int ScreenWidth,
    int ScreenHeight,
    int Levels,
    float OcclusionDepthBias,
    LodGpuCullBucket Bucket,
    float TaaPixelPad = 0f)
{
    public bool Wanted =>
        Pass is { Available: true, TwoPassAvailable: true }
        && PrevViewProjection is { Length: >= 16 }
        && PrevHzbTexture != 0
        && ScreenWidth > 0 && ScreenHeight > 0 && Levels > 0;
}

/// <summary>
/// Everything the cull step needs, gathered so the drawer can run it without knowing what a
/// depth pyramid is. A default value - no pass - means this frame draws every command the CPU
/// approved, which is the complete picture and the behaviour of every frame before Phase 5.
/// </summary>
internal readonly record struct LodGpuCullRequest(
    ILodGpuCullDispatch? Pass,
    float[]? ViewProjection,
    int HzbTexture,
    int ScreenWidth,
    int ScreenHeight,
    int Levels,
    float OcclusionDepthBias,
    LodGpuCullBucket Bucket)
{
    /// <summary>Whether this frame has everything culling needs. Anything missing draws everything.</summary>
    public bool Wanted =>
        Pass is { Available: true }
        && ViewProjection is { Length: >= 16 }
        && HzbTexture != 0
        && ScreenWidth > 0 && ScreenHeight > 0 && Levels > 0;
}

/// <summary>
/// Draws the command list the traversal already approved, one multi-draw per page set.
///
/// This is the first thing in the mod that puts a cached-terrain pixel on screen from a
/// regional arena rather than from a per-section MeshRef. It decides nothing about
/// visibility: every command it issues was chosen by the same CPU traversal, ownership
/// skip, distance cap and frustum test the established path uses, and the batches arrive
/// in the order that path submitted them.
///
/// A failure disables the drawer for the session rather than retrying per frame. The
/// established path is complete and always available, so the correct response to a driver
/// that will not multi-draw is to stop asking it.
/// </summary>
internal sealed class LodGpuIndirectDrawer : IDisposable
{
    const string HitchOpaqueBetween = "vh:lod opaque:other";
    const string HitchOpaqueUpload = "vh:lod opaque:upload";
    const string HitchOpaqueCull = "vh:lod opaque:cull";
    const string HitchOpaquePass1 = "vh:lod opaque:pass1";
    const string HitchOpaqueHzb = "vh:lod opaque:hzb";
    const string HitchOpaquePass2 = "vh:lod opaque:pass2";

    readonly ILodGpuDrawBackend backend;
    readonly Action<string> warn;
    readonly bool emitOpaqueSubParts;
    bool created;

    public LodGpuIndirectDrawer(
        ILodGpuDrawBackend backend,
        Action<string> warn,
        bool emitOpaqueSubParts = false)
    {
        this.backend = backend;
        this.warn = warn;
        this.emitOpaqueSubParts = emitOpaqueSubParts;
    }

    LodHitchMarks.Scope EnterSubPart(string part) =>
        emitOpaqueSubParts ? LodHitchMarks.EnterCapturePart(HitchOpaqueBetween, part) : default;

    /// <summary>Set once a failure has been reported; never cleared within a session.</summary>
    public bool Failed { get; private set; }

    public string FailureReason { get; private set; } = "";

    public long FramesDrawn { get; private set; }
    public long BatchesDrawn { get; private set; }
    public long CommandsDrawn { get; private set; }
    public long VisibleCommandsDrawn { get; private set; }

    /// <summary>What the most recent successful frame actually issued.</summary>
    public int LastBatches { get; private set; }
    public int LastCommands { get; private set; }

    /// <summary>
    /// Whether the most recent frame's commands were culled on the card before drawing.
    /// Reported rather than assumed, because a frame that quietly skipped the cull looks
    /// exactly like one where nothing happened to be hidden.
    /// </summary>
    public bool Culled { get; private set; }

    public long CullFrames { get; private set; }

    /// <summary>
    /// Whether a pass may be handed to this drawer. Asked before the pass rather than
    /// during it: a path chosen halfway through a frame would draw some sections twice
    /// and some not at all.
    /// </summary>
    public bool Ready => !Failed;

    /// <summary>
    /// True while the drawer still has first-time setup or startup warm-up GL error checks armed.
    /// </summary>
    public bool IsWarmingUp => !Failed && (!created || backend.IsWarmingUp);

    /// <summary>
    /// True when submitting <paramref name="builder"/> will issue a backend <c>GL.GetError()</c>
    /// check (first-time VAO/buffer setup, startup warm-up, or buffer growth). Pass
    /// <paramref name="withCull"/> only when the caller will invoke GPU culling on this builder,
    /// so non-culled passes (such as the 3D LOD shadow map or water) do not compare
    /// <see cref="LodGpuIndirectBuilder.Boxes"/> against an unallocated box buffer.
    /// </summary>
    public bool WillCheckErrors(LodGpuIndirectBuilder builder, bool withCull = false, bool twoPass = false) =>
        !Failed && builder.CommandCount > 0 && builder.Batches.Count > 0
        && WillCheckErrors(
            builder.Commands.Length,
            builder.Records.Length,
            withCull || twoPass ? builder.Boxes.Length : 0,
            builder.MaxQuadsPerCommand,
            twoPass);

    /// <summary>
    /// Upper-bound variant for passes whose command builder is populated after pass setup begins.
    /// </summary>
    public bool WillCheckErrors(
        int commandBytes, int recordBytes, int boxBytes = 0, int requiredQuads = 0, bool twoPass = false) =>
        !Failed && commandBytes > 0
        && (!created || backend.WillCheckErrors(commandBytes, recordBytes, boxBytes, requiredQuads, twoPass));

    /// <summary>
    /// Phase 9 test hook. It takes the exact permanent-fallback route a backend refusal takes,
    /// without issuing an invalid GL operation merely to make a driver complain.
    /// </summary>
    internal void InjectFailure(string reason) => Fail(reason);

    /// <summary>
    /// Issues the built command list. Returns false when nothing was drawn, in which case
    /// the caller has already submitted, or will submit, that terrain some other way.
    /// </summary>
    public bool Draw(LodGpuIndirectBuilder builder) => Draw(builder, default, null, null);

    public bool Draw(LodGpuIndirectBuilder builder, in LodGpuCullRequest cull) =>
        Draw(builder, cull, null, null);

    /// <summary>
    /// Issues the built command list, optionally running a depth-only pre-pass over the
    /// exact same uploaded and GPU-culled command buffer before the colour pass so dense
    /// alpha-tested foliage runs the full shading shader at 1x overdraw.
    /// </summary>
    public bool Draw(
        LodGpuIndirectBuilder builder,
        in LodGpuCullRequest cull,
        Action? beginDepthPrepass,
        Action? endDepthPrepass)
    {
        // Per-call state, never the last successful call's state. The renderer can issue two
        // buckets in one frame now, and an empty/refused second bucket must not report that
        // its commands were culled merely because the first bucket was.
        Culled = false;
        LastBatches = 0;
        LastCommands = 0;
        if (Failed) return false;
        if (builder.CommandCount == 0 || builder.Batches.Count == 0) return false;

        if (!created)
        {
            if (!Try(backend.Create, "the vertex array and command buffers were refused"))
                return false;
            created = true;
        }

        bool uploaded;
        LodHitchMarks.Scope uploadPart = EnterSubPart(HitchOpaqueUpload);
        try
        {
            uploaded = Try(() => backend.UploadFrame(builder.Commands, builder.Records),
                "this frame's commands could not be uploaded");
        }
        finally { uploadPart.Leave(); }
        if (!uploaded) return false;

        // Between the upload and the draw, and nowhere else. The commands the CPU approved
        // are on the card; the cull turns some of them off in place; the barrier inside
        // EndCull makes those writes visible to the multi-draw that follows. Every failure
        // here leaves the uploaded commands exactly as they were, which draws everything.
        LodHitchMarks.Scope cullPart = EnterSubPart(HitchOpaqueCull);
        try { Culled = TryCull(builder, cull); }
        finally { cullPart.Leave(); }

        LodHitchMarks.Scope drawPart = EnterSubPart(HitchOpaquePass1);
        int batches = 0;
        int commands = 0;
        try
        {
            if (!Try(backend.BeginDraw, "the indirect pass could not bind its state")) return false;

            bool twoPass = beginDepthPrepass != null && endDepthPrepass != null;
            try
            {
                if (twoPass)
                {
                    beginDepthPrepass!();
                    int prepassBatches = 0;
                    foreach (LodGpuDrawBatch batch in builder.Batches)
                    {
                        if (!Try(() => backend.DrawBatch(
                                batch.VertexPage, batch.IndexPage, batch.FirstCommand, batch.CommandCount),
                            "a depth pre-pass multi-draw was refused"))
                            break;
                        prepassBatches++;
                    }
                    if (prepassBatches != builder.Batches.Count) return false;
                    endDepthPrepass!();
                }

                foreach (LodGpuDrawBatch batch in builder.Batches)
                {
                    if (!Try(() => backend.DrawBatch(
                            batch.VertexPage, batch.IndexPage, batch.FirstCommand, batch.CommandCount),
                        "a multi-draw was refused"))
                        break;
                    batches++;
                    commands += batch.CommandCount;
                }
            }
            finally
            {
                // Restoration runs whatever happened, and deliberately not through Try: a
                // drawer that has just failed would skip it, and the engine's own renderer
                // goes next and must find the bindings it left. A failure here is reported
                // only if nothing has been reported yet.
                try
                {
                    if (!backend.EndDraw())
                        Fail("the indirect pass did not restore its state exactly");
                }
                catch (Exception e)
                {
                    Fail("the indirect pass did not restore its state exactly: " + e.Message);
                }
            }
        }
        finally { drawPart.Leave(); }

        // All or nothing. A pass that issued three batches of four has left a quarter of
        // the horizon undrawn, and the caller's only useful response is to draw the whole
        // list the established way: the same opaque geometry submitted twice writes no
        // second pixel, while a batch that never went out is a hole.
        if (batches != builder.Batches.Count || Failed) return false;

        LastBatches = batches;
        LastCommands = commands;
        FramesDrawn++;
        BatchesDrawn += batches;
        CommandsDrawn += commands;
        VisibleCommandsDrawn += builder.VisibleCommands;
        return true;
    }

    /// <summary>Issues one multi-draw batch inside an open BeginDraw/EndDraw scope.</summary>
    public bool IssueBatch(in LodGpuDrawBatch batch, string failureWhat)
    {
        if (Failed) return false;
        try
        {
            if (backend.DrawBatch(batch.VertexPage, batch.IndexPage, batch.FirstCommand, batch.CommandCount))
                return true;
            Fail(failureWhat);
            return false;
        }
        catch (Exception e)
        {
            Fail(failureWhat + ": " + e.Message);
            return false;
        }
    }

    /// <summary>
    /// Uploads, optionally culls, opens draw state, invokes <paramref name="drawPass"/> to issue
    /// batches (allowing shader switching between cutout and pure-solid batches), and closes state.
    /// </summary>
    public bool DrawCustom(
        LodGpuIndirectBuilder builder,
        in LodGpuCullRequest cull,
        Func<bool> drawPass)
    {
        Culled = false;
        LastBatches = 0;
        LastCommands = 0;
        if (Failed) return false;
        if (builder.CommandCount == 0 || builder.Batches.Count == 0) return false;

        if (!created)
        {
            if (!Try(backend.Create, "the vertex array and command buffers were refused"))
                return false;
            created = true;
        }

        bool uploaded;
        LodHitchMarks.Scope uploadPart = EnterSubPart(HitchOpaqueUpload);
        try
        {
            uploaded = Try(() => backend.UploadFrame(builder.Commands, builder.Records),
                "this frame's commands could not be uploaded");
        }
        finally { uploadPart.Leave(); }
        if (!uploaded) return false;

        LodHitchMarks.Scope cullPart = EnterSubPart(HitchOpaqueCull);
        try { Culled = TryCull(builder, cull); }
        finally { cullPart.Leave(); }

        bool drewAll = false;
        LodHitchMarks.Scope drawPart = EnterSubPart(HitchOpaquePass1);
        try
        {
            if (!Try(backend.BeginDraw, "the indirect pass could not bind its state")) return false;

            try
            {
                drewAll = drawPass();
            }
            finally
            {
                try
                {
                    if (!backend.EndDraw())
                        Fail("the indirect pass did not restore its state exactly");
                }
                catch (Exception e)
                {
                    Fail("the indirect pass did not restore its state exactly: " + e.Message);
                }
            }
        }
        finally { drawPart.Leave(); }

        if (!drewAll || Failed) return false;

        LastBatches = builder.Batches.Count;
        LastCommands = builder.CommandCount;
        FramesDrawn++;
        BatchesDrawn += LastBatches;
        CommandsDrawn += LastCommands;
        VisibleCommandsDrawn += builder.VisibleCommands;
        return true;
    }

    /// <summary>
    /// Runs two-pass temporal HZB occlusion culling over one unified command/record upload:
    /// 1. Pass 1 culls against frame N-1's depth pyramid and writes skipped commands into pass2.
    /// 2. Pass 1 draws surviving commands (prepass + color).
    /// 3. <paramref name="buildDepthPyramid"/> builds frame N's depth pyramid ONCE from vanilla + Pass 1.
    /// 4. If Pass 1 culled, Pass 2 re-tests pass2 commands against frame N's fresh pyramid and draws
    ///    any newly disoccluded clusters on this same frame (zero pop-in, zero CPU readbacks).
    /// </summary>
    public bool DrawTwoPass(
        LodGpuIndirectBuilder builder,
        in LodGpuTwoPassCullRequest pass1Cull,
        Func<bool> drawPass1,
        Action buildDepthPyramid,
        Func<LodGpuCullRequest> buildPass2Cull,
        Func<bool> drawPass2)
    {
        Culled = false;
        LastBatches = 0;
        LastCommands = 0;
        if (Failed) return false;
        if (builder.CommandCount == 0 || builder.Batches.Count == 0) return false;
        if (backend is not ILodGpuTwoPassDrawBackend twoPassBackend)
            return false;

        if (!created)
        {
            if (!Try(backend.Create, "the vertex array and command buffers were refused"))
                return false;
            created = true;
        }

        bool uploaded;
        LodHitchMarks.Scope uploadPart = EnterSubPart(HitchOpaqueUpload);
        try
        {
            uploaded = Try(() => backend.UploadFrame(builder.Commands, builder.Records),
                "this frame's commands could not be uploaded");
        }
        finally { uploadPart.Leave(); }
        if (!uploaded) return false;

        bool pass1Culled;
        LodHitchMarks.Scope pass1CullPart = EnterSubPart(HitchOpaqueCull);
        try { pass1Culled = TryTwoPassCull(twoPassBackend, builder, pass1Cull); }
        finally { pass1CullPart.Leave(); }

        bool pass1Ok = false;
        LodHitchMarks.Scope pass1Part = EnterSubPart(HitchOpaquePass1);
        try
        {
            if (!Try(backend.BeginDraw, "the indirect pass 1 could not bind its state")) return false;
            try
            {
                pass1Ok = drawPass1();
            }
            finally
            {
                try
                {
                    if (!backend.EndDraw())
                        Fail("the indirect pass 1 did not restore its state exactly");
                }
                catch (Exception e)
                {
                    Fail("the indirect pass 1 did not restore its state exactly: " + e.Message);
                }
            }
        }
        finally { pass1Part.Leave(); }
        if (!pass1Ok || Failed) return false;

        // Build frame N's depth pyramid once from vanilla + Pass 1 terrain.
        LodHitchMarks.Scope hzbPart = EnterSubPart(HitchOpaqueHzb);
        try { buildDepthPyramid(); }
        finally { hzbPart.Leave(); }

        int totalBatches = builder.Batches.Count;
        if (pass1Culled)
        {
            LodHitchMarks.Scope pass2CullPart = EnterSubPart(HitchOpaqueCull);
            try
            {
                LodGpuCullRequest pass2Cull = buildPass2Cull();
                TryPass2Cull(twoPassBackend, builder, pass2Cull);
            }
            finally { pass2CullPart.Leave(); }

            bool pass2Ok = false;
            LodHitchMarks.Scope pass2Part = EnterSubPart(HitchOpaquePass2);
            try
            {
                if (!Try(twoPassBackend.BeginDrawPass2, "the indirect pass 2 could not bind its state"))
                    return false;
                try
                {
                    pass2Ok = drawPass2();
                }
                finally
                {
                    try
                    {
                        if (!backend.EndDraw())
                            Fail("the indirect pass 2 did not restore its state exactly");
                    }
                    catch (Exception e)
                    {
                        Fail("the indirect pass 2 did not restore its state exactly: " + e.Message);
                    }
                }
            }
            finally { pass2Part.Leave(); }
            if (!pass2Ok || Failed) return false;
            totalBatches += builder.Batches.Count;
            Culled = true;
            CullFrames++;
        }

        LastBatches = totalBatches;
        LastCommands = builder.CommandCount;
        FramesDrawn++;
        BatchesDrawn += totalBatches;
        CommandsDrawn += LastCommands;
        VisibleCommandsDrawn += builder.VisibleCommands;
        return true;
    }

    bool TryTwoPassCull(
        ILodGpuTwoPassDrawBackend twoPassBackend,
        LodGpuIndirectBuilder builder,
        in LodGpuTwoPassCullRequest cull)
    {
        if (!cull.Wanted) return false;
        if (builder.Boxes.Length == 0) return false;

        bool begun;
        try { begun = twoPassBackend.BeginTwoPassCull(builder.Boxes, builder.Commands.Length); }
        catch { return false; }
        if (!begun) return false;

        bool dispatched = false;
        try
        {
            var span = LodFrameCapture.BeginGpu("vh:opaque pass1 cull");
            try
            {
                dispatched = cull.Pass!.DispatchTwoPass(
                    cull.PrevViewProjection!,
                    cull.CameraDeltaX, cull.CameraDeltaY, cull.CameraDeltaZ,
                    cull.PrevHzbTexture,
                    cull.ScreenWidth, cull.ScreenHeight, cull.Levels,
                    builder.CommandCount, cull.OcclusionDepthBias,
                    cull.TaaPixelPad,
                    cull.Bucket,
                    builder.Identities);
            }
            finally { span.End(); }
        }
        catch { dispatched = false; }
        finally
        {
            try
            {
                if (!twoPassBackend.EndTwoPassCull())
                    Fail("the two-pass cull did not restore its state exactly");
            }
            catch (Exception e)
            {
                Fail("the two-pass cull did not restore its state exactly: " + e.Message);
            }
        }
        return dispatched;
    }

    bool TryPass2Cull(
        ILodGpuTwoPassDrawBackend twoPassBackend,
        LodGpuIndirectBuilder builder,
        in LodGpuCullRequest cull)
    {
        if (!cull.Wanted) return false;

        bool begun;
        try { begun = twoPassBackend.BeginPass2Cull(); }
        catch { return false; }
        if (!begun) return false;

        bool dispatched = false;
        try
        {
            var span = LodFrameCapture.BeginGpu("vh:opaque pass2 cull");
            try
            {
                dispatched = cull.Pass!.Dispatch(
                    cull.ViewProjection!, cull.HzbTexture,
                    cull.ScreenWidth, cull.ScreenHeight, cull.Levels,
                    builder.CommandCount, cull.OcclusionDepthBias,
                    cull.Bucket,
                    builder.Identities);
            }
            finally { span.End(); }
        }
        catch { dispatched = false; }
        finally
        {
            try
            {
                if (!twoPassBackend.EndPass2Cull())
                    Fail("the pass-2 cull did not restore its state exactly");
            }
            catch (Exception e)
            {
                Fail("the pass-2 cull did not restore its state exactly: " + e.Message);
            }
        }
        return dispatched;
    }

    /// <summary>
    /// Runs the cull, or does not, and never throws either way.
    ///
    /// The whole method is written so that every early return leaves the command buffer
    /// holding exactly what the CPU uploaded. That is the only invariant that matters here:
    /// a cull which does not happen costs performance, and a cull which half-happens - bound
    /// but not barriered, dispatched but not finished - could let the driver read command
    /// data mid-write. So once BeginCull succeeds, EndCull runs no matter what.
    /// </summary>
    bool TryCull(LodGpuIndirectBuilder builder, in LodGpuCullRequest cull)
    {
        if (!cull.Wanted) return false;
        if (builder.Boxes.Length == 0) return false;

        // Deliberately not through Try: a cull that cannot start is not a reason to abandon
        // batching for the session. The established suppression is still in place and the
        // frame is correct without this.
        bool begun;
        try
        {
            begun = backend.BeginCull(builder.Boxes);
        }
        catch
        {
            return false;
        }
        if (!begun) return false;

        bool dispatched = false;
        try
        {
            string cullSpanName = cull.Bucket == LodGpuCullBucket.SplitFar
                ? "vh:opaque far cull"
                : cull.Bucket == LodGpuCullBucket.SplitNear
                    ? "vh:opaque near cull"
                    : "vh:opaque cull";
            var span = LodFrameCapture.BeginGpu(cullSpanName);
            try
            {
                dispatched = cull.Pass!.Dispatch(
                    cull.ViewProjection!, cull.HzbTexture,
                    cull.ScreenWidth, cull.ScreenHeight, cull.Levels,
                    builder.CommandCount, cull.OcclusionDepthBias,
                    cull.Bucket,
                    builder.Identities);
            }
            finally { span.End(); }
        }
        catch
        {
            dispatched = false;
        }
        finally
        {
            // The barrier lives in here, so it runs even for a dispatch that failed. A
            // failed dispatch may still have written some slots before it stopped.
            try
            {
                if (!backend.EndCull())
                    Fail("the cull pass did not restore its state exactly");
            }
            catch (Exception e)
            {
                Fail("the cull pass did not restore its state exactly: " + e.Message);
            }
        }

        if (dispatched) CullFrames++;
        return dispatched;
    }

    bool Try(Func<bool> action, string what)
    {
        if (Failed) return false;
        try
        {
            if (action()) return true;
            Fail(what);
            return false;
        }
        catch (Exception e)
        {
            Fail(what + ": " + e.Message);
            return false;
        }
    }

    void Fail(string reason)
    {
        if (Failed) return;
        Failed = true;
        FailureReason = reason;
        warn("[Landscapes] Indirect cached-terrain drawing disabled for this session; "
            + "the established renderer takes the next frame: " + reason);
    }

    public string Describe() => Failed
        ? "failed: " + FailureReason
        : FramesDrawn == 0
            ? "ready, nothing drawn yet"
            : $"{FramesDrawn} frames, {BatchesDrawn} multi-draws, {CommandsDrawn} commands "
                + $"({VisibleCommandsDrawn} visible)";

    public void Dispose()
    {
        try { backend.Dispose(); }
        catch { /* Context teardown must continue. */ }
        created = false;
    }
}
