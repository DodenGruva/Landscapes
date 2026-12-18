using System.Text;
using System.Text.RegularExpressions;
using Vintagestory.API.MathTools;

namespace VintageHorizons.Checks;

/// <summary>
/// Invariants that live across file boundaries, where no compiler or runtime check can
/// reach. Everything here reads committed files off disk and touches no game type at all.
/// </summary>
public static class StaticAssetChecks
{
    public static void Run(Check c)
    {
        WaterGroundMurkWiring(c);
        AsciiOnly(c);
        TextFilesAreUtf8(c);
        TintSlotAgreement(c);
        AlphaPacking(c);
        LodFallbackAndStableColour(c);
        VanillaLightingWiring(c);
        BrightnessFloor(c);
        ReadinessShadowWiring(c);
        ShaderLoadReportsSuccessNotOnlyFailure(c);
        ReadinessTelemetryContract(c);
        OwnershipMaskWiring(c);
        WaterSurfaceWiring(c);
        OcclusionCullingWiring(c);
        PersistenceCadenceWiring(c);
        CaveCullingDefaultsOn(c);
        HorizonSuppressionWiring(c);
        VersionAgreement(c);
        AssistServeLoopDoesNotLogProgress(c);
        ChatCommandNamesAreUnique(c);
        ConfigurationPanelIsOptInAndStable(c);
        ConfigDialogWiring(c);
        NoIntegerVectorUniforms(c);
        SourceHasNoControlCharacters(c);
        IndirectShaderVariant(c);
        SubtreeBoundsStayOutOfTheCoverageGate(c);
        SamplerUploadWiring(c);
        ClimateFieldWiring(c);
        SeasonRowWiring(c);
        EveryDocumentedSwitchIsReachable(c);
        TopFaceOverlayComesFromTheStrip(c);
        ClimateStorageIsWiredInTheRightOrder(c);
        FragmentDerivativesPrecedeDiscard(c);
    }

    /// <summary>
    /// The temporary development panel is an opt-in, low-churn inventory of Vintage Horizons
    /// configuration. Keep the reflection/counter dashboard and hidden scrollback from
    /// returning: a troubleshooting screenshot must capture every current input.
    /// </summary>
    static void ConfigurationPanelIsOptInAndStable(Check c)
    {
        string sourceRoot = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src");
        string hud = File.ReadAllText(Path.Combine(sourceRoot, "Gui",
            "VintageHorizonsDiagnosticsHud.cs"));
        string inventory = File.ReadAllText(Path.Combine(sourceRoot,
            "VintageHorizonsModSystem.Diagnostics.cs"));

        c.True(hud.Contains("const double Width = 400;", StringComparison.Ordinal)
            && hud.Contains("const double PreferredHeight = 800;", StringComparison.Ordinal)
            && hud.Contains("EnumDialogArea.RightMiddle", StringComparison.Ordinal)
            && hud.Contains("capi.Render.FrameHeight", StringComparison.Ordinal)
            && hud.Contains("const int MaxVisibleRows = 72;", StringComparison.Ordinal),
            "the configuration inventory is a compact right-side panel capped to the screen height");
        c.True(!hud.Contains("AddVerticalScrollbar", StringComparison.Ordinal)
            && hud.Contains("if (text == previous[i]) continue;", StringComparison.Ordinal),
            "all configuration stays visible and unchanged snapshots perform no text redraw");
        c.True(!inventory.Contains("BindingFlags", StringComparison.Ordinal)
            && !inventory.Contains("LodPhaseCost", StringComparison.Ordinal)
            && !inventory.Contains("FrameWidth", StringComparison.Ordinal)
            && !inventory.Contains("GPU adapter", StringComparison.Ordinal),
            "the panel does not reflect counters, game state or hardware diagnostics");
        c.True(inventory.Contains("string[] BuildConfigurationColumns()", StringComparison.Ordinal)
            && inventory.Contains(".dlband speckle", StringComparison.Ordinal)
            && inventory.Contains(".dlwater glint", StringComparison.Ordinal)
            && inventory.Contains("static void Entry(List<string> lines, string name, bool enabled)",
                StringComparison.Ordinal),
            "the panel includes numeric .vh configuration as well as boolean switches");

        string commands = File.ReadAllText(Path.Combine(sourceRoot,
            "VintageHorizonsModSystem.cs"));
        int diagStart = commands.IndexOf("ChatCommands.Create(\"dldiag\")",
            StringComparison.Ordinal);
        int diagEnd = commands.IndexOf("ChatCommands.Create(\"dlinfo\")", diagStart,
            StringComparison.Ordinal);
        c.True(diagStart >= 0 && diagEnd > diagStart,
            "the diagnostics-window command is registered before commands available while deferring");
        if (diagStart >= 0 && diagEnd > diagStart)
        {
            string diagCommand = commands[diagStart..diagEnd];
            c.True(diagCommand.Contains("OptionalBool(\"on\")", StringComparison.Ordinal)
                && diagCommand.Contains("SetDiagnosticsEnabled(enabled)", StringComparison.Ordinal),
                ".dldiag accepts on/off and routes both states through the diagnostics owner");
        }
        c.True(inventory.Contains("bool diagnosticsEnabled = false;", StringComparison.Ordinal)
            && inventory.Contains("if (!diagnosticsEnabled) return;", StringComparison.Ordinal),
            "the diagnostics window defaults off and LevelFinalize cannot open it while disabled");
        c.True(inventory.Contains("diagnosticsHud?.TryClose();", StringComparison.Ordinal)
            && inventory.Contains("return diagnosticsHud?.TryOpen(false) == true;",
                StringComparison.Ordinal),
            "the diagnostics owner closes immediately on off and opens immediately on on");

        int registerStart = commands.IndexOf("void RegisterCommands()", StringComparison.Ordinal);
        int registerEnd = commands.IndexOf("void ApplyGuiConfig(", registerStart,
            StringComparison.Ordinal);
        c.True(registerStart >= 0 && registerEnd > registerStart,
            "the client command registration block is identifiable");
        if (registerStart < 0 || registerEnd <= registerStart) return;

        string registerCommands = commands[registerStart..registerEnd];
        string[] commandSettingMembers = Regex.Matches(registerCommands,
                @"renderer\.(?<member>[A-Za-z0-9_]+)\s*=(?!=)")
            .Select(match => match.Groups["member"].Value)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        foreach (string member in commandSettingMembers)
        {
            string displayRead = member switch
            {
                "HalfBlockLevels" or "SurfaceHalfBlocksOnly" => "HalfBlockMode(renderer)",
                // The session override is shown through the radius in force (saved value in parentheses).
                "SunDiscSessionRadiusDeg" => "renderer.EffectiveSunDiscRadiusDeg",
                _ => "renderer." + member,
            };
            c.True(inventory.Contains(displayRead, StringComparison.Ordinal),
                $"the side panel displays the .vh command setting backed by {member}");
        }
        c.True(inventory.Contains("renderer.GpuShadowRequested", StringComparison.Ordinal)
            && inventory.Contains("renderer.BlendPipelineEnabled", StringComparison.Ordinal)
            && inventory.Contains("renderer.TemporalOcclusionProfileName", StringComparison.Ordinal)
            && inventory.Contains("!config.HideLodModNotice", StringComparison.Ordinal)
            && inventory.Contains("string.Join(\", \", otherLodMods)", StringComparison.Ordinal)
            && inventory.Contains("AddThresholds(lines, thresholds)", StringComparison.Ordinal),
            "method-backed GPU, blend, profile, LOD-mod notice and LOD settings are displayed too");
    }

    static void WaterGroundMurkWiring(Check c)
    {
        string fragment = ShaderBody("fsh").Replace("\r\n", "\n");
        string renderer = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot,
            "VintageHorizons", "src", "Render", "LodTerrainRenderer.cs"));
        string gameAssets = Path.Combine(GameAssemblies.GamePath, "assets", "game");
        string vanillaGround = File.ReadAllText(Path.Combine(gameAssets, "shaders", "chunkopaque.fsh"));
        string vanillaMurk = File.ReadAllText(Path.Combine(gameAssets, "shaderincludes", "underwatereffects.fsh"));

        // Compare against the installed engine, not a second copy of our shader math.
        // A changed engine contract must reopen this comparison rather than silently pass.
        string compactGround = Regex.Replace(vanillaGround, @"\s+", "");
        c.True(compactGround.Contains("floatmurkiness=getUnderwaterMurkiness();")
            && compactGround.Contains("clamp(fogAmount-50*murkiness,0,1)"),
            "the installed vanilla ground shader removes atmospheric fog using liquid depth");
        int vanillaFog = compactGround.IndexOf("applyFogAndShadowFromBrightness(");
        int vanillaTint = compactGround.IndexOf("applyUnderwaterEffects(outColor.rgb,murkiness)");
        c.True(vanillaFog >= 0 && vanillaTint > vanillaFog,
            "vanilla applies underwater colour after its fog and shadow operation");
        c.True(vanillaMurk.Contains("texture(liquidDepth,")
            && vanillaMurk.Contains("linearDepth(gl_FragCoord.z)")
            && vanillaMurk.Contains("cameraUnderwater > 0.7"),
            "the shared helper uses screen-space water depth and the engine's submerged-camera guard");
        c.True(fragment.Contains("#include underwatereffects.fsh")
            && fragment.Contains("groundMurk = vhUnderwaterMurkiness();")
            && fragment.Contains("const float VH_VANILLA_ZFAR = 3000.0;")
            && fragment.Contains("uniform int vhWaterDepthNorm = 1;")
            && fragment.Contains("float depthScale = vhWaterDepthNorm != 0 ? zFar / VH_VANILLA_ZFAR : 1.0;")
            && fragment.Contains("return clamp(max(0.0, fdepth - ldepth) * (350.0 * depthScale), 0.0, 1.0);"),
            "cached ground uses vanilla's underwater murkiness formula normalized to vanilla's 3000-block reference far plane on both exact and fallback paths");
        c.True(!fragment.Contains("if (vhExactWaterDepth == 0) return getUnderwaterMurkiness();", StringComparison.Ordinal),
            "fallback exact-depth path flows through the same normalized murk calculation instead of bypassing it");
        c.True(fragment.Contains("if (!translucent && waterGroundMurk == 1)\n    {\n        groundMurk = vhUnderwaterMurkiness();"),
            "the extra depth reads apply to ground alone and remain independently switchable");
        c.True(fragment.Contains("groundFog = clamp(fogAmount - 50.0 * groundMurk, 0.0, 1.0);"),
            "cached ground uses vanilla's fog-removal coefficient");
        int fog = fragment.IndexOf("terraColor = applyFog(terraColor, groundFog);");
        int spheres = fragment.IndexOf("terraColor = applySpheresFog(terraColor, groundFog, worldPos.xyz);");
        int murk = fragment.IndexOf("terraColor.rgb = applyUnderwaterEffects(terraColor.rgb, groundMurk);");
        c.True(fog >= 0 && spheres > fog && murk > spheres,
            "cached ground preserves vanilla's atmospheric fog, sphere fog, then underwater colour order");
        c.True(fragment.Contains("float groundMurk = 0.0;")
            && fragment.Contains("float groundFog = fogAmount;"),
            "water, thin cover and the disabled comparison retain their original fog");
        c.True(renderer.Contains("public bool WaterGroundMurk { get; set; } = true;")
            && renderer.Contains("prog.Uniform(\"waterGroundMurk\", WaterGroundMurk ? 1 : 0);"),
            "the owner-observed murk treatment is enabled and uses common render-path uniforms");
        c.True(fragment.Contains("if (ownershipBand == 1 && waterSurfaceVisible == 0) discard;")
            && renderer.Contains("prog.Uniform(\"waterSurfaceVisible\", WaterSurfaceVisible ? 1 : 0);"),
            "surface isolation hides water only, preserving ground and thin cover on all render paths");
    }

    /// <summary>
    /// The remembered-climate writer is taken after it exists, handed to before it is disposed,
    /// and dropped afterwards.
    ///
    /// All three were wrong at once and the feature was silently inert. The handle was read in
    /// `StartClientSide`, but the pipeline builds its storage thread in `Open`, which runs when
    /// a world is JOINED - so the reference was always null and nothing was ever written to or
    /// read from disk. The in-memory learning still worked inside a session, so coverage still
    /// grew as the owner explored and the absence was invisible in play.
    ///
    /// Then the flush that was meant to save on the way out sat behind that same null, which is
    /// the only reason it never threw: on the leave path the pipeline closes and disposes the
    /// worker BEFORE the renderer's mesh clear runs, so a live handle there would have set a
    /// disposed wait handle. Fixing the null alone would have turned an inert feature into a
    /// crash on every world leave.
    ///
    /// Ordering in source is a crude thing to assert. It is also exactly what this class of
    /// defect is made of: statements whose only requirement is which side of another statement
    /// they fall on.
    /// </summary>
    static void ClimateStorageIsWiredInTheRightOrder(Check c)
    {
        string mod = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
            "src", "VintageHorizonsModSystem.cs"));

        int open = mod.IndexOf("pipeline.Open(", StringComparison.Ordinal);
        int close = mod.IndexOf("pipeline.Close();", StringComparison.Ordinal);
        int take = mod.IndexOf("renderer.ClimateStorage = pipeline.StorageThread;",
            StringComparison.Ordinal);
        int drop = mod.IndexOf("renderer.ClimateStorage = null;", StringComparison.Ordinal);
        int flush = mod.IndexOf("renderer.SaveClimateMemory();", StringComparison.Ordinal);

        c.True(open > 0, "the pipeline is opened somewhere");
        c.True(close > 0, "and closed somewhere");
        c.True(take > 0, "the storage handle is taken");
        c.True(drop > 0, "and dropped");
        c.True(flush > 0, "and the memory is flushed");

        c.True(take > open, "the handle is taken AFTER Open, which is what builds the writer");
        c.True(flush < close, "the flush hands to the writer BEFORE Close disposes it");
        c.True(drop > close,
            "and the handle is dropped after Close, so the next world's writer is used");

        c.Eq(1, Regex.Matches(mod,
                "renderer\\.ClimateStorage\\s*=\\s*pipeline\\.StorageThread;").Count,
            "and only one place takes it, so there is no second site to keep in order");

        // And the renderer never WRITES from its mesh clear, where disposal order is not ours.
        string renderer = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot,
            "VintageHorizons", "src", "Render", "LodTerrainRenderer.cs"));
        int meshClear = renderer.IndexOf("void ClearMeshesLegacy(", StringComparison.Ordinal);
        int memoryClear = renderer.IndexOf("ClimateMemory.Clear();", StringComparison.Ordinal);
        c.True(meshClear > 0, "the mesh clear exists");
        c.True(memoryClear > meshClear, "and is where the in-memory copy is dropped");
        string tail = renderer.Substring(meshClear, Math.Max(0, memoryClear - meshClear) + 64);
        c.False(tail.Contains("SaveClimateMemory()", StringComparison.Ordinal),
            "and it does not write from there, where disposal order is not ours to choose");
    }

    /// <summary>
    /// The top face's overlay comes from the same texture in both places that ask for it.
    ///
    /// `chunktopsoil.fsh` draws a top face from the right half of `specialSecondTexture` and
    /// from nothing else, so both the colour path and the block-texture path must take it from
    /// there. The block-texture path preferred `particletop` instead - a particle texture, and
    /// for every `soil-*` block that is `normal-top` whatever the coverage - so sparse ground
    /// drew the full-grass pattern near the seam. The colour was unaffected, because the mean
    /// the shader divides by is the mean of whatever is sampled, which is precisely why this
    /// went unnoticed: nothing looks wrong until a sparse patch is held against the real thing.
    /// </summary>
    static void TopFaceOverlayComesFromTheStrip(Check c)
    {
        string mod = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
            "src", "VintageHorizonsModSystem.cs"));

        int body = mod.IndexOf("static bool TryTopSoilOverlay(", StringComparison.Ordinal);
        c.True(body > 0, "the overlay chooser exists");
        int end = mod.IndexOf("return false;", body, StringComparison.Ordinal);
        c.True(end > body, "and has a body this can read");
        string chooser = mod.Substring(body, Math.Max(0, end - body));

        int strip = chooser.IndexOf("\"specialSecondTexture\"", StringComparison.Ordinal);
        int particles = chooser.IndexOf("\"particletop\"", StringComparison.Ordinal);
        c.True(strip >= 0, "it can take the two-tile strip");
        c.True(particles >= 0, "and still falls back to the particle texture");
        c.True(strip < particles,
            "and tries the strip FIRST, because that is the one the engine draws");

        // The colour path takes the same texture, so the two cannot disagree about one block
        // the way they did before Session 73.
        c.True(mod.Contains("block.Textures.TryGetValue(\"specialSecondTexture\", out CompositeTexture? overlay)",
                StringComparison.Ordinal),
            "and the colour path reads the same texture");
    }

    /// <summary>
    /// Every switch a command's own help text names has a handler.
    ///
    /// Written after `.dltint field on|off` was deleted by accident: removing the neighbouring
    /// `weight` switch cut from one comment to another and took the block between them with it.
    /// The build stayed green, the property it set was still there, and the help text still
    /// advertised it - so the only symptom would have been a switch that silently did nothing,
    /// found by the owner trying to A/B something and getting no answer back.
    /// </summary>
    static void EveryDocumentedSwitchIsReachable(Check c)
    {
        string mod = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
            "src", "VintageHorizonsModSystem.cs"));

        var named = new HashSet<string>();
        foreach (Match m in Regex.Matches(mod, @"'\.dl\w+ (\w+) on\|off'"))
        {
            named.Add(m.Groups[1].Value);
        }

        c.True(named.Count > 0, "at least one on|off switch is documented");
        foreach (string name in named)
        {
            c.True(mod.Contains("Equals(\"" + name + "\", StringComparison.OrdinalIgnoreCase)",
                    StringComparison.Ordinal),
                "the documented switch '" + name + "' has a handler that answers to it");
        }
    }

    /// <summary>
    /// The seasonal row the shader picks per position, against the engine's own expression.
    ///
    /// The row is what makes a forest turn unevenly - during the autumn turn the sixteen rows of
    /// a leaf map run from clearly green to clearly yellow - and the mod drew the average of all
    /// of them. Reproducing the choice means reproducing three expressions exactly; a drift in
    /// any of them puts distant leaves in a different season from the ones beside them with
    /// nothing to say so, which is G144's shape.
    /// </summary>
    /// <summary>
    /// `coarse` from lodterrainbody.vsh: 0 where the variation is drawn in full, 1 where it is
    /// gone. Mirrored so the reach can be asserted at each level without a running GPU.
    /// </summary>
    static float LeafSeasonReach(float columnBlocks, float fadeBlocks) =>
        Math.Clamp((columnBlocks - 1f) / Math.Max(fadeBlocks - 1f, 1f), 0f, 1f);

    static void SeasonRowWiring(Check c)
    {
        string vertex = ShaderBody("vsh");
        string fragment = ShaderBody("fsh");

        // The pages, and the addressing the C# writes them at.
        c.Eq(128, LodSeasonMapPages.PageWidth, "a seasonal map is 128 columns of the year");
        c.Eq(16, LodSeasonMapPages.PageHeight, "and 16 rows of per-position variation");
        c.Eq(255, LodSeasonMapPages.NoPage, "255 means this slot has no paged seasonal map");
        // Full 128x(16*pages) per-page mipmapped seasonal atlas uploaded once per page adoption so
        // L0 seam shaders match vanilla's GL_NEAREST_MIPMAP_LINEAR + GL_LINEAR filtering, b/40
        // column jitter, and 3-corner rows without page bleed.
        c.True(vertex.Contains("texelFetch(seasonColumn, ivec2(x0, baseRow + y0), 0)",
                StringComparison.Ordinal)
            && fragment.Contains("vec3 seasonSampleGrad(int page, float uNorm, float vNorm, vec2 dUvDx, vec2 dUvDy)",
                StringComparison.Ordinal)
            && fragment.Contains("vec3 vhVanillaNoiseInt3(vec3 p0, vec3 p1, vec3 p2)",
                StringComparison.Ordinal)
            && fragment.Contains("void vhVanillaFaceTriangle(",
                StringComparison.Ordinal),
            "both vertex and packed fragment shaders sample the full 128x(16*pages) seasonal atlas and reconstruct vanilla's face triangles");

        // The slot table's page row carries three things and the shader reads each from its own
        // channel. Swapping two would send a slot to another map's page.
        c.True(vertex.Contains("int seasonPage = int(pageRow.g * 255.0 + 0.5);",
                StringComparison.Ordinal),
            "the seasonal page is the page row's green channel");
        c.True(vertex.Contains("int pageFlags = int(pageRow.b * 255.0 + 0.5);",
                StringComparison.Ordinal)
            && vertex.Contains("bool leaves = (pageFlags & 1) != 0;",
                StringComparison.Ordinal),
            "and bit zero of blue remains the leaves flag");
        c.True(vertex.Contains("bool frostable = (materialFlags & 2) != 0;",
                StringComparison.Ordinal)
            && vertex.Contains("bool unmappedFrost = (materialFlags & 4) != 0;",
                StringComparison.Ordinal)
            && vertex.Contains("float hereTemp = frostAdjusted + seasonTemperature;",
                StringComparison.Ordinal)
            && vertex.Contains("valuenoise(vanillaPos / 2.0)", StringComparison.Ordinal)
            && vertex.Contains("valuenoise(vanillaPos * 2.0)", StringComparison.Ordinal),
            "blue bits one and two drive mapped and unmapped frost from local climate and seasonal temperature in vanilla's reference frame");
        c.True(fragment.Contains("frostedTint = mix(vhSurfaceTint, vec3(1.0), vhFrostBlend);",
                StringComparison.Ordinal)
            && !fragment.Contains("frostedTint / max(tint, vec3(0.02))", StringComparison.Ordinal)
            && fragment.Contains("float vhValueNoiseLinear(vec3 p)", StringComparison.Ordinal)
            && fragment.Contains("vhVanillaFaceTriangle(sectionLocal, vhRefDelta, vhFaceAxis, normal,",
                StringComparison.Ordinal)
            && fragment.Contains("vec3 vhFrostColor = min(vec3(vhLuma + vhFrostAlpha * 0.2), vec3(1.0));",
                StringComparison.Ordinal),
            "mapped frost overlays the tint unclamped with vanilla per-triangle valuenoise sync on L0 seam without dividing by tint, and unmapped frost uses vanilla luminance frost");

        // The noise, against the engine's own file rather than a copy of it kept here.
        string enginePath = Path.Combine(GameAssemblies.GamePath, "assets", "game",
            "shaderincludes", "colormap.vsh");
        if (File.Exists(enginePath))
        {
            string engine = File.ReadAllText(enginePath);
            c.True(engine.Contains(
                    "valuenoise(worldPos.xyz / 6) + valuenoise(worldPos.xyz / 2) - 0.55",
                    StringComparison.Ordinal),
                "the engine still picks a LEAF row from noise at 6 and 2 blocks");
            c.True(engine.Contains(
                    "valuenoise(worldPos.xyz / 24) + valuenoise(worldPos.xyz / 12) - 0.55",
                    StringComparison.Ordinal),
                "and every other row from noise at 24 and 12");
            c.True(vertex.Contains(
                    "(valuenoise(p / 6.0) + valuenoise(p / 2.0) - 0.55) * 1.25",
                    StringComparison.Ordinal),
                "and this shader uses the leaf scales for leaves");
            c.True(vertex.Contains(
                    "(valuenoise(p / 24.0) + valuenoise(p / 12.0) - 0.55) * 1.25",
                    StringComparison.Ordinal),
                "and the other scales for everything else");
            c.True(engine.Contains("clamp(seasonRel + b/40, 0.01, 0.99)", StringComparison.Ordinal),
                "the engine still jitters the season column by b/40, b being 0..2");
        }

        // The column jitter is deliberately NOT reproduced per vertex - it costs two of the four
        // value noises and buys a dither of about three columns in a hundred and twenty eight,
        // which is what made this the largest per-frame cost in the vertex shader. What matters
        // is that the constant standing in for it is the MEAN, and that it is the same mean
        // LodSeasonColor centres its average on: this colour and that one are mixed together, so
        // a disagreement here would put the two ends of the blend at different points in the
        // year and the terrain's colour would depend on how coarse its voxels were.
        c.Eq(LodSeasonColor.MaxColumnJitter / 2f, LodSeasonMapPages.MeanColumnJitter,
            "the column is taken at the centre of the range LodSeasonColor integrates over");
        // The column moved to the CPU when the table shrank to one column, so the arithmetic
        // that used to be pinned in the shader is pinned here instead. Same clamps, same
        // truncation, same 128 columns - a drift would move the whole world's season.
        // The YEAR FRACTION is clamped to 0.01..0.99 before it becomes a column, so the ends
        // are 1 and 126 - the 0..127 clamp after it never binds. Pinned at the values the
        // shader actually produced rather than the round ones, because those are what four
        // accepted builds drew.
        c.Eq(1, LodSeasonMapPages.ColumnFor(-1f), "the year fraction clamps low at 0.01");
        c.Eq(126, LodSeasonMapPages.ColumnFor(1f), "and high at 0.99");
        c.Eq((int)((0.5f + 1f / 40f) * 128f), LodSeasonMapPages.ColumnFor(0.5f),
            "and mid-year lands where the engine's own jittered fraction does");
        c.True(vertex.Contains("else if (vhVanillaSeamSync == 1)", StringComparison.Ordinal)
            && vertex.Contains("float b = valuenoise(p) + nHalf;", StringComparison.Ordinal),
            "column jitter b/40 is evaluated only when vanilla seam sync is enabled and shares valuenoise(p/2)");

        // The engine's own noise, included rather than transcribed.
        c.True(vertex.Contains("#include noise3d.ash", StringComparison.Ordinal),
            "the noise is the engine's own file, not a copy of it");

        // And included EARLY. `vertexwarp.vsh`, which this body also includes, pulls in
        // noise3d.ash itself, and the registry's include handler is include-once: whichever
        // comes first is the one that emits, and the second emits nothing. So the noise is
        // defined at the point of the FIRST include, and every use of valuenoise has to sit
        // after it - GLSL has no forward declarations. Move this include below the helper, or
        // below vertexwarp, and the shader stops compiling and distant terrain stops drawing.
        int noise = vertex.IndexOf("#include noise3d.ash", StringComparison.Ordinal);
        int helper = vertex.IndexOf("vec3 seasonAt(", StringComparison.Ordinal);
        int warp = vertex.IndexOf("#include vertexwarp.vsh", StringComparison.Ordinal);
        c.True(noise >= 0 && helper > noise,
            "and it is included before the helper that calls valuenoise");
        c.True(warp < 0 || warp > noise,
            "and before vertexwarp.vsh, which would otherwise be the one that emits it");

        // Sampled at a STABLE world position (shifted into vanilla's playerReferencePos frame
        // when seam sync is enabled). A camera-relative position would make every tree change
        // season as the player walked, which is G47's original symptom in a new place.
        c.True(vertex.Contains("seasonAt(seasonPage, vanillaPos, leaves)", StringComparison.Ordinal),
            "the row is picked at the stable reference-shifted world position");
        int assign = vertex.IndexOf("vec3 vanillaPos =", StringComparison.Ordinal);
        int use = vertex.IndexOf("seasonAt(seasonPage, vanillaPos", StringComparison.Ordinal);
        c.True(assign >= 0 && use > assign,
            "and that position is assigned before the tint reads it");

        // Faded by the VOXEL SIZE rather than by distance: the variation is finer than a coarse
        // voxel can represent, and that is what G47 is actually about.
        c.True(vertex.Contains("uniform float leafSeasonFadeBlocks;", StringComparison.Ordinal),
            "how far out the variation is paid for is a uniform, not a constant");
        c.True(vertex.Contains("float coarse = clamp((columnBlocks - 1.0)",
                StringComparison.Ordinal)
            && vertex.Contains("/ max(leafSeasonFadeBlocks - 1.0, 1.0), 0.0, 1.0);",
                StringComparison.Ordinal),
            "and the fade is expressed in terms of it");

        // The default confines it to level 0. This is the feature's price: a section pays per
        // vertex and holds the same grid at every level, so the bill scales with how many
        // LEVELS are in, and the near levels are not the small ones - a measured view drew 31
        // sections at level 0 and 57 at level 1. A default of 8 charged three levels for a
        // variation already at 0.57 strength by the third.
        string rend = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
            "src", "Render", "LodTerrainRenderer.cs"));
        c.True(rend.Contains("public float LeafSeasonFadeBlocks { get; set; } = 2f;",
                StringComparison.Ordinal),
            "level 0 alone is the default reach");
        c.True(rend.Contains(
                "prog.Uniform(\"leafSeasonFadeBlocks\", Math.Max(2f, LeafSeasonFadeBlocks));",
                StringComparison.Ordinal),
            "and it is uploaded, floored at the level-0-only value");

        // The arithmetic itself, at the two settings that have a name.
        c.Eq(0f, LeafSeasonReach(1f, 2f), "at level 0 the variation is full");
        c.Eq(1f, LeafSeasonReach(2f, 2f), "and level 1 pays nothing for it by default");
        c.Eq(1f, LeafSeasonReach(4f, 2f), "nor level 2");
        c.Eq(0f, LeafSeasonReach(1f, 8f), "widened, level 0 is still full");
        c.True(LeafSeasonReach(2f, 8f) < 0.2f, "level 1 carries most of it");
        c.True(LeafSeasonReach(4f, 8f) < 0.5f, "level 2 about half");
        c.Eq(1f, LeafSeasonReach(8f, 8f), "and it is gone by 8 blocks per voxel either way");

        // And a vertex that would blend NONE of the row does not compute it. The fade reaches
        // zero at eight blocks per voxel, so every coarse section was evaluating four value
        // noises and multiplying the result by zero; outside the record path columnBlocks is a
        // uniform, which makes that an entire draw call's worth of wasted vertex work.
        int decided = vertex.IndexOf("float amount = leafSeasonVariation * (1.0 - coarse);",
            StringComparison.Ordinal);
        int branch = vertex.IndexOf("if (seasonPage < 255 && amount > 0.0)",
            StringComparison.Ordinal);
        int call = vertex.IndexOf("seasonAt(seasonPage, vanillaPos, leaves)",
            StringComparison.Ordinal);
        c.True(decided > 0, "the blend amount is computed");
        c.True(branch > decided, "before the branch that can skip the noise");
        c.True(call > branch, "and the noise is only reached through it");
    }

    /// <summary>
    /// The climate field: the addressing the shader reconstructs, and the engine arithmetic it
    /// transcribes.
    ///
    /// Two things can be wrong here without looking wrong. A cell address that disagrees with
    /// LodClimateField.TexelIndex misplaces every climate at once; and a transcription of the
    /// engine's own season weight or lapse rate that has drifted produces a confident colour
    /// that is simply not the one the game draws. The second is G139's shape exactly - a check
    /// written from the same wrong reduction agrees with the bug - so the engine's own shader
    /// source is read here rather than a copy of it kept in this file.
    /// </summary>
    static void ClimateFieldWiring(Check c)
    {
        string vertex = ShaderBody("vsh");
        string fragment = ShaderBody("fsh");
        string renderer = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
            "src", "Render", "LodTerrainRenderer.cs"));

        // ---- addressing, against the C# that fills the texture -------------------------
        // LodClimateField.TexelIndex is (cellZ & mask) * capacity + (cellX & mask): X is the
        // column and Z the row. Swapping them transposes the whole world's climate, which
        // reads as a colour bug and not an indexing one.
        c.True(vertex.Contains(
                "texelFetch(climateField, ivec2(cellX & wrap, cellZ & wrap), 0)",
                StringComparison.Ordinal),
            "the shader addresses a climate cell as (x, z) with the field's own wrap");
        c.True(vertex.Contains("int wrap = climateCapacity - 1;", StringComparison.Ordinal),
            "and takes the wrap from the capacity, as the C# does");
        c.Eq(0, LodClimateField.TexelIndex(0, 0, 128), "cell 0,0 is texel 0");
        c.Eq(1, LodClimateField.TexelIndex(1, 0, 128), "one cell east is the next texel");
        c.Eq(128, LodClimateField.TexelIndex(0, 1, 128), "one cell south is a whole row on");

        // The cell is sampled at its centre, so the lookup has to be shifted half a cell or
        // every climate lands half a cell from where it was measured.
        c.True(vertex.Contains("/ climateCellBlocks - 0.5;", StringComparison.Ordinal),
            "the shader shifts by half a cell to land on the sampled centres");

        // Snow is the third spatial result. It used to remain one snowLineY uniform sampled
        // at the player's X/Z after temperature and rainfall moved into this field, which made
        // every visible chunk gain or lose snow together whenever the player crossed climates.
        c.True(vertex.Contains("snowLineAtVertex = climateSnowMinY", StringComparison.Ordinal)
            && vertex.Contains("+ climateSample.a * 255.0 * climateSnowStepY;",
                StringComparison.Ordinal),
            "the vertex reconstructs snow from the climate cell at the terrain position");
        c.True(fragment.Contains(
                "snowLineAtVertex, snowLineAtVertex + 24.0, yLevel",
                StringComparison.Ordinal),
            "the fragment snow transition uses the interpolated per-position threshold");
        c.False(fragment.Contains("smoothstep(snowLineY", StringComparison.Ordinal),
            "no fragment can repaint the whole view from the player-local snow line");
        c.True(renderer.Contains(
                "seasonalRefreshTotalDays = capi.World.Calendar.TotalDays;",
                StringComparison.Ordinal)
            && renderer.Contains("EnumGetClimateMode.ForSuppliedDate_TemperatureOnly",
                StringComparison.Ordinal)
            && renderer.ReplaceLineEndings("\n").Contains(
                "Climate.GetScaledAdjustedTemperatureFloatClient(\n            rawTemperature",
                StringComparison.Ordinal),
            "remembered raw climate is advanced to the current season for each field cell");

        // ---- the colour map pages ------------------------------------------------------
        c.True(vertex.Contains("int row = page * 256;", StringComparison.Ordinal),
            "the shader stacks climate map pages 256 apart");
        c.Eq(256, LodClimateMapPages.PageSize,
            "which is the page size the C# writes them at");
        c.Eq(255, LodClimateMapPages.NoPage,
            "and 255 is the page that means this slot draws the flat fallback");
        c.True(vertex.Contains("int tintPage = 255;", StringComparison.Ordinal)
            && vertex.Contains("if (tintPage < 255)", StringComparison.Ordinal),
            "the shader falls back to the flat colour on exactly that value");

        // ---- the slot table rows -------------------------------------------------------
        c.Eq(0, LodTintRegistry.SeasonRow, "the season colour is row 0");
        c.Eq(1, LodTintRegistry.ShareRow, "the untinted share is row 1");
        c.Eq(2, LodTintRegistry.PageRow, "the climate map page is row 2");
        c.Eq(3, LodTintRegistry.FallbackRow, "the flat fallback is row 3");
        c.Eq(4, LodTintRegistry.SlotTableRows, "and the table is four rows tall");

        // A slot that has never been sampled must publish WHITE, not the zero its buffers start
        // at: BuildSlotTable runs over every slot, and zero diluted by a share of zero is black.
        // The same shape of mistake made a skipped slot draw untinted in 0.3.175.
        var fresh = new LodTintRegistry();
        for (int slot = 0; slot < LodTintRegistry.MaxSlots; slot++)
        {
            int fallback = fresh.SlotTable[
                LodTintRegistry.SlotTableTexel(slot, LodTintRegistry.FallbackRow)];
            c.Eq(255, (fallback >> 16) & 0xFF, $"slot {slot} starts white, not black");
            c.Eq(255, (fallback >> 8) & 0xFF, $"slot {slot} starts white, not black");
            c.Eq(255, fallback & 0xFF, $"slot {slot} starts white, not black");
            int page = (fresh.SlotTable[
                LodTintRegistry.SlotTableTexel(slot, LodTintRegistry.PageRow)] >> 16) & 0xFF;
            c.Eq(LodClimateMapPages.NoPage, page,
                $"slot {slot} starts with no climate map page");
        }
        c.True(vertex.Contains("texelFetch(slotTable, ivec2(slot, 0), 0)", StringComparison.Ordinal),
            "and the shader reads the season colour from row 0");
        c.True(vertex.Contains("texelFetch(slotTable, ivec2(slot, 1), 0).rgb", StringComparison.Ordinal),
            "the untinted share from row 1");
        c.True(vertex.Contains("tintPages[slot].r", StringComparison.Ordinal),
            "and the page from the uniform mirror of row 2");

        // ---- the arithmetic, against the ENGINE'S OWN SHADER ----------------------------
        // Read from the game install rather than quoted here. If a game update changes either
        // expression, this fails and says so, instead of the mod quietly drawing last
        // version's colours.
        string engine = Path.Combine(GameAssemblies.GamePath, "assets", "game",
            "shaderincludes", "colormap.vsh");
        if (File.Exists(engine))
        {
            string source = File.ReadAllText(engine);

            // The altitude term the weight uses. Note it ADDS 1.5 per block where the climate
            // coordinate SUBTRACTS 1/1.5; the two do not cancel, and reproducing the engine
            // means reproducing that.
            c.True(source.Contains("x += max(0.0, seaLevelDist * 1.5);", StringComparison.Ordinal),
                "the engine still shifts the weight's temperature by 1.5 per block of altitude");
            c.True(vertex.Contains("adjusted + max(0.0, seaLevelDist * 1.5);",
                    StringComparison.Ordinal),
                "and this shader shifts by the same amount");

            // The weight itself. The engine writes the first correction term as / 256 / 2.
            c.True(source.Contains(
                    "clamp(0.5 - cos(x / 42.0) / 2.3 + max(0.0, 128 - x) / 256 / 2 - max(0.0,x - 130)/200, 0.0, 1.0)",
                    StringComparison.Ordinal),
                "the engine's season weight is the expression this mod transcribed");
            c.True(vertex.Contains("0.5 - cos(weightTemp / 42.0) / 2.3", StringComparison.Ordinal)
                && vertex.Contains("+ max(0.0, 128.0 - weightTemp) / 512.0", StringComparison.Ordinal)
                && vertex.Contains("- max(0.0, weightTemp - 130.0) / 200.0", StringComparison.Ordinal),
                "and this shader computes the same one, with 256/2 written as 512");

            // The tropical branch is NOT reproduced, so a slot on a tropical season map has to
            // keep the ramp. This pins that the branch still exists to be avoided.
            c.True(source.Contains("(colormapData & 0xc0) == 0x40", StringComparison.Ordinal),
                "the engine still has a separate tropical weight this mod does not reproduce");
        }

        // The lapse rate, from Climate.GetAdjustedTemperature: temperature falls one count per
        // 1.5 blocks above sea level and rises below it, clamped to what the maps are indexed by.
        c.True(vertex.Contains("clamp(climate.x - seaLevelDist / 1.5, 0.0, 255.0)",
                StringComparison.Ordinal),
            "the shader applies the engine's lapse rate and its clamp");

        // ---- every uniform the shader reads is one the renderer uploads -----------------
        foreach (string uniform in new[]
        {
            "climateFieldEnabled", "climateTintEnabled", "climateMinCellX", "climateMinCellZ",
            "climateCapacity", "climateCellBlocks", "climateSeaLevel", "climateSnowMinY",
            "climateSnowStepY",
        })
        {
            c.True(vertex.Contains("uniform ", StringComparison.Ordinal)
                && vertex.Contains(uniform, StringComparison.Ordinal),
                $"the shader declares {uniform}");
            c.True(renderer.Contains($"\"{uniform}\"", StringComparison.Ordinal),
                $"and the renderer uploads {uniform}");
        }
        foreach (string sampler in new[] { "slotTable", "climateField", "climateMaps" })
        {
            c.True(vertex.Contains($"uniform sampler2D {sampler};", StringComparison.Ordinal),
                $"the shader declares the {sampler} sampler");
            c.True(renderer.Contains($"BindTexture2D(\"{sampler}\"", StringComparison.Ordinal),
                $"and the renderer binds {sampler}");
        }

        // Field availability and tint policy are separate. Snow must keep its own cell when
        // the player turns expensive far-biome colouring off, while tint still requires the
        // map and slot tables an unbound colour sampler would otherwise read as black.
        c.True(renderer.Contains(
                "prog.Uniform(\"climateFieldEnabled\", climateFieldOn ? 1 : 0);",
                StringComparison.Ordinal)
            && renderer.Contains(
                "prog.Uniform(\"climateTintEnabled\", climateTintOn ? 1 : 0);",
                StringComparison.Ordinal),
            "spatial snow stays live independently of the biome-colour setting");
    }

    /// <summary>
    /// Every texture this renderer uploads goes through one helper that makes the destination
    /// texture unit current first.
    ///
    /// `LoadOrUpdateTextureFromBgra` reaches GL.BindTexture with no GL.ActiveTexture of its own
    /// and never restores what it displaced, so the texture it writes stays bound to whatever
    /// unit happened to be current. An upload written inline in the middle of a binding sequence
    /// therefore steals a unit from the sampler that was just bound to it - no error, nothing in
    /// a diff, and a wrong picture that reads as a colour bug rather than a binding one. The
    /// tint ramp's upload sat one line after the block atlas bind, and the blend band drew the
    /// ramp as its block texture: several times too bright, and only inside the band, because
    /// the band is the only place the atlas is sampled.
    ///
    /// The rule this pins is the only thing that can catch the fourth upload someone adds.
    /// </summary>
    static void SamplerUploadWiring(Check c)
    {
        string renderer = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
            "src", "Render", "LodTerrainRenderer.cs"));

        c.Eq(1, Regex.Matches(renderer, @"capi\.Render\.LoadOrUpdateTextureFrom").Count,
            "the renderer uploads textures from exactly one place");

        int activate = renderer.IndexOf("GL.ActiveTexture(TextureUnit.Texture0 + unit);",
            StringComparison.Ordinal);
        int upload = renderer.IndexOf("capi.Render.LoadOrUpdateTextureFromBgra(",
            StringComparison.Ordinal);
        c.True(activate >= 0, "that place makes a texture unit current");
        c.True(upload > activate && upload - activate < 120,
            "and does so immediately before the upload, not somewhere else in the file");

        // Upload unit and bind unit are the same named constant, in both binding paths. They
        // were literals when they disagreed, which is exactly why they are not any more.
        c.True(renderer.Contains("UploadOwnTexture(tints.SlotTable, SlotTableUnit, ref texture)",
                StringComparison.Ordinal),
            "the slot table is uploaded onto its own unit");
        c.Eq(2, Regex.Matches(renderer,
                @"BindTexture2D\(""slotTable"", slotTableTexture\.TextureId, SlotTableUnit\)").Count,
            "and bound to the same one by the frame uniforms and by the sampler repair");
        c.True(renderer.Contains("UploadOwnTexture(seamField.Texels, SeamFieldUnit, ref texture)",
                StringComparison.Ordinal)
            && renderer.Contains(
                "UploadOwnTexture(readinessMask.Texels, ReadinessMaskUnit, ref texture)",
                StringComparison.Ordinal),
            "and the seam field and readiness mask go the same way");

        // One version counter, because the ramp is a texture and a texture is not program
        // state. Three counters plus a method that assigned a field was a guard that never
        // closed, and the ramp re-uploaded on every frame of every indirect pass.
        c.Eq(0, Regex.Matches(renderer, @"uploaded(Packed|Indirect)TintVersion").Count,
            "the ramp has one upload counter, not one per shader program");
    }

    /// <summary>
    /// Cached water's surface terms, which exist to make it meet vanilla's without a line.
    ///
    /// Every one of them is a uniform the renderer must actually upload. An uploaded-nowhere
    /// float uniform reads as zero with nothing in the log, and zero is a plausible-looking
    /// value for all of these - no glint, no foam, a flat surface - so the whole feature
    /// would silently not exist and look exactly like a tuning problem. That is G42's shape,
    /// and this is the only place it can be caught.
    /// </summary>
    static void WaterSurfaceWiring(Check c)
    {
        string renderer = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
            "src", "Render", "LodTerrainRenderer.cs"));
        string fragment = ShaderBody("fsh");
        string shaders = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets",
            "dodenslandscapes", "shaders");

        // The opacity term. Vanilla grades water by view angle; cached water was one flat
        // constant, which at the seam let the cached lakebed show through a surface vanilla
        // draws solid. Transcribed rather than approximated, so the two agree by derivation.
        //
        // The CEILING is the one deliberate departure, and it is a departure from a formula
        // rather than from the engine's behaviour: vanilla's expression saturates past a couple
        // of hundred blocks, and vanilla can afford that because it stops drawing water at 80%
        // of the view distance. This mod draws it to the horizon, where a saturated sheet hides
        // the depth-shaded bed that now sits under it. The angle term itself is still vanilla's,
        // exactly.
        c.True(fragment.Contains("waterFresnelValue = max(0.2, 0.01 + 4.5 * rise * rise * rise);",
                StringComparison.Ordinal)
            && fragment.Contains("0.8 * waterFresnelValue, 0.0, max(0.0, waterMaxAlpha)",
                StringComparison.Ordinal),
            "cached water carries the engine's own view-angle opacity under a settable ceiling");
        // A dot product one ulp below -1 would cube a negative number. Vanilla writes the
        // bare add and gets away with it; the guard is free and this pins it.
        c.True(fragment.Contains("float rise = max(0.0, 1.0 + eyeFresnel.y);", StringComparison.Ordinal),
            "and cannot raise a negative base to an odd power");
        // Applied to every cached water fragment, not faded in over the band: it describes the
        // surface rather than correcting it, and a band-weighted opacity would BE a seam.
        c.False(fragment.Contains("waterFresnel", StringComparison.Ordinal)
            && fragment.Contains("bandWeight * clamp(bandStrength, 0.0, 1.0) * waterFresnel",
                StringComparison.Ordinal),
            "opacity is never weighted by the blend band");

        // The capture after cached-ground drawing proved that depth, ground colour and murk
        // are already continuous at the source boundary; the visible difference first enters
        // in OIT composition. Vanilla contributes both RGB variation and alpha from its live
        // 32x32 water tile, while the cache previously carried only the tile's average RGB.
        string vanillaLiquid = File.ReadAllText(Path.Combine(
            GameAssemblies.GamePath, "assets", "game", "shaders", "chunkliquid.fsh"));
        string compactLiquid = Regex.Replace(vanillaLiquid, @"\s+", "");
        c.True(compactLiquid.Contains("rgbaFinal.a=rgba.a+max(0,texColor.a-0.4);")
            && compactLiquid.Contains("rgbaFinal.a=rgba.a+texColor.a;")
            && compactLiquid.Contains("texColor*=vec4(rgbaFinal.rgb*shadowBright,rgbaFinal.a);")
            && compactLiquid.Contains("texColor.a=clamp(texColor.a+fogAmount,0,1);"),
            "the installed liquid shader still contributes texture alpha to final water opacity");
        string dedicated = ModShaderSource.Read(Path.Combine(shaders, "lodwater.fsh"));
        c.True(File.ReadAllText(Path.Combine(shaders, "lodwater.fsh"))
                .Contains("#define VH_WATER_SURFACE 1", StringComparison.Ordinal)
            && File.ReadAllText(Path.Combine(shaders, "lodwateroit.fsh"))
                .Contains("#define VH_WATER_SURFACE 1", StringComparison.Ordinal),
            "both dedicated surface pipelines enable the same water-texture path");
        c.True(dedicated.Contains("textureGrad(", StringComparison.Ordinal)
            && dedicated.Contains("blockAtlas, waterRect.xy + localUv * rectSize", StringComparison.Ordinal)
            && dedicated.Contains("waterTexel.rgb / max(waterMean, vec3(0.02))", StringComparison.Ordinal)
            && dedicated.Contains("float mappedWaterAlpha = waterTexel.a * tintAlpha;",
                StringComparison.Ordinal)
            && dedicated.Contains("mappedWaterAlpha * (outAlpha + textureAlphaAddition)",
                StringComparison.Ordinal),
            "dedicated water uses the live tile's stable RGB detail and climate-mapped vanilla alpha product");
        c.True(dedicated.Contains(
                "if (band == 1) terraColor.a = clamp(terraColor.a + fogAmount, 0.0, 1.0);",
                StringComparison.Ordinal),
            "dedicated water adds atmospheric fog to opacity at the same point as vanilla");
        foreach (string uniform in new[]
        {
            "waterTextureEnabled", "waterTextureSlot", "waterTextureTintSlot", "vhWaterStill",
        })
        {
            c.True(dedicated.Contains($" {uniform};", StringComparison.Ordinal),
                $"the dedicated water shader declares {uniform}");
            c.True(renderer.Contains($"prog.Uniform(\"{uniform}\"", StringComparison.Ordinal),
                $"and the renderer uploads {uniform}");
        }
        c.True(renderer.Contains("blockTexturesOn || plantTexturesOn || waterSurfaceTextureOn", StringComparison.Ordinal)
            && renderer.Contains("WaterSurfaceTextureReady", StringComparison.Ordinal),
            "water atlas binding remains independent of the land texture switch");

        // Carried on every cached water fragment, NOT faded across the band. Band-weighting
        // them was tried for one build to bound the per-pixel cost and produced the defect it
        // was meant to avoid: the terms faded out and then stopped, drawing a line across
        // distant water exactly where the band ended. A term that ends nowhere has no edge.
        c.True(fragment.Contains("float waterAmount = band == 1 ? 1.0 : 0.0;",
                StringComparison.Ordinal),
            "glint and foam are carried everywhere cached water draws");
        c.False(fragment.Contains("band == 1 ? bandWeight", StringComparison.Ordinal),
            "and are never faded out across the blend band, which would put back the line");

        foreach (string uniform in new[]
        {
            "waterFresnel", "waterGlint", "waterFoam", "waterNearChunks",
            "camChunkX", "camChunkZ",
            "vhSunPosRel", "vhReflectColor", "vhSunSpecular",
            "vhWaterWave", "vhWindWave", "vhWaterFlow", "vhWindSpeed", "vhFoamOrigin",
        })
        {
            c.True(fragment.Contains($" {uniform};", StringComparison.Ordinal),
                $"the fragment shader declares {uniform}");
            c.True(renderer.Contains($"prog.Uniform(\"{uniform}\"", StringComparison.Ordinal),
                $"and the renderer uploads {uniform} - an unuploaded float reads as zero (G42)");
        }

        // Sampler bindings are GLOBAL GL state and the engine rewrites several of them on
        // every ShaderProgramBase.Use(), binding the shared includes' own samplers to whatever
        // unit the linker gave them in THAT program. So a program that is activated without
        // re-applying the frame uniforms draws with someone else's textures on this mod's
        // units. That is what put a flat square on water and thin cover for four builds: the
        // seam field sampled a shadow map, read ~0, and the shader read zero as "distance zero
        // from vanilla", which is full band strength everywhere inside the field window.
        //
        // Two rebind sites, and both matter. The one in the indirect bucket covers every path
        // downstream of a program switch; the one in the water pass covers the frame where no
        // bucket ran. Neither reports anything when it is missing, which is why this is here.
        c.True(renderer.Contains("void RebindOwnSamplers(IShaderProgram target)", StringComparison.Ordinal),
            "the renderer can re-bind its own samplers independently of the frame uniforms");
        c.Eq(2, CountOccurrences(renderer, "RebindOwnSamplers(prog"),
            "and does so after a program switch and again before the water pass");
        int bucketUse = renderer.IndexOf("cutoutProg.Stop();", StringComparison.Ordinal);
        int bucketRebind = renderer.IndexOf("RebindOwnSamplers(prog);", StringComparison.Ordinal);
        c.True(bucketUse > 0 && bucketRebind > bucketUse,
            "the rebind follows the Use() that can clobber the units, never precedes it");

        // Engine state only, and only through public API. Reaching into the client for any of
        // this would tie the water terms to an internal the engine is free to move.
        c.True(renderer.Contains("capi.Render.ShaderUniforms", StringComparison.Ordinal)
            && renderer.Contains("capi.World.Calendar.ReflectColor", StringComparison.Ordinal),
            "the engine's own liquid inputs are read from public API");
    }

    static void HorizonSuppressionWiring(Check c)
    {
        string root = GameAssemblies.RepoRoot;
        string mod = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src",
            "VintageHorizonsModSystem.cs"));
        string effects = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src",
            "Render", "VanillaHorizonEffects.cs"));
        string policy = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src",
            "Render", "VanillaHorizonPolicy.cs"));

        // Until 0.4.139 this had to come after a return that kept it off while another LOD mod
        // drew. This mod no longer steps aside, so it installs with every start.
        int lodMods = mod.IndexOf("otherLodMods = FindOtherLodMods();", StringComparison.Ordinal);
        int install = mod.IndexOf("new VanillaHorizonEffects", StringComparison.Ordinal);
        c.True(lodMods >= 0 && install > lodMods,
            "horizon suppression installs on every start, after the other LOD mods are named");
        c.True(mod.Contains("horizonEffects?.Dispose()", StringComparison.Ordinal),
            "mod disposal disables and removes horizon suppression");
        c.True(effects.Contains("nameof(ShaderProgramBase.Use)", StringComparison.Ordinal),
            "distance fade is changed once when a vanilla shader becomes active");
        c.False(effects.Contains("nameof(ShaderProgramBase.Uniform)", StringComparison.Ordinal),
            "the per-uniform hot path is not patched");
        foreach (string forbidden in new[]
        {
            "AmbientManager", "AmbientModifier", "BlendedFogDensity",
            "DensityWithoutVanillaBase", "RetainBaseFog",
        })
        {
            c.False((effects + policy).Contains(forbidden, StringComparison.Ordinal),
                "production horizon-effects source contains no " + forbidden + " policy");
        }
        c.True(effects.Contains("HarmonyPatchType.All, HarmonyId", StringComparison.Ordinal),
            "unload removes only Vintage Horizons' own hooks");
        c.False(effects.Contains("viewDistanceLod0", StringComparison.Ordinal),
            "vanilla terrain's independent LOD transition distance is untouched");

        int dispose = effects.IndexOf("public void Dispose()", StringComparison.Ordinal);
        int inert = dispose < 0 ? -1 : effects.IndexOf(
            "Interlocked.CompareExchange(ref active, null, this)", dispose,
            StringComparison.Ordinal);
        int unpatch = dispose < 0 ? -1 : effects.IndexOf(
            "UnpatchInstalledMethods()", dispose, StringComparison.Ordinal);
        c.True(dispose >= 0 && inert > dispose && unpatch > inert,
            "teardown makes terrain-wall callbacks inert before structural unpatching");
    }

    static void CaveCullingDefaultsOn(Check c)
    {
        string root = GameAssemblies.RepoRoot;
        string renderer = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src",
            "Render", "LodTerrainRenderer.cs"));
        string mod = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src",
            "VintageHorizonsModSystem.cs"));

        c.True(renderer.Contains(
                "Environment.GetEnvironmentVariable(\"VINTAGEHORIZONS_CAVE_CULLING\") != \"0\"",
                StringComparison.Ordinal),
            "cave culling starts on unless the environment explicitly disables it");
        c.True(mod.Contains("ChatCommands.Create(\"dlcavecull\")", StringComparison.Ordinal),
            "the cave-culling command uses the explicit .dlcavecull name");
        c.False(mod.Contains("ChatCommands.Create(\"vhcaves\")", StringComparison.Ordinal),
            "the ambiguous old .vhcaves command is retired");
        c.True(mod.Contains("On by default. Changing it rebuilds distant terrain",
                StringComparison.Ordinal),
            "the .dlcavecull help text reports the shipping default");
    }

    /// <summary>
    /// The aggregate subtree bound belongs to the draw walk and nowhere else.
    ///
    /// The trap it is kept out of: `AllVisibleChildrenCovered` does not decide what is
    /// drawn, it decides whether a parent may STOP drawing its own coarse mesh over a
    /// quadrant. The aggregate covers the meshes resident UNDER a child, not the parent's
    /// coarser rendition of the same ground, and those have different vertical extents. A
    /// child holding nothing but a deep cave mesh would be rejected vertically, the parent
    /// would descend believing the quadrant covered, and the surface it had been drawing
    /// there would become a hole - visible only from the angle nobody was testing.
    ///
    /// Passing the span there looks like an obvious consistency fix, which is exactly why
    /// this is pinned rather than left to the comment beside it.
    /// </summary>
    static void SubtreeBoundsStayOutOfTheCoverageGate(Check c)
    {
        string renderer = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot,
            "VintageHorizons", "src", "Render", "LodTerrainRenderer.cs"));

        c.Eq(1, Regex.Matches(renderer, @"SubtreeSpan\(key\)").Count,
            "exactly one traversal site culls a subtree with its aggregate");
        c.Eq(0, Regex.Matches(renderer, @"SubtreeSpan\(ck\)").Count,
            "and the child-coverage gate keeps the full-height box");
        c.True(renderer.Contains("LodHeightSpan subtree = SubtreeSpan(key);", StringComparison.Ordinal),
            "the walk reads the aggregate once per node rather than per test");
    }


    /// <summary>
    /// The indirect path's acceptance gate is that it draws pixels identical to the
    /// established path. That is only a real gate while the two cannot drift: they share
    /// one body file, and the only difference between the programs is one define.
    ///
    /// This holds four things a silent edit could break. That the wrappers differ by the
    /// define alone, so nobody can start "just tweaking" the fast variant. That the
    /// per-section attributes sit at the locations the draw backend points them at, since
    /// a mismatch there addresses the wrong value for every section at once and looks
    /// like a geometry bug. That both stages agree about the two values the vertex stage
    /// forwards. And that the vertex body no longer declares the per-section uniforms
    /// outside their variant block, which would shadow the defines and fail to compile
    /// only in the variant nobody builds by default.
    /// </summary>
    static void IndirectShaderVariant(Check c)
    {
        string root = GameAssemblies.RepoRoot;
        string renderer = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src",
            "Render", "LodTerrainRenderer.cs"));
        string mod = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src",
            "VintageHorizonsModSystem.cs"));
        string bench = File.ReadAllText(Path.Combine(root, "scripts", "bench-windows.ps1"));
        string packedBackend = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src",
            "Render", "Gpu", "LodGpuPackedDrawBackend.cs"));
        string injection = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src",
            "Render", "Gpu", "LodGpuFailureInjection.cs"));

        c.True(injection.Contains("VINTAGEHORIZONS_GPU_INJECT_FAILURE", StringComparison.Ordinal)
            && renderer.Contains("LodGpuFailureStage.ArenaSetup", StringComparison.Ordinal)
            && renderer.Contains("LodGpuFailureStage.FastShaders", StringComparison.Ordinal)
            && renderer.Contains("LodGpuFailureStage.DepthCopy", StringComparison.Ordinal)
            && renderer.Contains("LodGpuFailureStage.IndirectDraw", StringComparison.Ordinal),
            "Phase 9 can inject each runtime fallback boundary without changing normal defaults");

        // Default ON since 0.3.103, with an explicit environment override that still wins.
        // The direction flipped; the requirement did not. A phase gate is a controlled A/B,
        // a switch that can only be typed in game cannot be pinned for a route, and a
        // comparison whose switches were set by hand is how session 40 lost a run - so the
        // variable must still be able to take either side of the comparison from a script.
        c.True(renderer.Contains("Environment.GetEnvironmentVariable(\"VINTAGEHORIZONS_GPU_INDIRECT\") != \"0\"",
                StringComparison.Ordinal),
            "batched drawing is on unless the environment takes it away");
        // The staging commands are retired as of 0.3.103, and these assert they stay retired.
        // They existed to A/B an experiment; the experiment is now the product, and a switch
        // that can select a half-built stage is a way to file a bug against a configuration
        // nobody ships. The scripted environment overrides above remain the supported way to
        // take either side of a controlled comparison.
        foreach (string retired in new[]
        {
            "vhphase8", "vhindirect", "vhpacked", "vhclusters",
            "vhcull", "vhlate", "vhheight", "vhflicker",
        })
        {
            c.False(mod.Contains($"ChatCommands.Create(\"{retired}\")", StringComparison.Ordinal),
                $"the retired staging command .{retired} is gone");
        }

        // The one GPU switch remains as a deliberate failure test. It may disable the product
        // path, but must not reactivate the retired renderer.
        c.True(mod.Contains("ChatCommands.Create(\"dlgpu\")", StringComparison.Ordinal),
            "the packed path keeps one explicit fail-loud off switch");
        c.True(renderer.Contains("bool indirectWanted = packedWanted;", StringComparison.Ordinal)
            && renderer.Contains("void RejectIndirectLeftovers", StringComparison.Ordinal)
            && !renderer.Contains("void DrawIndirectLeftovers", StringComparison.Ordinal),
            "visible opaque drawing requires packed arenas and has no expanded/per-section fallback");
        int submitOpaque = renderer.IndexOf("void SubmitOpaqueMesh", StringComparison.Ordinal);
        int submitWater = renderer.IndexOf("void SubmitWaterMesh", submitOpaque, StringComparison.Ordinal);
        string submitOpaqueBody = submitOpaque >= 0 && submitWater > submitOpaque
            ? renderer.Substring(submitOpaque, submitWater - submitOpaque)
            : string.Empty;
        c.False(submitOpaqueBody.Contains("RenderMesh", StringComparison.Ordinal),
            "the retired per-section opaque submitter cannot draw a MeshRef");
        c.True(renderer.Contains("REQUIRED PACKED TERRAIN PATH FAILED", StringComparison.Ordinal)
            && mod.Contains("No legacy fallback exists", StringComparison.Ordinal),
            "missing packed prerequisites fail visibly in both log and command response");
        c.True(mod.Contains("ChatCommands.Create(\"dlhzb\")", StringComparison.Ordinal),
            "and the depth report the owner reads stays available");
        c.True(bench.Contains("VINTAGEHORIZONS_GPU_INDIRECT", StringComparison.Ordinal)
            && bench.Contains("$GpuIndirect", StringComparison.Ordinal),
            "the benchmark runner can pin either side of the comparison for a whole run");
        c.True(renderer.Contains("VINTAGEHORIZONS_GPU_PACKED", StringComparison.Ordinal)
            && bench.Contains("$GpuPacked", StringComparison.Ordinal),
            "packed drawing keeps its whole-run comparison control");
        c.True(packedBackend.Contains("GL.MultiDrawElementsIndirect(", StringComparison.Ordinal)
            && packedBackend.Contains(
                "GL.BindBuffer(BufferTarget.ElementArrayBuffer, sharedIndexBuffer);",
                StringComparison.Ordinal)
            && !packedBackend.Contains("GL.MultiDrawArraysIndirect(", StringComparison.Ordinal),
            "the packed backend shades four indexed corners rather than six array vertices");

        // Delayed occlusion cannot run under batching, so the pair must stay comparable
        // only when it is off on both sides. The renderer enforces that itself.
        c.True(renderer.Contains("&& !indirectDrawingThisFrame", StringComparison.Ordinal),
            "delayed occlusion is suspended while batched drawing is on, in one place");

        string shaders = Path.Combine(
            GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes", "shaders");

        foreach (string stage in new[] { "vsh", "fsh" })
        {
            string plain = File.ReadAllText(Path.Combine(shaders, "lodterrain." + stage));
            string indirect = File.ReadAllText(Path.Combine(shaders, "lodterrainindirect." + stage));
            string packed = File.ReadAllText(Path.Combine(shaders, "lodterrainpacked." + stage));

            c.True(plain.Contains("#include lodterrainbody." + stage, StringComparison.Ordinal),
                $"the established {stage} program includes the shared body");
            c.True(indirect.Contains("#include lodterrainbody." + stage, StringComparison.Ordinal),
                $"the indirect {stage} program includes the same shared body");
            c.False(plain.Contains("VH_INDIRECT", StringComparison.Ordinal),
                $"the established {stage} program does not define the indirect switch");
            c.True(indirect.Contains("#define VH_INDIRECT 1", StringComparison.Ordinal),
                $"the indirect {stage} program defines the indirect switch");
            c.True(packed.Contains("#include lodterrainbody." + stage, StringComparison.Ordinal)
                && packed.Contains("#define VH_INDIRECT 1", StringComparison.Ordinal)
                && packed.Contains("#define VH_PACKED 1", StringComparison.Ordinal),
                $"the packed {stage} program changes only both shared-body switches");

            // A wrapper is a version line, an extension line, comments, and an include.
            // Anything else in one is shader code that exists in only one variant.
            c.Eq(3, CodeLines(plain),
                $"the established {stage} wrapper is only a version, an extension and an include");
            c.Eq(4, CodeLines(indirect),
                $"the indirect {stage} wrapper adds only the define");
            // The packed fragment stage is 3.30 with the extension line, like the others:
            // under 4.x NVIDIA 617.42 rejects the vanilla includes' int/float clamp calls.
            c.Eq(stage == "fsh" ? 5 : 4, CodeLines(packed),
                $"the packed {stage} wrapper is version, two defines, and the shared include");
        }

        c.True(File.ReadAllText(Path.Combine(shaders, "lodterrainpacked.fsh"))
                .StartsWith("#version 330 core", StringComparison.Ordinal),
            "the packed fragment stage stays at GLSL 3.30, where the vanilla includes compile on every driver");

        string vertex = ShaderBody("vsh");
        string fragment = ShaderBody("fsh");

        // Attribute locations, against the offsets the draw backend binds them to.
        foreach ((int location, string name) in new[]
        {
            (2, "vhRecordOrigin"), (3, "vhRecordNoise"),
            (4, "vhRecordMask"), (5, "vhRecordOpenEdges"),
        })
        {
            c.True(vertex.Contains($"layout(location = {location}) in ", StringComparison.Ordinal)
                && vertex.Contains(name + ";", StringComparison.Ordinal),
                $"the indirect vertex body reads {name} from attribute {location}");
        }

        // The per-slot table lives in two shapes and they must not drift apart. Rows 0 and 1
        // are read only inside the climate branch and stay texels, fetched rather than
        // filtered - hardware filtering would blend along X and mix one block's tint into its
        // neighbour's, which is silent and looks like a colour bug. Rows 2 and 3 are read by
        // EVERY vertex, so they are uniform arrays: as texels they cost a scattered dependent
        // fetch per vertex each, which was measured as the largest part of the 0.3.127 ->
        // 0.3.194 frame-time regression that no feature switch could remove.
        c.True(vertex.Contains("uniform sampler2D slotTable;", StringComparison.Ordinal),
            "the vertex body still reads the season and share rows as a texture");
        c.True(vertex.Contains("uniform vec4 tintFallback[TINT_SLOTS];", StringComparison.Ordinal)
            && vertex.Contains("uniform vec4 tintPages[TINT_SLOTS];", StringComparison.Ordinal),
            "and the two per-vertex rows as uniform arrays sized by the slot count");
        c.True(vertex.Contains("tint = tintFallback[slot].rgb;", StringComparison.Ordinal),
            "and takes the flat fallback from the uniform mirror of its fourth row");

        // The mirror is only safe while it carries the same numbers as the texture, because a
        // slot reads its fallback from one and its season blend from the other. One source,
        // derived twice - never two sources.
        c.True(renderer.Contains("prog.Uniforms4(\"tintFallback\", LodTintRegistry.MaxSlots, tints.FallbackUniforms);",
                StringComparison.Ordinal)
            && renderer.Contains("prog.Uniforms4(\"tintPages\", LodTintRegistry.MaxSlots, tints.PageUniforms);",
                StringComparison.Ordinal),
            "the renderer uploads both mirrors every frame, outside the climate switch");
        {
            var mirrored = new LodTintRegistry();
            for (int slot = 0; slot < LodTintRegistry.MaxSlots; slot++)
            {
                foreach ((int row, float[] into) in new[]
                {
                    (LodTintRegistry.FallbackRow, mirrored.FallbackUniforms),
                    (LodTintRegistry.PageRow, mirrored.PageUniforms),
                })
                {
                    int packed = mirrored.SlotTable[LodTintRegistry.SlotTableTexel(slot, row)];
                    c.Eq(((packed >> 16) & 0xFF) / 255f, into[slot * 4 + 0],
                        $"slot {slot} row {row} mirrors red");
                    c.Eq(((packed >> 8) & 0xFF) / 255f, into[slot * 4 + 1],
                        $"slot {slot} row {row} mirrors green");
                    c.Eq((packed & 0xFF) / 255f, into[slot * 4 + 2],
                        $"slot {slot} row {row} mirrors blue");
                    c.Eq(((packed >> 24) & 0xFF) / 255f, into[slot * 4 + 3],
                        $"slot {slot} row {row} mirrors alpha");
                }
            }
        }

        // Two whole tint mechanisms have been retired here. Neither may come back by accident:
        // the two-height uniform arrays, and the 96-step height ramp that replaced them and was
        // itself replaced by climate the shader finishes per vertex.
        foreach (string gone in new[]
        {
            "tintsLow", "tintsHigh", "tintYLow", "tintYHigh",
            "tintRamp", "tintRampOriginY", "tintRampInvStep", "tintRampSteps",
        })
        {
            c.True(!vertex.Contains(gone, StringComparison.Ordinal),
                $"the retired tint uniform {gone} is gone from the vertex body");
        }

        c.True(vertex.Contains("flat out float vhColumnBlocks;", StringComparison.Ordinal)
            && fragment.Contains("flat in float vhColumnBlocks;", StringComparison.Ordinal),
            "the column size is handed to the fragment stage as a flat varying");
        c.True(vertex.Contains("flat out ivec2 vhMaskSectionOrigin;", StringComparison.Ordinal)
            && fragment.Contains("flat in ivec2 vhMaskSectionOrigin;", StringComparison.Ordinal),
            "the chunk origin is handed over as flat integers, never interpolated floats");

        // Every per-section uniform must sit inside the variant block. A stray declaration
        // outside it collides with the define and only breaks the indirect build.
        foreach (string declaration in new[]
        {
            "uniform mat4 modelMatrix;", "uniform vec4 noiseOrigin;",
            "uniform vec4 openEdges;", "uniform float sectionSize;",
        })
        {
            c.Eq(1, Occurrences(vertex, declaration),
                $"the vertex body declares {declaration} exactly once, inside the variant block");
        }
        foreach (string declaration in new[]
        {
            "uniform int maskSectionOriginX;", "uniform int maskSectionOriginZ;",
            "uniform float columnBlocks;",
        })
        {
            c.Eq(1, Occurrences(fragment, declaration),
                $"the fragment body declares {declaration} exactly once, inside the variant block");
        }

        // The vertex body branches twice - once to choose uniforms or attributes, once at
        // the end of main to fill the varyings - and the fragment body once. A body that
        // branched in five places would be two shaders again, written in one file.
        c.Eq(2, Occurrences(vertex, "#ifdef VH_INDIRECT"),
            "the vertex body branches on the variant exactly twice");
        c.Eq(1, Occurrences(fragment, "#ifdef VH_INDIRECT"),
            "the fragment body branches on the variant exactly once");
        c.Eq(8, Occurrences(vertex, "#ifndef VH_PACKED"),
            "non-packed vertex branches cover inputs, expanded texture payloads, climate/tint, water waves, and redundant varyings");
        c.Eq(2, Occurrences(vertex, "#ifdef VH_PACKED"),
            "the vertex body branches twice on packed quads: to decode them, and for a twig card's ownership "
            + "cell (only packed records carry twigs; unguarded it broke the unpacked lodterrain, 0.5.4-dev.38)");
        c.Eq(7, Occurrences(fragment, "#ifdef VH_PACKED"),
            "packed fragment branches move climate/season/albedo post-Early-Z, specialize opaque-only varyings/water bypass, and apply far wall self-shadowing");
        c.True(vertex.Contains("uint vhQuad = uint(gl_VertexID) / 4u;", StringComparison.Ordinal)
            && vertex.Contains("uint vhLogicalCorner = uint(gl_VertexID) % 4u;", StringComparison.Ordinal)
            && vertex.Contains("uint vhBase = vhQuad * 3u;", StringComparison.Ordinal)
            && vertex.Contains("layout(std430, binding = 0) readonly buffer VhPackedQuadBuffer",
                StringComparison.Ordinal),
            "the packed variant pulls three scalar words for four reusable corners");

        int earlyBackface = vertex.IndexOf("bool vhBackface = packedBackfaceCull != 0",
            StringComparison.Ordinal);
        int materialFetch = vertex.IndexOf("texelFetch(blockTable", StringComparison.Ordinal);
        c.True(renderer.Contains(
                "prog.Uniform(\"packedBackfaceCull\", OpaqueBackfaceCulling ? 1 : 0);",
                StringComparison.Ordinal)
            && vertex.Contains("vhFace == 2u && vhEyeRel.x + vhX0 <= 0.0",
                StringComparison.Ordinal)
            && vertex.Contains("vhFace == 3u && vhEyeRel.x + vhX1 >= 0.0",
                StringComparison.Ordinal)
            && vertex.Contains("vhFace == 4u && vhEyeRel.z + vhZ0 <= 0.0",
                StringComparison.Ordinal)
            && vertex.Contains("vhFace == 5u && vhEyeRel.z + vhZ1 >= 0.0",
                StringComparison.Ordinal),
            "the packed shader rejects each vertical orientation only from its back side");

        // Record origins are measured from the game's CameraPos, the player's feet; the view is
        // drawn from the eye above it. Until 0.5.4-dev.30 the back-face tests measured from the
        // feet and dropped every cached top between the feet and the eye (owner's video).
        string assets = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes");
        foreach (string file in new[] { "shaderincludes/lodterrainbody.vsh", "shaders/lodterrainpackeddepth.vsh",
            "shaders/lodterrainpackedouterdepth.vsh", "shaders/lodterrainpackedsoliddepth.vsh" })
        {
            string src = File.ReadAllText(Path.Combine(assets, file));
            int at = src.IndexOf("bool vhBackface", StringComparison.Ordinal);
            int end = at < 0 ? -1 : src.IndexOf("if (vhBackface)", at, StringComparison.Ordinal);
            c.True(src.Contains("vec3 vhEyeRel = vhRecordOrigin.xyz - vhEyeOffset;", StringComparison.Ordinal)
                    && src.Contains("float vhPlaneY = vhEyeRel.y + vhY0", StringComparison.Ordinal)
                    && end > at && !src[at..end].Contains("vhRecordOrigin", StringComparison.Ordinal),
                $"{Path.GetFileName(file)} tests back faces from the eye, not the feet");
        }
        foreach (string file in new[] { "shaderincludes/lodvertexinputs.vsh", "shaders/lodterrainpackeddepth.vsh",
            "shaders/lodterrainpackedouterdepth.vsh", "shaders/lodterrainpackedsoliddepth.vsh" })
            c.True(File.ReadAllText(Path.Combine(assets, file)).Contains("uniform vec3 vhEyeOffset;", StringComparison.Ordinal),
                $"{Path.GetFileName(file)} declares the eye offset it is sent");
        c.Eq(Occurrences(renderer, "Uniform(\"packedBackfaceCull\""), Occurrences(renderer, "Uniform(\"vhEyeOffset\", EyeOffset());"),
            "every program sent the back-face switch is sent the eye offset too");
        c.True(renderer.Contains("int halfBlockLevels = NearHalfBlockLevels;",
                StringComparison.Ordinal)
            && renderer.Contains("SurfaceHalfBlocksOnly { get; set; } = true;",
                StringComparison.Ordinal)
            && mod.Contains("'surface' is the default low-cost mode throughout level 0, independent of the blend band",
                StringComparison.Ordinal),
            "surface-only slabs are the shipping default throughout level 0, not only the blend band");
        c.True(earlyBackface >= 0 && materialFetch > earlyBackface
            && vertex.IndexOf("return;", earlyBackface, StringComparison.Ordinal) < materialFetch,
            "packed back faces return before block material and shared vertex work");

        // One #else per stage: the declaration block. The second vertex branch only fills
        // the varyings and has no established-path half, and the SSAO branches the engine
        // includes bring in are #if, not #ifdef, so they are not counted here.
        c.Eq(4, Occurrences(vertex, "#else"),
            "only the input, climate-uniform, per-section, and indirect water oceanity declaration blocks have two halves");
        c.Eq(7, Occurrences(fragment, "#else"),
            "fragment alternatives map water coverage, indirect water stand-in quarters, post-Early-Z packed albedo, and pure-solid bypass");

        // Indirect water shader wrappers share the exact water bodies, stay ASCII-only (G10),
        // and carry no trailing semicolons on #define macros.
        string shadersDir = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes", "shaders");
        foreach ((string file, string expectedInclude) in new[]
        {
            ("lodwaterdepthindirect.vsh", "#include lodwaterbody.vsh"),
            ("lodwaterdepthindirect.fsh", "#include lodterrainbody.fsh"),
            ("lodwateroitindirect.vsh", "#include lodwaterbody.vsh"),
            ("lodwateroitindirect.fsh", "#include lodwaterfragment.fsh"),
        })
        {
            string src = File.ReadAllText(Path.Combine(shadersDir, file));
            c.True(src.Contains("#define VH_INDIRECT 1", StringComparison.Ordinal)
                && src.Contains("#define VH_WATER_INDIRECT 1", StringComparison.Ordinal)
                && src.Contains(expectedInclude, StringComparison.Ordinal),
                $"{file} defines VH_INDIRECT/VH_WATER_INDIRECT and includes {expectedInclude}");
            c.True(src.All(ch => ch < 128), $"{file} is ASCII-only (G10)");
        }
        foreach (string line in (vertex + "\n" + fragment).Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith("#define ", StringComparison.Ordinal))
            {
                c.False(trimmed.EndsWith(';'),
                    $"shader #define must not end with a semicolon: {trimmed}");
            }
        }
    }

    /// <summary>Non-blank, non-comment lines: what a wrapper actually compiles.</summary>
    static int CodeLines(string source) => source
        .Split('\n')
        .Count(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith("//", StringComparison.Ordinal));

    static int Occurrences(string haystack, string needle)
    {
        int count = 0;
        for (int i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0;
             i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    /// <summary>
    /// The shader body, which is where every rule below actually lives. The two programs
    /// under assets/.../shaders are three-line wrappers that include it: one plain, one
    /// with VH_INDIRECT defined. Checks read the body rather than a wrapper, because a
    /// rule that held in only one variant would be worse than no rule at all.
    /// </summary>
    static string ShaderBody(string stage) => ModShaderSource.Read(Path.Combine(
        GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes",
        "shaderincludes", "lodterrainbody." + stage));

    static void PersistenceCadenceWiring(Check c)
    {
        string src = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src");
        string pipeline = File.ReadAllText(Path.Combine(src, "Lod", "LodPipeline.cs"));
        string storage = File.ReadAllText(Path.Combine(src, "Storage", "LodStorageThread.cs"));
        string renderer = File.ReadAllText(Path.Combine(src, "Render", "LodTerrainRenderer.cs"));
        string assist = File.ReadAllText(Path.Combine(src, "Net", "LodAssistServerSystem.cs"));
        string modSystem = File.ReadAllText(Path.Combine(src, "VintageHorizonsModSystem.cs"));

        c.True(pipeline.Contains("PersistenceCheckpointIntervalMs = 30_000", StringComparison.Ordinal),
            "LOD persistence uses a 30-second checkpoint interval");
        c.True(pipeline.Contains("autoCommitSaves: false", StringComparison.Ordinal),
            "the live pipeline keeps snapshots in RAM until checkpoint publication");
        c.True(storage.Contains("store.SaveBatch(batch)", StringComparison.Ordinal),
            "a published checkpoint uses the batched SQLite path");
        c.True(renderer.Contains("SeasonalRefreshIntervalMs = 30_000", StringComparison.Ordinal),
            "seasonal tint refresh uses a 30-second cadence");
        c.True(renderer.Contains("MeshEvictionChecksPerFrame", StringComparison.Ordinal),
            "mesh eviction is a rolling per-frame queue");
        c.False(renderer.Contains("EvictSweepInterval", StringComparison.Ordinal),
            "the renderer no longer performs periodic full mesh sweeps");
        c.True(renderer.Contains("TemporalOcclusionQueryIssuesPerFrame", StringComparison.Ordinal)
            && renderer.Contains("TemporalOcclusionResultChecksPerFrame", StringComparison.Ordinal),
            "render-context occlusion queries have fixed per-frame issue and result budgets");
        c.True(assist.Contains("MeasureOfferNewKeys(), 30000", StringComparison.Ordinal),
            "server manifest follow-up scans align with the 30-second checkpoint");
        c.True(modSystem.Contains("localOffers.RequestBlob", StringComparison.Ordinal)
            && modSystem.Contains("localOffers.TryTakeBlobResult", StringComparison.Ordinal),
            "singleplayer sibling-cache blob reads use the background I/O worker");
        c.True(modSystem.Contains(
                "if (localOffers == null) pipeline.AddRemoteUpdates(refreshed)",
                StringComparison.Ordinal),
            "integrated play accepts refresh announcements from one freshness authority");
        c.False(modSystem.Contains("localOffers.Blob(", StringComparison.Ordinal),
            "the game tick never performs a synchronous sibling-cache SQLite read");
    }

    /// <summary>
    /// Shader source must be pure ASCII. OpenTK passes managed strings to GL by handing
    /// over a char count where the driver reads utf8 bytes, so a single non-ASCII
    /// character silently truncates the source by (utf8 bytes - chars) characters. The
    /// tail of the shader just disappears; there is no error, only wrong output.
    ///
    /// Scans the whole asset tree rather than a list of known shaders, so a file added
    /// later is covered without anyone remembering to add it here.
    /// </summary>
    /// <summary>
    /// Every tracked text file must decode as UTF-8. Windows tooling defaults to cp1252,
    /// so an editing pass that reads and rewrites a file without naming an encoding turns
    /// one em dash into a lone 0x97 byte. The round trip is byte-preserving for content it
    /// did not touch, which is exactly why it goes unnoticed: the file still opens, the
    /// documentation checks still pass, and only the characters that pass actually
    /// change. Introduced twice in one session before this check existed.
    /// </summary>
    static void TextFilesAreUtf8(Check c)
    {
        string root = GameAssemblies.RepoRoot;
        string[] extensions = [".md", ".cs", ".json", ".ps1", ".sh", ".py", ".vsh", ".fsh", ".ash", ".txt"];
        var offenders = new List<string>();
        int scanned = 0;

        foreach (string path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            if (!extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) continue;
            string relative = Path.GetRelativePath(root, path);
            if (relative.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                || relative.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                || relative.StartsWith(".testdata", StringComparison.Ordinal)
                || relative.StartsWith(".git", StringComparison.Ordinal)
                || relative.StartsWith("dist", StringComparison.Ordinal)
                || relative.StartsWith("NuGetScratch", StringComparison.Ordinal)) continue;

            scanned++;
            byte[] bytes = File.ReadAllBytes(path);
            try
            {
                new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
            }
            catch (ArgumentException)
            {
                int at = FirstInvalidByte(bytes);
                offenders.Add($"{relative} byte {at} = 0x{bytes[at]:X2}");
            }
        }

        c.SeqEq(Array.Empty<string>(), offenders, $"all {scanned} tracked text files decode as UTF-8");
    }

    static int FirstInvalidByte(byte[] bytes)
    {
        var strict = new UTF8Encoding(false, throwOnInvalidBytes: true);
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] < 0x80) continue;
            try { strict.GetString(bytes, i, Math.Min(4, bytes.Length - i)); }
            catch (ArgumentException) { return i; }
        }
        return 0;
    }

    static void AsciiOnly(Check c)
    {
        string assets = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets");
        c.True(Directory.Exists(assets), "asset directory exists");

        var offenders = new List<string>();
        int scanned = 0;

        foreach (string path in Directory.EnumerateFiles(assets, "*", SearchOption.AllDirectories))
        {
            // Binary assets are exempt: a PNG is full of high bytes by definition.
            if (Path.GetExtension(path) is ".png" or ".jpg" or ".ogg" or ".wav") continue;

            scanned++;
            byte[] bytes = File.ReadAllBytes(path);
            for (int i = 0; i < bytes.Length; i++)
            {
                if (bytes[i] >= 0x80)
                {
                    offenders.Add($"{Path.GetRelativePath(GameAssemblies.RepoRoot, path)} byte {i} = 0x{bytes[i]:X2}");
                    break;
                }
            }
        }

        c.True(scanned > 0, "found asset files to scan");
        c.SeqEq(Array.Empty<string>(), offenders, $"all {scanned} text assets are pure ASCII");
    }

    /// <summary>
    /// The shaders carry their own `const int TINT_SLOTS` because this game version offers
    /// no way to inject a #define, and a mismatch decodes water as opaque and thin plants
    /// as water with no compile error.
    ///
    /// This used to be guarded at shader load by comparing MaxSlots against a second C#
    /// constant that mirrored the shader's value by hand - two constants in the same file,
    /// which cannot detect a shader being edited at all. The compiler said as much: that
    /// branch raised CS0162, unreachable code. Both the mirror and the dead guard are gone.
    ///
    /// Reading the shader files is the only check that can actually close it, and it also
    /// catches the .vsh and .fsh disagreeing with each other, which nothing did before.
    /// </summary>
    static void TintSlotAgreement(Check c)
    {
        string assets = Path.Combine(
            GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes");

        var found = new Dictionary<string, int>();
        foreach (string path in Directory.EnumerateFiles(assets, "*.*sh", SearchOption.AllDirectories))
        {
            Match m = Regex.Match(File.ReadAllText(path), @"const\s+int\s+TINT_SLOTS\s*=\s*(\d+)\s*;");
            if (m.Success) found[Path.GetFileName(path)] = int.Parse(m.Groups[1].Value);
        }

        c.True(found.ContainsKey("lodvertexinputs.vsh"), "shared vertex inputs declare TINT_SLOTS");
        c.True(found.ContainsKey("lodfragmentinputs.fsh"), "shared fragment inputs declare TINT_SLOTS");

        foreach ((string file, int value) in found)
        {
            c.Eq(LodTintRegistry.MaxSlots, value, $"{file} TINT_SLOTS matches LodTintRegistry.MaxSlots");
        }

        c.Eq(1, found.Values.Distinct().Count(), "the vertex and fragment shaders agree with each other");
    }

    /// <summary>
    /// LodMesher packs the tint slot into a vertex alpha byte in four bands: opaque at
    /// slot, water at MaxSlots + slot, thin at MaxSlots * 2 + slot, and observed snow at
    /// MaxSlots * 3 + slot. Alpha is a byte, so all four bands must fit or a material wraps
    /// into a different band with no error anywhere.
    /// </summary>
    static void AlphaPacking(Check c)
    {
        c.True(LodTintRegistry.MaxSlots * 4 <= 256,
            $"tint bands fit in a byte (MaxSlots {LodTintRegistry.MaxSlots} * 4 <= 256)");
    }

    /// <summary>
    /// Three rendering regressions are expressible only across the renderer and its two
    /// shader stages: the near handoff must retain cached fallback, the transition must
    /// not deform geometry, and cosmetic noise must use a world-stable coordinate rather
    /// than the camera-relative position required by projection and fog.
    /// </summary>
    static void LodFallbackAndStableColour(Check c)
    {
        string root = GameAssemblies.RepoRoot;
        string vertex = ShaderBody("vsh");
        string fragment = ShaderBody("fsh");
        string renderer = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src", "Render",
            "LodTerrainRenderer.cs"));

        c.False(fragment.Contains("dist < 0.0", StringComparison.Ordinal),
            "cached terrain is not discarded at the old outer handoff boundary");
        // One shared handoff distance for every cached fragment, water included. Water used to
        // take the larger of this and a cutoff of its own; that cutoff was a circle and is
        // gone. See WaterSurfaceWiring for what replaced it.
        c.True(fragment.Contains(
                "if (radialDistance < cacheHandoffDistance || dist > 1.0) discard;",
                StringComparison.Ordinal),
            "cached terrain hands the conservative close field back to vanilla terrain");
        c.True(renderer.Contains("prog.Uniform(\"cacheHandoffDistance\"", StringComparison.Ordinal),
            "the renderer uploads the conservative near handoff radius");
        // The rule this guards is not "nothing lowers geometry". The transition sink that
        // was removed was eight blocks deep and RAMPED, so it slid visibly as the player
        // walked toward it; what replaced it is a single constant sub-block offset with no
        // ramp and no edge anywhere, which exists to stop two opaque surfaces fighting for
        // depth in the vanilla overlap. So: exactly one place may lower geometry, it must be
        // that uniform on its own, and the renderer must actually upload it - an unuploaded
        // float uniform reads as zero with nothing in the log, the same silent shape as G42.
        c.Eq(1, vertex.Split("worldPos.y -=").Length - 1,
            "exactly one place lowers cached geometry");
        c.True(vertex.Contains("worldPos.y -= bandSinkBlocks;", StringComparison.Ordinal),
            "the only downward offset is the constant sink uniform, with no ramp applied to it");
        c.True(vertex.Contains("uniform float bandSinkBlocks", StringComparison.Ordinal),
            "the sink depth is a uniform rather than a baked shader constant");
        c.True(renderer.Contains("prog.Uniform(\"bandSinkBlocks\"", StringComparison.Ordinal),
            "the renderer uploads the sink depth");

        c.True(vertex.Contains("uniform vec4 noiseOrigin", StringComparison.Ordinal),
            "the vertex shader declares a stable section noise origin");
        c.True(renderer.Contains("prog.Uniform(\"noiseOrigin\"", StringComparison.Ordinal),
            "the renderer uploads the stable section noise origin");
        c.True(fragment.Contains("vhValueNoise(terrainPos / period)", StringComparison.Ordinal),
            "terrain colour noise uses the stable terrain coordinate");
        c.False(fragment.Contains("valuenoise(worldPos", StringComparison.Ordinal)
            || fragment.Contains("vhValueNoise(worldPos", StringComparison.Ordinal),
            "terrain colour noise never follows the camera-relative render position");

        BlendBandWiring(c, vertex, fragment, renderer);
    }

    /// <summary>
    /// The blend band's uniforms have the same silent failure shape as every other uniform
    /// in this shader pair: GLSL leaves an unwritten one at zero, so a missing upload turns
    /// the band permanently off - or, worse for the float ones, applies a zero-width band
    /// and a black gain - with no compile error and nothing in the log.
    ///
    /// Two facts are pinned beyond the wiring. The cell size the fragment shader divides by
    /// must equal the field's own, or every fragment reads a neighbouring cell's distance;
    /// and the band must not be expressible as a distance from the camera, which is the
    /// property that separates this design from the radial ring that was rejected.
    /// </summary>
    static void BlendBandWiring(Check c, string vertex, string fragment, string renderer)
    {
        string[] uploaded =
        {
            "bandEnabled", "bandDebug", "bandMinCellX", "bandMinCellZ", "bandWidthCells",
            "bandDepthCells", "bandCapacity", "bandWidthBlocks", "bandStepBlocks",
            "bandStrength", "bandInnerBlocks", "bandDarken", "bandSaturate", "bandSpeckle",
        };
        foreach (string name in uploaded)
        {
            c.True(fragment.Contains(name, StringComparison.Ordinal),
                $"the fragment shader reads {name}");
            c.True(renderer.Contains($"prog.Uniform(\"{name}\"", StringComparison.Ordinal),
                $"the renderer uploads {name}");
        }

        c.True(renderer.Contains("prog.BindTexture2D(\"seamField\"", StringComparison.Ordinal),
            "the renderer binds the seam distance field texture");
        c.True(fragment.Contains("texelFetch(seamField", StringComparison.Ordinal),
            "the fragment shader point-samples the seam distance field");

        // The shader reconstructs the field address from an integer section origin in whole
        // vanilla chunks, so it needs both the cells-per-chunk multiplier and the cell size.
        c.Eq(4, VanillaSeamDistanceField.CellsPerChunk,
            "the field stores four cells per vanilla chunk on each axis");
        c.Eq(8, VanillaSeamDistanceField.CellBlocks, "field cells are eight blocks");
        c.True(fragment.Contains("maskSectionOriginX * 4 +", StringComparison.Ordinal),
            "the fragment shader scales the section origin by cells per chunk");
        c.True(fragment.Contains("snapToPlane(sectionLocal.x, 8.0) / 8.0", StringComparison.Ordinal),
            "the fragment shader divides by the field's own cell size");

        // NVIDIA interpolates a face's own plane coordinate to within a last bit of it, so a
        // plain floor() flickered the band's steps and its speckle between neighbouring cells
        // pixel by pixel (2026-10-21). Both must snap that plane first.
        c.True(fragment.Contains("snapToPlane(sectionLocal.z, 8.0) / 8.0", StringComparison.Ordinal),
            "the band's 8-block steps snap a wall onto its plane on both axes");
        c.True(fragment.Contains("int(floor(snapToPlane(sectionLocal.y, 1.0)))", StringComparison.Ordinal)
                && !fragment.Contains("mod(floor(terrainPos), 256.0)", StringComparison.Ordinal),
            "the seam speckle addresses its block with the face's plane snapped");

        // The band picks top or wall texture, and the plane to tile it on, from the quad's
        // exact face where the packed vertex stage knows it; the derivative normal is only the
        // fallback. On NVIDIA the guess put side grass on tops (2026-10-21).
        string vertexBody = ShaderBody("vsh");
        c.True(vertexBody.Contains("vhFaceAxis = vhFace < 2u ? 1 : (vhFace < 4u ? 2 : (vhFace < 6u ? 3 : 4));", StringComparison.Ordinal)
                && vertexBody.Contains("vhFaceAxis = 0;", StringComparison.Ordinal),
            "packed quads hand the band their exact face; other meshes say unknown");
        c.True(fragment.Contains("bool vhWall = vhFaceAxis != 0 ? vhFaceAxis != 1 : abs(normal.y) <= 0.5;", StringComparison.Ordinal)
                && fragment.Contains("int vhWallRow = vhAlongX ? 4 : 6;", StringComparison.Ordinal)
                && fragment.Contains("vhAcross = sectionLocal.zy;", StringComparison.Ordinal),
            "the band's wall rows and tiling plane follow the exact face");

        // A clear texel stores a colour the game never shows; cattails' is pure white over a
        // dark cob mean, which blew the cube out to a glowing lime (2026-10-22). The band reads
        // clear texels as the mean, so they carry no pattern.
        c.True(fragment.Contains("vec3 texel = mix(vhBlockMean, baseTexel.rgb, baseTexel.a);", StringComparison.Ordinal),
            "see-through texels read as the texture's own mean in the band");

        // Never finer than one world block. A ramp below the world's own grid reads as a GPU
        // effect painted over the terrain rather than as terrain, which is what sank the
        // earlier smooth radial transition.
        c.True(fragment.Contains("max(8.0, bandStepBlocks)", StringComparison.Ordinal),
            "the band's step size can never fall below one stored cell");

        // No radius anywhere in it. The band's shape is vanilla's own footprint.
        c.False(fragment.Contains("radialDistance", StringComparison.Ordinal)
            && fragment.Contains("bandWeight = clamp(1.0 - stepped", StringComparison.Ordinal)
            && fragment.Contains("bandWeight = clamp(radial", StringComparison.Ordinal),
            "the band weight is not a function of distance from the camera");

        // Water keeps its own surface height. A lake surface is a flat reference plane, so an
        // offset applied to it and not to vanilla's reads as a lip running across the water.
        c.True(vertex.Contains("if (slotRaw / TINT_SLOTS != 1) worldPos.y -= bandSinkBlocks;",
                StringComparison.Ordinal),
            "the sink exempts water surfaces");

        BlockTextureWiring(c, vertex, fragment, renderer);
    }

    /// <summary>
    /// Real vanilla block textures. Two failures here are silent and expensive.
    ///
    /// A textured quad carries a block slot in the field its colour would occupy, so the
    /// vertex stage MUST be able to read the table to get that colour back - and it must be
    /// bound whether or not textures are switched on, or turning them off would leave every
    /// textured quad reading its colour out of whatever texture sits on unit zero.
    ///
    /// And meshes must not carry slots before a shader that understands the flag exists, or
    /// the slot number draws as a colour: near-black ground.
    /// </summary>
    static void BlockTextureWiring(Check c, string vertex, string fragment, string renderer)
    {
        string root = GameAssemblies.RepoRoot;
        string pipeline = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src", "Lod",
            "LodPipeline.cs"));
        string modSystem = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src",
            "VintageHorizonsModSystem.cs"));

        c.True(vertex.Contains("uniform sampler2D blockTable", StringComparison.Ordinal),
            "the vertex stage declares the block table it reads a textured quad's colour from");
        c.True(vertex.Contains("(vhGeometry & 0x80000000u) != 0u", StringComparison.Ordinal),
            "the vertex stage tests the flag that says word two is a slot");
        c.Eq(192, LodMesher.LegacyTextureBase,
            "the expanded comparison stream shares the fourth band used by packed snow");
        c.True(vertex.Contains("if (vhEncodedAlpha >= 192)", StringComparison.Ordinal)
            && vertex.Contains("vhEncodedAlpha - 192", StringComparison.Ordinal)
            && vertex.Contains("vhSlotBytes.r | (vhSlotBytes.g << 8) | (vhSlotBytes.b << 16)",
                StringComparison.Ordinal),
            "the visible legacy shader decodes the texture slot and restores its opaque tint");
        // The SLOT is carried, not the rows unpacked from it. Three unpacked rows meant
        // eleven floats of flat varying and three table fetches on every vertex, written on
        // both branches and so paid in full even with the blend pipeline off - for data only
        // a fragment inside the blend band ever reads. The averaged colour stays in the
        // vertex stage because it is the quad's albedo and every fragment needs it.
        c.True(vertex.Contains("flat out int vhBlockSlot;", StringComparison.Ordinal)
            && fragment.Contains("flat in int vhBlockSlot;", StringComparison.Ordinal),
            "the block slot is carried flat rather than the rows unpacked from it");
        c.True(!vertex.Contains("vhBlockRect", StringComparison.Ordinal)
            && !vertex.Contains("vhBlockMean", StringComparison.Ordinal)
            && !vertex.Contains("vhBlockOverlay", StringComparison.Ordinal),
            "and the vertex stage no longer unpacks the atlas rectangle, mean or overlay");
        c.True(fragment.Contains("uniform sampler2D blockTable;", StringComparison.Ordinal)
            && fragment.Contains("texelFetch(blockTable, ivec2(vhBlockSlot, 0), 0)",
                StringComparison.Ordinal),
            "the fragment stage reads the atlas rectangle itself, inside the band");
        c.True(vertex.Contains("texelFetch(blockTable, ivec2(vhBlockSlot, 1), 0)",
                StringComparison.Ordinal),
            "while the averaged colour is still read per vertex, where the albedo is needed");
        // And a packed wall reads its own axis's colour row post-Early-Z in the fragment pass.
        // A block's colour is its top's, so without this a standing log's bark drew as its cut end.
        c.True(fragment.Contains("int vhColorRow = vhFaceAxis == 1 ? 1 : (vhFaceAxis == 2 ? 8 : 9);",
                StringComparison.Ordinal)
            && fragment.Contains("texelFetch(blockTable, ivec2(vhBlockSlot, vhColorRow), 0)",
                StringComparison.Ordinal),
            "a packed wall takes its colour from its own axis's row");

        // Walls have rows of their own. The engine draws a cube's sides from the textures
        // named for them, so a standing log is bark on its sides and the cut end on its top;
        // one texture for every face put rings up the side of every distant trunk.
        int texGate = fragment.IndexOf("if (textureAmount > 0.0)", StringComparison.Ordinal);
        int meanRead = fragment.IndexOf("texelFetch(blockTable, ivec2(vhTexSlot, vhMeanRowIndex), 0)",
            StringComparison.Ordinal);
        c.True(fragment.Contains("int vhWallRow = vhAlongX ? 4 : 6;", StringComparison.Ordinal)
            && fragment.Contains("int vhRectRow = vhWall ? vhWallRow : 0;", StringComparison.Ordinal)
            && fragment.Contains("texelFetch(blockTable, ivec2(vhTexSlot, vhRectRow), 0)",
                StringComparison.Ordinal)
            && texGate > 0 && meanRead > texGate,
            "walls select a single face rectangle row and defer mean/overlay fetches behind textureAmount > 0");
        c.True(fragment.Contains("uniform int vhSnowTextureSlot;", StringComparison.Ordinal)
            && fragment.Contains("uniform vec3 vhSnowAlbedo;", StringComparison.Ordinal)
            && fragment.Contains("bool vhFullSnowCover = vhUsePredictedSnow ? (vhPredictedSnow >= 0.999) : (band == 3);",
                StringComparison.Ordinal)
            && fragment.Contains("bool vhObservedSnowTop = !translucent && vhFullSnowCover && vhFaceAxis < 4",
                StringComparison.Ordinal)
            && fragment.Contains("ivec3 vhHashBlock = vhObservedSnowTop ? vhBlock + ivec3(0, 1, 0) : vhBlock;",
                StringComparison.Ordinal)
            && fragment.Contains("vhTextureShown = !vhObservedSnowTop ? textureAmount * (1.0 - vhSnowMix) : textureAmount;",
                StringComparison.Ordinal)
            && !fragment.Contains("vec3(0.93, 0.94, 0.97)", StringComparison.Ordinal),
            "observed and full predicted snow tops use the live snow texture slot with y+1 alternate hashing, partial snow scales breakup without double-fading ground detail, and flat snow uses vhSnowAlbedo");
        c.True(renderer.Contains("prog.Uniform(\"vhSnowTextureSlot\",", StringComparison.Ordinal)
            && renderer.Contains("blockTexturesOn && SnowSurfaceTextureReady ? SnowSurfaceTextureSlot : 0",
                StringComparison.Ordinal)
            && renderer.Contains("prog.Uniform(\"vhSnowAlbedo\", snowSurfaceAlbedo);", StringComparison.Ordinal)
            && renderer.Contains("SnowSurfaceTextureSlot = 0;", StringComparison.Ordinal)
            && renderer.Contains("ResetSnowSurfaceAlbedo();", StringComparison.Ordinal),
            "the renderer uploads gated vhSnowTextureSlot and vhSnowAlbedo and resets both at world boundaries");
        c.True(modSystem.Contains("ResolveSnowSurfaceTexture();", StringComparison.Ordinal)
            && modSystem.Contains("\"snowlayer-1\"", StringComparison.Ordinal)
            && modSystem.Contains("\"snowblock\"", StringComparison.Ordinal)
            && modSystem.Contains("TryGetTopMeanRgb(slot, out float r, out float g, out float b)",
                StringComparison.Ordinal),
            "mod startup resolves game:snowlayer-1 (fallback game:snowblock) and uploads its exact row-2 mean");
        c.True(renderer.Contains(
                "LodBlockTextureRegistry.MaxSlots, LodBlockTextureRegistry.TableRows, 0,",
                StringComparison.Ordinal),
            "the uploaded table is as tall as the registry's rows");

        // An explicit level, computed from gradients the shader works out itself. Two reasons,
        // and both matter: fract() tears once per block, so a GPU left to infer the level picks
        // the coarsest mip on every block boundary and draws a grid of grey lines; and the
        // level has to be chosen sharper than the footprint asks for, because correct
        // minification averages a distant tile down to its own mean and leaves the texture
        // doing nothing at all.
        c.True(fragment.Contains("textureLod(blockAtlas", StringComparison.Ordinal),
            "the fragment stage samples the atlas at a level it chooses");
        c.True(fragment.Contains("max(mipWanted - groundTextureDetail, 0.0)", StringComparison.Ordinal),
            "that level can reach sharper than the distance warrants");
        c.False(fragment.Contains("texture(blockAtlas", StringComparison.Ordinal),
            "the atlas is never sampled with inferred derivatives");

        foreach (string name in new[]
        {
            "blockTextureEnabled", "blockTextureStrength", "blockTextureMipLimit",
            "blockTextureDetail", "groundTextureDetail", "blockAtlasSize",
        })
        {
            c.True(fragment.Contains(name, StringComparison.Ordinal),
                $"the fragment shader reads {name}");
            c.True(renderer.Contains($"prog.Uniform(\"{name}\"", StringComparison.Ordinal),
                $"the renderer uploads {name}");
        }

        c.True(renderer.Contains("prog.BindTexture2D(\"blockTable\"", StringComparison.Ordinal),
            "the renderer binds the block table");
        c.True(renderer.Contains("prog.BindTexture2D(\"blockAtlas\"", StringComparison.Ordinal),
            "the renderer binds the game's own block atlas");
        c.True(renderer.Contains("if (blockTexturesLive && blockTableTexture != 0)", StringComparison.Ordinal),
            "the table is bound independently of whether textures are switched on");

        // Emission is an immutable job fact gated on the table reaching the GPU. The matching
        // revision check prevents a job queued before a live toggle from publishing afterward.
        c.True(renderer.Contains("EmitTextureSlots = includeTextureSlots", StringComparison.Ordinal),
            "each mesh job snapshots whether texture slots are ready");
        c.True(renderer.Contains("TextureModeRevision = textureModeRevision", StringComparison.Ordinal),
            "each mesh job snapshots the texture-mode identity");
        c.True(renderer.Contains("result.TextureModeRevision != textureModeRevision",
                StringComparison.Ordinal),
            "a result from the old side of the blend toggle is rejected");
        c.True(renderer.Contains("WorldEpoch = currentWorldEpoch()", StringComparison.Ordinal)
            && renderer.Contains("result.WorldEpoch != currentEpoch", StringComparison.Ordinal),
            "mesh work carries world identity and stale-world results are rejected");
        c.True(renderer.Contains("ContentRevision = contentRevision", StringComparison.Ordinal)
            && renderer.Contains("RenderRevision = renderRevision", StringComparison.Ordinal),
            "mesh jobs snapshot same-world content and render identities");
        c.True(renderer.Contains(
                "result.RenderRevision != world.RenderDirty.Revision(result.Key)",
                StringComparison.Ordinal),
            "same-world stale render results are rejected before publication");
        c.False(renderer.Contains(
                "result.ContentRevision != world.ContentRevision(result.Key)",
                StringComparison.Ordinal),
            "provenance-only content changes do not reject an identical terrain mesh");
        c.True(renderer.Contains("LodWorld.KeyLevel(key) != 0", StringComparison.Ordinal),
            "the toggle remesh is restricted to L0, where texture slots can exist");
        c.True(renderer.Contains("liveTexturedMeshes > 0", StringComparison.Ordinal)
            && renderer.Contains("DisposeBlockTableTexture();", StringComparison.Ordinal),
            "the block table survives the transition and is released after the last textured mesh");
        c.True(renderer.Contains("GL.TexSubImage2D(TextureTarget.Texture2D, 0, 0, 0,", StringComparison.Ordinal)
            && renderer.Contains("blockTableTexture = createdTexture", StringComparison.Ordinal)
            && renderer.Contains("DrainPendingGlErrors(\"before block texture table creation\"", StringComparison.Ordinal)
            && renderer.Contains("bool checkRefreshError = blockTableRefreshErrorChecks > 0;", StringComparison.Ordinal)
            && renderer.Contains("CommitBlockTableUpload(uploadSucceeded: false,", StringComparison.Ordinal),
            "a failed table refresh preserves the previous live table until its meshes retire and steady refreshes avoid G373 GL.GetError stalls");

        c.True(pipeline.Contains("tintSlot, ResolveTextureSlot(block)", StringComparison.Ordinal)
            && pipeline.Contains("TextureSlotsEnabled && block != null", StringComparison.Ordinal),
            "live palette registration resolves slots only while the pipeline is enabled");
        c.True(renderer.Contains("section, includeTextureSlots, wallColors, crossedShapeOf, leafPlanesHere, fruitWoodTable,",
                StringComparison.Ordinal)
            && renderer.Contains("section, includeTextureSlots, includeWallColors: wallColors != null,",
                StringComparison.Ordinal),
            "the renderer omits the texture-slot snapshot array while the pipeline is off");
        c.True(modSystem.Contains("textureSlotsEnabled: config.BlendPipeline", StringComparison.Ordinal)
            && modSystem.Contains("pipeline.SetTextureSlotsEnabled", StringComparison.Ordinal)
            && modSystem.Contains("renderer.TextureSlotSourceReady = pipeline.TextureSlotsPrepared",
                StringComparison.Ordinal),
            "the saved master switch gates palette work and delays textured publication until ready");
        c.True(modSystem.Contains("renderer.ResetBlockTextureStateForWorld();", StringComparison.Ordinal)
            && modSystem.Contains("blockTextures.Clear();", StringComparison.Ordinal)
            && pipeline.Contains("Worker.ClearMeshWork();", StringComparison.Ordinal),
            "world leave clears queued mesh work, render-table state, and the block-slot registry");
    }

    /// <summary>
    /// The four lighting corrections are each an `int` uniform read by the fragment shader
    /// and written by the renderer. A missing upload is silent: GLSL leaves the uniform at
    /// zero, so the switch reads permanently off and the correction simply never happens,
    /// with no compile error and nothing in the log. Same failure shape as G42.
    ///
    /// The formulas are pinned as literals because they are transcriptions of the engine's
    /// own `fogandlight.fsh` and `chunkopaque.vsh`, not values of ours to tune. If a game
    /// update changes vanilla's numbers, this check will not notice - but a silent edit on
    /// our side, which is the likelier accident, fails here.
    /// </summary>
    static void VanillaLightingWiring(Check c)
    {
        string root = GameAssemblies.RepoRoot;
        string fragment = ShaderBody("fsh");
        string renderer = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src", "Render",
            "LodTerrainRenderer.cs"));

        foreach (string name in new[] { "flatTopLight", "lightMoonDir", "lightVanillaRamp",
                                        "lightAmbientColor", "lightDayBoost", "lightSkyDayLight" })
        {
            c.True(fragment.Contains($"uniform int {name};", StringComparison.Ordinal),
                $"the fragment shader declares the {name} switch");
            c.True(renderer.Contains($"prog.Uniform(\"{name}\"", StringComparison.Ordinal),
                $"the renderer uploads the {name} switch");
        }

        // The ambient colour is the only one of vanilla's lighting inputs the engine does
        // not already push into any program including fogandlight.fsh.
        c.True(fragment.Contains("uniform vec3 rgbaAmbientIn;", StringComparison.Ordinal),
            "the fragment shader declares vanilla's ambient colour");
        c.True(renderer.Contains("prog.Uniform(\"rgbaAmbientIn\", seamAmbient)",
                StringComparison.Ordinal),
            "the renderer uploads the shared seam ambient colour matching patched vanilla shaders");

        // chunkopaque.vsh: nb = max(max(intensity, 0.5 + 0.5 * dot(normal, lightPosition)),
        // normal.y * 0.95), with intensity 0.45 when shadows are off - which is the case a
        // LOD section is always in, having no shadow map.
        c.True(fragment.Contains("max(0.45, 0.5 + 0.5 * sunAngle)", StringComparison.Ordinal),
            "the shade ramp and floor are vanilla's");
        c.True(fragment.Contains("clamp(normal.y, 0.0, 1.0) * 0.95", StringComparison.Ordinal),
            "the up-facing floor is vanilla's");

        // fogandlight.vsh applyLight, reduced for sky light and no block light. The
        // reduction this check used to encode dropped the sun light level as though it
        // cancelled: it does not. bMax renormalisation cancels the ambient colour's own
        // mean, and `lightColor.a` survives it, so vanilla's terrain is
        // `1.05 * lightColor.a * ambientColor`. Reading that factor as 1 made every cached
        // surface 1.24x too bright at every hour; the assertion is spelled out here because
        // a check that agrees with the bug is worse than no check.
        // dev.19: the ambient is vanilla's at the seam and the steady one (without the player's own
        // weather) beyond it; the term itself is unchanged.
        c.True(fragment.Contains("vec3 vhSky = sunLightLevel * vhAmbient;", StringComparison.Ordinal)
                && fragment.Contains("vec3 vhAmbient = mix(rgbaAmbientIn, vhSteadyAmbient, vhSteady);", StringComparison.Ordinal),
            "the sky light is vanilla's ambient times the sun light level");

        // fogandlight.fsh applyFogAndShadowFromBrightness, verbatim, with the shared seam shadow intensity.
        c.True(fragment.Contains("1.0 + max(0.0, mix(vhSeamShadowIntensity, vhSteadyShadowIntensity, vhSteady) * 2.0 - 1.66) / 1.5",
                StringComparison.Ordinal),
            "the daylight brightening matches vanilla's");
        c.True(fragment.Contains("if (lightDayBoost == 1 && band != 1)",
                StringComparison.Ordinal),
            "the daylight brightening stays off liquid, whose vanilla shader never applies it");

        // SystemRenderSky.OnRenderFrame3D, transcribed. DefaultShaderUniforms.SkyDaylight is
        // internal, so the value the engine computed cannot be read; only rebuilt. Every
        // engine shader that calls getSkyColorAt passes this, never DayLightStrength.
        c.True(renderer.Contains("1.25f * Math.Max(calendar.DayLightStrength - calendar.MoonLightStrength / 2f, 0.05f)",
                StringComparison.Ordinal),
            "the sky daylight reconstruction matches the engine's formula");
        c.True(renderer.Contains("capi.World.Player.Entity.Pos.Y - capi.World.SeaLevel - 1000.0) / 30000.0",
                StringComparison.Ordinal),
            "the sky daylight reconstruction keeps the engine's high-altitude attenuation");
        c.True(fragment.Contains("clamp(skyLight, 0.0, 1.0), horizonFog", StringComparison.Ordinal),
            "the far sky fade uses the corrected sky daylight");
        // The mod's own night glow dimming is calibrated against DayLightStrength, which
        // reaches zero; sky daylight floors at 0.0625 and would leave a glow burning.
        c.True(fragment.Contains("skyGlow.y *= clamp((dayLight - 0.05)", StringComparison.Ordinal),
            "the glow clamp keeps the daylight strength it was calibrated against");

        // These two arrive free with the fogandlight.fsh include; uploading them again
        // would be harmless but would hide the fact that the engine already owns them.
        c.False(renderer.Contains("prog.Uniform(\"lightPosition\"", StringComparison.Ordinal)
            || renderer.Contains("prog.Uniform(\"shadowIntensity\"", StringComparison.Ordinal),
            "the light vector and shadow intensity are left to the engine's own upload");
    }

    /// <summary>
    /// `applyLight` in fogandlight.vsh (the branch with dynamic lights), transcribed line by line
    /// for sky-lit ground: no glow, no point light, no night vision, no glitch. The block light
    /// colour is the vertex's level-0 grey, not black: reading it as black (G311) is what drew a
    /// raised night cyan beside vanilla's grey, and the old check agreed with that mistake.
    /// </summary>
    static (float R, float G, float B) GameApplyLight(Vec3f ambient, float sunAlpha, float grey, float minBright)
    {
        float contrast = 1.05f;
        float a = Math.Max(0.001f, sunAlpha);
        float sunR = a * ambient.X, sunG = a * ambient.Y, sunB = a * ambient.Z;
        float bSun = (sunR + sunG + sunB) / 3f;
        float bBlock = (grey + grey + grey) / 3f;
        float bPoint = 0f, bGlow = 0f;
        bBlock /= 1f;
        bBlock = Math.Max(minBright, bBlock);
        float div = 2f * bSun + bBlock + bPoint;
        float r = (2f * bSun * sunR + bBlock * grey) / div;
        float g = (2f * bSun * sunG + bBlock * grey) / div;
        float b = (2f * bSun * sunB + bBlock * grey) / div;
        float bMax = Math.Max(bGlow, Math.Max(bPoint, Math.Max(bSun, bBlock)));
        float fix = bMax / ((r + g + b) / 3f);
        r *= fix; g *= fix; b *= fix;
        float glow = 1f + bGlow / 4f;
        return (r * glow * contrast, g * glow * contrast, b * glow * contrast);
    }

    /// <summary>
    /// `applyLightWithoutPointLight` in fogandlight.vsh, which `applyLight` returns through when
    /// `maxDynamicLights` is 0: the same mix with no minbrightness floor and no contrast.
    /// </summary>
    static (float R, float G, float B) GameApplyLightWithoutPointLight(Vec3f ambient, float sunAlpha, float grey)
    {
        float a = Math.Max(0.001f, sunAlpha);
        float sunR = a * ambient.X, sunG = a * ambient.Y, sunB = a * ambient.Z;
        float bSun = (sunR + sunG + sunB) / 3f;
        float bBlock = (grey + grey + grey) / 3f;
        float bGlow = 0f;
        float r = (2f * bSun * sunR + bBlock * grey) / (2f * bSun + bBlock);
        float g = (2f * bSun * sunG + bBlock * grey) / (2f * bSun + bBlock);
        float b = (2f * bSun * sunB + bBlock * grey) / (2f * bSun + bBlock);
        float fix = Math.Max(bGlow, Math.Max(bSun, bBlock)) / ((r + g + b) / 3f);
        return (r * fix, g * fix, b * fix);
    }

    /// <summary>What the shader computes for sky-lit ground, through the renderer's own helpers.</summary>
    static Vec3f OurSkyLight(Vec3f ambient, float sunLevel, float grey, float minBright, int dynamicLights) =>
        LodTerrainRenderer.VanillaSkyLight(new Vec3f(sunLevel * ambient.X, sunLevel * ambient.Y, sunLevel * ambient.Z),
            LodTerrainRenderer.VanillaBlockBrightness(grey, minBright, dynamicLights), grey,
            LodTerrainRenderer.VanillaLightContrast(dynamicLights));

    static bool Near(Vec3f ours, (float R, float G, float B) game) =>
        Math.Abs(ours.X - game.R) <= 1e-5f + 1e-4f * Math.Abs(game.R)
        && Math.Abs(ours.Y - game.G) <= 1e-5f + 1e-4f * Math.Abs(game.G)
        && Math.Abs(ours.Z - game.B) <= 1e-5f + 1e-4f * Math.Abs(game.B);

    /// <summary>
    /// The sky light is the one light term the checks can run rather than read, since there is no
    /// GLSL compiler here: the C# mirror is compared with the game's own arithmetic, and the shader
    /// with text pins on the same expression. An unset uniform reads as zero, which on the contrast
    /// would be black terrain rather than a correction quietly missing.
    /// </summary>
    static void BrightnessFloor(Check c)
    {
        string fragment = ShaderBody("fsh");
        string renderer = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
            "src", "Render", "LodTerrainRenderer.cs"));
        string lightning = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
            "src", "Render", "LodTerrainRenderer.Lightning.cs"));

        // The bytes a vertex carries. 0.016 is the base game's block light level 0; the world
        // metadata packet cuts it to sixty-fourths (0.015625) before the client sees it.
        float baseGrey = LodTerrainRenderer.VertexLightByte(0.015625f);
        c.Eq(3f / 255f, baseGrey, "the base game's level-0 block light reaches a vertex as 3/255");
        c.Eq(203f / 255f, LodTerrainRenderer.VertexLightByte(0.796875f),
            "the base game's sun level 22 (0.806, cut to sixty-fourths for the client) reaches a vertex as 203/255");
        c.Eq(31f / 255f, LodTerrainRenderer.VertexLightByte(0.125f), "a custom 1/8 ramp entry truncates to 31/255, as LightUtil does");
        c.Eq(0f, LodTerrainRenderer.VertexLightByte(-0.5f), "a negative ramp entry is no light, not a wrapped byte");
        c.Eq(1f, LodTerrainRenderer.VertexLightByte(1f), "a full ramp entry is 255/255");

        c.Eq(baseGrey, LodTerrainRenderer.VanillaBlockBrightness(baseGrey, 0f, 10), "the default setting leaves the grey as the block brightness");
        c.Eq(baseGrey, LodTerrainRenderer.VanillaBlockBrightness(baseGrey, -0.5f, 10), "a negative setting is no floor, as in the game's max()");
        c.Eq(0.3f, LodTerrainRenderer.VanillaBlockBrightness(baseGrey, 0.3f, 10), "with dynamic lights the setting raises the block brightness");
        c.Eq(baseGrey, LodTerrainRenderer.VanillaBlockBrightness(baseGrey, 0.3f, 0), "with dynamic lights off the game skips the floor, so this does too");
        c.Eq(1.05f, LodTerrainRenderer.VanillaLightContrast(10), "the branch with dynamic lights has the 1.05 contrast");
        c.Eq(1f, LodTerrainRenderer.VanillaLightContrast(0), "applyLightWithoutPointLight has none");

        bool matchesGame = true, matchesWithout = true;
        string firstMiss = "";
        foreach (Vec3f ambient in new[] { new Vec3f(0.04f, 0.05f, 0.09f), new Vec3f(0.3f, 0.35f, 0.6f),
                                          new Vec3f(0.9f, 0.6f, 0.3f), new Vec3f(1f, 1f, 1f), new Vec3f(0.01f, 0.01f, 0.02f) })
        {
            foreach (float sunLevel in new[] { 0.001f, 31f / 255f, 0.4f, 203f / 255f, 206f / 255f, 1f })
            {
                foreach (float grey in new[] { 0f, baseGrey, 10f / 255f })
                {
                    foreach (float floor in new[] { 0f, 0.02f, 0.3f, 0.6f, 1f })
                    {
                        Vec3f ours = OurSkyLight(ambient, sunLevel, grey, floor, 10);
                        if (!Near(ours, GameApplyLight(ambient, sunLevel, grey, floor)))
                        {
                            matchesGame = false;
                            firstMiss = $"ambient {ambient}, sun {sunLevel}, grey {grey}, floor {floor}";
                        }
                    }
                    matchesWithout &= Near(OurSkyLight(ambient, sunLevel, grey, 0.6f, 0),
                        GameApplyLightWithoutPointLight(ambient, sunLevel, grey));
                }
            }
        }
        c.True(matchesGame, $"the sky light is applyLight's across night, dusk and day, every floor and grey {firstMiss}");
        c.True(matchesWithout, "with dynamic lights off it is applyLightWithoutPointLight's, floor and contrast both absent");

        // Issue 2: at minbrightness 1 on a night ambient vanilla's blue/red is about 1.26; the old
        // hue-keeping scale held it at 2.25, the cyan beside vanilla's grey.
        Vec3f night = new(0.04f, 0.05f, 0.09f);
        Vec3f dark = OurSkyLight(night, 203f / 255f, baseGrey, 0f, 10);
        Vec3f raised = OurSkyLight(night, 203f / 255f, baseGrey, 1f, 10);
        c.True(raised.Z / raised.X < 1.3f && raised.Z / raised.X > 1.2f,
            $"a night raised to minbrightness 1 turns near-neutral as vanilla's does (blue/red {raised.Z / raised.X:0.###})");
        c.True(dark.Z / dark.X > 2f, "the same night at the default setting keeps its blue");
        c.True(Math.Abs((dark.X + dark.Y + dark.Z) / 3f - 1.05f * (203f / 255f) * (night.X + night.Y + night.Z) / 3f) < 0.002f,
            "at the default setting the grey barely changes the night's brightness");

        Vec3f black = LodTerrainRenderer.VanillaSkyLight(new Vec3f(), 1f, 0f, 1.05f);
        c.True(black.X == 0f && black.Y == 0f && black.Z == 0f, "black sky with no grey is finite black even with a floor");
        Vec3f greyOnly = LodTerrainRenderer.VanillaSkyLight(new Vec3f(), 0.3f, baseGrey, 1.05f);
        c.True(Math.Abs(greyOnly.X - 0.315f) < 1e-5f && greyOnly.X == greyOnly.Z,
            "black sky with the grey is the floor in neutral grey, as vanilla gives a cave");

        // The lamp blend's handling of this sky term (no cyan rim as a lamp's light fades to nothing)
        // is checked on the shader itself in OpenGL: scripts/sky-light-check.py.
        c.True(fragment.Contains("uniform float vhBlockBrightness;", StringComparison.Ordinal)
                && fragment.Contains("uniform float vhLevel0Grey;", StringComparison.Ordinal)
                && fragment.Contains("uniform float vhLightContrast;", StringComparison.Ordinal),
            "the fragment shader declares the block brightness, the grey and the contrast");
        c.False(fragment.Contains("brightnessFloorScale", StringComparison.Ordinal), "the hue-keeping floor scale is gone");
        c.True(fragment.Contains("float vhGrey = vhBlockBrightness * vhLevel0Grey;", StringComparison.Ordinal)
                && fragment.Contains("float vhMixWeight = 2.0 * vhSkyMean * vhSkyMean + vhGrey;", StringComparison.Ordinal)
                && fragment.Contains("vhLightContrast * max(vhSkyMean, vhBlockBrightness) * (2.0 * vhSkyMean * vhSky + vec3(vhGrey)) / vhMixWeight",
                    StringComparison.Ordinal)
                && fragment.Contains("light = vhMixWeight > 0.0", StringComparison.Ordinal),
            "the shader's sky light is VanillaSkyLight's expression, black where its weight is zero");
        c.True(fragment.Contains("vec3 light = clamp(sunColor * dayLight, 0.02, 1.0);", StringComparison.Ordinal),
            "the comparison-only sunColor path stays without it");
        int skyAt = fragment.IndexOf("vec3 vhSky = sunLightLevel * vhAmbient;", StringComparison.Ordinal);
        int lampAt = fragment.IndexOf("float vhSunLevel = (light.r + light.g + light.b) / 3.0;", StringComparison.Ordinal);
        c.True(skyAt >= 0 && lampAt > skyAt, "the Distant Lights blend takes the corrected sky light as its sun term");
        c.True(renderer.Contains("prog.Uniform(\"vhBlockBrightness\", VanillaBlockBrightness(", StringComparison.Ordinal)
                && renderer.Contains("prog.Uniform(\"vhLevel0Grey\", level0Grey);", StringComparison.Ordinal)
                && renderer.Contains("prog.Uniform(\"vhLightContrast\", VanillaLightContrast(dynamicLights));", StringComparison.Ordinal)
                && renderer.Contains("capi.Settings.Float[\"minbrightness\"]", StringComparison.Ordinal)
                && renderer.Contains("capi.Settings.Int[\"maxDynamicLights\"]", StringComparison.Ordinal)
                && renderer.Contains("capi.World.BlockLightLevels;", StringComparison.Ordinal),
            "the renderer uploads the terms from the game's own two settings and the world's block light ramp");
        c.True(lightning.Contains("VanillaSkyLight(", StringComparison.Ordinal),
            "the lightning ground glow divides by the same sky light the terrain draws with");
        foreach ((string variant, HashSet<string> names) in FarCloudShadowChecks.UniformsByProgram())
            foreach (string uniform in new[] { "vhBlockBrightness", "vhLevel0Grey", "vhLightContrast" })
                c.True(names.Contains(uniform), $"{variant} declares {uniform}");
    }

    /// <summary>
    /// The shader load path must be able to say that it WORKED, not only that it failed.
    ///
    /// <para>
    /// G68 established this in session 42 and only half of it was built: the indirect variant
    /// reported its success while the main program - the one whose failure means no distant
    /// terrain at all - could only ever log a failure. The engine replays the expected
    /// first-attempt link errors in its own startup summary, so a reader sees three shader
    /// errors and no statement that anything compiled, and concludes the shaders are broken.
    /// That has cost reading time twice now, which is exactly the cost G68 exists to prevent.
    /// </para>
    /// <para>
    /// Asserted structurally rather than by wording, so the sentence can be rewritten freely:
    /// what must survive is that a success path exists, that it is gated to fire once, and
    /// that the first provisional attempt still cannot report a failure at full volume.
    /// </para>
    /// </summary>
    static void ShaderLoadReportsSuccessNotOnlyFailure(Check c)
    {
        string renderer = File.ReadAllText(Path.Combine(
            GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render", "LodTerrainRenderer.cs"));

        // Bounded by the next member rather than by a character count. The first version of
        // this used a 6000-character window and the assertion it needed sat at 6028 - a check
        // that fails for a reason having nothing to do with what it is checking.
        int load = renderer.IndexOf("public bool LoadShader()", StringComparison.Ordinal);
        int end = renderer.IndexOf("void WarnIfIncludeMissing(", StringComparison.Ordinal);
        c.True(load > 0 && end > load, "the shader load path is identifiable");
        if (load <= 0 || end <= load) return;
        string body = renderer.Substring(load, end - load);

        c.True(body.Contains("shaderOk && !reportedShadersOk", StringComparison.Ordinal),
            "the main shader program reports its success, once, and not only its failure");
        c.True(body.Contains("shaders ready after", StringComparison.Ordinal),
            "and the report says so in a line a reader can search for");
        c.True(body.Contains("reportedShadersOk = true", StringComparison.Ordinal),
            "the success report is latched so a reload does not repeat it every time");

        // Re-armed on a real failure: a driver that breaks on one reload and recovers on the
        // next has to say so, or the log's last word on shaders is a stale success.
        c.True(body.Contains("if (!shaderOk) reportedShadersOk = false;", StringComparison.Ordinal),
            "a genuine failure re-arms the report so a later recovery is announced");

        // 2026-10-13: the first build used to run from the constructor, before the engine had
        // refilled its include table from mod assets. It always failed, was treated as
        // provisional, and still left twelve engine errors in every log (the engine's startup
        // summary repeats them). Now the first build is the engine's own reload, so no attempt
        // is doomed and none is excused.
        int constructorHook = renderer.IndexOf("capi.Event.ReloadShader += LoadShader;", StringComparison.Ordinal);
        int registerRenderer = renderer.IndexOf("RegisterRenderer();", constructorHook + 1, StringComparison.Ordinal);
        c.True(constructorHook > 0 && registerRenderer > constructorHook
                && !renderer.Substring(constructorHook, registerRenderer - constructorHook)
                    .Contains("LoadShader();", StringComparison.Ordinal),
            "the renderer does not build its shaders before the engine's reload with mod assets");
        c.False(renderer.Contains("ShaderLoadIsProvisional", StringComparison.Ordinal),
            "no shader attempt is treated as provisional any more");
        c.True(Regex.IsMatch(body, @"if \(!shaderOk\)\s*capi\.Logger\.Error"),
            "so a failure is reported at full volume from the first attempt");
        string waterDepth = File.ReadAllText(Path.Combine(
            GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render", "LodTerrainRenderer.WaterDepth.cs"));
        c.True(Regex.IsMatch(waterDepth, @"void PrepareBeforeFrame\(float dt\)\s*\{\s*EnsureShadersLoaded\(\);"),
            "and a first frame that the reload never reached builds the shaders itself");

        // `scripts/check-log.py` treats the failure sentence as fatal by its mere presence, so
        // the wording of THAT one is load-bearing and is pinned here rather than left to luck.
        c.True(renderer.Contains("lodterrain shader failed to compile", StringComparison.Ordinal),
            "the failure sentence the log scanner greps for is unchanged");
    }

    static void ReadinessShadowWiring(Check c)
    {
        string renderDir = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render");
        string renderer = File.ReadAllText(Path.Combine(renderDir, "LodTerrainRenderer.cs"));
        string model = File.ReadAllText(Path.Combine(renderDir, "VanillaRenderReadiness.cs"));

        c.True(renderer.Contains("capi.Event.ChunkDirty += OnReadinessChunkDirty", StringComparison.Ordinal),
            "the shadow tracker receives event-fed client chunk candidates");
        c.True(renderer.Contains("capi.Event.ChunkDirty -= OnReadinessChunkDirty", StringComparison.Ordinal),
            "renderer teardown unsubscribes the readiness event");
        c.True(renderer.Contains("capi.IsChunkRendered(readinessProbePos)", StringComparison.Ordinal),
            "readiness probes use the supported public engine query");
        // Emptiness may be counted and must never decide ownership: a column counts as
        // owned only when every one of its chunks does, and every column has sky, so
        // refusing air its cell removes ownership from the entire world at once (G40).
        // Returning void is the structural half of that guarantee - a measurement with no
        // result cannot be branched on, whatever a later edit intends.
        c.True(Regex.IsMatch(renderer, @"void MeasureDrawnChunk\(VanillaChunkCell cell"),
            "the empty-chunk question is measured rather than acted on");
        c.True(Regex.IsMatch(renderer,
                @"if \(rendered && atOwnershipDecision\)\s*\{[^}]*GetChunk\(cell\.X, cell\.Y, cell\.Z\)"),
            "the measurement runs only for chunks the engine claims it drew");
        // The chunk lookup takes the client's chunk lock. Doing it for every probe doubles
        // that traffic on the render thread while a world is loading, which is when the
        // probe queue is longest and the loader threads want the same lock.
        c.True(renderer.Contains("bool atOwnershipDecision = decisionState is VanillaReadinessState.ObservedRendered",
            StringComparison.Ordinal),
            "the chunk lookup happens only where an observation can change ownership");
        // ONE lookup for the whole decision. Three rules need the chunk - the measurement, the
        // exact range clause and the geometry rule - and each used to fetch it for itself, so
        // a single ownership decision could take that lock three times. They share it now, and
        // the sharing is structural: both consumers take the chunk as a parameter, so neither
        // can quietly reintroduce a lookup of its own (G45). Counted inside the probe loop
        // only: the standing diagnostics look chunks up too, and they run when a player asks.
        int probeLoop = renderer.IndexOf("while (probed < maxProbes)", StringComparison.Ordinal);
        int probeEnd = renderer.IndexOf("SweepRangeLosses(frameCounter);", StringComparison.Ordinal);
        c.True(probeLoop > 0 && probeEnd > probeLoop, "the probe loop is identifiable");
        string probeBody = probeLoop > 0 && probeEnd > probeLoop
            ? renderer.Substring(probeLoop, probeEnd - probeLoop)
            : string.Empty;
        c.Eq(1, CountOccurrences(probeBody, "GetChunk(cell.X, cell.Y, cell.Z)"),
            "the probe loop takes the client's chunk lock at most once per ownership decision");
        c.True(Regex.IsMatch(renderer, @"void MeasureDrawnChunk\(VanillaChunkCell cell, IWorldChunk\? chunk"),
            "the measurement is handed the chunk rather than fetching its own");
        c.True(Regex.IsMatch(renderer, @"bool VanillaChunkHoldsDrawableGround\(IWorldChunk\? chunk\)"),
            "the geometry rule is handed the chunk rather than fetching its own");
        c.True(renderer.Contains(
                "bool gainingOwnership = decisionState == VanillaReadinessState.ObservedRendered;",
                StringComparison.Ordinal),
            "the geometry signal can delay ownership gain but cannot revoke committed ownership");
        int geometryMethod = renderer.IndexOf(
            "bool VanillaChunkHoldsDrawableGround(IWorldChunk? chunk)", StringComparison.Ordinal);
        c.True(geometryMethod > 0, "the geometry gain predicate is identifiable");
        string geometryBody = geometryMethod > 0
            ? renderer.Substring(geometryMethod, Math.Min(900, renderer.Length - geometryMethod))
            : string.Empty;
        c.True(geometryBody.Contains("TryHoldsGeometry(chunk, out bool holdsGeometry)",
                StringComparison.Ordinal),
            "the geometry gain gate reads uploaded pool geometry");
        c.False(geometryBody.Contains("TryIsVanillaDrawing", StringComparison.Ordinal),
            "the geometry gain gate does not treat a transient cull verdict as ownership loss");

        ExactDrawRangeWiring(c, renderer, model,
            File.ReadAllText(Path.Combine(renderDir, "VanillaChunkGeometry.cs")));
        c.False(renderer.Contains("IsVanillaChunkEmpty(cell)) rendered = false", StringComparison.Ordinal),
            "an empty-chunk reading cannot decide ownership");
        c.True(renderer.Contains("ReadinessProbeMaxItemsPerFrame", StringComparison.Ordinal)
            && renderer.Contains("ReadinessProbeMaxMillisecondsPerFrame", StringComparison.Ordinal),
            "readiness probing has both item and elapsed-time ceilings");
        c.True(renderer.Contains("ReadinessProbeCatchUpItemsPerFrame", StringComparison.Ordinal)
            && renderer.Contains("ReadinessProbeCatchUpMillisecondsPerFrame", StringComparison.Ordinal),
            "a deep queue raises both ceilings rather than only the item count");
        c.True(renderer.Contains("readiness.PendingCandidates >= ReadinessProbeCatchUpQueueDepth", StringComparison.Ordinal),
            "the raised budget is entered only on measured backlog");
        c.True(model.Contains("PromoteObserved", StringComparison.Ordinal),
            "first true observations wait in a deferred render-frame queue");
        // Classification now reaches the draw path, but only to skip a section the mask
        // would have discarded entirely, and only while the mask is live. A skip decided
        // without the texture behind it would remove terrain the GPU still had to draw.
        c.True(renderer.Contains("readiness.Classify(key) != VanillaSectionOwnership.VanillaOnly", StringComparison.Ordinal),
            "only a wholly vanilla-owned section is skipped");
        int skipMethod = renderer.IndexOf("bool SkipVanillaOwnedSection(long key)", StringComparison.Ordinal);
        c.True(skipMethod > 0, "the whole-mesh skip has its own guard");
        string skipBody = skipMethod > 0
            ? renderer.Substring(skipMethod, Math.Min(420, renderer.Length - skipMethod))
            : string.Empty;
        c.True(skipBody.Contains("if (!readinessMaskActive", StringComparison.Ordinal),
            "a section is never skipped unless the GPU mask is live");
        c.Eq(2, CountOccurrences(renderer, "if (SkipVanillaOwnedSection(key)) continue;"),
            "both opaque comparison paths share the same skip decision");
        // Opaque only, still. Ownership hides cached water per fragment and only inside
        // waterMaskRadius, because the engine's liquid alpha can reach zero before its ground
        // stops drawing and cached water has to keep filling that outer ring - G124's dry
        // riverbeds. A whole-section decision cannot express that; the per-fragment test can.
        int waterMethod = renderer.IndexOf("void DrawWaterMeshes()", StringComparison.Ordinal);
        c.True(waterMethod > 0, "the water pass has its own submission loop");
        string waterBody = waterMethod > 0
            ? renderer.Substring(waterMethod,
                skipMethod > waterMethod
                    ? skipMethod - waterMethod
                    : Math.Min(4096, renderer.Length - waterMethod))
            : string.Empty;
        c.False(waterBody.Contains("SkipVanillaOwnedSection", StringComparison.Ordinal),
            "water submission is never skipped whole for vanilla ownership");

        // The root fix for cached water hiding vanilla's, and the one thing in this file that
        // cannot be observed anywhere else. This mod draws in the Opaque stage; the engine
        // draws its water in the LATER OIT stage with depth writes already off, testing
        // against the depth this stage left behind. A cached water fragment that writes depth
        // therefore depth-rejects the real animated surface, silently, with nothing missing
        // and nothing in the log - G126. Both halves are pinned: an unbalanced disable would
        // leak into every renderer registered after this one.
        c.True(waterBody.Contains("GL.DepthMask(false);", StringComparison.Ordinal),
            "the water pass disables depth writes so vanilla's later water pass survives it");
        c.True(waterBody.Contains("GL.DepthMask(true);", StringComparison.Ordinal),
            "and restores them before returning");
        int disable = waterBody.IndexOf("GL.DepthMask(false);", StringComparison.Ordinal);
        int restore = waterBody.IndexOf("GL.DepthMask(true);", StringComparison.Ordinal);
        c.True(disable > 0 && restore > disable, "in that order");
        c.True(waterBody.Contains("finally", StringComparison.Ordinal)
            && restore > waterBody.IndexOf("finally", StringComparison.Ordinal),
            "and the restore is in the finally block, so a throwing draw cannot leak it");
        c.False(skipBody.Contains("Evict", StringComparison.Ordinal)
            || skipBody.Contains("RenderDirty", StringComparison.Ordinal)
            || skipBody.Contains("Remove", StringComparison.Ordinal),
            "skipping a draw does not touch residency or dirty obligations");
        c.True(renderer.Contains("nearHandoff.Update(", StringComparison.Ordinal)
            && renderer.Contains("readinessOwnsHandoff", StringComparison.Ordinal),
            "the near handoff is driven by measured readiness with an explicit fallback flag");
        c.True(renderer.Contains("LodNearHandoff.InnerDiscardRadius(viewDistance)", StringComparison.Ordinal),
            "the established radial constant remains available when readiness is unavailable");
    }

    /// <summary>
    /// Structural guarantees for the exact draw-range rule. Every one of these is a property
    /// no runtime check can see failing: the mod would simply own slightly the wrong ground,
    /// and the only symptom would be a seam somebody has to be standing at.
    /// </summary>
    static void ExactDrawRangeWiring(Check c, string renderer, string model, string geometry)
    {
        // Public API, not reflection. The culler is reachable through IRenderAPI, so if this
        // ever became a private-field read it would be a silent supported-version hazard for
        // a value that has a supported accessor.
        c.True(renderer.Contains("capi.Render.DefaultFrustumCuller", StringComparison.Ordinal),
            "the engine's own culler is read through the supported render API");
        c.False(renderer.Contains("GetField(\"frustumCuller\"", StringComparison.Ordinal),
            "and never by reaching into ClientMain for it");

        // The anchor and the distance are the two values this rule gets from somewhere other
        // than the rest of the renderer, and both differences are deliberate. Pinning them
        // stops a later tidy-up from "unifying" them with camPos and ApprovedViewDistance,
        // which would silently reintroduce a third-person offset and a server-capped bound.
        int capture = renderer.IndexOf("VanillaDrawRangeState CaptureDrawRange()", StringComparison.Ordinal);
        c.True(capture > 0, "the frame's range inputs are captured in one place");
        string captureBody = capture > 0
            ? renderer.Substring(capture, Math.Min(1200, renderer.Length - capture))
            : string.Empty;
        c.True(captureBody.Contains("culler.ViewDistanceSq", StringComparison.Ordinal),
            "the bound is the culler's own view distance, not the server-approved one");
        c.False(captureBody.Contains("ApprovedViewDistance()", StringComparison.Ordinal),
            "the server-approved distance does not decide what the engine draws");
        c.True(captureBody.Contains("capi.World.Player.Entity.Pos", StringComparison.Ordinal),
            "the anchor is the player's position, which is what the engine measures from");
        c.False(captureBody.Contains("camPos", StringComparison.Ordinal),
            "the camera does not decide it: in third person the two are blocks apart");

        // Read once per frame. Reading it per decision would let the player cross a block
        // boundary mid-batch and settle two halves of one frontier against two anchors.
        c.Eq(1, CountOccurrences(renderer, "drawRange = CaptureDrawRange();"),
            "the range inputs are captured exactly once per frame");

        // The fallback is the whole safety story. If the binding, the culler or the switch is
        // unavailable, every cell must land on 0.3.152's conservative bound rather than on a
        // guess - so the bounded call has to still exist and still carry the overlap margin.
        c.True(renderer.Contains("VanillaRenderReadiness.BeyondVanillaDrawRange(\n                            cell.X, cell.Z, camPos.X, camPos.Z, viewDistance, OverlapMarginBlocks)",
                StringComparison.Ordinal)
            || Regex.IsMatch(renderer,
                @"BeyondVanillaDrawRange\(\s*cell\.X, cell\.Z, camPos\.X, camPos\.Z, viewDistance, OverlapMarginBlocks\)"),
            "an unreadable chunk falls back to the conservative column bound");
        c.True(renderer.Contains("bool ExactDrawRange { get; set; } = true", StringComparison.Ordinal),
            "the exact rule is a live switch, so the two seams can be compared in one place");

        // The deadlock, pinned shut. A first sighting commits nothing, so refusing it achieves
        // nothing - but it leaves the cell Pending, and a Pending cell is not an ownership
        // decision, so it never reaches the branch that reads the real sphere. The inaccurate
        // rule then permanently prevents the accurate one from ever running.
        //
        // Shipped in 0.3.154 and measured in 0.3.157: at a 64-block vanilla view distance the
        // bounded gate is `64 - 46` = 18 blocks, and chunks 28 blocks away that the engine was
        // plainly drawing sat Pending forever. At 32 blocks the gate is zero and no cell can
        // ever be owned at all. The range block must stay inside the decision guard.
        c.True(renderer.Contains("if (rendered && ChunkMaskEnabled && atOwnershipDecision)",
            StringComparison.Ordinal),
            "the range rule runs only where an observation can change ownership");
        c.False(Regex.IsMatch(renderer,
                @"bool exact = ExactDrawRange && atOwnershipDecision"),
            "and the exact branch is not separately gated on it, which is what created the deadlock");

        // The counter every probe reads first, and the one the all-signals report omitted while
        // two sessions were spent reasoning about which gate had refused a chunk.
        c.True(geometry.Contains("drawn={drawn}", StringComparison.Ordinal),
            "the all-signals report prints the drawn counter that IsChunkRendered reads");

        // Fast loss, cautious gain. The sweep may only ever withdraw ownership: granting from
        // stored state would hand ground to vanilla without re-confirming the mesh, the hide
        // flag or the culler, which are the other three terms of the engine's predicate.
        int sweep = renderer.IndexOf("void SweepRangeLosses(long frameCounter)", StringComparison.Ordinal);
        c.True(sweep > 0, "the per-frame range sweep exists");
        string sweepBody = sweep > 0
            ? renderer.Substring(sweep, Math.Min(1800, renderer.Length - sweep))
            : string.Empty;
        c.True(sweepBody.Contains("rendered: false", StringComparison.Ordinal),
            "the sweep only ever proposes loss");
        c.False(sweepBody.Contains("rendered: true", StringComparison.Ordinal),
            "the sweep never grants ownership from stored state");
        c.True(sweepBody.Contains("ResolvePublication(publication, accepted: true)", StringComparison.Ordinal),
            "sweep losses go through the same atomic publication handshake as probe losses");
        c.True(sweepBody.Contains("drawRange.DiffersFrom(lastSweptDrawRange)", StringComparison.Ordinal),
            "the sweep runs only when one of the engine's quantised inputs actually moved");

        // Whole-set, never cursored. A cursored revalidation that fails to reach ground the
        // camera moved away from is exactly G39, and it left the mask hiding cached terrain
        // nothing else drew.
        c.False(sweepBody.Contains("cursor", StringComparison.Ordinal),
            "the sweep covers the whole committed set rather than a moving slice of it");

        // The ring is mirrored state, so a slot changing hands has to forget it - the same
        // shape of bug as G44, with the sphere as the payload instead of the ownership bit.
        int clearSlot = model.IndexOf("void ClearSlot(int slot)", StringComparison.Ordinal);
        c.True(clearSlot > 0, "the tracker funnels every wipe through one method");
        string clearBody = clearSlot > 0
            ? model.Substring(clearSlot, Math.Min(2400, model.Length - clearSlot))
            : string.Empty;
        c.True(clearBody.Contains("Array.Clear(lodMasks, baseIndex, verticalChunks)", StringComparison.Ordinal)
            && clearBody.Contains("Array.Fill(sphereCentreX, float.NaN, baseIndex, verticalChunks)", StringComparison.Ordinal)
            && clearBody.Contains("Array.Fill(sphereCentreZ, float.NaN, baseIndex, verticalChunks)", StringComparison.Ordinal),
            "an evicted ring slot forgets the sphere it was holding");

        // Everything derived from the refused ring has to follow it to zero, or it describes a
        // boundary that is no longer there. Water is the one that shows.
        c.True(renderer.Contains("float RefusedOwnershipRingBlocks()", StringComparison.Ordinal),
            "the refused ring has one definition");
        int ring = renderer.IndexOf("float RefusedOwnershipRingBlocks()", StringComparison.Ordinal);
        string ringBody = ring > 0
            ? renderer.Substring(ring, Math.Min(400, renderer.Length - ring))
            : string.Empty;
        // Under the exact rule the ring is the early handover ALONE - the 46 blocks of
        // sphere-placement slack are what reading the sphere deletes, and the margin covers a
        // different thing (an unload a probe has not caught up with yet) that reading the
        // sphere does not answer.
        c.True(ringBody.Contains("ExactDrawRange && drawRange.Available && VanillaChunkGeometry.Available", StringComparison.Ordinal)
            && ringBody.Contains("return margin", StringComparison.Ordinal),
            "the exact rule drops the sphere slack and keeps only the early handover");
        c.True(ringBody.Contains("VanillaRenderReadiness.SphereCentreSlackBlocks + margin", StringComparison.Ordinal),
            "and the fallback still carries both");
        c.True(renderer.Contains("waterFootprintDilation != dilation", StringComparison.Ordinal),
            "a change to the growth rebuilds the water footprint without waiting for ownership to move");

        // The band's inner offset is the other thing derived from the ring, and the one that
        // shows immediately: it is how far the blend starts INSIDE the seam a player sees, so
        // a fixed 46 under the exact rule would start the blend 46 blocks past the seam it
        // exists to hide.
        c.True(renderer.Contains("bandInnerBlocks >= 0f ? bandInnerBlocks : RefusedOwnershipRingBlocks()",
            StringComparison.Ordinal),
            "the band's inner offset follows the refused ring unless it is pinned");
        c.True(renderer.Contains("float reach = Math.Max(0f, BandWidthBlocks) + Math.Max(0f, BandInnerBlocks)",
            StringComparison.Ordinal),
            "and the seam field's margin is sized from the offset that is actually in force");
        c.True(renderer.Contains("seamFieldBuiltMarginCells != marginCells", StringComparison.Ordinal),
            "a changed margin rebuilds the seam field rather than serving distances for the old reach");

        // The derived consumers must not keep their own copy of the arithmetic. Water's growth
        // had one, and a copy is how a derived quantity keeps describing a boundary after the
        // boundary has moved.
        int dilation = renderer.IndexOf("int WaterFootprintDilationChunks()", StringComparison.Ordinal);
        c.True(dilation > 0, "water's growth has one definition");
        string dilationBody = dilation > 0
            ? renderer.Substring(dilation, Math.Min(500, renderer.Length - dilation))
            : string.Empty;
        c.True(dilationBody.Contains("RefusedOwnershipRingBlocks()", StringComparison.Ordinal),
            "water's growth is derived from the ring rather than recomputing it");
        c.False(dilationBody.Contains("SphereCentreSlackBlocks", StringComparison.Ordinal),
            "and keeps no copy of the slack it used to add up itself");
    }

    /// <summary>
    /// The shader reconstructs the same wrapped atlas address that C# writes. Nothing at
    /// runtime can catch a divergence - it would simply read another chunk's ownership and
    /// hide the wrong ground - so the two addressings are held together here, along with
    /// the ordering and fallback rules the mask depends on.
    /// </summary>
    static void OwnershipMaskWiring(Check c)
    {
        string renderDir = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render");
        string renderer = File.ReadAllText(Path.Combine(renderDir, "LodTerrainRenderer.cs"));
        string maskSource = File.ReadAllText(Path.Combine(renderDir, "VanillaReadinessMask.cs"));
        string fragment = ShaderBody("fsh");

        // Row = wrapped Z plus a whole capacity-sized block per Y level; column = wrapped X.
        c.True(maskSource.Contains("int row = (chunkZ & mask) + chunkY * capacity;", StringComparison.Ordinal)
            && maskSource.Contains("return row * capacity + (chunkX & mask);", StringComparison.Ordinal),
            "the mask addresses a cell as wrapped X across a Y-stacked wrapped Z row");
        c.True(fragment.Contains("ivec2(cellX & wrap, (cellZ & wrap) + cellY * maskCapacity)", StringComparison.Ordinal),
            "the shader reconstructs that same wrapped address");
        c.True(fragment.Contains("int wrap = maskCapacity - 1;", StringComparison.Ordinal),
            "the shader wraps with the same power-of-two mask the ring uses");

        // Ownership must come from an integer section origin plus a small local offset. A
        // summed world coordinate is not exact in float32: at 512k blocks a fragment 0.03
        // blocks below a chunk edge rounds onto the next chunk and takes its ownership.
        c.True(fragment.Contains("maskSectionOriginX + int(floor((sectionLocal.x", StringComparison.Ordinal)
            && fragment.Contains("maskSectionOriginZ + int(floor((sectionLocal.z", StringComparison.Ordinal),
            "ownership addressing uses an integer section origin plus the section-local offset");
        c.False(fragment.Contains("floor(terrainPos.x / 32.0)", StringComparison.Ordinal),
            "ownership is never derived from a summed world coordinate");

        // A wall is emitted IN the plane between two ownership cells, at its own block's
        // face - the near edge going west or north, the FAR edge going east or south. So an
        // east wall standing on a chunk boundary is drawn at the next chunk's origin, and a
        // plain floor() charges it to a neighbour that may not hold its block at all. Where
        // that neighbour was owned and the wall's own chunk was not, the wall was discarded
        // and vanilla drew nothing in its place. Asking every candidate is what closes it,
        // and nothing at runtime can catch a regression here: the picture simply loses a
        // face, on two of the four sides of the seam, wherever the ground steps down across
        // one particular plane.
        c.True(fragment.Contains("float maskPlaneOffset(float localBlocks)", StringComparison.Ordinal)
            && fragment.Contains("return localBlocks - 32.0 * floor(localBlocks / 32.0 + 0.5);", StringComparison.Ordinal),
            "the shader measures how far a fragment is from the nearest chunk plane");
        c.True(fragment.Contains("int edgeX = abs(planeOffsetX) < MASK_PLANE_SLACK ? 1 : 0;", StringComparison.Ordinal)
            && fragment.Contains("int edgeY = abs(planeOffsetY) < MASK_PLANE_SLACK ? 1 : 0;", StringComparison.Ordinal)
            && fragment.Contains("int edgeZ = abs(planeOffsetZ) < MASK_PLANE_SLACK ? 1 : 0;", StringComparison.Ordinal),
            "and records that a fragment lying in an X, Y, or Z chunk plane has two candidate cells, not one");
        c.True(fragment.Contains("if (owned && edgeX == 1) owned = vanillaOwnsCell(cellX - 1, cellY, cellZ, ownershipBand);", StringComparison.Ordinal)
            && fragment.Contains("if (owned && edgeZ == 1) owned = vanillaOwnsCell(cellX, cellY, cellZ - 1, ownershipBand);", StringComparison.Ordinal),
            "a face in a chunk plane is hidden only when BOTH cells that could hold its block are owned");
        c.True(fragment.Contains("owned = vanillaOwnsCell(cellX - 1, cellY, cellZ - 1, ownershipBand);", StringComparison.Ordinal),
            "and the chunk-corner line asks the fourth candidate too");
        c.True(fragment.Contains("if (owned && ownershipBand != 1 && edgeY == 1 && cellY > 0)", StringComparison.Ordinal)
            && fragment.Contains("owned = vanillaOwnsCell(cellX, cellY - 1, cellZ, ownershipBand);", StringComparison.Ordinal)
            && fragment.Contains("owned = vanillaOwnsCell(cellX - 1, cellY - 1, cellZ - 1, ownershipBand);", StringComparison.Ordinal),
            "a ground face on a Y chunk plane also requires the lower chunk cell (and X/Z corner combinations) to be owned, while leaving water untouched");
        // The slack absorbs interpolation slop at a plane and nothing else. Larger than a
        // quarter block would swallow the thin-cover mat, the shortest surface drawn here,
        // and start treating ordinary faces as boundaries.
        c.True(fragment.Contains("const float MASK_PLANE_SLACK = 0.03125;", StringComparison.Ordinal),
            "the plane slack stays far below the shortest surface the mesher emits");
        // Two scalars, and never the Vec2i overload: that one reaches glUniform2f, which an
        // integer uniform rejects outright, so the origin never leaves the CPU. G42.
        // Matched against the source with its whitespace collapsed, so wrapping the call
        // over two lines stays legal while dropping the cast still fails.
        string flattened = Regex.Replace(renderer, @"\s+", " ");
        c.True(flattened.Contains("prog.Uniform(\"maskSectionOriginX\", (int)", StringComparison.Ordinal)
            && flattened.Contains("prog.Uniform(\"maskSectionOriginZ\", (int)", StringComparison.Ordinal),
            "the renderer supplies that integer origin per draw");
        c.False(renderer.Contains("new Vec2i(", StringComparison.Ordinal),
            "no uniform is set through the integer-vector overload the driver rejects");

        int maskCheck = fragment.IndexOf("maskEnabled == 1", StringComparison.Ordinal);
        int shading = fragment.IndexOf("normalize(cross(", StringComparison.Ordinal);
        c.True(maskCheck > 0 && shading > 0 && maskCheck < shading,
            "ownership is decided before normals, lighting, noise, fog and output work");
        c.Eq(1, CountOccurrences(fragment, "texelFetch(readinessMask"),
            "opaque and water pass through exactly one shared ownership lookup");
        c.True(fragment.Contains("if (maskEnabled == 1)", StringComparison.Ordinal),
            "a disabled mask executes no readiness sample");
        // Water is under the mask again, which is what gives it a chunk-shaped edge rather
        // than the circle a per-pixel radius draws - but bounded outward, because ownership
        // asks whether the engine draws a CHUNK and its ground answers for that. Vanilla's
        // water can stop before its ground does, and suppressing ours inside that ring is
        // G124's dry riverbed.
        // ONE ownership test, for every band, at every distance. Water carried an outward
        // allowance for two builds - ownership barred from hiding it past a fraction of the
        // view distance - and past that fraction cached water drew straight into chunks the
        // engine was already drawing. Measured in play, twice. The allowance was a radius, and
        // a radius cannot express a chunk boundary, so it is gone rather than retuned.
        c.False(fragment.Contains("maskMaySuppress", StringComparison.Ordinal)
            || fragment.Contains("waterMaskRadius", StringComparison.Ordinal)
            || fragment.Contains("waterMaskBounded", StringComparison.Ordinal),
            "no outward allowance exempts cached water from the ownership mask");
        c.True(fragment.Contains("if (maskEnabled == 1)", StringComparison.Ordinal),
            "cached water obeys the ownership mask exactly as solid ground does");
        // Two channels of the same texel, one lookup. Red is ground's footprint, green is
        // water's - the same footprint grown by whole chunks, because ground keeps drawing
        // through the ring ownership refuses as a hole guard and water must not.
        c.True(fragment.Contains(
                "if ((ownershipBand == 1 ? ownership.g : ownership.r) > 0.5)",
                StringComparison.Ordinal),
            "water reads its own ownership channel and ground reads its own");
        c.Eq(1, CountOccurrences(fragment, "texelFetch(readinessMask"),
            "and both still come from exactly one ownership lookup");
        c.True(renderer.Contains("readinessMask.RebuildWaterFootprint(", StringComparison.Ordinal)
            && renderer.Contains("WaterFootprintDilationChunks()", StringComparison.Ordinal),
            "the renderer rebuilds water's footprint from the ground one every time it moves");
        c.False(renderer.Contains("WaterMaskRadius", StringComparison.Ordinal)
            || renderer.Contains("WaterMaskBounded", StringComparison.Ordinal),
            "and the renderer has no view-distance bound left to upload");
        // NO RADIUS. Two builds gave cached water a near cutoff measured against the camera -
        // first a share of the view distance, then an absolute distance - and both drew a
        // visible ring across every lake, because a per-pixel distance test is a circle and
        // the world contains no circles. The only near rule left is a Chebyshev count of
        // 32-block chunk columns, whose boundary can only fall on a chunk edge, and it is off
        // by default. Pinned as source text because the failure is invisible to every other
        // check here: it compiles, it runs, and it looks like a GPU effect painted on the sea.
        c.False(fragment.Contains("waterNearRadius", StringComparison.Ordinal),
            "no camera-distance cutoff survives anywhere in the water path");
        c.True(fragment.Contains(
                "max(abs(cellX - camChunkX), abs(cellZ - camChunkZ)) < waterNearChunks",
                StringComparison.Ordinal),
            "the near water rule is a chunk count, so its boundary lands on chunk edges");
        c.True(renderer.Contains("prog.Uniform(\"waterNearChunks\", waterNearChunks);", StringComparison.Ordinal),
            "and the renderer uploads it as whole chunks");
        c.Eq(0, LodNearHandoff.WaterNearChunks, "with no near rule at all by default");
        c.False(renderer.Contains("WaterNearFraction", StringComparison.Ordinal)
            || renderer.Contains("WaterNearBlocks", StringComparison.Ordinal),
            "and neither block nor view-distance form of the old cutoff survives");

        c.True(renderer.Contains("prog.Uniform(\"maskEnabled\"", StringComparison.Ordinal)
            && renderer.Contains("prog.Uniform(\"maskCapacity\"", StringComparison.Ordinal)
            && renderer.Contains("prog.BindTexture2D(\"readinessMask\"", StringComparison.Ordinal),
            "the renderer uploads the ring uniforms and binds the mask itself");
        // A healthy mask must be the only suppressor. If the radius stayed live it would
        // hide cached terrain in cells the mask still assigns to the cache.
        int handoffUniform = renderer.IndexOf("prog.Uniform(\"cacheHandoffDistance\"", StringComparison.Ordinal);
        c.True(handoffUniform > 0, "the renderer still sets the handoff distance uniform");
        string handoffAssignment = handoffUniform > 0
            ? renderer.Substring(handoffUniform, Math.Min(260, renderer.Length - handoffUniform))
            : string.Empty;
        c.True(handoffAssignment.Contains("maskOwnsPixels", StringComparison.Ordinal)
            && handoffAssignment.Contains("MaskNearFloor()", StringComparison.Ordinal),
            "a healthy mask replaces the radial handoff with its own near-field floor");

        // The floor exists to keep coarse cached geometry out of the player's face, but it
        // must never suppress terrain where vanilla has not proven it draws.
        int floorMethod = renderer.IndexOf("float MaskNearFloor()", StringComparison.Ordinal);
        c.True(floorMethod > 0, "the near floor is computed in one place");
        string floorBody = floorMethod > 0
            ? renderer.Substring(floorMethod, Math.Min(520, renderer.Length - floorMethod))
            : string.Empty;
        // The radius is a knob now, defaulting to nothing, because it also hid cached terrain
        // from a player who turned the vanilla view distance down far enough to want to look
        // at it. Whatever it is set to, it must still only ever apply where vanilla has proven
        // it draws - an unproven cell keeps its cached terrain.
        c.True(floorBody.Contains("VanillaReadinessState.VanillaReady", StringComparison.Ordinal)
            && floorBody.Contains("NearSuppressionBlocks", StringComparison.Ordinal)
            && floorBody.Contains("0f", StringComparison.Ordinal),
            "the near radius applies only while the camera's own cell is committed ready");
        c.Eq(0f, LodTerrainRenderer.MaskNearFloorDefaultBlocks,
            "and defaults to suppressing nothing at all");

        // Removing the radius must not touch the per-cell mask. The radius is one distance
        // around the camera; the mask is what hides cached terrain wherever vanilla is
        // actually drawing, which is the whole handoff and a different mechanism entirely.
        c.True(fragment.Contains("if (maskEnabled == 1)", StringComparison.Ordinal),
            "per-cell ownership still decides every fragment, independently of the radius");
        c.True(renderer.Contains("readiness.Classify(key) != VanillaSectionOwnership.VanillaOnly",
                StringComparison.Ordinal),
            "wholly owned sections are still skipped before drawing");
        // The mask became the default in 0.3.17, so the old opt-in gate is gone. What has to
        // survive is the override that lets the benchmark harness pin either path: without a
        // way to force the mask off, the radial path it is measured against is unreachable
        // and every "off" run would silently measure the mask instead.
        c.True(renderer.Contains("VINTAGEHORIZONS_CHUNK_MASK", StringComparison.Ordinal)
            && renderer.Contains("!= \"0\"", StringComparison.Ordinal),
            "the mask can still be forced off for a controlled comparison");
        c.True(renderer.Contains("DisposeReadinessMaskTexture();", StringComparison.Ordinal),
            "the mask texture is released on teardown");
    }

    static int CountOccurrences(string text, string needle)
    {
        int count = 0;
        for (int i = text.IndexOf(needle, StringComparison.Ordinal); i >= 0;
             i = text.IndexOf(needle, i + needle.Length, StringComparison.Ordinal))
            count++;
        return count;
    }

    /// <summary>
    /// The benchmark runner's readiness gate reads one log line that the renderer formats.
    /// A rename on either side would leave the gate matching nothing, which is only
    /// discovered after a ten-minute game run, so the two are matched here instead: the
    /// renderer's interpolated literal is rendered with sample values and must satisfy the
    /// runner's own pattern. PowerShell uses this exact regex engine.
    /// </summary>
    static void ReadinessTelemetryContract(Check c)
    {
        string renderer = File.ReadAllText(Path.Combine(
            GameAssemblies.RepoRoot, "VintageHorizons", "src", "Render", "LodTerrainRenderer.cs"));
        string runner = File.ReadAllText(Path.Combine(
            GameAssemblies.RepoRoot, "scripts", "bench-windows.ps1"));

        c.True(runner.Contains("RequireReadinessConvergence", StringComparison.Ordinal),
            "the benchmark runner exposes the readiness convergence gate");

        Match describe = Regex.Match(renderer,
            @"public string DescribeReadiness\(\).*?(?<statement>return \$""shadow .*?;)",
            RegexOptions.Singleline);
        c.True(describe.Success, "the renderer still formats a readiness line to parse");
        if (!describe.Success) return;

        var line = new StringBuilder();
        foreach (Match part in Regex.Matches(describe.Groups["statement"].Value, @"\$""(?<text>[^""]*)"""))
            line.Append(part.Groups["text"].Value);
        // Holes formatted to one decimal print a fractional number; the rest are counts.
        string sample = Regex.Replace(line.ToString(), @"\{[^{}]*\}",
            m => m.Value.Contains(":0.0", StringComparison.Ordinal) ? "342.3" : "7");
        c.False(sample.Contains('{'), "every readiness hole was substituted with a sample value");

        Match pattern = Regex.Match(runner,
            @"\$shadowPattern =(?<parts>(?:\s*'[^']*'\s*\+?)+)");
        c.True(pattern.Success, "the runner still declares its readiness pattern");
        if (!pattern.Success) return;

        var expression = new StringBuilder();
        foreach (Match part in Regex.Matches(pattern.Groups["parts"].Value, @"'(?<text>[^']*)'"))
            expression.Append(part.Groups["text"].Value);

        Match parsed = Regex.Match("  vanilla readiness: " + sample, expression.ToString());
        c.True(parsed.Success, "the runner's readiness pattern matches the renderer's own line");
        if (!parsed.Success) return;
        foreach (string group in new[] { "ready", "unknown", "age", "probes", "errors", "dropped" })
            c.True(parsed.Groups[group].Success && parsed.Groups[group].Value.Length > 0,
                $"the readiness gate can read its {group} value");
    }

    /// <summary>
    /// scripts/package.sh names the release zip from modinfo.json, while the assembly
    /// identity comes from the csproj. Drift between them ships an artifact whose filename
    /// disagrees with the version the game reports.
    /// </summary>
    static void VersionAgreement(Check c)
    {
        CheckPair(c, "VintageHorizons", Path.Combine("VintageHorizons", "VintageHorizons.csproj"),
            Path.Combine("VintageHorizons", "modinfo.json"));
        CheckPair(c, "VintageHorizonsBench",
            Path.Combine("bench", "VintageHorizonsBench", "VintageHorizonsBench.csproj"),
            Path.Combine("bench", "VintageHorizonsBench", "modinfo.json"));
    }

    static void CheckPair(Check c, string label, string csprojRel, string modinfoRel)
    {
        string csproj = Path.Combine(GameAssemblies.RepoRoot, csprojRel);
        string modinfo = Path.Combine(GameAssemblies.RepoRoot, modinfoRel);

        if (!File.Exists(csproj) || !File.Exists(modinfo))
        {
            c.True(false, $"{label}: both csproj and modinfo.json exist");
            return;
        }

        Match fromCsproj = Regex.Match(File.ReadAllText(csproj), @"<Version>([^<]+)</Version>");
        Match fromModinfo = Regex.Match(File.ReadAllText(modinfo), @"""version""\s*:\s*""([^""]+)""");

        c.True(fromCsproj.Success, $"{label}: csproj declares a Version");
        c.True(fromModinfo.Success, $"{label}: modinfo.json declares a version");

        if (fromCsproj.Success && fromModinfo.Success)
        {
            c.Eq(fromCsproj.Groups[1].Value, fromModinfo.Groups[1].Value,
                $"{label}: csproj Version matches modinfo.json version");
        }
    }

    /// <summary>
    /// The old every-200-sections progress notification ran inside the 50 ms owning-thread
    /// assist callback. The synchronous logger reproduced multi-millisecond service tails;
    /// cumulative progress already belongs to the stats callback and /dlserver.
    /// </summary>
    static void AssistServeLoopDoesNotLogProgress(Check c)
    {
        string path = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src", "Net",
            "LodAssistServerSystem.cs");
        string source = File.ReadAllText(path);
        int start = source.IndexOf("void AdmitPending(", StringComparison.Ordinal);
        int end = start < 0 ? -1 : source.IndexOf("LodAssistBlobReader? EnsureBlobReader(",
            start, StringComparison.Ordinal);

        c.True(start >= 0 && end > start, "the assist admission method is found for static inspection");
        if (start >= 0 && end > start)
        {
            string admission = source[start..end];
            c.False(admission.Contains("Mod.Logger.", StringComparison.Ordinal),
                "the 50 ms assist admission loop contains no synchronous logger call");
        }
    }

    /// <summary>
    /// Two commands registered under one name throw at the second registration, and the
    /// throw aborts StartClientSide part-way: every command declared after the collision
    /// silently does not exist, and the mod reports as a failed system while still
    /// running. The compiler cannot see it because the names are strings, and the game
    /// only says so in a log line nobody reads during a playtest.
    /// </summary>
    static void ChatCommandNamesAreUnique(Check c)
    {
        string src = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src");
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        var duplicates = new List<string>();

        foreach (string path in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(GameAssemblies.RepoRoot, path);
            foreach (Match m in Regex.Matches(File.ReadAllText(path),
                @"ChatCommands\s*\.\s*Create\s*\(\s*""(?<name>[^""]+)"""))
            {
                string name = m.Groups["name"].Value;
                if (seen.TryGetValue(name, out string? first)) duplicates.Add($"{name} in {first} and {rel}");
                else seen[name] = rel;
            }
        }

        c.True(seen.Count > 0, "found chat command registrations to scan");
        c.SeqEq(Array.Empty<string>(), duplicates,
            $"all {seen.Count} chat command names are registered exactly once");

        // Vintage Story parses chat replies and /help descriptions as VTML wrapped in <font>...</font>:
        // raw angle brackets (<name>, bare >) wedge subsequent chat redraws (caught live on .dlset).
        // Assemble constant string concatenations ("a" + "b") across all command/helper sources
        // (excluding GLSL/SQL/plain-text GUI/log-only calls) and validate every string containing
        // angle brackets through Vintage Story's real VtmlParser.
        var vtmlViolations = new List<string>();
        var nonChatFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "VanillaShadowShaderPatcher.cs",
            "CloudLightningShaderPatcher.cs",
            "LodGpuRuntimeProbe.cs",
            "LodHzbClassifier.cs",
            "LodStore.cs",
            "LodAssistBlobReader.cs",
            "LodSilhouetteStore.cs",
        };
        foreach (string allowed in nonChatFiles)
        {
            c.True(Directory.EnumerateFiles(src, allowed, SearchOption.AllDirectories).Any(),
                $"VTML allowlist entry {allowed} exists in VintageHorizons/src");
        }
        foreach (string path in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            string file = Path.GetFileName(path);
            if (nonChatFiles.Contains(file)) continue;
            string rel = Path.GetRelativePath(GameAssemblies.RepoRoot, path);
            string text = File.ReadAllText(path);
            foreach (var (line, assembled, isLogOrSql) in ExtractAssembledCSharpStrings(text))
            {
                if (isLogOrSql) continue;
                if (!assembled.Contains('<') && !assembled.Contains('>')) continue;
                string? err = CheckVtmlInChatWrapper(assembled);
                if (err != null)
                    vtmlViolations.Add($"{rel}:{line}: {err} ({assembled})");
            }
        }
        c.SeqEq(Array.Empty<string>(), vtmlViolations,
            "all assembled chat/command/helper/tooltip strings tokenize cleanly as VTML");

        string setCommandSource = File.ReadAllText(Path.Combine(src, "VintageHorizonsModSystem.SetCommand.cs"));
        c.True(setCommandSource.Contains("TextCommandResult.Error(FormatUnknownSettingError(name))", StringComparison.Ordinal)
            && setCommandSource.Contains("TextCommandResult.Error(FormatRefusedSettingError(refused, about))", StringComparison.Ordinal),
            ".dlset handler routes unknown-setting and refused-value errors through its VTML-escaping formatters");
        string modSystemSource = File.ReadAllText(Path.Combine(src, "VintageHorizonsModSystem.cs"));
        c.True(modSystemSource.Contains("no tab called '\" + EscapeChatVtml(name)", StringComparison.Ordinal)
            && modSystemSource.Contains("no block called '{EscapeChatVtml(code)}'", StringComparison.Ordinal),
            ".dlconfig and .dltint escape echoed user arguments before returning chat errors");

        string[] dynamicReplies =
        [
            "[Landscapes] wrote 65 settings to client-main.log. Use .dlset [name] to inspect one, or .dlset [name] [value] to change it.",
            VintageHorizonsModSystem.FormatUnknownSettingError("<name>"),
            VintageHorizonsModSystem.FormatUnknownSettingError("&lt;foo>"),
            VintageHorizonsModSystem.FormatRefusedSettingError("expected <0-1> or > 0", "Far Clouds (clouds): on/off"),
            "[Landscapes] Balanced preset chosen. Change it any time in Settings &gt; Landscapes or with .dlconfig.",
            "The look, also on Developer &gt; Clouds: shadowdepth 0-1",
        ];
        var dynamicErrors = new List<string>();
        foreach (string reply in dynamicReplies)
        {
            if (CheckVtmlInChatWrapper(reply) is { } err)
                dynamicErrors.Add($"{err} ({reply})");
        }
        c.SeqEq(Array.Empty<string>(), dynamicErrors,
            "production .dlset error formatters and escaped chat replies tokenize cleanly as VTML");
        c.True(CheckVtmlInChatWrapper("use .dlset <name> <value>") != null,
            "the VTML tokenizer guard rejects unclosed angle-bracket placeholders");
        c.True(CheckVtmlInChatWrapper("Settings > Landscapes") != null,
            "the VTML tokenizer guard rejects bare closing angle brackets");
        var splitSample = ExtractAssembledCSharpStrings("string s = \"<font>Settings\" + \" Landscapes</font>\";");
        c.True(splitSample.Count == 1 && CheckVtmlInChatWrapper(splitSample[0].Text) == null,
            "the VTML guard joins split string concatenations before tokenizing");
        var groupedSample = ExtractAssembledCSharpStrings("string s = (\"<font>Settings\" + \" Landscapes\") + \"</font>\";");
        c.True(groupedSample.Count == 1 && CheckVtmlInChatWrapper(groupedSample[0].Text) == null,
            "the VTML guard joins parenthesized string concatenations before tokenizing");
    }

    static List<(int Line, string Text, bool IsLogOrSql)> ExtractAssembledCSharpStrings(string src)
    {
        var results = new List<(int Line, string Text, bool IsLogOrSql)>();
        int line = 1;
        int i = 0;
        while (i < src.Length)
        {
            char ch = src[i];
            if (ch == '\n') { line++; i++; continue; }
            if (ch == '/' && i + 1 < src.Length && src[i + 1] == '/')
            {
                while (i < src.Length && src[i] != '\n') i++;
                continue;
            }
            if (ch == '/' && i + 1 < src.Length && src[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < src.Length && !(src[i] == '*' && src[i + 1] == '/'))
                {
                    if (src[i] == '\n') line++;
                    i++;
                }
                i = Math.Min(src.Length, i + 2);
                continue;
            }
            if (ch == '\'')
            {
                i++;
                while (i < src.Length)
                {
                    if (src[i] == '\\') { i += 2; continue; }
                    if (src[i] == '\n') line++;
                    if (src[i] == '\'') { i++; break; }
                    i++;
                }
                continue;
            }
            if (ch != '"') { i++; continue; }

            int startLine = line;
            bool isLogOrSql = PrecedingCallIsLogOrSql(src, i);
            var combined = new System.Text.StringBuilder();
            while (true)
            {
                string part = ReadCSharpStringLiteral(src, ref i, ref line);
                combined.Append(part);
                int j = i;
                int tempLine = line;
                SkipWhitespaceAndComments(src, ref j, ref tempLine);
                // Allow closing parentheses wrapping a grouped concatenation like ("a" + "b") + "c".
                while (j < src.Length && src[j] == ')')
                {
                    j++;
                    SkipWhitespaceAndComments(src, ref j, ref tempLine);
                }
                if (j < src.Length && src[j] == '+')
                {
                    j++;
                    SkipWhitespaceAndComments(src, ref j, ref tempLine);
                    while (j < src.Length && src[j] == '(')
                    {
                        j++;
                        SkipWhitespaceAndComments(src, ref j, ref tempLine);
                    }
                    // Allow $"...", @"...", $@"...", @$"..."
                    int k = j;
                    if (k < src.Length && (src[k] == '$' || src[k] == '@')) k++;
                    if (k < src.Length && (src[k] == '$' || src[k] == '@') && src[k] != src[j]) k++;
                    if (k < src.Length && src[k] == '"')
                    {
                        i = k;
                        line = tempLine;
                        continue;
                    }
                }
                break;
            }
            results.Add((startLine, combined.ToString(), isLogOrSql));
        }
        return results;
    }

    static bool PrecedingCallIsLogOrSql(string src, int quoteIndex)
    {
        int start = Math.Max(0, quoteIndex - 160);
        string prefix = src.Substring(start, quoteIndex - start);
        int stmtBoundary = Math.Max(prefix.LastIndexOf(';'), prefix.LastIndexOf('{'));
        if (stmtBoundary >= 0) prefix = prefix.Substring(stmtBoundary + 1);
        return prefix.Contains("Logger.", StringComparison.Ordinal)
            || prefix.Contains("CommandText", StringComparison.Ordinal)
            || prefix.Contains("LogImpl", StringComparison.Ordinal)
            || prefix.Contains("Console.Write", StringComparison.Ordinal)
            || prefix.EndsWith(".Replace(", StringComparison.Ordinal);
    }

    static void SkipWhitespaceAndComments(string src, ref int i, ref int line)
    {
        while (i < src.Length)
        {
            char ch = src[i];
            if (ch == '\n') { line++; i++; }
            else if (char.IsWhiteSpace(ch)) { i++; }
            else if (ch == '/' && i + 1 < src.Length && src[i + 1] == '/')
            {
                while (i < src.Length && src[i] != '\n') i++;
            }
            else if (ch == '/' && i + 1 < src.Length && src[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < src.Length && !(src[i] == '*' && src[i + 1] == '/'))
                {
                    if (src[i] == '\n') line++;
                    i++;
                }
                i = Math.Min(src.Length, i + 2);
            }
            else break;
        }
    }

    static string ReadCSharpStringLiteral(string src, ref int i, ref int line)
    {
        bool interp = (i > 0 && src[i - 1] == '$')
            || (i > 1 && src[i - 1] == '@' && src[i - 2] == '$');
        bool verbatim = (i > 0 && src[i - 1] == '@')
            || (i > 1 && src[i - 1] == '$' && src[i - 2] == '@');
        // Handle raw string literals ("""...""") by skipping safely.
        if (!verbatim && i + 2 < src.Length && src[i + 1] == '"' && src[i + 2] == '"')
        {
            int quotes = 0;
            while (i < src.Length && src[i] == '"') { quotes++; i++; }
            int closeRun = 0;
            while (i < src.Length)
            {
                if (src[i] == '\n') line++;
                if (src[i] == '"') { closeRun++; if (closeRun == quotes) { i++; break; } }
                else closeRun = 0;
                i++;
            }
            return "";
        }
        var sb = new System.Text.StringBuilder();
        int braceDepth = 0;
        bool inInnerString = false;
        bool innerEscaped = false;
        i++; // skip opening quote
        for (; i < src.Length; i++)
        {
            char ch = src[i];
            if (ch == '\n') line++;
            if (interp && braceDepth > 0)
            {
                if (inInnerString)
                {
                    if (innerEscaped) innerEscaped = false;
                    else if (ch == '\\') innerEscaped = true;
                    else if (ch == '"') inInnerString = false;
                }
                else if (ch == '"') inInnerString = true;
                else if (ch == '{') braceDepth++;
                else if (ch == '}') braceDepth--;
                continue;
            }
            if (verbatim)
            {
                if (ch == '"')
                {
                    if (i + 1 < src.Length && src[i + 1] == '"') { sb.Append('"'); i++; continue; }
                    i++;
                    break;
                }
                if (interp && ch == '{')
                {
                    if (i + 1 < src.Length && src[i + 1] == '{') { sb.Append('{'); i++; continue; }
                    braceDepth = 1;
                    continue;
                }
                sb.Append(ch);
            }
            else
            {
                if (ch == '\\' && i + 1 < src.Length)
                {
                    char next = src[++i];
                    if (next == '\n') line++;
                    sb.Append(next == 'n' ? '\n' : next);
                    continue;
                }
                if (ch == '"') { i++; break; }
                if (interp && ch == '{')
                {
                    if (i + 1 < src.Length && src[i + 1] == '{') { sb.Append('{'); i++; continue; }
                    braceDepth = 1;
                    continue;
                }
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    internal static string? CheckVtmlInChatWrapper(string text)
    {
        var logger = new VtmlCaptureLogger();
        Vintagestory.API.Common.VtmlParser.Tokenize(logger, "<font>" + text + "</font>");
        return logger.FirstError;
    }

    sealed class VtmlCaptureLogger : Vintagestory.API.Common.LoggerBase
    {
        public string? FirstError { get; private set; }
        protected override void LogImpl(Vintagestory.API.Common.EnumLogType logType, string message, params object[] args)
        {
            if (FirstError == null && (logType == Vintagestory.API.Common.EnumLogType.Error
                || logType == Vintagestory.API.Common.EnumLogType.Warning
                || logType == Vintagestory.API.Common.EnumLogType.Fatal))
            {
                FirstError = args.Length > 0 ? string.Format(message, args) : message;
            }
        }
    }

    static void ConfigDialogWiring(Check c)
    {
        string src = Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "src");
        string mod = File.ReadAllText(Path.Combine(src, "VintageHorizonsModSystem.cs"));
        string dialog = File.ReadAllText(Path.Combine(src, "Gui", "VintageHorizonsConfigDialog.cs"));
        string scale = File.ReadAllText(Path.Combine(src, "Gui", "LodThresholdScaleElement.cs"));
        string settings = File.ReadAllText(Path.Combine(
            src, "Gui", "VintageHorizonsSettingsIntegration.cs"));
        string renderer = File.ReadAllText(Path.Combine(src, "Render", "LodTerrainRenderer.cs"));

        c.True(mod.Contains("ChatCommands.Create(\"dlconfig\")", StringComparison.Ordinal),
            "the player-facing config command remains registered");
        c.True(dialog.Contains("new LodThresholdScaleElement", StringComparison.Ordinal),
            "the config window uses one shared multi-marker LOD scale");
        c.True(scale.Contains("LevelColors", StringComparison.Ordinal)
            && scale.Contains("LodThresholdScaleLayout.VisibleBand(", StringComparison.Ordinal)
            && scale.Contains("$\"L{i}\"", StringComparison.Ordinal),
            "the distance map shades and labels all seven LOD bands");
        c.True(scale.Contains("vanillaViewDistance", StringComparison.Ordinal)
            && scale.Contains("Vanilla {vanillaViewDistance.ToString(\"N0\", CultureInfo.InvariantCulture)}", StringComparison.Ordinal)
            && mod.Contains("ClientSettings.ViewDistance = value;", StringComparison.Ordinal)
            && mod.Contains("GraphicsPreset.Custom.PresetId", StringComparison.Ordinal),
            "the scale adjusts the real vanilla render distance and marks its preset Custom");
        c.True(scale.Contains("if (vanillaChanged) onVanillaChanged(vanillaViewDistance);",
                StringComparison.Ordinal),
            "the vanilla setting commits once on mouse-up, like the game's own slider");

        c.Near(0, LodThresholdScaleLayout.FractionFor(
            LodThresholdScaleLayout.MinScaleDistance), 1e-6,
            "the expanded distance map starts at its documented near endpoint");
        c.Near(1, LodThresholdScaleLayout.FractionFor(LodWorld.MaxLevelThreshold), 1e-6,
            "the expanded distance map reaches the far endpoint");
        int[] mapThresholds = { 256, 512, 1024, 2048, 4096, 8192 };
        float previousEnd = 0;
        for (int level = 0; level <= LodWorld.MaxLevel; level++)
        {
            (float start, float end) = LodThresholdScaleLayout.Band(mapThresholds, level);
            c.Near(previousEnd, start, 1e-6, $"LOD map band L{level} begins at the prior edge");
            c.True(end >= start, $"LOD map band L{level} has non-negative width");
            previousEnd = end;
        }
        c.Near(1, previousEnd, 1e-6, "the LOD bands cover the entire distance map");
        (float l0Start, float l0End) = LodThresholdScaleLayout.VisibleBand(
            mapThresholds, 0, 128);
        c.Near(LodThresholdScaleLayout.FractionFor(128), l0Start, 1e-6,
            "the visible L0 band starts at the vanilla edge");
        c.Near(LodThresholdScaleLayout.FractionFor(256), l0End, 1e-6,
            "and still ends at the L1 marker");
        (float hiddenStart, float hiddenEnd) = LodThresholdScaleLayout.VisibleBand(
            mapThresholds, 0, 512);
        c.Near(hiddenStart, hiddenEnd, 1e-6,
            "L0 is empty rather than overlapping vanilla when its threshold falls inside it");
        c.Eq(32, LodThresholdScaleLayout.MinVanillaDistance,
            "the mirrored vanilla slider starts at 32 blocks");
        c.Eq(1536, LodThresholdScaleLayout.MaxVanillaDistance,
            "and stops at the game's 1,536-block maximum");
        c.Eq(32, LodThresholdScaleLayout.VanillaDistanceStep,
            "with the same 32-block increment as the Graphics page");
        c.Eq(192, LodThresholdScaleLayout.SnapVanillaDistance(201),
            "a dragged vanilla marker snaps to that increment");
        c.True(scale.Contains("LevelColors[i + 1].Border", StringComparison.Ordinal)
                && scale.Contains("LevelColors[level].Fill", StringComparison.Ordinal),
            "each L1-L6 handle border uses the exact palette entry of the region to its right");
        c.True(dialog.Contains("AddButton(\"Defaults\"", StringComparison.Ordinal)
            && dialog.Contains("AddButton(\"Save\"", StringComparison.Ordinal)
            && dialog.Contains("AddButton(\"Cancel\"", StringComparison.Ordinal),
            "the config window retains Defaults, Save and Cancel actions");
        c.True(scale.Contains("values[dragging - 1] + LodWorld.ThresholdStepBlocks", StringComparison.Ordinal)
            && scale.Contains("values[dragging + 1] - LodWorld.ThresholdStepBlocks", StringComparison.Ordinal),
            "each LOD marker remains constrained by both neighbours");
        c.True(LodThresholdScaleElement.MarkerTextFor(0, 928) == "L1 928"
                && LodThresholdScaleElement.MarkerTextFor(4, 2560) == "L5 2,560"
                && scale.Contains("MarkerText(index), CairoFont.WhiteDetailText()", StringComparison.Ordinal)
                && !scale.Contains("WhiteDetailText().WithFontSize(12)", StringComparison.Ordinal)
                && scale.Contains("iconSize, iconSize, 0, RainIconColor", StringComparison.Ordinal)
                && scale.Contains("Render2DLoadedTexture(label, labelX", StringComparison.Ordinal),
            "every threshold handle uses the same uniform comma-formatted font and explicit blue rain icon color");
        c.True(scale.Contains("const int MaxDrawDistance = 32768", StringComparison.Ordinal)
            && scale.Contains("const int DrawDistanceStep = 128", StringComparison.Ordinal)
            && dialog.Contains("MaxDrawDistance = LodThresholdScaleLayout.MaxDrawDistance", StringComparison.Ordinal),
            "the cached draw-distance slider stops at 32,768, in 128-block increments past its fine range");
        // Defaults has to restore what a fresh install actually draws. They were different
        // numbers - the button said 32,768 while a new config said unlimited - so pressing it
        // changed the setting rather than resetting it.
        // Both are the Quality preset since 2026-10-19 (owner: players should see what the mod
        // can do).
        c.True(dialog.Contains("pendingFarCap = LodPreset.Quality.DrawDistance;", StringComparison.Ordinal)
            && new VintageHorizonsConfig().FarViewDistanceCap == LodPreset.Quality.DrawDistance
            && LodPreset.Quality.DrawDistance == 8192,
            "a new install and the Defaults button agree on Quality's 8,192-block cached draw distance");
        c.True(dialog.Contains("ToString(\"N0\", CultureInfo.InvariantCulture)", StringComparison.Ordinal),
            "the config window displays full block values instead of abbreviated thousands");
        // Every optional visual feature has to survive a restart, which means it has to exist
        // at four points at once: the settings value, a config field of the same name, the
        // write that puts it on disk, and the startup read that puts it back in the renderer.
        // Miss any one and the window appears to work while the choice quietly resets - which
        // is exactly what these settings were before they were saved at all.
        string visuals = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot,
            "VintageHorizons", "src", "Gui", "LodVisualSettings.cs"));
        string[] settingNames =
        {
            "BlendPipeline", "SeamBand", "BlockTextures", "ClimateTint",
            "ClimateTintRange", "LeafSeasonColours", "HalfBlockTerrain", "WaterEffects",
            "DistantAntiAliasing", "PlantTextures",
        };
        foreach (string name in settingNames)
        {
            c.True(visuals.Contains(name, StringComparison.Ordinal),
                $"LodVisualSettings carries {name}");
            c.True(mod.Contains($"public bool {name} = true", StringComparison.Ordinal)
                || mod.Contains($"public float {name} = ", StringComparison.Ordinal),
                $"the config file remembers {name}, defaulting to the established look");
            c.True(mod.Contains($"config.{name} = v.{name};", StringComparison.Ordinal),
                $"and WriteVisualSettings puts {name} on disk");
            c.True(mod.Contains($"{name}: config.{name}", StringComparison.Ordinal)
                || mod.Contains($"{name}: Math.Max(0f, config.{name})", StringComparison.Ordinal),
                $"and reads {name} back out of it");
        }
        c.True(mod.Contains("ApplyVisualSettings(ConfiguredVisualSettings());",
                StringComparison.Ordinal),
            "the saved visual settings reach the renderer before the first frame");
        c.True(mod.Contains("WriteVisualSettings(CurrentVisualSettings());",
                StringComparison.Ordinal),
            "and SaveConfig writes what the renderer is actually doing, not a stale copy");

        // The window has to offer them, or none of the above is reachable without commands.
        foreach (string key in new[]
        {
            "seam-blending", "climate-tint", "climate-range", "leaf-season",
            "half-blocks", "water-effects", "distant-aa",
        })
        {
            c.True(dialog.Contains($"\"{key}\"", StringComparison.Ordinal),
                $"the settings window has a row for {key}");
        }
        c.True(dialog.Contains("AddGridToggle(composer, column, line, row.Key, row.Title, row.Cost, row.Tip, on => OnVisualChanged(row, on));",
                StringComparison.Ordinal),
            "each visual row is a switch bound to its own row rather than a hand-written pair");
        c.True(dialog.Contains("LodPreset.All.Select(preset => preset.Name).Append(\"Custom\")", StringComparison.Ordinal)
            && LodPreset.All.Select(preset => preset.Name).SequenceEqual(new[] { "Performance", "Balanced", "Quality", "Max" }),
            "and the four presets are offered");
        c.True(LodPreset.Performance.DrawDistance == 2048 && LodPreset.Balanced.DrawDistance == 8192
                && LodPreset.Quality.DrawDistance == 8192,
            "each preset carries its cached draw distance (owner, 2026-10-19; Balanced 8,192 from 2026-11-03)");
        c.True(LodVisualSettings.Balanced.LeafSeasonColours && LodVisualSettings.Balanced.ClimateTint
                && LodVisualSettings.Balanced.BlendPipeline
                && LodVisualSettings.Balanced.BandReach == LodVisualSettings.BalancedBandReach,
            "Balanced keeps biome and tree colours and blends the seam over a third of level 0 (owner, 2026-11-03)");
        LodSilhouetteSettings farseer = LodSilhouetteSettings.Default;
        VintageHorizons.Render.CloudLook look = VintageHorizons.Render.CloudLook.Default;
        c.True(LodPreset.All.All(preset => LodPreset.Matching(preset.Visuals, preset.DrawDistance,
                    preset.ApplyTo(farseer), true, preset.TargetPixels, preset.Clouds, preset.Rain,
                    preset.ApplyTo(look)) == preset)
                && LodPreset.Matching(LodPreset.Quality.Visuals, 4096, LodPreset.Quality.ApplyTo(farseer),
                    true, LodPreset.Quality.TargetPixels, true, true, look) == null
                && LodPreset.Matching(LodPreset.Quality.Visuals, 8192, LodPreset.Quality.ApplyTo(farseer),
                    false, LodPreset.Quality.TargetPixels, true, true, look) == null,
            "a preset reads back as itself; a dragged draw distance or Automatic off reads as Custom");
        // Owner, 2026-11-23 (0.5.3-dev.101): presets set clouds, rain and shadows.
        c.True(!LodPreset.Performance.Clouds && !LodPreset.Performance.Rain && !LodPreset.Performance.Shadows
                && LodPreset.Balanced.Clouds && !LodPreset.Balanced.Rain && LodPreset.Balanced.Shadows
                && LodPreset.Balanced.SmallShadows == 0f
                && LodPreset.Quality is { Clouds: true, Rain: true, Shadows: true }
                && LodPreset.Max is { Clouds: true, Rain: true, Shadows: true }
                && LodPreset.Quality.SmallShadows == look.SmallShadows && LodPreset.Max.SmallShadows == look.SmallShadows,
            "Performance has no clouds, rain or shadows; Balanced clouds and large shadows only; Quality and Max all");
        c.True(LodPreset.Matching(LodPreset.Quality.Visuals, 8192, LodPreset.Quality.ApplyTo(farseer), true,
                    LodPreset.Quality.TargetPixels, true, false, look) == null
                && LodPreset.Matching(LodPreset.Quality.Visuals, 8192, LodPreset.Quality.ApplyTo(farseer), true,
                    LodPreset.Quality.TargetPixels, true, true, look with { Shadows = false }) == null
                && LodPreset.Matching(LodPreset.Balanced.Visuals, 8192, LodPreset.Balanced.ApplyTo(farseer), true,
                    LodPreset.Balanced.TargetPixels, true, true, LodPreset.Balanced.ApplyTo(look)) == null
                && LodPreset.Matching(LodPreset.Performance.Visuals, 2048, LodPreset.Performance.ApplyTo(farseer), true,
                    LodPreset.Performance.TargetPixels, false, true, LodPreset.Performance.ApplyTo(look)) == LodPreset.Performance,
            "rain or shadows off Quality reads as Custom, Balanced with rain too; rain left on with clouds off still is Performance");
        c.True(LodPreset.Performance.ApplyTo(look with { SmallShadows = 0.3f }).SmallShadows == 0.3f
                && LodPreset.Balanced.ApplyTo(look).SmallShadows == 0f && !LodPreset.Performance.ApplyTo(look).Shadows
                && (look with { Shadows = false }).TerrainShadowsInForce == 0f && look.TerrainShadowsInForce == look.TerrainShadows,
            "a preset sets the shadow switch and small shadows' share; Shadows off draws none and keeps the dial");
        c.True(LodPreset.Quality.TargetPixels == LodAutoThresholds.DefaultTargetPixels
                && LodPreset.Balanced.TargetPixels == 2f && LodPreset.Performance.TargetPixels == 3f,
            "presets hand LOD levels over at 1.5, 2 and 3 px on screen (owner, 2026-10-19)");
        c.True(dialog.Replace("\r\n", "\n").Contains("pendingAutomatic = true;\n        pendingTargetPixels = preset.TargetPixels;", StringComparison.Ordinal)
                && dialog.Contains("\"detail-target\"", StringComparison.Ordinal),
            "a preset turns Automatic on and sets the target, which Developer also offers as a slider");

        // The explanations live on hover. Printing them under the titles was tried and does not
        // fit: a medium-weight title is taller than the box it is given, so every row overran
        // the two lines beneath it and the window read as a wall. That build also had tabs whose
        // strip clipped the labels to "Det" and "Visual fe", and the window went to one page.
        // Tabs came back in 0.4.60 for anti-aliasing sliders: a tab is as wide as its label, and
        // the strip sits above the window. Anti-Aliasing and Farseer folded into Developer and
        // General in 0.4.166 (owner).
        c.True(dialog.Contains("AddHorizontalTabs(", StringComparison.Ordinal)
                && dialog.Contains("_ => \"General\"", StringComparison.Ordinal)
                && dialog.Contains("GenerateTab => \"Generate\"", StringComparison.Ordinal)
                && dialog.Contains("DeveloperTab => \"Developer\"", StringComparison.Ordinal)
                && !dialog.Contains("PerformanceTab", StringComparison.Ordinal),
            "the settings window has General, Generate and Developer tabs");
        c.True(dialog.Contains("OnWorldGenPrepare", StringComparison.Ordinal)
                && dialog.Contains("OnWorldGenConfirm", StringComparison.Ordinal)
                && dialog.Contains("OnWorldGenPause", StringComparison.Ordinal)
                && dialog.Contains("OnWorldGenResume", StringComparison.Ordinal)
                && dialog.Contains("OnWorldGenStop", StringComparison.Ordinal),
            "the Generate page exposes prepare/confirm and complete job controls");
        c.True(dialog.Contains("controlserver permission is required", StringComparison.Ordinal)
                && dialog.Contains("This permanently adds terrain to the savegame", StringComparison.Ordinal),
            "the Generate page states its permission boundary and permanent-save warning");
        c.True(dialog.Contains("\"Open Live Controls + Unpause\"", StringComparison.Ordinal)
                && mod.Contains("dialog.GetType().Name == \"GuiDialogEscapeMenu\") dialog.TryClose();", StringComparison.Ordinal)
                && dialog.Contains("capi.IsSinglePlayer, capi.IsGamePaused", StringComparison.Ordinal)
                && dialog.Contains("worldGen.OpenLive", StringComparison.Ordinal),
            "paused singleplayer Settings hands generation to a live non-pausing window");
        c.True(dialog.Contains("LastWorldGenControlError", StringComparison.Ordinal),
            "a passive status poll cannot erase the Generate page's last control refusal");
        c.True(mod.Contains("assist?.PumpWorldGen();", StringComparison.Ordinal)
                && dialog.Contains("WorldGenStatusChanged += OnWorldGenStatus", StringComparison.Ordinal)
                && dialog.Contains("WorldGenStatusChanged -= OnWorldGenStatus", StringComparison.Ordinal),
            "network-thread generation status reaches the live page and the session unsubscribes");
        c.True(dialog.Contains("AddTip(composer, row.Tip", StringComparison.Ordinal),
            "and each feature explains itself on hover");
        c.True(dialog.Contains("composer.AddToggleButton(PresetNames[i], font, on => OnPresetButton(index), bounds,", StringComparison.Ordinal),
            "the presets are a row of buttons, the current combination lit (owner, 2026-11-03)");
        c.True(dialog.Contains("composer.AddStaticText(\"Cost\", CairoFont.WhiteDetailText()",
                StringComparison.Ordinal)
            && dialog.Contains("ElementBounds.Fixed(VintageHorizonsConfigLayout.GridCostX(column),", StringComparison.Ordinal)
            && dialog.Contains("VintageHorizonsConfigLayout.VisualRowsY - 18",
                StringComparison.Ordinal),
            "the per-row cost words carry a column heading over the same box they use");

        double featureBottom = VintageHorizonsConfigLayout.GridRowY(VintageHorizonsConfigLayout.GridRows - 1) + 32;
        c.True(featureBottom < VintageHorizonsConfigLayout.ButtonY,
            "all visual rows finish above the action buttons");
        c.True(VintageHorizonsConfigLayout.ShowTaaY + 32
                < VintageHorizonsConfigLayout.ButtonY,
            "the anti-aliasing tint switch finishes above the action buttons");
        c.True(VintageHorizonsConfigLayout.DialSliderX
                - VintageHorizonsConfigLayout.Margin - 12 >= 280
            && dialog.Contains("row.Title, CairoFont.WhiteSmallishText()", StringComparison.Ordinal),
            "long anti-aliasing labels get a wide single-line smallish-text column");
        c.True(VintageHorizonsConfigLayout.ScaleHeight
                    >= LodThresholdScaleElement.BandOffsetY + LodThresholdScaleElement.BottomDistanceLabelOffsetY + 22
                && VintageHorizonsConfigLayout.ScaleY + VintageHorizonsConfigLayout.ScaleHeight
                    <= VintageHorizonsConfigLayout.RuleY,
            "the distance map holds its lanes down to the Farseer box and finishes above the rule");

        c.True(settings.Contains(
                "internal const string HarmonyId = \"dodenslandscapes.settingstab\"",
                StringComparison.Ordinal)
            && settings.Contains(
                "internal const string PageCode = \"dodenslandscapes\"",
                StringComparison.Ordinal)
            && settings.Contains("AddToggleButton(\"Landscapes\"", StringComparison.Ordinal),
            "the in-world vanilla Settings header carries a dedicated Landscapes tab");
        c.True(settings.Contains("onMainscreen", StringComparison.Ordinal)
            && settings.Contains("if ((bool)(mainScreenField?.GetValue(settings) ?? true)) return;",
                StringComparison.Ordinal),
            "the added Settings tab is limited to an active game");
        c.True(settings.Contains("EnqueueMainThreadTask", StringComparison.Ordinal)
            && settings.Contains("ComposeEmbedded(composer)", StringComparison.Ordinal),
            "the vanilla Settings page re-composes only after its originating click finishes");
        c.True(settings.Contains("use .dlconfig instead", StringComparison.Ordinal)
            && mod.Contains("ChatCommands.Create(\"dlconfig\")", StringComparison.Ordinal),
            "a changed vanilla Settings seam fails back to the command window");
        c.True(settings.Contains("BeforeLeavingSettings", StringComparison.Ordinal)
            && settings.Contains("oldEditor?.CloseEmbedded();", StringComparison.Ordinal),
            "leaving Settings cancels an unsaved live Farseer preview");
        c.True(settings.Contains("const double HorizonsButtonWidth = 150", StringComparison.Ordinal),
            "the full Landscapes label fits its vanilla Settings header button");
        c.True(VintageHorizonsConfigLayout.EmbeddedTabsY >= 80
                && VintageHorizonsConfigLayout.EmbeddedTabsY + 28
                    < VintageHorizonsConfigLayout.EmbeddedContentY + 42,
            "the editor tabs sit below vanilla's header and above their page title");
        c.True(VintageHorizonsConfigLayout.TabsWidth
                / VintageHorizonsConfigLayout.PlannedTabCount >= 150,
            "the tab strip reserves at least 150 pixels for each tab");
        c.True(VintageHorizonsConfigLayout.Margin + VintageHorizonsConfigLayout.TabsWidth
                <= VintageHorizonsConfigLayout.Width,
            "the tab strip fits inside the window, embedded or standalone");
        c.True(dialog.Contains("\"all-cores-gc\"", StringComparison.Ordinal)
                && dialog.Contains("collector.Save(pendingAllCores);", StringComparison.Ordinal)
                && mod.Contains("public bool AllCoresGarbageCollection;", StringComparison.Ordinal)
                && mod.Contains("SyncGameCollector();", StringComparison.Ordinal),
            "General saves its all-cores switch, and each start keeps the game's file in step");

        c.True(dialog.Contains("\"load-while-paused\"", StringComparison.Ordinal)
                && mod.Contains("public bool LoadWhilePaused = true;", StringComparison.Ordinal)
                && mod.Contains("renderer.ContinueLoadingWhilePaused = loadWhilePaused;",
                    StringComparison.Ordinal),
            "the General page saves and applies its load-while-paused switch");
        c.True(mod.Contains("PumpLodWork(PausedLodLoadingPolicy.IntervalMilliseconds / 1000f);",
                    StringComparison.Ordinal)
                && renderer.Contains("PausedLoadingPump?.Invoke();", StringComparison.Ordinal),
            "paused render frames feed the same bounded owner-thread work at the normal cadence");

        // Far biome colour is the far half of ONE shader threshold, so it cannot be on with
        // the near half off. Both directions of that are enforced where the switch is written,
        // and getting it wrong shows up as a switch that will not stay where it is put.
        c.True(dialog.Contains("ClimateTint = on || v.ClimateTint", StringComparison.Ordinal),
            "turning far biome colour on turns the close half on with it");
        c.True(dialog.Contains("? v.ClimateTintRange", StringComparison.Ordinal),
            "and turning the close half off drops the far half back to the near range");
        c.True(mod.Contains("ChatCommands.Create(\"dlblend\")", StringComparison.Ordinal),
            "the same saved master switch is available as a simple command");

        // A water wall is drawn wherever nothing is known about what is beside the water, and
        // the existing guard only answers an absent SECTION - a single uncaptured column, even
        // inside a loaded section, still turns into a seabed-deep sheet. Whether that is the
        // band the owner sees at the seam is not established; this switch exists so it can be
        // answered by flipping rather than by argument, which is how the last three attributions
        // in this area went wrong.
        string mesherWalls = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot,
            "VintageHorizons", "src", "Lod", "LodMesher.cs"));
        c.True(mesherWalls.Contains("if (isTranslucent && job.SuppressUnknownWaterWalls",
                StringComparison.Ordinal)
            && mesherWalls.Contains("(nb == null || !nb.Captured[ncol])", StringComparison.Ordinal),
            "water walls can be dropped at any uncaptured neighbour, not just an absent section");
        c.True(mod.Contains("public bool SuppressUnknownWaterWalls = false;", StringComparison.Ordinal),
            "and the established behaviour is what a fresh install still draws");

        // Water darkens what is under it, one light level per block, and cached terrain carries
        // no per-position light at all - so the bed has to be shaded when the mesh is built.
        string mesher = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
            "src", "Lod", "LodMesher.cs"));
        string rend = File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons",
            "src", "Render", "LodTerrainRenderer.cs"));
        string water = ShaderBody("fsh");

        // The switch has to reach the mesher, or a bed shaded at build time can never be
        // un-shaded and the A/B is not an A/B.
        c.True(mesher.Contains("job.WaterAbsorption == null || isTranslucent", StringComparison.Ordinal),
            "the whole depth computation is gated on the absorption table");
        c.True(rend.Contains("WaterAbsorption = WaterAbsorptionTable(),", StringComparison.Ordinal)
            && rend.Contains("if (!waterDepthShading) return null;", StringComparison.Ordinal),
            "and the renderer supplies that table only while the setting is on");

        // A water SURFACE must not take a depth of its own. Doing so breaks a lake into one
        // quad per depth step and measured +75% of the water buffer for a gradient the bed
        // underneath already carries. The bug that hid it is worth its own line: with the
        // gate missing, the split happened in BOTH halves of the A/B and cancelled to zero.
        c.False(mesher.Contains("SubmergedBlocks(yTop - yBottom)", StringComparison.Ordinal),
            "a water surface takes no depth of its own");

        // A textured quad spends its colour word on a texture slot, and the shader recovers the
        // colour from the block table by that slot - so a darkened colour written there is read
        // as an index and thrown away. Reported in play (2026-09-04) as depth shading that
        // worked beyond the L0/L1 threshold and nowhere inside it. Until 0.5.3-dev.63 a
        // submerged quad gave its slot up, which drew lakebeds in the band flat; now the
        // darkening rides above the slot and is multiplied back in after the lookup.
        c.True(mesher.Contains("slot | SubmergedShade(submerged, absorption) << LodPackedQuadFormat.DepthShadeShift",
                StringComparison.Ordinal),
            "a submerged quad carries its slot and the water's darkening");
        c.True(ShaderBody("vsh").Contains("vhBlockSlot = int(vhColor & 0x00000FFFu);",
                StringComparison.Ordinal)
            && ShaderBody("vsh").Contains("vec3(1.0 - float((vhColor >> 12u) & 255u) / 255.0)",
                StringComparison.Ordinal),
            "the vertex stage takes the slot and the darkening apart");
        c.True(File.ReadAllText(Path.Combine(GameAssemblies.RepoRoot, "VintageHorizons", "assets",
                    "dodenslandscapes", "shaderincludes", "lodsurfacecolor.fsh"))
                .Contains("ivec2(vhBlockSlot, vhColorRow), 0).rgb * vertexColor.rgb", StringComparison.Ordinal),
            "and the fragment darkens the table's colour by it");

        // Both merge keys must carry it, or quads at different depths merge and take one
        // colour - which is the same class of defect as the plane splits the sort exists for.
        c.True(mesher.Contains("c = a.Submerged.CompareTo(b.Submerged);", StringComparison.Ordinal),
            "submerged depth is part of the face sort");
        c.True(mesher.Contains("faces[end].Submerged == first.Submerged", StringComparison.Ordinal)
            && mesher.Contains("next.Submerged != seg.Submerged", StringComparison.Ordinal),
            "and of both greedy scans, horizontal and vertical");

        // The ramp is the world's, not a constant: a server may replace either.
        c.True(rend.Contains("capi.World.SunLightLevels", StringComparison.Ordinal)
            && rend.Contains("SubmergedLight(levels, sky,", StringComparison.Ordinal)
            && rend.Contains("MathF.Round(levels[level] * 255f)", StringComparison.Ordinal),
            "the absorption table is read from the world's own light ramp");

        // Light makes TWO trips through the water and the engine only models one. Its
        // illuminator knows the sunlight going down, a level a block; the trip back up to the
        // eye is what vanilla's see-through surface does per pixel. Modelling only the first
        // made the ramp far too gradual - measured against the owner's screenshots, vanilla's
        // mid-depth water sat at luma 40 to our 63 while the shallows already matched at 76.
        // Vanilla has no separate return-path term: its bed carries the sunlight that reached
        // it and the surface supplies the view-dependent appearance. The setting can still be
        // disabled with zero, and zero is the default since dev.65: with the game's liquid
        // occlusion and its one-level offset in the table the owner saw the lake match at 0
        // (2026-11-22). It remains a dial for anyone who wants murkier water.
        c.True(rend.Contains("float viewPath = clarity > 0f ? MathF.Exp(-depth / clarity) : 1f;",
                StringComparison.Ordinal),
            "the invented return-path term can be switched off entirely");
        // The owner's eye is the acceptance evidence for these appearance defaults. Keep both
        // values pinned so a new configuration cannot silently return to an older comparison.
        c.True(mod.Contains("public float WaterClarity = 0f;", StringComparison.Ordinal)
            && rend.Contains("float waterClarity = 0f;", StringComparison.Ordinal)
            && mod.Contains("public float WaterMaxAlpha = 1.3f;", StringComparison.Ordinal)
            && mod.Contains("renderer.WaterFoam = v.WaterEffects ? 1.6f : 0f;",
                StringComparison.Ordinal),
            "a fresh install draws the settings the owner accepted, not the derived ones");
        // Clarity's meaning moved with dev.64's underwater light, so a value saved before it is put
        // back to 0 once (owner, 2026-11-22), as the fog's moved densities were; an unreadable
        // file is never overwritten, and the marker keeps it from happening twice.
        int clarityReset = mod.IndexOf("void ResetOutdatedWaterClarity(bool fromFile)", StringComparison.Ordinal);
        int clarityGuard = clarityReset < 0 ? -1
            : mod.IndexOf("if (!fromFile) return;", clarityReset, StringComparison.Ordinal);
        int clarityStore = clarityGuard < 0 ? -1
            : mod.IndexOf("capi.StoreModConfig(config, \"dodenslandscapes.json\");", clarityGuard, StringComparison.Ordinal);
        c.True(clarityReset > 0 && clarityGuard > clarityReset && clarityStore > clarityGuard
                && mod.Contains("ResetOutdatedWaterClarity(configLoaded);", StringComparison.Ordinal)
                && mod.Contains("if (config.WaterLightModel >= WaterLightModel) return;", StringComparison.Ordinal)
                && mod.Contains("config.WaterClarity = 0f;", StringComparison.Ordinal)
                && mod.Contains("public int WaterLightModel;", StringComparison.Ordinal),
            "a clarity saved under the old underwater light is reset to 0 once");

        // A diagnostic that answers from a cache its own setter just cleared says the same
        // thing whether the feature works or not. It has to resolve.
        c.True(rend.Contains("float[]? table = WaterAbsorptionTable();", StringComparison.Ordinal),
            "the depth-shading report resolves the table rather than reporting the cache");
        c.True(rend.Contains("waterAbsorption = null;", StringComparison.Ordinal),
            "changing the clarity drops the cached table rather than shading with a stale one");

        // Vanilla warps its water surface and ours was flat, so where they meet its surface
        // dips below ours and leaves an opening - up to 0.96 blocks on open ocean in wind.
        // Carrying the same wave needs the surface split finely enough to hold it, and its
        // wavelength is about three blocks.
        string vsh = ShaderBody("vsh");
        c.True(vsh.Contains("applyLiquidWarping(true, worldPos, div)", StringComparison.Ordinal),
            "the wave is the ENGINE'S own applyLiquidWarping, not a transcription of it");
        c.True(vsh.Contains("float div = 5.0 * max(0.2, 1.0 - clamp(vhOceanity, 0.0, 1.0));",
                StringComparison.Ordinal),
            "with chunkliquid.vsh's own oceanity divisor");
        c.True(rend.Contains("ocean.GetUnpaddedIntLerpedForBlockPos", StringComparison.Ordinal),
            "and oceanity read from the game's own map rather than guessed");

        // The split is confined to the 32-block vanilla chunk grid, which is the only place a
        // seam can land because ownership is decided per chunk. Measured on a real cache:
        // +1.02% of the mesh here against +16.32% for splitting water everywhere.
        c.True(mesher.Contains("int dx = Math.Min(cx % 32, 32 - cx % 32);", StringComparison.Ordinal)
            && mesher.Contains("if (dx >= stripBlocks && dz >= stripBlocks) return 0;",
                StringComparison.Ordinal),
            "per-block water is confined to a strip on the vanilla chunk grid");
        c.True(mesher.Contains("faces[end].SeamCell == first.SeamCell", StringComparison.Ordinal)
            && mesher.Contains("c = a.SeamCell.CompareTo(b.SeamCell);", StringComparison.Ordinal),
            "and the merge key carries it, or the split does not happen at all");

        // Between the strips water is still merged into wide quads, and waving those would
        // displace their corners and facet the surface. The amplitude is therefore held to
        // vanilla's own edge - which the shader already knows - and faded out beyond it.
        c.True(vsh.Contains("1.0 - max(0.0, radial - viewDistance) / vhWaveReach",
                StringComparison.Ordinal),
            "the wave is anchored to vanilla's view distance, where the seam actually is");
        c.False(rend.Contains("vhWaveStart", StringComparison.Ordinal),
            "and not to the near-suppression floor, which is zero by default");

        // Vanilla's liquid shader has no normal term at all. Ours shared the ground's, which
        // was invisible while cached water was one flat plane and drew a bright crease the
        // moment the surface started to tilt: a 20-pixel band measured luma 29 -> 49 -> 31
        // across a chunk edge with the same water at the same depth either side.
        c.True(water.Contains("if (band == 1) shade = 1.0;", StringComparison.Ordinal),
            "water takes no shading from its normal, as vanilla's liquid shader takes none");

        // Vanilla's foam is a shallow-water term; substituting zero depth pinned it on over
        // every ocean and is most of why cached water measured 1.7x vanilla's across a seam.
        c.True(water.Contains("uniform float waterShoreFoam;", StringComparison.Ordinal)
            && water.Contains("float diff = 0.0;", StringComparison.Ordinal)
            && water.Contains("1.0 - gap * 1500.0 + fineNoise", StringComparison.Ordinal),
            "the foam term measures the water's depth with vanilla's scale and is zero without it");
        c.True(water.Contains("#if defined(VH_WATER_OIT) && FOAMEFFECT > 0", StringComparison.Ordinal),
            "only the OIT program reads depth, and only with the game's own foam setting on");
        c.True(water.Contains("gapTotal * 5.0 / 16.0", StringComparison.Ordinal),
            "five samples keep the scale of vanilla's 25 summed over 16");
        c.True(water.Contains("smoothstep(0.25, 1.0, pixelBlocks)", StringComparison.Ordinal),
            "the fine noise fades by the pixel's size in the world, not by a distance");
        c.True(water.Contains("surfaceLight * diff * 0.3 * waterAmount", StringComparison.Ordinal)
            && water.Contains("bright * grain / 10.0 * foamAmount", StringComparison.Ordinal),
            "shore foam scales by the light, as vanilla's rgba does, and the accepted 1.6 stays on the grain");
        c.True(water.Contains("float ownDepth = linearDepth(gl_FragCoord.z);", StringComparison.Ordinal)
            && water.Contains("float depthScale = vhWaterDepthNorm != 0 ? zFar / VH_VANILLA_ZFAR : 1.0;", StringComparison.Ordinal)
            && water.Contains("float gap = (ownDepth - linearDepth(scene)) * depthScale;", StringComparison.Ordinal)
            && !water.Contains("uniform float vhZFar;", StringComparison.Ordinal)
            && !water.Contains("vhLinearDepth(", StringComparison.Ordinal),
            "shore foam uses fogandlight's live linearDepth and normalizes signed depth gaps to vanilla's 3000-block far plane");
        c.True(rend.Contains("public bool WaterDepthNormalized", StringComparison.Ordinal)
            && rend.Contains("prog.Uniform(\"vhWaterDepthNorm\", WaterDepthNormalized ? 1 : 0);", StringComparison.Ordinal)
            && mod.Contains("case \"depthscale\":", StringComparison.Ordinal),
            "the session-only .dlwater depthscale A/B toggles vhWaterDepthNorm across cached and patched vanilla shaders");
        c.True(rend.Contains("float waterShoreFoam = 1f;", StringComparison.Ordinal)
            && mod.Contains("shore [0-2]", StringComparison.Ordinal),
            "vanilla's own strength is the default and a live switch compares it");
        c.True(rend.Contains("set => waterFoam = Math.Clamp(value, 0f, 2f);",
                StringComparison.Ordinal)
            && mod.Contains("foam [0-2]", StringComparison.Ordinal),
            "the live foam diagnostic can amplify the vanilla term beyond its literal strength");
        c.True(water.Contains("uniform float waterMaxAlpha;", StringComparison.Ordinal)
            && water.Contains("0.8 * waterFresnelValue, 0.0, max(0.0, waterMaxAlpha)",
                StringComparison.Ordinal)
            && water.Contains("/ clamp(waterFresnelValue, 0.5, 1.0)",
                StringComparison.Ordinal)
            && rend.Contains("Math.Clamp(WaterMaxAlpha, 0.05f, 2f)",
                StringComparison.Ordinal),
            "and water can reach vanilla's pre-texture alpha ceiling before atmospheric fog");
    }

    /// <summary>
    /// Our shaders may not declare an integer vector uniform, because the client cannot
    /// set one. Its only pair-of-integers setter is
    /// <c>ShaderProgramBase.Uniform(string, Vec2i)</c>, which reaches
    /// <c>GL.Uniform2(location, float, float)</c>; against an <c>ivec</c> uniform the
    /// driver answers GL_INVALID_OPERATION and the uniform keeps its previous value.
    /// Nothing throws, the shader compiles, the check tier's own re-implementation of the
    /// arithmetic still agrees - and the value never arrives. That shipped: the ownership
    /// mask addressed chunk (0,0) for every section in the world while its error was
    /// buried in a per-frame log line. Scalar int uniforms are set correctly, so split the
    /// vector.
    /// </summary>
    static void NoIntegerVectorUniforms(Check c)
    {
        string shaders = Path.Combine(
            GameAssemblies.RepoRoot, "VintageHorizons", "assets", "dodenslandscapes", "shaders");
        var offenders = new List<string>();
        int scanned = 0;

        foreach (string path in Directory.EnumerateFiles(shaders, "*.*sh"))
        {
            scanned++;
            foreach (Match m in Regex.Matches(File.ReadAllText(path),
                @"^\s*uniform\s+(?<type>[iu]vec[234])\s+(?<name>\w+)", RegexOptions.Multiline))
            {
                offenders.Add($"{Path.GetFileName(path)}: {m.Groups["type"].Value} {m.Groups["name"].Value}");
            }
        }

        c.True(scanned > 0, "found shader files to scan for integer vector uniforms");
        c.SeqEq(Array.Empty<string>(), offenders,
            "no shader declares an integer vector uniform the client cannot set");
    }

    /// <summary>
    /// The experimental culler relies only on render order: vanilla terrain populates the
    /// depth buffer at 0.37, then cached terrain follows at 0.38. The engine sorts a
    /// renderer only when it is registered, so a live toggle must unregister and register
    /// again rather than merely change the property returned by RenderOrder.
    /// </summary>
    static void OcclusionCullingWiring(Check c)
    {
        string root = GameAssemblies.RepoRoot;
        string renderer = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src", "Render",
            "LodTerrainRenderer.cs"));
        string mod = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src",
            "VintageHorizonsModSystem.cs"));

        c.True(mod.Contains("ChatCommands.Create(\"dlocclusion\")", StringComparison.Ordinal),
            "the live occlusion toggle is registered");
        c.True(mod.Contains("VINTAGEHORIZONS_OCCLUSION_CULLING\") != \"0\"", StringComparison.Ordinal),
            "post-vanilla depth rejection is default-on with an explicit off override");
        c.True(renderer.Contains("bool postVanillaDepthCulling = true", StringComparison.Ordinal),
            "direct renderer construction also starts at the accepted post-vanilla order");
        c.True(renderer.Contains("PreVanillaRenderOrder = 0.36", StringComparison.Ordinal)
            && renderer.Contains("PostVanillaRenderOrder = 0.38", StringComparison.Ordinal),
            "the experiment brackets vanilla terrain's established 0.37 order");
        c.True(renderer.Contains("capi.Event.UnregisterRenderer(this, EnumRenderStage.Opaque)",
                StringComparison.Ordinal)
            && CountOccurrences(renderer,
                "capi.Event.RegisterRenderer(this, EnumRenderStage.Opaque") == 1,
            "changing order re-registers the renderer through one shared registration path");
        c.False(renderer.Contains("BeginConditionalRender", StringComparison.Ordinal)
            || renderer.Contains("lodocclusion", StringComparison.Ordinal)
            || renderer.Contains("LodOcclusionProbe", StringComparison.Ordinal),
            "the rejected proxy/conditional-render path is absent");
        c.True(mod.Contains("ChatCommands.Create(\"dltemporal\")", StringComparison.Ordinal)
            && mod.Contains("ChatCommands.Create(\"dltemporalprofile\")", StringComparison.Ordinal)
            && renderer.Contains("RenderOpaqueMesh(key)", StringComparison.Ordinal)
            && renderer.Contains("QueryTarget.AnySamplesPassed", StringComparison.Ordinal)
            && renderer.Contains("readiness.Classify(key) == VanillaSectionOwnership.Mixed", StringComparison.Ordinal),
            "the accepted delayed exact-geometry path is wired behind its own live toggle");
        c.True(renderer.Contains("VINTAGEHORIZONS_TEMPORAL_OCCLUSION\") != \"0\"", StringComparison.Ordinal)
            && renderer.Contains("TemporalOcclusionProfileName { get; private set; } = \"aggressive\"", StringComparison.Ordinal)
            && renderer.Contains("float temporalOcclusionRotationMatrixLimit = float.PositiveInfinity;", StringComparison.Ordinal),
            "accepted aggressive temporal occlusion, including turn persistence, is default-on with an explicit off override");
        // A fourth reason since 0.3.53: switching batched drawing on or off. Under batching
        // no per-section queries are issued at all, so every stored answer is from the
        // other path and from an older camera; carrying them across the switch would show
        // as terrain missing after switching back.
        c.Eq(4, CountOccurrences(renderer, "InvalidateTemporalOcclusionScene();"),
            "only profile, render-order, camera/projection and draw-path changes globally "
            + "invalidate temporal results");
        c.True(renderer.Contains("query.State.Invalidate(temporalOcclusionEpoch)", StringComparison.Ordinal),
            "a replaced cached mesh invalidates its own query rather than every hidden section");

        // Step 1A drain & lifecycle invariants:
        // - .dlgpu off preserves user-requested IndirectDrawEnabled and GpuCullEnabled;
        // - RemeshForShadowBackfill never walks world.Sections.Keys;
        // - !published disposes newWater and defers via arenaRefused while shadow stays enabled;
        // - ApplyGpuShadowRequest runs before UpdateLodShadowMap.
        c.False(renderer.Contains("IndirectDrawEnabled = false;", StringComparison.Ordinal),
            ".dlgpu off preserves IndirectDrawEnabled so re-enabling restores packed drawing");
        c.False(renderer.Contains("GpuCullEnabled = false;", StringComparison.Ordinal),
            ".dlgpu off preserves GpuCullEnabled so re-enabling restores GPU culling");
        int backfillStart = renderer.IndexOf("void RemeshForShadowBackfill()", StringComparison.Ordinal);
        int backfillEnd = renderer.IndexOf("public string DescribeGpuShadow()", backfillStart, StringComparison.Ordinal);
        c.True(backfillStart >= 0 && backfillEnd > backfillStart, "RemeshForShadowBackfill located");
        string backfillBody = renderer.Substring(backfillStart, backfillEnd - backfillStart);
        c.False(backfillBody.Contains("world.Sections", StringComparison.Ordinal),
            "RemeshForShadowBackfill never iterates world.Sections");
        c.True(backfillBody.Contains("opaqueWithheld", StringComparison.Ordinal)
            && backfillBody.Contains("waterMeshes.Keys", StringComparison.Ordinal),
            "RemeshForShadowBackfill targets live opaque, withheld opaque, and water sections only");
        int drainStart = renderer.IndexOf("void UploadFinishedMeshes()", StringComparison.Ordinal);
        int drainEnd = renderer.IndexOf("void FlushDeferredWaterDisposals()", drainStart, StringComparison.Ordinal);
        c.True(drainStart >= 0 && drainEnd > drainStart, "UploadFinishedMeshes located");
        string drainBody = renderer.Substring(drainStart, drainEnd - drainStart);
        c.True(drainBody.Contains("if (!renderPathConfigured) return;", StringComparison.Ordinal)
            && drainBody.Contains("DisposeMeshRef(newWater);", StringComparison.Ordinal)
            && drainBody.Contains("arenaRefused.Add(result.Key);", StringComparison.Ordinal)
            && drainBody.Contains("FlushDeferredWaterDisposals();", StringComparison.Ordinal),
            "UploadFinishedMeshes gates startup probe, disposes rejected water, defers arena refusal, and flushes water disposal after commit");
        int prepStart = renderer.IndexOf("void PrepareRenderFrame(float deltaTime)", StringComparison.Ordinal);
        int applyIdx = renderer.IndexOf("ApplyGpuShadowRequest();", prepStart, StringComparison.Ordinal);
        int shadowMapIdx = renderer.IndexOf("UpdateLodShadowMap();", prepStart, StringComparison.Ordinal);
        c.True(applyIdx > prepStart && shadowMapIdx > applyIdx,
            "ApplyGpuShadowRequest runs before UpdateLodShadowMap in PrepareRenderFrame");
        c.True(renderer.Contains("childOpaqueAwaitingBackfill = opaqueSections.Contains(key)", StringComparison.Ordinal)
            && renderer.Contains("opaqueWithheld.Contains(key) && (!renderPaths.ShadowEnabled || gpuShadow.Mirror == null)", StringComparison.Ordinal)
            && renderer.Contains("bool hasMarker = opaqueWithheld.Contains(key) || arenaUploadFailed.Contains(key)", StringComparison.Ordinal)
            && renderer.Contains("ShouldEvictMarker(key)", StringComparison.Ordinal)
            && renderer.Contains("clusterDrawingThisFrame || !opaqueSections.Contains(key)", StringComparison.Ordinal),
            "stand-in gate, water-only quarter clipping, radial demand terminal check, and finite marker eviction all honor opaqueWithheld");

        // publishedEmpty (0.5.5-dev.20): terminal for radial demand only, recorded before seam
        // guesses (whose repair Add must invalidate it), dropped on eviction and reset; the
        // coverage gate does not read it (draw-through deferred).
        int publishLegacyStart = renderer.IndexOf("void PublishLegacy(", StringComparison.Ordinal);
        int notePublishedEmptyIdx = renderer.IndexOf("NotePublishedEmpty(publishedEmpty, key,", publishLegacyStart, StringComparison.Ordinal);
        int seamGuessIdx = renderer.IndexOf("RecordPublishedSeamGuesses(", publishLegacyStart, StringComparison.Ordinal);
        c.True(publishLegacyStart >= 0 && notePublishedEmptyIdx > publishLegacyStart && seamGuessIdx > notePublishedEmptyIdx,
            "PublishLegacy records publishedEmpty before RecordPublishedSeamGuesses");
        int removeMeshesStart = renderer.IndexOf("void RemoveMeshesLegacy(long worldEpoch, long key)", StringComparison.Ordinal);
        int removePublishedEmptyIdx = renderer.IndexOf("publishedEmpty.Remove(key);", removeMeshesStart, StringComparison.Ordinal);
        int removeArenaRefusedIdx = renderer.IndexOf("arenaRefused.Remove(key);", removeMeshesStart, StringComparison.Ordinal);
        int remeshAllStart = renderer.IndexOf("public int RemeshAll()", StringComparison.Ordinal);
        int remeshAllEnd = renderer.IndexOf("return queued;", remeshAllStart, StringComparison.Ordinal);
        string remeshAllBody = remeshAllStart >= 0 && remeshAllEnd > remeshAllStart
            ? renderer.Substring(remeshAllStart, remeshAllEnd - remeshAllStart) : "";
        int uncoveredStart = renderer.IndexOf("int UncoveredVisibleChildren(long key)", StringComparison.Ordinal);
        int uncoveredEnd = renderer.IndexOf("void CountCoarseWait(", uncoveredStart, StringComparison.Ordinal);
        string uncoveredBody = uncoveredStart >= 0 && uncoveredEnd > uncoveredStart
            ? renderer.Substring(uncoveredStart, uncoveredEnd - uncoveredStart) : "";
        int covUncoveredStart = renderer.IndexOf("int CoverageUncoveredChildren(long key)", StringComparison.Ordinal);
        int covUncoveredEnd = renderer.IndexOf("bool CollectChildren(", covUncoveredStart, StringComparison.Ordinal);
        string covUncoveredBody = covUncoveredStart >= 0 && covUncoveredEnd > covUncoveredStart
            ? renderer.Substring(covUncoveredStart, covUncoveredEnd - covUncoveredStart) : "";
        c.True(renderer.Contains("|| IsPublishedEmpty(key);", StringComparison.Ordinal)
            && removeMeshesStart >= 0 && removePublishedEmptyIdx > removeMeshesStart && removePublishedEmptyIdx < removeArenaRefusedIdx
            && remeshAllBody.Contains("publishedEmpty.Keys", StringComparison.Ordinal)
            && renderer.Contains("publishedEmpty.Clear();", StringComparison.Ordinal)
            && renderer.Contains("|| publishedEmpty.ContainsKey(key)", StringComparison.Ordinal)
            && !uncoveredBody.Contains("publishedEmpty", StringComparison.OrdinalIgnoreCase)
            && !covUncoveredBody.Contains("publishedEmpty", StringComparison.OrdinalIgnoreCase),
            "publishedEmpty is a radial-demand terminal, remeshed on settings toggle, evicted/reset with other markers, and not read by coverage gates");

        // Step 1C-1 steady-frame GL query & error-countdown invariants.
        string depthPyramid = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src", "Render", "Gpu", "LodGpuDepthPyramid.cs"));
        string runtimeProbe = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src", "Render", "Gpu", "LodGpuRuntimeProbe.cs"));
        string copyProbe = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src", "Render", "Gpu", "LodGpuDepthCopyProbe.cs"));
        string waterOit = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src", "Render", "LodTerrainRenderer.WaterOit.cs"));
        string waterRepair = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src", "Render", "LodTerrainRenderer.WaterRepair.cs"));
        string precip = File.ReadAllText(Path.Combine(root, "VintageHorizons", "src", "Render", "LodTerrainRenderer.PrecipitationVolume.cs"));
        c.True(depthPyramid.Contains("StartupErrorChecks", StringComparison.Ordinal)
            && depthPyramid.Contains("validatedSourceAttachment", StringComparison.Ordinal)
            && depthPyramid.Contains("framebufferValidated", StringComparison.Ordinal),
            "LodGpuDepthPyramid gates startup error checks, caches validated source attachment, and checks private FBO once per allocation");
        c.True(runtimeProbe.Contains("verify: true", StringComparison.Ordinal)
            && copyProbe.Contains("verify: true", StringComparison.Ordinal),
            "startup GPU probes retain explicit GL state-restore verification");
        c.True(waterOit.Contains("WaterOitStartupErrorChecks", StringComparison.Ordinal)
            && waterRepair.Contains("WaterRepairStartupErrorChecks", StringComparison.Ordinal)
            && precip.Contains("PrecipitationStartupErrorChecks", StringComparison.Ordinal),
            "water OIT, water repair, and ordered precipitation use bounded startup GL error countdowns");
    }

    /// <summary>
    /// No source file may contain a control character. Shader assets are already covered by
    /// the ASCII rule, but C#, PowerShell and Markdown were not, and an editing pipeline
    /// that re-parses backslash escapes turns a regex `` into a literal backspace. The
    /// result is invisible in a terminal, compiles without complaint, and silently changes
    /// what a pattern matches. It has happened twice in this repository.
    /// </summary>
    static void SourceHasNoControlCharacters(Check c)
    {
        string root = GameAssemblies.RepoRoot;
        var offenders = new List<string>();
        int scanned = 0;

        foreach (string dir in new[] { "VintageHorizons", "tests", "scripts", "dev", "bench" })
        {
            string path = Path.Combine(root, dir);
            if (!Directory.Exists(path)) continue;

            foreach (string file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
            {
                if (file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                    || file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")) continue;
                if (Path.GetExtension(file) is not (".cs" or ".ps1" or ".sh" or ".md" or ".json" or ".txt" or ".py")) continue;

                scanned++;
                string text = File.ReadAllText(file);
                for (int i = 0; i < text.Length; i++)
                {
                    char ch = text[i];
                    // Tab, CR and LF by code point: writing them as escapes is how the
                    // stray characters this check exists to catch got here in the first place.
                    if (ch >= ' ' || ch == (char)9 || ch == (char)13 || ch == (char)10) continue;
                    offenders.Add($"{Path.GetRelativePath(root, file)} offset {i} = 0x{(int)ch:X2}");
                    break;
                }
            }
        }

        c.True(scanned > 0, "found source files to scan for control characters");
        c.SeqEq(Array.Empty<string>(), offenders, $"none of {scanned} source files contain a control character");
    }

    /// <summary>
    /// Every screen-space derivative (dFdx, dFdy, fwidth) in our terrain, water, depth-prepass,
    /// and silhouette fragment shaders must execute before any per-fragment discard. Calling
    /// derivatives after lodownershiptest.fsh or cutout discards reads killed 2x2 quad helper
    /// lanes on AMD OpenGL, tilting seam normals on odd scanlines/columns (dark 1-px land dashes
    /// and 100%-opaque cyan water dashes).
    /// </summary>
    static void FragmentDerivativesPrecedeDiscard(Check c)
    {
        string shaderDir = Path.Combine(GameAssemblies.RepoRoot,
            "VintageHorizons", "assets", "dodenslandscapes", "shaders");
        string[] programs =
        {
            "lodterrain.fsh",
            "lodterrainindirect.fsh",
            "lodterrainpacked.fsh",
            "lodterrainpackedearlyz.fsh",
            "lodterrainpackedouter.fsh",
            "lodterrainpackedouterearlyz.fsh",
            "lodterrainpackedsolid.fsh",
            "lodterrainpackeddepth.fsh",
            "lodterrainpackedouterdepth.fsh",
            "lodwater.fsh",
            "lodwateroit.fsh",
            "lodwateroitindirect.fsh",
            "lodsilhouette.fsh",
        };

        var stripComments = new Regex(@"//[^\n]*|/\*[\s\S]*?\*/", RegexOptions.Compiled);
        var mainRegex = new Regex(@"\bvoid\s+main\s*\(\s*\)", RegexOptions.Compiled);
        var discardRegex = new Regex(@"\bdiscard\s*;", RegexOptions.Compiled);
        var derivRegex = new Regex(@"\b(?:dFdx|dFdy|fwidth)(?:Fine|Coarse)?\s*\(", RegexOptions.Compiled);

        foreach (string name in programs)
        {
            string expanded = ModShaderSource.Read(Path.Combine(shaderDir, name));
            string code = stripComments.Replace(expanded, " ");
            Match mainMatch = mainRegex.Match(code);
            c.True(mainMatch.Success, $"{name}: expanded shader has void main()");
            if (!mainMatch.Success) continue;

            string beforeMain = code[..mainMatch.Index];
            c.False(derivRegex.IsMatch(beforeMain),
                $"{name}: no screen-space derivatives in helper functions outside main()");

            string mainBody = code[mainMatch.Index..];
            Match firstDiscard = discardRegex.Match(mainBody);
            Match firstDeriv = derivRegex.Match(mainBody);
            c.True(firstDeriv.Success, $"{name}: expanded shader computes hoisted derivatives");
            if (!firstDiscard.Success) continue;

            Match postDiscardDeriv = derivRegex.Match(mainBody, firstDiscard.Index + firstDiscard.Length);
            c.False(postDiscardDeriv.Success,
                $"{name}: no dFdx/dFdy/fwidth after first discard (offset {firstDiscard.Index})");
        }
    }
}
