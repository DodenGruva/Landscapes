using System.Reflection;
using FluffyClouds;
using HarmonyLib;
using OpenTK.Graphics.OpenGL4;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.Client.NoObf;
using VintageHorizons.Render;

namespace VintageHorizons;

public partial class LodTerrainRenderer
{
    const int PrecipitationStartupErrorChecks = 240;
    const string OrderedWeatherHookId = FarClouds.HarmonyId + ".orderedweather";
    const double OrderedWeatherClockPeriod = 4096.0;
    internal const float RainSlantSmoothSeconds = 4.0f;
    internal const float DefaultRainTuftLateralBend = 28.0f, DefaultRainTuftVerticalBend = 24.0f;
    internal const float MaxRainTuftVerticalBend = 36.7f;
    internal const float DefaultRainShaftWeaveBlocks = 40.0f;
    static LodTerrainRenderer? orderedWeatherOwner;
    static Harmony? orderedWeatherHarmony;
    static MethodInfo? orderedWeatherTarget;

    IShaderProgram? orderedWeatherProgram, cloudsOnlyProgram;
    IShaderProgram? skippingWeatherProgram, weatherResolveProgram, verifiedWeatherProgram;
    int skippingGroundSampler = -1;
    string orderedWeatherStatus = "waiting for the first volumetric cloud pass";
    bool orderedWeatherFailed;
    bool orderedWeatherActive;
    bool orderedWeatherHadField;
    bool orderedWeatherSkippedGroups;
    WeatherGroupSkipMode orderedWeatherDrawnMode = WeatherGroupSkipMode.Auto;
    int orderedWeatherWetTiles;
    int orderedWeatherTotalTiles;
    int orderedWeatherWetGroups;
    int orderedWeatherTotalGroups;
    int precipitationErrorChecksLeft = PrecipitationStartupErrorChecks;
    bool precipitationReportedPendingError;
    int verifiedWeatherFramebuffer;
    double orderedWeatherClock;
    double rainTuftFallOffset, rainEddyPhase1, rainEddyPhase2, rainWeavePhaseA, rainWeavePhaseB;
    long nextOrderedWindSample;
    bool orderedWindInitialized;
    (float X, float Z) orderedWindTarget;
    readonly Vec3d orderedWindSamplePos = new();
    readonly Vec2f orderedWind = new();
    readonly Vec2f orderedNoise = new();
    readonly int[] orderedWeatherTextures = new int[9];
    readonly float[] orderedProjection = new float[16];
    readonly int[] halfWeatherTextures = new int[4];
    readonly bool[] orderedBlendEnabled = new bool[4];
    int halfWeatherFramebuffer, halfWeatherWidth, halfWeatherHeight;
    static readonly string[] HalfWeatherSamplers = ["halfNear", "halfMiddle", "halfFar", "halfDepth"];
    static readonly DrawBuffersEnum[] HalfWeatherAttachments =
        [DrawBuffersEnum.ColorAttachment0, DrawBuffersEnum.ColorAttachment1,
         DrawBuffersEnum.ColorAttachment2, DrawBuffersEnum.ColorAttachment3];

    internal bool OrderedWeatherEnabled { get; set; } = true;
    internal float OrderedRainTone { get; set; } = CloudLook.Default.RainTone;
    internal float OrderedPrecipitationDensity { get; set; } = CloudLook.Default.RainDensity;
    internal float OrderedRainTuftGain { get; set; } = CloudLook.Default.RainTuftGain;
    internal float OrderedRainTuftFallSpeed { get; set; } = CloudLook.Default.RainTuftFallSpeed;
    internal float OrderedRainTuftBend { get; set; } = CloudLook.Default.RainTuftBend;
    internal float OrderedRainEddySpeed { get; set; } = CloudLook.Default.RainEddySpeed;
    internal float OrderedRainShaftWeave { get; set; } = CloudLook.Default.RainShaftWeave;

    // Horizontal drift in blocks per vertical block of fall. Keeps a subtle ~8 deg base lean
    // in prevailing cloud-drift (+X) when calm so distant rain never looks ruler-vertical,
    // and leans further with unsheltered sky wind up to ~24 deg in gales.
    internal static (float X, float Z) ComputeRainSlant(double windX, double windZ)
    {
        const double BaseSlant = 0.14;
        const double WindGain = 0.28;
        const double MaxSlant = 0.45;
        const double CalmTransitionSpeed = 0.05;
        double speed = Math.Sqrt(windX * windX + windZ * windZ);
        double dirX = speed > 0.0 ? windX / speed : 1.0;
        double dirZ = speed > 0.0 ? windZ / speed : 0.0;
        if (speed < CalmTransitionSpeed)
        {
            double t = speed / CalmTransitionSpeed;
            double blend = t * t * (3.0 - 2.0 * t);
            // Let opposing headings pass through vertical without snapping across the calm lean.
            dirX = 1.0 + (dirX - 1.0) * blend;
            dirZ *= blend;
        }
        double magnitude = Math.Clamp(BaseSlant + speed * WindGain, BaseSlant, MaxSlant);
        return ((float)(dirX * magnitude), (float)(dirZ * magnitude));
    }

    internal static (float X, float Z) StepRainSlant(float prevX, float prevZ, float targetX, float targetZ,
        float dtSeconds, float tauSeconds = RainSlantSmoothSeconds)
    {
        double alpha = dtSeconds <= 0f ? 0.0 : 1.0 - Math.Exp(-(double)dtSeconds / tauSeconds);
        return ((float)(prevX + (targetX - (double)prevX) * alpha),
                (float)(prevZ + (targetZ - (double)prevZ) * alpha));
    }

    internal static (double EddyRate1, double EddyRate2, double WeaveRateA, double WeaveRateB)
        ComputeRainAnimationRates(float fallSpeed, float eddySpeed)
    {
        double m = Math.Max(0.0, eddySpeed) * Math.Sqrt(Math.Max(fallSpeed, 8.0) / 32.0);
        return (m / 19.0, m / 14.2, m / 40.0, m / 52.0);
    }

    // Integrate only the elapsed time at the current settings to preserve phase when a dial changes.
    internal static (double FallOffset, double EddyPhase1, double EddyPhase2, double WeavePhaseA, double WeavePhaseB)
        StepRainAnimation(
            (double FallOffset, double EddyPhase1, double EddyPhase2, double WeavePhaseA, double WeavePhaseB) previous,
            double dt, float fallSpeed, float eddySpeed)
    {
        if (dt <= 0.0) return previous;
        var (eddyRate1, eddyRate2, weaveRateA, weaveRateB) = ComputeRainAnimationRates(fallSpeed, eddySpeed);
        return ((previous.FallOffset + fallSpeed * dt) % 512.0,
            (previous.EddyPhase1 + eddyRate1 * dt) % 1.0,
            (previous.EddyPhase2 + eddyRate2 * dt) % 1.0,
            (previous.WeavePhaseA + weaveRateA * dt) % 1.0,
            (previous.WeavePhaseB + weaveRateB * dt) % 1.0);
    }

    internal static (float Lateral, float Vertical) ComputeRainTuftBend(float bendScale,
        float fallSpeed = CloudLook.DefaultRainTuftFallSpeed, float eddySpeed = CloudLook.DefaultRainEddySpeed)
    {
        float lateral = DefaultRainTuftLateralBend * bendScale;
        if (fallSpeed <= 0f) return (lateral, 0f);

        float vertical = MathF.Min(DefaultRainTuftVerticalBend * bendScale, MaxRainTuftVerticalBend);
        var (eddyRate1, eddyRate2, _, _) = ComputeRainAnimationRates(fallSpeed, eddySpeed);
        double eddyRate = eddyRate1 + eddyRate2;
        if (eddyRate > 0.0)
            vertical = MathF.Min(vertical, (float)(0.6 * fallSpeed / (Math.PI * eddyRate)));
        return (lateral, vertical);
    }

    internal static float ComputeRainWeaveAmplitude(float shaftWeave) => DefaultRainShaftWeaveBlocks * shaftWeave;

    internal static MethodInfo? ResolveOrderedWeatherTarget()
    {
        Type type = typeof(CloudRendererVolumetric);
        return AccessTools.DeclaredField(type, "map")?.FieldType == typeof(CloudRendererMap)
            ? AccessTools.DeclaredMethod(type, nameof(CloudRendererVolumetric.OnRenderFrame),
                [typeof(float), typeof(EnumRenderStage)])
            : null;
    }

    void RegisterOrderedWeather()
    {
        try
        {
            MethodInfo? method = ResolveOrderedWeatherTarget();
            if (method == null)
                throw new InvalidOperationException("the game has an incompatible volumetric cloud renderer");
            if (orderedWeatherTarget == null)
            {
                orderedWeatherHarmony ??= new Harmony(OrderedWeatherHookId);
                orderedWeatherHarmony.Patch(method, prefix: new HarmonyMethod(
                    AccessTools.DeclaredMethod(typeof(LodTerrainRenderer), nameof(BeforeStockClouds))));
                orderedWeatherTarget = method;
            }
            orderedWeatherOwner = this;
        }
        catch (Exception e)
        {
            orderedWeatherStatus = "hook unavailable, using the game's clouds";
            capi.Logger.Warning("[Landscapes] ordered cloud hook unavailable: {0}", e.Message);
        }
    }

    void UnregisterOrderedWeather()
    {
        if (ReferenceEquals(orderedWeatherOwner, this))
        {
            orderedWeatherOwner = null;
            if (orderedWeatherTarget is { } target)
            {
                try { orderedWeatherHarmony!.Unpatch(target, HarmonyPatchType.All, OrderedWeatherHookId); }
                catch (Exception e) { capi.Logger.Warning("[Landscapes] unable to remove ordered clouds hook: {0}", e.Message); }
                orderedWeatherTarget = null;
            }
        }
        if (orderedWeatherProgram is IDisposable disposable) disposable.Dispose();
        (cloudsOnlyProgram as IDisposable)?.Dispose();
        (skippingWeatherProgram as IDisposable)?.Dispose();
        (weatherResolveProgram as IDisposable)?.Dispose();
        skippingWeatherProgram = weatherResolveProgram = verifiedWeatherProgram = null;
        orderedWeatherProgram = cloudsOnlyProgram = null;
        orderedWeatherActive = false;
        orderedWeatherStatus = "waiting for the first volumetric cloud pass";
        ReleaseWeatherBounds();
        if (rainFoldNoiseTexture != 0) GL.DeleteTexture(rainFoldNoiseTexture);
        rainFoldNoiseTexture = 0;
        if (halfWeatherFramebuffer != 0) GL.DeleteFramebuffer(halfWeatherFramebuffer);
        halfWeatherFramebuffer = 0;
        foreach (int texture in halfWeatherTextures)
            if (texture != 0) GL.DeleteTexture(texture);
        Array.Clear(halfWeatherTextures);
        halfWeatherWidth = halfWeatherHeight = 0;
    }

    // Harmony runs the stock cloud draw unless the ordered pass claimed this frame.
    internal static bool BeforeStockClouds(float __0, EnumRenderStage __1, CloudRendererMap ___map) =>
        __1 != EnumRenderStage.OIT || orderedWeatherOwner?.TryDrawOrderedWeather(___map, __0) != true;

    void LoadOrderedWeatherShader()
    {
        if (orderedWeatherProgram is IDisposable disposable) disposable.Dispose();
        (cloudsOnlyProgram as IDisposable)?.Dispose();
        (skippingWeatherProgram as IDisposable)?.Dispose();
        (weatherResolveProgram as IDisposable)?.Dispose();
        orderedWeatherProgram = NewTaaProgram("lodprecipitationdirect");
        skippingWeatherProgram = NewTaaProgram("lodprecipitationvolume");
        weatherResolveProgram = NewTaaProgram("lodweatherresolve");
        cloudsOnlyProgram = NewTaaProgram("lodprecipitationclouds");
        orderedWeatherFailed = false;
        orderedWeatherActive = false;
        orderedWeatherStatus = "waiting for the first volumetric cloud pass";
        precipitationErrorChecksLeft = PrecipitationStartupErrorChecks;
        verifiedWeatherFramebuffer = 0;
        verifiedWeatherProgram = null;
        orderedGroundSampler = orderedWeatherProgram.Compile() ? PrecipitationGroundSampler(orderedWeatherProgram) : -1;
        skippingGroundSampler = skippingWeatherProgram.Compile() ? PrecipitationGroundSampler(skippingWeatherProgram) : -1;
        orderedRainFoldSampler = RainFoldNoiseSampler(orderedWeatherProgram);
        skippingRainFoldSampler = RainFoldNoiseSampler(skippingWeatherProgram);
        if (orderedGroundSampler >= 0 && skippingGroundSampler >= 0
            && orderedRainFoldSampler >= 0 && skippingRainFoldSampler >= 0
            && weatherResolveProgram.Compile() && cloudsOnlyProgram.Compile() && LoadWeatherBounds()) return;
        orderedWeatherStatus = "shader setup failed, using the game's clouds";
        orderedWeatherFailed = true;
        capi.Logger.Warning("[Landscapes] the ordered weather shaders could not initialize.");
    }

    bool TryDrawOrderedWeather(CloudRendererMap cloudMap, float dt)
    {
        if (!OrderedWeatherEnabled || !FarClouds.Enabled || orderedWeatherFailed)
        {
            orderedWeatherActive = false;
            return false;
        }
        if (!FarCloudShadows.Available || capi.World?.Player?.Entity is not { } player)
        {
            orderedWeatherActive = false;
            orderedWeatherStatus = !FarCloudShadows.Available
                ? FarCloudShadows.NotAvailableReason ?? "cloud map not available, using the game's clouds"
                : "waiting for the player";
            return false;
        }

        bool submitted = false;
        orderedWeatherActive = false;
        var timing = LodHitchMarks.Enter("vs:oit ordered clouds", "dl:ordered-weather");
        try
        {
            var buffers = capi.Render.FrameBuffers;
            var primary = PrimaryFrameBuffer();
            if (primary == null || buffers.Count <= (int)EnumFrameBuffer.LiquidDepth
                || buffers.Count <= (int)EnumFrameBuffer.Transparent
                || buffers[(int)EnumFrameBuffer.LiquidDepth] is not { Disposed: false, DepthTextureId: > 0 } liquid
                || buffers[(int)EnumFrameBuffer.Transparent] is not { Disposed: false, FboId: > 0 } target
                || target.Width != primary.Width || target.Height != primary.Height)
            {
                orderedWeatherStatus = "waiting for terrain, water and transparency buffers";
                return false;
            }
            Vec3d camera = player.CameraPos;
            string? reason = FarCloudShadows.ReadPlacement(cloudMap, capi.World.BlockAccessor.MapSizeY, camera, out var frame);
            if (reason != null || frame.ColourTextureId == 0)
            {
                orderedWeatherStatus = frame.On ? "waiting for cloud colours" : reason ?? "waiting for the cloud map";
                return false;
            }
            RememberBoltCloudFrame(frame, camera);
            if (GL.GetInteger(GetPName.DrawFramebufferBinding) != target.FboId
                || !GL.IsEnabled(EnableCap.Blend) || ShaderProgramBase.CurrentShaderProgram != null)
            {
                orderedWeatherStatus = "waiting for the game's transparency pass";
                return false;
            }
            GL.GetFramebufferAttachmentParameter(FramebufferTarget.DrawFramebuffer, FramebufferAttachment.DepthAttachment,
                FramebufferParameterName.FramebufferAttachmentObjectName, out int attachedDepth);
            double[] projection = capi.Render.PerspectiveProjectionMat;
            for (int i = 0; i < orderedProjection.Length; i++) orderedProjection[i] = (float)projection[i];
            if (Mat4f.Invert(rainInvProjection, orderedProjection) == null
                || Mat4f.Invert(rainInvView, capi.Render.CameraMatrixOriginf) == null)
            {
                orderedWeatherStatus = "waiting for camera matrices";
                return false;
            }

            FarRainTable.Result? field = null;
            if (DrawsFallingPrecipitation && OrderedPrecipitationDensity > 0f
                && ReferenceEquals(rainFieldMap, cloudMap) && rainTable.Latest is { } current
                && current.PrecipitatingTiles > 0 && rainWeather is { } weather
                && current.IsCurrent(FarRainTable.Grid.Around(camera.X, camera.Z, frame.Width + 4),
                    currentWorldEpoch(), FarRainTable.WeatherRevision.Read(weather), capi.World.Calendar.TotalDays)
                && current.HasPrecipitationWithin(camera.X, camera.Z, RainReachBlocks))
                field = current;

            bool advanceWeather = !capi.IsGamePaused && dt > 0f;
            if (advanceWeather)
            {
                orderedWeatherClock = (orderedWeatherClock + dt) % OrderedWeatherClockPeriod;
                (rainTuftFallOffset, rainEddyPhase1, rainEddyPhase2, rainWeavePhaseA, rainWeavePhaseB) =
                    StepRainAnimation((rainTuftFallOffset, rainEddyPhase1, rainEddyPhase2, rainWeavePhaseA, rainWeavePhaseB),
                        dt, OrderedRainTuftFallSpeed, OrderedRainEddySpeed);
            }

            if (field == null) orderedWindInitialized = false;
            else
            {
                long now = capi.ElapsedMilliseconds;
                // A newly visible field needs a valid slant even on a paused frame.
                if (!orderedWindInitialized || (advanceWeather && now >= nextOrderedWindSample))
                {
                    orderedWindSamplePos.Set(player.Pos.X, Math.Max(player.Pos.Y, frame.CloudLevel), player.Pos.Z);
                    Vec3d skyWind = capi.World.BlockAccessor.GetWindSpeedAt(orderedWindSamplePos);
                    orderedWindTarget = ComputeRainSlant(skyWind.X, skyWind.Z);
                    nextOrderedWindSample = now + 250;
                }
                if (!orderedWindInitialized)
                {
                    (orderedWind.X, orderedWind.Y) = orderedWindTarget;
                    orderedWindInitialized = true;
                }
                else if (advanceWeather)
                    (orderedWind.X, orderedWind.Y) = StepRainSlant(orderedWind.X, orderedWind.Y, orderedWindTarget.X, orderedWindTarget.Z, dt);
            }
            WeatherGroupSkipMode drawnMode = WeatherGroupSkip;
            bool skipGroups = ResolveWeatherGroupSkipping(drawnMode, field);
            IShaderProgram? program = field == null ? cloudsOnlyProgram
                : skipGroups ? skippingWeatherProgram : orderedWeatherProgram;
            if (program is not { LoadError: false, Disposed: false } shader)
            {
                orderedWeatherStatus = "ordered weather shader unavailable";
                return false;
            }
            IShaderProgram? resolveShader = field != null ? weatherResolveProgram : null;
            if (field != null && resolveShader is not { LoadError: false, Disposed: false })
            {
                orderedWeatherStatus = "ordered weather resolve shader unavailable";
                return false;
            }
            IShaderProgram drawShader = resolveShader ?? shader;
            if (target.FboId != verifiedWeatherFramebuffer || !ReferenceEquals(drawShader, verifiedWeatherProgram))
            {
                if (drawShader is not ShaderProgramBase native || GL.GetFragDataLocation(native.ProgramId, "volumeFar") != 5
                    || !HasOrderedWeatherAttachments())
                    throw new InvalidOperationException("the game's six-output transparency layout is unavailable");
                verifiedWeatherFramebuffer = target.FboId;
                verifiedWeatherProgram = drawShader;
            }
            DrawOrderedWeather(shader, resolveShader, primary, liquid, frame, field, camera, player, skipGroups,
                attachedDepth == primary.DepthTextureId, ref submitted);
            orderedWeatherActive = true;
            orderedWeatherHadField = field != null;
            orderedWeatherSkippedGroups = skipGroups;
            orderedWeatherDrawnMode = drawnMode;
            orderedWeatherWetTiles = field?.PrecipitatingTiles ?? 0;
            orderedWeatherTotalTiles = field != null ? field.Grid.Width * field.Grid.Width : 0;
            orderedWeatherWetGroups = field?.PrecipitatingGroups ?? 0;
            orderedWeatherTotalGroups = field?.TotalGroups ?? 0;
            orderedWeatherStatus = field == null ? "drawing clouds" : "drawing clouds and precipitation at half resolution";
            if (skipGroups)
                orderedWeatherStatus = field == null ? "drawing clouds with empty-space skipping"
                    : "drawing clouds and precipitation at half resolution with empty-space skipping";
        }
        catch (Exception e)
        {
            orderedWeatherFailed = true;
            orderedWeatherActive = false;
            orderedWeatherStatus = "stopped after a render error, using the game's clouds";
            capi.Logger.Warning("[Landscapes] ordered weather stopped: {0}", e.Message);
        }
        finally { timing.Leave(); }
        return submitted;
    }

    internal string DescribeOrderedWeather() =>
        FormatOrderedWeatherTelemetry(
            orderedWeatherActive, orderedWeatherHadField, orderedWeatherSkippedGroups,
            orderedWeatherWetTiles, orderedWeatherTotalTiles,
            orderedWeatherWetGroups, orderedWeatherTotalGroups,
            orderedWeatherDrawnMode, orderedWeatherStatus);

    internal static string FormatOrderedWeatherTelemetry(
        bool active, bool hadField, bool skipGroups,
        int wetTiles, int totalTiles,
        int wetGroups, int totalGroups,
        WeatherGroupSkipMode drawnMode,
        string fallbackStatus)
    {
        if (!active) return fallbackStatus;
        string requested = drawnMode switch
        {
            WeatherGroupSkipMode.On => "on",
            WeatherGroupSkipMode.Off => "off",
            _ => "auto"
        };
        string renderMode = hadField ? "half-res clouds+precip" : "clouds-only";
        if (!hadField || totalTiles <= 0)
        {
            string skip = skipGroups ? "group-skip on [clouds-only]" : "group-skip off";
            return $"{renderMode} (no precipitation field, {skip}, mode {requested})";
        }
        string effSkip = skipGroups ? "group-skip on" : "group-skip off";
        double tilePct = 100.0 * wetTiles / totalTiles;
        string tilePart = $"{wetTiles}/{totalTiles} tiles wet = {tilePct.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}%";
        if (totalGroups > 0)
        {
            double groupPct = 100.0 * wetGroups / totalGroups;
            string groupPart = $"{wetGroups}/{totalGroups} rain-table groups wet = {groupPct.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}%";
            return $"{renderMode} ({tilePart}, {groupPart}, {effSkip}, mode {requested})";
        }
        return $"{renderMode} ({tilePart}, {effSkip}, mode {requested})";
    }

    static bool HasOrderedWeatherAttachments()
    {
        for (int i = 0; i < 6; i++)
            if (GL.GetInteger((GetPName)((int)GetPName.DrawBuffer0 + i)) != (int)DrawBufferMode.ColorAttachment0 + i)
                return false;
        return true;
    }

    void DrawOrderedWeather(IShaderProgram shader, IShaderProgram? resolveShader,
        FrameBufferRef primary, FrameBufferRef liquid,
        FarCloudShadows.Frame frame, FarRainTable.Result? field, Vec3d camera,
        EntityPlayer player, bool skipGroups,
        bool detachSceneDepth, ref bool submitted)
    {
        var saved = LodGlStateGuard.Capture(rainStateApi,
            LodGlStateMask.Program | LodGlStateMask.VertexArray | LodGlStateMask.Texture2DUnit0
            | LodGlStateMask.Framebuffers);
        bool depthTest = GL.IsEnabled(EnableCap.DepthTest);
        bool depthWrite = GL.GetBoolean(GetPName.DepthWritemask);
        bool cull = GL.IsEnabled(EnableCap.CullFace);
        int unpack = GL.GetInteger(GetPName.UnpackAlignment);
        var incomingGround = field != null ? CapturePrecipitationGroundBinding() : default;
        var incomingRainFold = field != null ? CaptureRainFoldBinding() : default;
        int incomingGroups = 0;
        if (skipGroups)
        {
            GL.ActiveTexture(TextureUnit.Texture0 + WeatherGroupsUnit);
            incomingGroups = GL.GetInteger(GetPName.TextureBinding2D);
        }
        GL.ActiveTexture(TextureUnit.Texture0 + WeatherBoundsUnit);
        int incomingBounds = GL.GetInteger(GetPName.TextureBinding2D);
        int textureCount = field == null ? 5 : orderedWeatherTextures.Length;
        for (int i = 0; i < textureCount; i++)
        {
            GL.ActiveTexture(TextureUnit.Texture0 + i);
            orderedWeatherTextures[i] = GL.GetInteger(GetPName.TextureBinding2D);
        }

        bool depthDetached = false;
        try
        {
            int boundsGroups = (frame.Width + WeatherGroupSize - 1) / WeatherGroupSize;
            bool halfAllocDue = field != null && (halfWeatherFramebuffer == 0
                || halfWeatherWidth != (primary.Width + 1) / 2
                || halfWeatherHeight != (primary.Height + 1) / 2);
            if (weatherGroupsSize != boundsGroups || halfAllocDue
                || (field != null && rainFoldNoiseTexture == 0))
                precipitationErrorChecksLeft = PrecipitationStartupErrorChecks;
            if (precipitationErrorChecksLeft > 0)
                DrainPendingGlErrors("before ordered weather pass", ref precipitationReportedPendingError);
            if (field != null && !ReferenceEquals(field, uploadedRain))
            {
                UploadRainTable(field);
                uploadedRain = field;
            }
            if (rainVao == 0) rainVao = GL.GenVertexArray();
            GL.BindVertexArray(rainVao);
            GL.Disable(EnableCap.DepthTest);
            GL.DepthMask(false);
            GL.Disable(EnableCap.CullFace);
            rainOriginXZ.X = field == null ? frame.OriginX : (float)(field.Grid.OriginTileX * (double)FarRainTable.TileBlocks - camera.X);
            rainOriginXZ.Y = field == null ? frame.OriginZ : (float)(field.Grid.OriginTileZ * (double)FarRainTable.TileBlocks - camera.Z);
            rainCloudOriginXZ.X = frame.OriginX;
            rainCloudOriginXZ.Y = frame.OriginZ;
            var boundsProfile = OrderedWeatherCapturePart("dl:weather bounds");
            try { DrawWeatherBounds(frame, field != null, saved.DrawFramebuffer); }
            finally { boundsProfile.Leave(); }

            shader.Use();
            shader.UniformMatrix("invProjection", rainInvProjection);
            shader.UniformMatrix("invView", rainInvView);
            shader.Uniform("cameraY", (float)camera.Y);
            shader.Uniform("cloudOrigin", rainCloudOriginXZ);
            shader.Uniform("cloudTileBlocks", frame.TileSize);
            shader.Uniform("cloudLevel", frame.CloudLevel);
            ApplyOrderedLightning(shader, camera);
            shader.BindTexture2D("sceneDepth", primary.DepthTextureId, 0);
            shader.BindTexture2D("liquidDepth", liquid.DepthTextureId, 1);
            shader.BindTexture2D("cloudMap", frame.TextureId, 3);
            shader.BindTexture2D("cloudColour", frame.ColourTextureId, 4);
            if (skipGroups)
                shader.BindTexture2D("weatherGroups", weatherGroupsTexture, WeatherGroupsUnit);
            shader.BindTexture2D("weatherBounds", weatherBoundsTexture, WeatherBoundsUnit);

            if (field != null)
            {
                orderedNoise.X = (float)RainWrap(camera.X, 8192.0);
                orderedNoise.Y = (float)RainWrap(camera.Z, 8192.0);
                shader.Uniform("cameraNoiseXZ", orderedNoise);
                shader.Uniform("rainOrigin", rainOriginXZ);
                shader.Uniform("rainTileBlocks", (float)FarRainTable.TileBlocks);
                shader.Uniform("fallSeconds", (float)orderedWeatherClock);
                var (lateralBend, verticalBend) = ComputeRainTuftBend(
                    OrderedRainTuftBend, OrderedRainTuftFallSpeed, OrderedRainEddySpeed);
                shader.Uniform("rainTuft", (float)rainTuftFallOffset, (float)rainEddyPhase1, (float)rainEddyPhase2,
                    OrderedRainTuftGain);
                shader.Uniform("rainTuftBend", lateralBend, verticalBend);
                shader.Uniform("rainWeave", (float)rainWeavePhaseA, (float)rainWeavePhaseB,
                    ComputeRainWeaveAmplitude(OrderedRainShaftWeave), 0f);
                shader.Uniform("windSlant", orderedWind);
                shader.Uniform("rainTone", OrderedRainTone);
                shader.Uniform("precipitationDensity", OrderedPrecipitationDensity);
                shader.Uniform("hasWeather", 1);
                // The engine's collector omits sampler3D. Give the active sampler its own unit.
                GL.Uniform1(skipGroups ? skippingRainFoldSampler : orderedRainFoldSampler, RainFoldNoiseUnit);
                BindRainFoldNoise();
                shader.BindTexture2D("rainTable", rainLinearTexture, 2);
                BindPrecipitationGround(shader, skipGroups ? skippingGroundSampler : orderedGroundSampler, camera);
                BindPrecipitationHandoff(shader, camera, player);

                var profile = OrderedWeatherCapturePart("dl:weather half trace");
                try { TraceOrderedWeatherHalf(shader, primary.Width, primary.Height, saved.DrawFramebuffer); }
                finally { profile.Leave(); }
                shader.Stop();

                resolveShader!.Use();
                resolveShader.UniformMatrix("invProjection", rainInvProjection);
                resolveShader.UniformMatrix("invView", rainInvView);
                resolveShader.Uniform("cameraY", (float)camera.Y);
                resolveShader.Uniform("cloudTileBlocks", frame.TileSize);
                resolveShader.Uniform("cloudLevel", frame.CloudLevel);
                BindPrecipitationHandoff(resolveShader, camera, player);
                resolveShader.BindTexture2D("sceneDepth", primary.DepthTextureId, 0);
                resolveShader.BindTexture2D("liquidDepth", liquid.DepthTextureId, 1);
                resolveShader.BindTexture2D("weatherBounds", weatherBoundsTexture, WeatherBoundsUnit);
                for (int i = 0; i < halfWeatherTextures.Length; i++)
                    resolveShader.BindTexture2D(HalfWeatherSamplers[i], halfWeatherTextures[i], 5 + i);
            }

            // The engine also attaches primary depth to this framebuffer. Avoid sampling an
            // attached image during our fullscreen draw, then restore it for later renderers.
            if (detachSceneDepth)
            {
                GL.FramebufferTexture2D(FramebufferTarget.DrawFramebuffer, FramebufferAttachment.DepthAttachment,
                    TextureTarget.Texture2D, 0, 0);
                depthDetached = true;
            }
            var drawProfile = OrderedWeatherCapturePart(field != null ? "dl:weather resolve" : "dl:clouds full trace");
            try { GL.DrawArrays(PrimitiveType.Triangles, 0, 3); }
            finally { drawProfile.Leave(); }
            submitted = true;
            if (precipitationErrorChecksLeft > 0)
            {
                ErrorCode after = GL.GetError();
                if (after != ErrorCode.NoError) throw new InvalidOperationException("ordered cloud draw: " + after);
                precipitationErrorChecksLeft--;
            }
        }
        finally
        {
            if (ShaderProgramBase.CurrentShaderProgram == shader) shader.Stop();
            else if (resolveShader != null && ShaderProgramBase.CurrentShaderProgram == resolveShader) resolveShader.Stop();
            if (depthDetached)
                GL.FramebufferTexture2D(FramebufferTarget.DrawFramebuffer, FramebufferAttachment.DepthAttachment,
                    TextureTarget.Texture2D, primary.DepthTextureId, 0);
            if (depthTest) GL.Enable(EnableCap.DepthTest);
            GL.DepthMask(depthWrite);
            if (cull) GL.Enable(EnableCap.CullFace);
            GL.PixelStore(PixelStoreParameter.UnpackAlignment, unpack);
            if (field != null)
            {
                RestorePrecipitationGroundBinding(incomingGround);
                RestoreRainFoldBinding(incomingRainFold);
            }
            if (skipGroups)
            {
                GL.ActiveTexture(TextureUnit.Texture0 + WeatherGroupsUnit);
                GL.BindTexture(TextureTarget.Texture2D, incomingGroups);
            }
            GL.ActiveTexture(TextureUnit.Texture0 + WeatherBoundsUnit);
            GL.BindTexture(TextureTarget.Texture2D, incomingBounds);
            for (int i = 0; i < textureCount; i++)
            {
                GL.ActiveTexture(TextureUnit.Texture0 + i);
                GL.BindTexture(TextureTarget.Texture2D, orderedWeatherTextures[i]);
            }
            if (!LodGlStateGuard.TryRestore(rainStateApi, saved, out string failure))
                throw new InvalidOperationException(failure);
        }
    }

    static LodHitchMarks.Scope OrderedWeatherCapturePart(string part) =>
        LodFrameCapture.IsRecording ? LodHitchMarks.EnterPart("dl:weather setup", part) : default;

    void TraceOrderedWeatherHalf(IShaderProgram shader, int width, int height, int engineFramebuffer)
    {
        GL.GetInteger(GetPName.Viewport, rainViewport);
        bool scissor = GL.IsEnabled(EnableCap.ScissorTest);
        for (int i = 0; i < orderedBlendEnabled.Length; i++)
            orderedBlendEnabled[i] = GL.IsEnabled(IndexedEnableCap.Blend, i);
        try
        {
            int halfWidth = (width + 1) / 2, halfHeight = (height + 1) / 2;
            BindHalfWeatherFramebuffer(halfWidth, halfHeight);
            for (int i = 0; i < orderedBlendEnabled.Length; i++)
                GL.Disable(IndexedEnableCap.Blend, i);
            if (scissor) GL.Disable(EnableCap.ScissorTest);
            GL.Viewport(0, 0, halfWidth, halfHeight);
            shader.Uniform("traceMode", 1);
            GL.DrawArrays(PrimitiveType.Triangles, 0, 3);
            if (precipitationErrorChecksLeft > 0)
            {
                ErrorCode error = GL.GetError();
                if (error != ErrorCode.NoError) throw new InvalidOperationException("half-resolution cloud draw: " + error);
            }
        }
        finally
        {
            GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, engineFramebuffer);
            GL.Viewport(rainViewport[0], rainViewport[1], rainViewport[2], rainViewport[3]);
            if (scissor) GL.Enable(EnableCap.ScissorTest);
            for (int i = 0; i < orderedBlendEnabled.Length; i++)
                if (orderedBlendEnabled[i]) GL.Enable(IndexedEnableCap.Blend, i);
        }
    }

    void BindHalfWeatherFramebuffer(int width, int height)
    {
        if (halfWeatherFramebuffer == 0) halfWeatherFramebuffer = GL.GenFramebuffer();
        if (halfWeatherFramebuffer == 0) throw new InvalidOperationException("could not create weather framebuffer");
        GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, halfWeatherFramebuffer);
        if (width == halfWeatherWidth && height == halfWeatherHeight) return;
        GL.ActiveTexture(TextureUnit.Texture8);
        for (int i = 0; i < halfWeatherTextures.Length; i++)
        {
            if (halfWeatherTextures[i] == 0) halfWeatherTextures[i] = GL.GenTexture();
            if (halfWeatherTextures[i] == 0) throw new InvalidOperationException("could not create weather texture");
            GL.BindTexture(TextureTarget.Texture2D, halfWeatherTextures[i]);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMinFilter, (int)TextureMinFilter.Nearest);
            GL.TexParameter(TextureTarget.Texture2D, TextureParameterName.TextureMagFilter, (int)TextureMagFilter.Nearest);
            bool depth = i == 3;
            GL.TexImage2D(TextureTarget.Texture2D, 0, depth ? PixelInternalFormat.R32f : PixelInternalFormat.Rgba16f,
                width, height, 0, depth ? PixelFormat.Red : PixelFormat.Rgba, PixelType.Float, IntPtr.Zero);
            GL.FramebufferTexture2D(FramebufferTarget.DrawFramebuffer,
                (FramebufferAttachment)((int)FramebufferAttachment.ColorAttachment0 + i),
                TextureTarget.Texture2D, halfWeatherTextures[i], 0);
        }
        GL.DrawBuffers(HalfWeatherAttachments.Length, HalfWeatherAttachments);
        if (GL.CheckFramebufferStatus(FramebufferTarget.DrawFramebuffer) != FramebufferErrorCode.FramebufferComplete)
            throw new InvalidOperationException("half-resolution weather framebuffer incomplete");
        halfWeatherWidth = width;
        halfWeatherHeight = height;
    }
}
