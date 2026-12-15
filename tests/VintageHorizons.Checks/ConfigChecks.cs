using VintageHorizons.Net;
using VintageHorizons.Silhouette;

namespace VintageHorizons.Checks;

/// <summary>
/// The server-side admin knobs. Sanitize is the boundary between a config file an admin
/// typed and the values that reach the serve loop, and its ceilings come from measurement
/// rather than taste - a served section costs about 0.9ms of main-thread blob read, so the
/// total cap is what decides how much of a core an admin can hand over by editing a file.
/// </summary>
public static class ConfigChecks
{
    public static void Run(Check c)
    {
        Defaults(c);
        Clamps(c);
        Description(c);
        DirectImportFrontier(c);
        ClientGpuDefaults(c);
        ClientLoadingDefaults(c);
        TypedNumbersReadOnAnyPc(c);
    }

    static void DirectImportFrontier(Check c)
    {
        const string mode = LodServerConfig.DirectImportVariable;
        const string frontier = LodServerConfig.DirectImportFrontierVariable;
        string? oldMode = Environment.GetEnvironmentVariable(mode);
        string? oldFrontier = Environment.GetEnvironmentVariable(frontier);
        try
        {
            Environment.SetEnvironmentVariable(mode, null);
            Environment.SetEnvironmentVariable(frontier, null);
            var config = new LodServerConfig { DirectSavegameImport = "enabled" };
            c.False(config.DirectImportFrontier, "frontier recovery defaults off in the file");
            c.False(config.DirectImportFrontierEnabled, "enabling direct import alone leaves frontier recovery off");
            c.True(config.Describe().Contains("frontier recovery off", StringComparison.Ordinal), "status shows recovery off");
            foreach (string value in new[] { "1", " TrUe ", "ON" })
            {
                Environment.SetEnvironmentVariable(frontier, value);
                c.True(config.DirectImportFrontierEnabled, $"frontier override accepts {value}");
            }
            c.True(config.Describe().Contains("frontier recovery on", StringComparison.Ordinal), "status shows the effective override");
            config.DirectImportFrontier = true;
            foreach (string value in new[] { "0", "FaLsE", " OFF " })
            {
                Environment.SetEnvironmentVariable(frontier, value);
                c.False(config.DirectImportFrontierEnabled, $"frontier override accepts {value}");
            }
            c.True(config.Describe().Contains("frontier recovery off", StringComparison.Ordinal), "status shows the disabling override");
            foreach (string value in new[] { "", "unknown" })
            {
                Environment.SetEnvironmentVariable(frontier, value);
                config.DirectImportFrontier = true;
                c.True(config.DirectImportFrontierEnabled, "empty or unknown override keeps an enabled config");
                config.DirectImportFrontier = false;
                c.False(config.DirectImportFrontierEnabled, "empty or unknown override keeps a disabled config");
            }
            Environment.SetEnvironmentVariable(frontier, "on");
            Environment.SetEnvironmentVariable(mode, "off");
            c.False(config.DirectImportFrontierEnabled, "frontier recovery requires an active direct-import mode");
            c.False(config.Describe().Contains("frontier recovery", StringComparison.Ordinal), "inactive direct import omits frontier status");
            Environment.SetEnvironmentVariable(mode, "shadow");
            c.True(config.DirectImportFrontierEnabled, "shadow can measure frontier recovery");
            config.SweepSavegame = false;
            c.False(config.DirectImportFrontierEnabled, "the override still requires the savegame sweep");
        }
        finally
        {
            Environment.SetEnvironmentVariable(frontier, oldFrontier);
            Environment.SetEnvironmentVariable(mode, oldMode);
        }
    }

    static void Defaults(Check c)
    {
        var config = new LodServerConfig();

        // Installing the mod on a server IS the opt-in; a mod that silently does nothing
        // until a file is edited reads as broken.
        c.True(config.EnableCapture, "capture is on by default");
        c.True(config.EnableServing, "serving is on by default");

        // But the radius is deliberately bounded rather than unlimited: sections come from
        // wherever players have collectively been, so an uncapped default would let a new
        // player pull a survey of the whole explored world without travelling.
        c.Eq(8192, config.ServeRadiusBlocks, "the default radius is bounded, not unlimited");

        // Generating terrain nobody has visited is opt-in.
        c.Eq(0, config.PregenRadiusChunks, "pre-generation is off by default");

        // Sweeping is not, and the asymmetry is the point: it loads terrain that already
        // exists, so it costs no worldgen and reveals nowhere a player has not been.
        c.True(config.SweepSavegame, "savegame sweeping is on by default");
        c.True(config.SweepEnabled, "the defaults leave sweeping enabled");
        c.Eq(64, config.DirectImportColumnsPerSecond,
            "direct import admits up to 64 columns per second by default");
        c.Eq(1, config.RefreshColumnsPerSecond,
            "existing terrain refreshes at one column per second by default");
        c.True(config.RefreshEnabled, "the defaults leave automatic snow refresh enabled");
        c.False(new LodServerConfig { SweepSavegame = false }.SweepEnabled,
            "clearing the flag disables sweeping");
        c.False(new LodServerConfig { SweepSavegame = false }.RefreshEnabled,
            "snow campaigns cannot run without the safe sweep map");
        c.False(new LodServerConfig { RefreshColumnsPerSecond = 0 }.RefreshEnabled,
            "a zero refresh rate disables only the rolling pass");

        c.Eq(LodAssist.MaxSectionsPerSecondPerPlayer, config.MaxSectionsPerSecondPerPlayer,
            "the per-player default tracks the protocol constant");
        c.Eq(LodAssist.MaxSectionsPerSecondTotal, config.MaxSectionsPerSecondTotal,
            "the total default tracks the protocol constant");

        // Generation is on by default where pregen is not: it runs only when a person
        // with the controlserver privilege asks, and peeks write nothing to the savegame.
        c.True(config.EnableGenerateCommand, "the generate command is enabled by default");
        c.True(config.GenerateEnabled, "the defaults leave generation available");
        c.Eq(128, config.GenerateMaxRadiusChunks, "the generate ceiling is 128 chunks");
        c.Eq(32, config.GenerateDefaultRadiusChunks, "the no-argument radius is 32 chunks");
        c.Eq(16, config.GenerateColumnsPerSecond, "the generate rate default is 16 columns/s");
        c.Eq(64, config.GenerateMaxInFlight, "the in-flight cap default is TopoHorizon's measured 64");
        c.False(new LodServerConfig { EnableGenerateCommand = false }.GenerateEnabled,
            "clearing the flag disables generation");
        c.False(new LodServerConfig { GenerateMaxRadiusChunks = 0 }.GenerateEnabled,
            "a zero ceiling disables generation as surely as the flag does");

        c.True(config.EnableWorldGeneration, "the confirmed savegame generator is available by default");
        c.True(config.WorldGenerationEnabled, "the default world-generation settings are usable");
        c.Eq(256, config.WorldGenMaxRadiusChunks, "real generation has a bounded radius ceiling");
        c.Eq(32, config.WorldGenDefaultRadiusChunks, "real generation defaults to radius 32");
        c.Eq(120, config.WorldGenQueueTarget, "the Balanced queue target is 120");
        c.Eq(160, config.WorldGenMaxInFlight, "Balanced keeps at most 160 columns resident");
        c.Eq(512, config.WorldGenDirtySectionLimit, "generation yields at 512 dirty sections");
        c.Eq(120, config.WorldGenOldestDirtySeconds, "generation yields to a two-minute-old save");
        c.False(new LodServerConfig { EnableWorldGeneration = false }.WorldGenerationEnabled,
            "the world-generation flag disables starts");
        c.False(new LodServerConfig { WorldGenMaxRadiusChunks = 0 }.WorldGenerationEnabled,
            "a zero real-generation ceiling also disables starts");

        // Silhouettes are automatic: on where one process is both client and server. Dedicated
        // servers wait for the dedicated-server test (silhouette plan P3).
        c.True(config.EnableSilhouettes == null, "silhouettes are automatic by default");
        c.True(config.SilhouetteUseAccelerators, "accepted optional silhouette accelerators are on by default");
        c.Eq(8192, config.SilhouetteReachBlocks, "dedicated silhouettes default to an 8,192-block ceiling");
        c.Eq(16, config.SilhouettePreviewsPerSecond, "silhouette previews default to 16 per second");
        c.True(config.SilhouettesEnabled(isDedicated: false), "automatic means on in singleplayer and LAN-hosted worlds");
        c.False(config.SilhouettesEnabled(isDedicated: true), "automatic means off on a dedicated server");
        c.False(new LodServerConfig { EnableSilhouettes = false }.SilhouettesEnabled(isDedicated: false),
            "switching them off in the config switches them off in singleplayer too");
        c.True(new LodServerConfig { EnableSilhouettes = true }.SilhouettesEnabled(isDedicated: true),
            "true explicitly opts a dedicated server into silhouettes");
        c.True(config.SilhouetteHeightsKept(isDedicated: true, measuring: true),
            "a dedicated test server measuring silhouettes keeps their heights");
        c.False(config.SilhouetteHeightsKept(isDedicated: true, measuring: false),
            "a dedicated server keeps no silhouette heights unless it is measuring them");
        c.False(new LodServerConfig { EnableSilhouettes = false }.SilhouetteHeightsKept(isDedicated: true, measuring: true),
            "measuring never overrides silhouettes switched off in the config");
        c.True(config.SilhouetteHeightsKept(isDedicated: false, measuring: false),
            "singleplayer keeps heights wherever it offers silhouettes");
        c.True(config.Describe().Contains("silhouettes automatic (singleplayer and LAN only)", StringComparison.Ordinal)
                && config.Describe().Contains("silhouette accelerators on", StringComparison.Ordinal)
                && new LodServerConfig { EnableSilhouettes = false }.Describe().Contains("silhouettes off",
                    StringComparison.Ordinal),
            "the config description states the silhouette setting");

        var untouched = new LodServerConfig();
        untouched.Sanitize();
        c.Eq(8192, untouched.ServeRadiusBlocks, "sanitizing the defaults changes nothing");
        c.Eq(LodAssist.MaxSectionsPerSecondTotal, untouched.MaxSectionsPerSecondTotal,
            "sanitizing leaves in-range values alone");
    }

    static void Clamps(Check c)
    {
        // The measured ceilings. 128/s is roughly 115ms per second of blob reads, about 11%
        // of a core. An earlier 1024 would have been ~920ms per second: a server wedged by
        // its own config file.
        c.Eq(128, Sanitized(cfg => cfg.MaxSectionsPerSecondTotal = 100000).MaxSectionsPerSecondTotal,
            "the total rate is capped at the measured ceiling");
        c.Eq(64, Sanitized(cfg => cfg.MaxSectionsPerSecondPerPlayer = 100000).MaxSectionsPerSecondPerPlayer,
            "the per-player rate is capped");

        // Zero would stall the serve loop outright rather than slow it.
        c.Eq(1, Sanitized(cfg => cfg.MaxSectionsPerSecondTotal = 0).MaxSectionsPerSecondTotal,
            "a zero total rate becomes one, not a stall");
        c.Eq(1, Sanitized(cfg => cfg.MaxSectionsPerSecondPerPlayer = -5).MaxSectionsPerSecondPerPlayer,
            "a negative per-player rate becomes one");

        c.Eq(256, Sanitized(cfg => cfg.PregenRadiusChunks = 99999).PregenRadiusChunks,
            "pre-generation radius is capped at 256 chunks");
        c.Eq(0, Sanitized(cfg => cfg.PregenRadiusChunks = -1).PregenRadiusChunks,
            "a negative pre-generation radius means off");
        c.Eq(64, Sanitized(cfg => cfg.PregenColumnsPerSecond = 1000).PregenColumnsPerSecond,
            "pre-generation rate is capped");
        c.Eq(1, Sanitized(cfg => cfg.PregenColumnsPerSecond = 0).PregenColumnsPerSecond,
            "a zero pre-generation rate becomes one");

        c.Eq(64, Sanitized(cfg => cfg.SweepColumnsPerSecond = 1000).SweepColumnsPerSecond,
            "sweep rate is capped");
        c.Eq(1, Sanitized(cfg => cfg.SweepColumnsPerSecond = 0).SweepColumnsPerSecond,
            "a zero sweep rate becomes one, not a stall");
        c.Eq(512, Sanitized(cfg => cfg.DirectImportColumnsPerSecond = 1000).DirectImportColumnsPerSecond,
            "direct import rate is capped at 512 columns per second");
        c.Eq(1, Sanitized(cfg => cfg.DirectImportColumnsPerSecond = 0).DirectImportColumnsPerSecond,
            "a zero direct import rate becomes one");
        c.Eq(16, Sanitized(cfg => cfg.RefreshColumnsPerSecond = 1000).RefreshColumnsPerSecond,
            "the snow campaign rate cannot exceed the tested startup cadence");
        c.Eq(0, Sanitized(cfg => cfg.RefreshColumnsPerSecond = -1).RefreshColumnsPerSecond,
            "a negative refresh rate disables the rolling pass");
        c.Eq(0, Sanitized(cfg => cfg.RefreshColumnsPerSecond = 0).RefreshColumnsPerSecond,
            "zero remains the explicit rolling-refresh off switch");
        RetiredSweepRadius(c);

        c.Eq(256, Sanitized(cfg => cfg.GenerateMaxRadiusChunks = 99999).GenerateMaxRadiusChunks,
            "the generate ceiling is capped at 256 chunks");
        c.Eq(0, Sanitized(cfg => cfg.GenerateMaxRadiusChunks = -1).GenerateMaxRadiusChunks,
            "a negative generate ceiling means off");
        c.Eq(64, Sanitized(cfg => cfg.GenerateColumnsPerSecond = 1000).GenerateColumnsPerSecond,
            "generate rate is capped");
        c.Eq(1, Sanitized(cfg => cfg.GenerateColumnsPerSecond = 0).GenerateColumnsPerSecond,
            "a zero generate rate becomes one, not a stall");
        c.Eq(256, Sanitized(cfg => cfg.GenerateMaxInFlight = 99999).GenerateMaxInFlight,
            "the in-flight cap is bounded");
        c.Eq(1, Sanitized(cfg => cfg.GenerateMaxInFlight = 0).GenerateMaxInFlight,
            "a zero in-flight cap becomes one");

        c.Eq(256, Sanitized(cfg => cfg.WorldGenMaxRadiusChunks = 99999).WorldGenMaxRadiusChunks,
            "real-generation radius is capped at 256 chunks");
        c.Eq(0, Sanitized(cfg => cfg.WorldGenMaxRadiusChunks = -1).WorldGenMaxRadiusChunks,
            "a negative real-generation ceiling means off");
        c.Eq(8, Sanitized(cfg => cfg.WorldGenMaxRadiusChunks = 8).WorldGenDefaultRadiusChunks,
            "the real-generation default clamps to its ceiling");
        c.Eq(1200, Sanitized(cfg => cfg.WorldGenMaxInFlight = 99999).WorldGenMaxInFlight,
            "kept real columns remain below the engine's 2000-entry queue");
        c.Eq(900, Sanitized(cfg =>
            {
                cfg.WorldGenQueueTarget = 99999;
                cfg.WorldGenMaxInFlight = 1200;
            }).WorldGenQueueTarget,
            "the engine queue target preserves neighbour-expansion headroom");
        var crossedWorldGen = Sanitized(cfg =>
        {
            cfg.WorldGenQueueTarget = 900;
            cfg.WorldGenMaxInFlight = 24;
        });
        c.Eq(24, crossedWorldGen.WorldGenQueueTarget,
            "the queue target cannot exceed the kept-column bound");
        c.Eq(16, Sanitized(cfg => cfg.WorldGenDirtySectionLimit = 0).WorldGenDirtySectionLimit,
            "the save-count gate cannot be disabled into a zero stall");
        c.Eq(4096, Sanitized(cfg => cfg.WorldGenDirtySectionLimit = 99999).WorldGenDirtySectionLimit,
            "the save-count gate is bounded");
        c.Eq(10, Sanitized(cfg => cfg.WorldGenOldestDirtySeconds = 0).WorldGenOldestDirtySeconds,
            "the oldest-save gate retains a safety minimum");
        c.Eq(600, Sanitized(cfg => cfg.WorldGenOldestDirtySeconds = 99999).WorldGenOldestDirtySeconds,
            "the oldest-save gate is bounded at ten minutes");
        c.Eq(LodSilhouetteBuilder.MinReachBlocks,
            Sanitized(cfg => cfg.SilhouetteReachBlocks = -1).SilhouetteReachBlocks,
            "a dedicated silhouette reach cannot fall below one tile ring's useful minimum");
        c.Eq(LodSilhouetteBuilder.MaxReachBlocks,
            Sanitized(cfg => cfg.SilhouetteReachBlocks = 99999).SilhouetteReachBlocks,
            "a dedicated silhouette reach cannot exceed the distance scale");
        c.Eq(1, Sanitized(cfg => cfg.SilhouettePreviewsPerSecond = 0).SilhouettePreviewsPerSecond,
            "a zero silhouette preview rate cannot stall the builder");
        c.Eq(64, Sanitized(cfg => cfg.SilhouettePreviewsPerSecond = 9999).SilhouettePreviewsPerSecond,
            "the silhouette preview rate is bounded");

        // The cross-field clamp. A lowered ceiling must never leave a default the
        // command itself then refuses as out of range.
        c.Eq(8, Sanitized(cfg => cfg.GenerateMaxRadiusChunks = 8).GenerateDefaultRadiusChunks,
            "the default radius clamps down to a lowered ceiling");
        c.Eq(0, Sanitized(cfg => cfg.GenerateMaxRadiusChunks = 0).GenerateDefaultRadiusChunks,
            "a zero ceiling zeroes the default radius too");
        c.Eq(32, Sanitized(cfg => cfg.GenerateDefaultRadiusChunks = 32).GenerateDefaultRadiusChunks,
            "an in-range default radius is preserved exactly");

        // The invariant that matters downstream: WithinServeRadius squares this value and
        // compares it against a squared distance, so a negative would compare as positive
        // and quietly serve a radius the admin never asked for.
        c.True(Sanitized(cfg => cfg.ServeRadiusBlocks = -1).ServeRadiusBlocks >= 0,
            "the serve radius is never left negative");
        c.Eq(512, Sanitized(cfg => cfg.ServeRadiusBlocks = 512).ServeRadiusBlocks,
            "an in-range serve radius is preserved exactly");
        c.Eq(0, Sanitized(cfg => cfg.ServeRadiusBlocks = 0).ServeRadiusBlocks,
            "zero is preserved, and means unlimited");

        // Sanitize must be idempotent: it runs on load and the result is written back to
        // disk, so a second run on its own output has to be a no-op or the file drifts
        // every restart.
        var once = Sanitized(cfg => { cfg.ServeRadiusBlocks = -7; cfg.MaxSectionsPerSecondTotal = 9999; });
        var twice = Sanitized(cfg =>
        {
            cfg.ServeRadiusBlocks = once.ServeRadiusBlocks;
            cfg.MaxSectionsPerSecondTotal = once.MaxSectionsPerSecondTotal;
        });
        c.Eq(once.ServeRadiusBlocks, twice.ServeRadiusBlocks, "sanitize is idempotent for the radius");
        c.Eq(once.MaxSectionsPerSecondTotal, twice.MaxSectionsPerSecondTotal,
            "sanitize is idempotent for the rate");
    }

    /// <summary>Describe() is what /dlserver prints, so admins read these words to check their config took.</summary>
    static void Description(Check c)
    {
        string text = new LodServerConfig().Describe();
        c.True(text.Contains("capture on"), "the description reports capture state");
        c.True(text.Contains("serving on"), "the description reports serving state");
        c.True(text.Contains("8192 blocks"), "the description reports the radius in blocks");

        var unlimited = new LodServerConfig { ServeRadiusBlocks = 0 };
        c.True(unlimited.Describe().Contains("unlimited"), "a zero radius is described as unlimited");

        var off = new LodServerConfig { EnableCapture = false, EnableServing = false };
        c.True(off.Describe().Contains("capture off"), "capture off is described");
        c.True(off.Describe().Contains("serving off"), "serving off is described");

        c.True(text.Contains("sweep all explored land"), "the description reports the sweep's reach");
        c.True(text.Contains("refresh 1/s"), "the description reports the snow campaign rate");
        c.True(new LodServerConfig { SweepSavegame = false }.Describe().Contains("sweep off"),
            "a disabled sweep is described as off");
        c.True(new LodServerConfig { RefreshColumnsPerSecond = 0 }.Describe().Contains("refresh off"),
            "disabled automatic snow refresh is described as off");

        c.True(text.Contains("generate on request up to 128 chunks"),
            "the description reports the generate ceiling");
        c.True(new LodServerConfig { EnableGenerateCommand = false }.Describe().Contains("generate off"),
            "disabled generation is described as off");
        c.True(text.Contains("world generation on request up to 256 chunks, queue 120"),
            "the description reports real generation and its queue target");
        c.True(new LodServerConfig { EnableWorldGeneration = false }.Describe()
                .Contains("world generation off"),
            "disabled real generation is described as off");
    }

    /// <summary>
    /// The sweep's radius setting, retired in 0.5.1, through the same Newtonsoft calls the game
    /// uses to load and store mod configs. Every server that ever ran the mod has 128 written in
    /// its file, so a radius that was still honoured would keep "all explored land" from ever
    /// reaching them; and 0 was a documented off switch, so it must stay off.
    /// </summary>
    static void RetiredSweepRadius(Check c)
    {
        LodServerConfig Loaded(string json)
        {
            LodServerConfig config = Newtonsoft.Json.JsonConvert.DeserializeObject<LodServerConfig>(json)!;
            config.Sanitize();
            return config;
        }

        c.True(Loaded("{\"SweepSavegame\": true, \"SweepRadiusChunks\": 128}").SweepEnabled,
            "an old file's saved radius no longer limits or disables the sweep");
        c.False(Loaded("{\"SweepSavegame\": true, \"SweepRadiusChunks\": 0}").SweepEnabled,
            "an old file that switched the sweep off with a zero radius keeps it off");
        c.False(Loaded("{\"SweepSavegame\": true, \"SweepRadiusChunks\": 0}").SweepSavegame,
            "that off switch moves onto SweepSavegame, so it survives the setting's removal");
        c.True(Loaded("{\"SweepSavegame\": true}").SweepEnabled,
            "a file without the old setting sweeps");

        string stored = Newtonsoft.Json.JsonConvert.SerializeObject(
            Loaded("{\"SweepSavegame\": true, \"SweepRadiusChunks\": 64}"),
            Newtonsoft.Json.Formatting.Indented);
        c.False(stored.Contains("SweepRadiusChunks", StringComparison.Ordinal),
            "the retired setting is not written back to the file");
        c.True(stored.Contains("\"SweepSavegame\": true", StringComparison.Ordinal),
            "the on/off switch still is");
    }

    static LodServerConfig Sanitized(Action<LodServerConfig> setup)
    {
        var config = new LodServerConfig();
        setup(config);
        config.Sanitize();
        return config;
    }
    /// <summary>
    /// The client's GPU path switches, which are saved and, since 0.3.103, default ON.
    ///
    /// A fresh install has no config file, so these defaults ARE what every new player gets.
    /// They were off for as long as the path was an experiment, and the reasoning is worth
    /// keeping because it says what had to change: batching suspends the delayed occlusion
    /// queries, which were worth 170 to 500 FPS on a hill view, and depth culling could not
    /// pay for itself while cached terrain could not occlude cached terrain. The same-frame
    /// near/far split answered the second, the measured far-command suppression answered the
    /// first, and the 0.3.101 texel-mapping fix closed the correctness defect that stood in
    /// the way. The owner made the call to default it on.
    ///
    /// This check is still here for the same reason it always was: a default flipped by
    /// ACCIDENT is silent, because the symptom is somebody else's frame rate. It now pins the
    /// deliberate value rather than the cautious one. Note that these are not a capability
    /// claim - a failed probe, shader, allocation or draw still selects the legacy renderer.
    /// </summary>
    static void ClientGpuDefaults(Check c)
    {
        var config = new VintageHorizonsConfig();

        c.True(config.GpuArenas, "the regional arenas are on for a fresh install");
        c.True(config.IndirectDraw, "batched drawing is on for a fresh install");
        c.True(config.DepthCull, "depth culling is on for a fresh install");
        c.True(config.LateDepthPicture, "and so is the same-frame near/far split");

        // The settings the mod has always shipped, checked alongside so a new field cannot
        // quietly change one of them.
        c.True(config.ChunkMask, "the chunk mask stays on by default");
        c.True(config.BlendPipeline,
            "seam blending and L0 textures stay on for a fresh install");
        c.False(config.HideLodModNotice, "and the login notice about other LOD mods shows until hidden");
    }

    static void ClientLoadingDefaults(Check c)
    {
        c.True(new VintageHorizonsConfig().LoadWhilePaused,
            "a fresh install keeps bounded LOD loading moving behind the pause menu");
        c.True(PausedLodLoadingPolicy.IsDue(1_000, long.MinValue),
            "the first paused render may pump immediately");
        c.False(PausedLodLoadingPolicy.IsDue(1_049, 1_000),
            "paused renders cannot pump faster than the ordinary game-tick cadence");
        c.True(PausedLodLoadingPolicy.IsDue(1_050, 1_000),
            "paused loading resumes exactly at the 50 ms cadence");
        c.True(PausedLodLoadingPolicy.IsDue(5, 100),
            "a monotonic-clock reset cannot strand paused loading");
    }

    /// <summary>
    /// Pre-release review B5: the command dials parsed numbers with the PC's language, so on a
    /// German-language PC ".dlband width 1.5" was refused. Both separators now read the same
    /// on any PC.
    /// </summary>
    static void TypedNumbersReadOnAnyPc(Check c)
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            foreach (string culture in new[] { "en-US", "de-DE" })
            {
                System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo(culture);
                c.True(VintageHorizonsModSystem.TryParseSetting("1.5", out float dot) && dot == 1.5f,
                    $"'1.5' is one and a half on a {culture} PC");
                c.True(VintageHorizonsModSystem.TryParseSetting("1,5", out float comma) && comma == 1.5f,
                    $"and so is '1,5'");
                c.True(VintageHorizonsModSystem.TryParseSetting(" 48 ", out float whole) && whole == 48f,
                    "a whole number with spaces around it reads");
                c.False(VintageHorizonsModSystem.TryParseSetting("wide", out _), "a word is still refused");
                c.False(VintageHorizonsModSystem.TryParseSetting(null, out _), "and so is nothing at all");
            }
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }
}
