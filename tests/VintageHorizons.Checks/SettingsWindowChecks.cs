using System.Text.RegularExpressions;
using VintageHorizons.Net;

namespace VintageHorizons.Checks;

/// <summary>
/// The settings window (owner, 2026-10-19): General and Generate, plus Developer while General's
/// Developer options switch is on. Every tuning dial is on Developer, one group at a time; Farseer,
/// the seam fog, all-cores collection and the no-sampler warning are on General, in two columns.
/// </summary>
public static class SettingsWindowChecks
{
    public static void Run(Check c)
    {
        DeveloperIsOptIn(c);
        DeveloperGroupsCoverEveryDial(c);
        RainDials(c);
        FarseerRowOnGeneral(c);
        GenerateReadsAsAFlow(c);
        NoticePointsAtTheSettings(c);
        LayoutStaysClear(c);
    }


    static void DeveloperIsOptIn(Check c)
    {
        int[] hidden = VintageHorizonsConfigDialog.VisibleTabs(false);
        int[] shown = VintageHorizonsConfigDialog.VisibleTabs(true);
        // Owner, 2026-11-03: the Plants tab became a Developer group, with Plant Detail on General.
        c.Eq(2, hidden.Length, "without Developer options: General and Generate");
        c.Eq(3, shown.Length, "with them, Developer as well");
        c.Eq(VintageHorizonsConfigLayout.PlannedTabCount, shown.Length, "the strip is sized for all three");
        c.True(shown.Select((tab, i) => tab == i).All(x => x) && shown.Take(2).SequenceEqual(hidden),
            "a tab's id is its position, and hiding Developer moves no other tab");
        int? general = VintageHorizonsConfigDialog.TabNamed("general");
        c.True(general == shown[0]
                && VintageHorizonsConfigDialog.TabNamed("Farseer") == general
                && VintageHorizonsConfigDialog.TabNamed("performance") == general
                && VintageHorizonsConfigDialog.TabNamed("Developer") == shown[2]
                && VintageHorizonsConfigDialog.TabNamed("plants") == shown[2]
                && VintageHorizonsConfigDialog.TabNamed("aa") == shown[2]
                && VintageHorizonsConfigDialog.TabNamed("nonsense") == null,
            ".dlconfig opens a tab named in any case; Farseer and Performance open General, AA and plants Developer");
        c.True(VintageHorizonsConfigDialog.DeveloperGroupNamed("Plants") == 4
                && VintageHorizonsConfigDialog.DeveloperGroupNamed("aa") == 0
                && VintageHorizonsConfigDialog.DeveloperGroupNamed("general") == null,
            ".dlconfig plants opens Developer on its Plants group");

        c.False(new VintageHorizonsConfig().ShowDeveloperOptions, "a fresh install hides Developer");
        string dialog = Source("Gui", "VintageHorizonsConfigDialog.cs");
        string mod = Source("VintageHorizonsModSystem.cs");
        c.True(mod.Contains("config.ShowDeveloperOptions = on;", StringComparison.Ordinal)
                && mod.Contains("new DeveloperOptionsTuning(config.ShowDeveloperOptions", StringComparison.Ordinal)
                && dialog.Contains("\"developer-options\"", StringComparison.Ordinal),
            "the Developer options switch is on General and remembered in the mod's config");
        c.True(dialog.Contains("if (Array.IndexOf(VisibleTabs(showDeveloper), tab) < 0) return false;", StringComparison.Ordinal)
                && mod.Contains("if (!configDialog!.ShowTab(tab))", StringComparison.Ordinal),
            ".dlconfig developer says so instead of opening a hidden tab");
        c.False(dialog.Contains("show-advanced", StringComparison.Ordinal)
                || mod.Contains("ShowAdvancedSettings", StringComparison.Ordinal),
            "there is no Advanced switch and nothing remembers one");
    }

    static void DeveloperGroupsCoverEveryDial(Check c)
    {
        string dialog = Source("Gui", "VintageHorizonsConfigDialog.cs");
        c.True(dialog.Contains("\"Anti-aliasing\", \"Farseer\", \"Seam fog\"", StringComparison.Ordinal)
                && dialog.Contains("\"developer-groups\");", StringComparison.Ordinal)
                && dialog.Contains("GetHorizontalTabs(\"developer-groups\").activeElement = developerGroup;", StringComparison.Ordinal),
            "Developer picks its groups from sub-tabs at the top of the page, with Farseer shortened");
        c.False(dialog.Contains("clouds.Status()", StringComparison.Ordinal),
            "Developer > Clouds omits the wall of diagnostic status text at the bottom");
        c.False(dialog.Contains("pendingAllCores = false;", StringComparison.Ordinal),
            "Defaults leaves the all-cores collector as it is (owner, 2026-10-19)");
        c.True(dialog.Contains("foreach (LodTaaSliders.Row row in LodTaaSliders.All)", StringComparison.Ordinal)
                && dialog.Contains("\"taa-show\"", StringComparison.Ordinal),
            "the anti-aliasing group has every dial and the tint switch");
        c.True(dialog.Contains("\"silhouette-reach\"", StringComparison.Ordinal)
                && dialog.Contains("SilhouetteRow[] rows = GroupRows(fog);", StringComparison.Ordinal)
                && dialog.Contains("row.Key.StartsWith(\"sil-fog\", StringComparison.Ordinal) == fog", StringComparison.Ordinal),
            "Farseer look has the reach and the look dials, Seam fog the fog dials, split by key");
        c.True(dialog.Contains("foreach (SilhouetteRow row in GroupRows(developerGroup == SeamFogGroup))\n                    pendingSilhouettes = row.Write(pendingSilhouettes, row.Read(defaults));",
                StringComparison.Ordinal),
            "Defaults on Developer resets only the group on show");
    }

    static void RainDials(Check c)
    {
        string dialog = Source("Gui", "VintageHorizonsConfigDialog.cs");
        string clouds = Regex.Match(dialog, @"CloudDial\[\] CloudDials =\s*\{([\s\S]*?)\};").Groups[1].Value;
        (string Key, string Title, string Field, int Max, string Command, string Range)[] expected =
        [
            ("rain-tone", "Rain tone", "RainTone", 150, "raintone", "0-1.5"),
            ("rain-density", "Rain density", "RainDensity", 400, "raindensity", "0-4"),
            ("rain-tufts", "Rain tufts", "RainTuftGain", 100, "tufts", "0-1"),
            ("rain-tuft-speed", "Rain tuft fall", "RainTuftFallSpeed", 12800, "tuftspeed", "0-128"),
            ("rain-tuft-bend", "Rain tuft bend", "RainTuftBend", 200, "tuftbend", "0-2"),
            ("rain-eddy-speed", "Rain eddy speed", "RainEddySpeed", 300, "eddies", "0-3"),
            ("rain-shaft-weave", "Rain shaft weave", "RainShaftWeave", 200, "shaftweave", "0-2"),
        ];
        string mod = Source("VintageHorizonsModSystem.cs");
        var entries = Regex.Split(clouds, @"(?=\bnew\("")").Where(entry => entry.TrimStart().StartsWith("new(")).ToArray();
        c.Eq(expected.Length, entries.Length, "Developer > Clouds shows seven rain dials");
        foreach (var ((key, title, field, max, command, range), entry) in expected.Zip(entries))
        {
            c.True(entry.StartsWith($"new(\"{key}\", \"{title}\",", StringComparison.Ordinal)
                && entry.Contains($"(.dlclouds {command})", StringComparison.Ordinal)
                && entry.Contains($"{max}, look => look.{field}, (look, v) => look with {{ {field} = v }}", StringComparison.Ordinal),
                $"{title} has the expected order, key, maximum and CloudLook binding");
            c.True(mod.Contains($"\"{command}\" => look with {{ {field} = dial }}", StringComparison.Ordinal)
                && mod.Contains($"{command} {range}", StringComparison.Ordinal),
                $".dlclouds {command} sets the same value and reports its range in help");
        }
        c.True(clouds.Contains("Label: value => $\"{value / 100} b/s\", Step: 100", StringComparison.Ordinal),
            "the fall slider displays whole blocks/s and advances one block/s per step");

        string storms = Regex.Match(dialog, @"CloudDial\[\] StormCloudDials =\s*\{([\s\S]*?)\};").Groups[1].Value;
        string darkening = Regex.Match(storms, @"new\(""storm-darkening"", ""Storm darkening"",([\s\S]*?)\}\),").Value;
        c.True(darkening.Contains("125, look => look.StormDarkening, (look, v) => look with { StormDarkening = v }",
                StringComparison.Ordinal)
            && mod.Contains("\"stormdarkening\" => look with { StormDarkening = dial }", StringComparison.Ordinal)
            && mod.Contains("| stormdarkening 0-1.25 |", StringComparison.Ordinal),
            "the Storm darkening slider reaches 125% and chat help reports the same range");
        string darkeningTip = string.Concat(Regex.Matches(darkening, "\"([^\"]*)\"").Skip(2).Select(match => match.Groups[1].Value));
        c.Eq("Dims clouds above precipitation. At 100%, full-strength rain and hail can reduce cloud brightness by up to 75%, "
            + "and snow by up to 18%. (.dlclouds stormdarkening)", darkeningTip,
            "Storm darkening gives the correct rain, hail and snow brightness reductions");

        int rainRows = (entries.Length + 1) / 2;
        int stormRows = (Regex.Matches(storms, "new\\(\"").Count + 1) / 2;
        string layout = Regex.Match(dialog, @"void ComposeCloudSwitches\(GuiComposer composer\)([\s\S]*?)void ComposeCloudDial\(").Groups[1].Value;
        c.True(Regex.IsMatch(layout, @"for \(int i = 0; i < CloudDials.Length; i\+\+\)\s*\{\s*double x = VintageHorizonsConfigLayout.ColumnX\(i % 2\);"
            + @"\s*ComposeCloudDial\(composer, CloudDials\[i\], y \+ i / 2 \* CloudDialRowHeight, x, x \+ 168, 165\);\s*\}"
            + @"\s*y \+= \(\(CloudDials.Length \+ 1\) / 2\) \* CloudDialRowHeight;\s*for \(int i = 0; i < StormCloudDials.Length;"),
            "rain uses two columns and advances by its full row count before the storm dials");
        c.True(rainRows + stormRows == 6 && VintageHorizonsConfigLayout.Height == 640 && VintageHorizonsConfigLayout.VersionY == 566
            && VintageHorizonsConfigLayout.DialRowsY + 2 * VintageHorizonsConfigLayout.VisualRowHeight + 18
                + (rainRows + stormRows - 1) * VintageHorizonsConfigDialog.CloudDialRowHeight + 30
                <= VintageHorizonsConfigLayout.VersionY,
            "the Rain and Storm dials fit above the version line in Developer > Clouds");
    }

    static void FarseerRowOnGeneral(Check c)
    {
        string dialog = Source("Gui", "VintageHorizonsConfigDialog.cs");
        c.True(dialog.Contains("const string FarseerTitle = \"Farseer Horizon\";", StringComparison.Ordinal)
                && dialog.Contains("\"silhouette-enabled\", FarseerTitle, FarseerCost,", StringComparison.Ordinal)
                && dialog.Contains("\"silhouette-enabled\"", StringComparison.Ordinal)
                && dialog.Contains("\"silhouette-fog\"", StringComparison.Ordinal),
            "Farseer and the seam fog have their switches on General");
        c.True(dialog.Contains("bool noSampler = silhouettes.NoSampler();", StringComparison.Ordinal)
                && dialog.Contains("noSampler ? FarseerTip + \"\\n\\n\" + NoSamplerWarning : FarseerTip", StringComparison.Ordinal)
                && dialog.Contains("ElementBounds.Fixed(noteX, Y(VintageHorizonsConfigLayout.GridRowY(0) + 5), noteWidth, 22)", StringComparison.Ordinal),
            "with no sampler mod Farseer's row shows a short red note beside its title, and its hover explains (owner, 2026-11-03)");
        c.True(VintageHorizonsConfigDialog.NoSamplerNote == "NO SAMPLER",
            "the note fits between Farseer's title and its cost word");
        c.True(dialog.Contains("pendingSilhouettes = LodPreset.Quality.ApplyTo(pendingSilhouettes);", StringComparison.Ordinal),
            "Defaults is the Quality preset, Farseer's switches and reach included");
        string mod = Source("VintageHorizonsModSystem.cs");
        string prompt = Source("Gui", "LodPresetPrompt.cs");
        c.False(new VintageHorizonsConfig().PresetPromptShown, "a fresh install asks for a preset once");
        c.True(prompt.Contains("for (int i = 0; i < columns; i++)", StringComparison.Ordinal)
                && prompt.Contains("closed();", StringComparison.Ordinal)
                && mod.Contains("config.PresetPromptRound = LodPresetPrompt.PromptRound;", StringComparison.Ordinal),
            "the prompt offers every preset and, however it closes, is not shown again this round");
        c.Eq(0, new VintageHorizonsConfig().PresetPromptRound, "a config from before rounds reads round 0");
        c.True(LodPresetPrompt.PromptRound == 2
                && mod.Contains("if (config.PresetPromptRound >= LodPresetPrompt.PromptRound)", StringComparison.Ordinal),
            "so a player who answered 0.5.0's prompt is asked once more for 0.5.2's presets (owner, 2026-11-03)");
        c.Eq("Quality (Recommended)", LodPresetPrompt.ButtonLabel(LodPreset.Quality),
            "the prompt steers players to Quality (owner, 2026-11-03)");
        c.Eq("Max", LodPresetPrompt.ButtonLabel(LodPreset.Max), "and names the others plainly");
    }

    static void GenerateReadsAsAFlow(Check c)
    {
        c.Eq(VintageHorizonsConfigDialog.WorldGenIdleHint,
            VintageHorizonsConfigDialog.WorldGenPageMessage(EnumWorldGenRemoteState.Idle,
                "[Landscapes] No savegame world-generation job has run. Use /dlworldgen start ..."),
            "at rest the page explains its buttons instead of quoting the chat command");
        c.Eq("", VintageHorizonsConfigDialog.WorldGenPageMessage(EnumWorldGenRemoteState.Running, "x"),
            "while running, the progress text carries the message, so it is not repeated");
        c.Eq("[Landscapes] Interrupted world-generation job available: 10/20 durable columns.",
            LodWorldGenPageMath.PageText(
                "[Landscapes] Interrupted world-generation job available: 10/20 durable columns. "
                + "Use /dlworldgen resume or stop."),
            "a command tail is dropped where the page has the buttons");
        c.Eq("Ready. Confirm within two minutes.",
            VintageHorizonsConfigDialog.WorldGenPageMessage(EnumWorldGenRemoteState.Prepared,
                "Ready. Confirm within two minutes."),
            "a prepared job's message shows as the server wrote it");
        c.Eq("Ready.", LodWorldGenPageMath.PageText("Ready."), "a message without one is unchanged");
        c.Eq("", LodWorldGenPageMath.PageText(null), "and no message is empty");

        c.False(VintageHorizonsConfigDialog.ShowsWorldGenProgress(EnumWorldGenRemoteState.Idle),
            "no progress bar at rest");
        c.False(VintageHorizonsConfigDialog.ShowsWorldGenProgress(EnumWorldGenRemoteState.Prepared),
            "nor while a prepared job waits for Confirm");
        c.True(VintageHorizonsConfigDialog.ShowsWorldGenProgress(EnumWorldGenRemoteState.Running)
                && VintageHorizonsConfigDialog.ShowsWorldGenProgress(EnumWorldGenRemoteState.Paused)
                && VintageHorizonsConfigDialog.ShowsWorldGenProgress(EnumWorldGenRemoteState.Complete),
            "from the start of a run until the next Prepare");

        string dialog = Source("Gui", "VintageHorizonsConfigDialog.cs");
        c.True(dialog.Contains("if (shownTab == GenerateTab) return;", StringComparison.Ordinal),
            "Generate has no Save, Cancel or Defaults: it works through its own buttons");
        c.True(dialog.Contains("worldGen.Save(pendingWorldGen.Normalize(ServerWorldGenMaxRadius()));\n\n        int x",
                StringComparison.Ordinal),
            "so Prepare is what remembers the chosen area");
        c.False(dialog.Contains("Balanced (engine default)", StringComparison.Ordinal),
            "and the preset line that looked like a choice is gone");
    }

    static void NoticePointsAtTheSettings(Check c)
    {
        c.True(LodModNotice.SettingsPointer.Contains(".dlconfig", StringComparison.Ordinal)
                && LodModNotice.SettingsPointer.Contains("Landscapes", StringComparison.Ordinal),
            "the login notice names both ways to the settings");
        string notice = Source("Gui", "LodModNotice.cs");
        c.True(notice.Contains("composer.AddButton(\"Open settings\", OnOpenSettings", StringComparison.Ordinal)
                && notice.Contains("+ \"\\n\\n\" + SettingsPointer", StringComparison.Ordinal),
            "and offers a button that opens them, under either form of the notice");
        string mod = Source("VintageHorizonsModSystem.cs");
        c.True(mod.Contains("\"dodenslandscapes-notice-settings\"", StringComparison.Ordinal),
            "the button opens the window once the notice has finished with the click");
    }

    static void LayoutStaysClear(Check c)
    {
        c.True(VintageHorizonsConfigLayout.LodTitleY + 28 <= VintageHorizonsConfigLayout.AutoNoteY
                && VintageHorizonsConfigLayout.AutoNoteY + 22 <= VintageHorizonsConfigLayout.ScaleY,
            "one title heads the page, with the line on Automatic between it and the bar (owner, 2026-10-19)");
        string dialog = Source("Gui", "VintageHorizonsConfigDialog.cs");
        c.True(dialog.Contains("\"LOD Thresholds (Drag to adjust)\"", StringComparison.Ordinal)
                && !dialog.Contains("draw-distance-label", StringComparison.Ordinal)
                && !dialog.Contains("threshold-help", StringComparison.Ordinal)
                && dialog.Contains("AddTip(composer, ScaleHelp,", StringComparison.Ordinal),
            "the draw-distance readout and help line are gone; the help is the title's hover");
        c.True(VintageHorizonsConfigLayout.ShowTaaY + 32 <= VintageHorizonsConfigLayout.VersionY
                && VintageHorizonsConfigLayout.VersionY + 18 <= VintageHorizonsConfigLayout.ButtonY
                && dialog.Contains("GetMod(\"dodenslandscapes\")?.Info?.Version", StringComparison.Ordinal),
            "off General the version sits above Save, clear of the rows and buttons, as the game loaded it (owner, 2026-11-03)");

        // Owner, 2026-11-03: cost words from Session 124's measurements.
        var costs = VintageHorizonsConfigDialog.Rows.Concat(VintageHorizonsConfigDialog.PlantRows)
            .ToDictionary(row => row.Key, row => row.Cost);
        c.True(costs["seam-blending"] == "Low" && costs["climate-tint"] == "Low" && costs["distant-aa"] == "Low"
                && costs["plant-textures"] == "Low",
            "seam blending, close biome colours, anti-aliasing and Plant Textures (it carries leaf shapes) are Low");
        c.True(new[] { "climate-range", "leaf-season", "half-blocks", "water-effects", "distant-lights",
                    "fruit-tree-colors", "crop-shapes", "reed-shapes", "vine-shapes", "forage-markers",
                    "flower-sheets", "bush-textures" }.All(key => costs[key] == "Minimal"),
            "everything the bench could not measure says Minimal");
        c.True(costs.Values.All(word => word is "Minimal" or "Low" or "Moderate" or "High"),
            "every cost word is on the four-word scale");
        c.True(dialog.Contains("const string FarseerCost = \"Low\";", StringComparison.Ordinal)
                && dialog.Contains("const string SeamFogCost = \"Varies\";", StringComparison.Ordinal),
            "Farseer stays Low and the seam fog says Varies, its cost following how much fog is on screen (owner)");
        c.True(dialog.Contains("\"Plant Detail\", \"Low\", PlantDetailTip, OnPlantDetailChanged", StringComparison.Ordinal)
                && dialog.Contains("else if (developerGroup == PlantsGroup) ComposePlantDials(composer);", StringComparison.Ordinal)
                && dialog.Contains("\"Seam band\", \"Plants\", \"Clouds\", \"Shadows\", \"Haze\", \"Lightning\" }", StringComparison.Ordinal),
            "Plant Detail is on General and each plant feature under Developer > Plants (owner, 2026-11-03)");

        // Owner, 2026-11-17 / 2026-11-24: Far Clouds, far weather and rain shafts live under Developer > Clouds,
        // and cloud/terrain shadow switches and dials (including shadow face contrast) live under Developer > Shadows.
        c.True(dialog.Contains("else if (developerGroup == CloudsGroup) ComposeCloudSwitches(composer);", StringComparison.Ordinal)
                && dialog.Contains("else if (developerGroup == ShadowsGroup) ComposeShadowDials(composer);", StringComparison.Ordinal)
                && dialog.Contains("\"far-clouds\"", StringComparison.Ordinal)
                && dialog.Contains("\"far-weather\"", StringComparison.Ordinal)
                && dialog.Contains("\"cloud-shadows\"", StringComparison.Ordinal)
                && dialog.Contains("\"terrain-shadows-on\"", StringComparison.Ordinal)
                && dialog.Contains("\"shadow-contrast\"", StringComparison.Ordinal)
                && dialog.Contains("\"rain-shafts\"", StringComparison.Ordinal)
                && dialog.Contains("clouds.Save(pendingFarClouds, pendingCloudFill, pendingCloudShadows, pendingRainShafts,", StringComparison.Ordinal)
                && VintageHorizonsConfigDialog.DeveloperGroupNamed("Clouds") == 5
                && VintageHorizonsConfigDialog.DeveloperGroupNamed("Shadows") == 6
                && VintageHorizonsConfigDialog.TabNamed("clouds") == VintageHorizonsConfigDialog.TabNamed("developer")
                && VintageHorizonsConfigDialog.TabNamed("shadows") == VintageHorizonsConfigDialog.TabNamed("developer"),
            "Developer > Clouds holds Far Clouds/weather/rain and Developer > Shadows holds shadow switches and dials; .dlconfig clouds/shadows open them");
        c.True(dialog.Contains("if (shownTab == DeveloperTab && developerGroup != PlantsGroup)", StringComparison.Ordinal),
            "Defaults on Developer > Plants resets the plants, not the Farseer look dials");

        // An open drop-down list lies over rows whose tips showed through it (owner, 2026-11-03).
        c.True(!dialog.Contains(".AddHoverText(", StringComparison.Ordinal)
                    || dialog.Split(".AddHoverText(").Length == 2,
            "every tip goes through AddTip, so the frame hook knows it");
        c.True(dialog.Contains("dropDownKeys.Add(\"leaf-shape\");", StringComparison.Ordinal)
                && dialog.Contains("listMenu?.IsOpened == true", StringComparison.Ordinal)
                && dialog.Contains("SetAutoDisplay(!listOpen)", StringComparison.Ordinal)
                && dialog.Contains("new FrameHook(capi, OnFrame)", StringComparison.Ordinal),
            "while a drop-down list is open no tip on the page shows");
        string scaleElement = Source("Gui", "LodThresholdScaleElement.cs");
        c.Eq(0, LodThresholdScaleLayout.SnapCloudReach(32), "far left selects vanilla clouds");
        c.Eq(500, LodThresholdScaleLayout.SnapCloudReach(300), "the active Clouds grid has a 500-block minimum");
        c.Eq(0, LodThresholdScaleLayout.SnapRainReach(LodThresholdScaleLayout.MinScaleDistance),
            "far left turns the Rain reach off");
        c.Eq(1_250, LodThresholdScaleLayout.SnapRainReach(1268), "Rain reach is independent of Clouds reach");
        c.Eq(5_000, LodThresholdScaleLayout.SnapRainReach(9000), "Rain reach stops at the weather-grid limit");
        c.True(scaleElement.Contains("OnLockedMarkerGrabbed?.Invoke();", StringComparison.Ordinal)
                && dialog.Contains("OnLockedMarkerGrabbed = FlashAutomatic,", StringComparison.Ordinal)
                && dialog.Contains("\"auto-label\"", StringComparison.Ordinal),
            "grabbing a locked L1-L6 handle flashes the Automatic label red");
        c.True(dialog.Contains("ComposeFooterToggles(composer);", StringComparison.Ordinal)
                && VintageHorizonsConfigLayout.FooterLeft
                    >= VintageHorizonsConfigLayout.Margin + VintageHorizonsConfigLayout.FooterButtonWidth
                && VintageHorizonsConfigLayout.FooterRight
                    <= VintageHorizonsConfigLayout.Width - VintageHorizonsConfigLayout.Margin
                        - 2 * VintageHorizonsConfigLayout.FooterButtonWidth - VintageHorizonsConfigLayout.FooterButtonGap,
            "paused loading and Developer options sit in the action row between Defaults and Cancel");
        c.True(VintageHorizonsConfigLayout.ScaleY + VintageHorizonsConfigLayout.ScaleHeight
                    <= VintageHorizonsConfigLayout.RuleY
                && VintageHorizonsConfigLayout.RuleY + VintageHorizonsConfigLayout.RuleHeight
                    <= VintageHorizonsConfigLayout.VisualHeadingY - 2,
            "a rule sits between the bar and the visual features heading");
        // Owner, 2026-11-23 (0.5.3-dev.101): three columns of five, Clouds, Rain and Shadows added.
        var places = VintageHorizonsConfigDialog.Rows.Select(row => VintageHorizonsConfigDialog.GridPlace(row.Key))
            .Concat(new[] { (0, 0), (1, 0), (2, 0), (2, 1), (2, 2), (2, 3), (2, 4) }).ToList();
        c.True(places.Count == VintageHorizonsConfigLayout.GridColumns * VintageHorizonsConfigLayout.GridRows
                && places.Distinct().Count() == places.Count
                && places.All(p => p.Item1 < VintageHorizonsConfigLayout.GridColumns && p.Item2 < VintageHorizonsConfigLayout.GridRows),
            "fifteen switches fill the three-by-five grid, one to a cell");
        c.True(VintageHorizonsConfigLayout.GridCostX(0) - VintageHorizonsConfigLayout.GridColumnX(0) - 4 >= 150
                && VintageHorizonsConfigLayout.GridColumnX(2) + VintageHorizonsConfigLayout.GridColumnWidth
                    <= VintageHorizonsConfigLayout.SwitchX + 32 + 0.01,
            "each grid title has 150 units before its cost word, and the third column ends under the Automatic switch");
        c.True(VintageHorizonsConfigDialog.Rows.All(row => row.Title.Length <= 18) && dialog.Contains("\"All-Cores GC\"", StringComparison.Ordinal)
                && dialog.Contains("const string FarseerTitle = \"Farseer Horizon\";", StringComparison.Ordinal),
            "the feature names are the owner's short ones");
        c.True(LodPreset.All.All(preset => preset.Visuals.PlantTextures),
            "Plant Textures is on in every preset");
        c.True(VintageHorizonsConfigLayout.ColumnX(1) + VintageHorizonsConfigLayout.ColumnWidth
                == VintageHorizonsConfigLayout.SwitchX + 32
                && VintageHorizonsConfigLayout.ColumnCostX(0) - VintageHorizonsConfigLayout.ColumnX(0) >= 250,
            "the right column ends under the Automatic switch, and a title has 250 units before its cost");
        // Owner, 2026-11-03: the presets head the page as buttons, a rule under them.
        c.True(VintageHorizonsConfigLayout.PresetButtonX(LodPreset.All.Length)
                    + VintageHorizonsConfigLayout.PresetButtonWidth
                    <= VintageHorizonsConfigLayout.Width - VintageHorizonsConfigLayout.Margin
                && VintageHorizonsConfigLayout.PresetRowY + VintageHorizonsConfigLayout.PresetButtonHeight
                    <= VintageHorizonsConfigLayout.PresetRuleY
                && VintageHorizonsConfigLayout.PresetRuleY + VintageHorizonsConfigLayout.RuleHeight
                    <= VintageHorizonsConfigLayout.LodTitleY - 4,
            "every preset and Custom fit across the top, with a rule between them and the LOD title");
        c.True(dialog.Contains("ComposePresetButtons(composer);\n        AddRule(composer, VintageHorizonsConfigLayout.PresetRuleY);", StringComparison.Ordinal)
                && dialog.Contains("composer.GetToggleButton(\"preset-\" + PresetCodes[i])?.SetValue(i == shown);", StringComparison.Ordinal)
                && !dialog.Contains("AddDropDown(PresetCodes", StringComparison.Ordinal),
            "the drop-down is gone, and every press redraws the row from the settings, so Custom stays a readout");
        c.True(VintageHorizonsConfigLayout.VisualHeadingY + 30 <= VintageHorizonsConfigLayout.VisualRowsY,
            "the visual features heading finishes before the first feature row");
        c.True(VintageHorizonsConfigLayout.RowSwitchSize <= VintageHorizonsConfigLayout.VisualRowHeight - 2,
            "a row's switch fits its pitch");
        c.True(VintageHorizonsConfigLayout.GridRowY(VintageHorizonsConfigLayout.GridRows)
                    <= VintageHorizonsConfigLayout.ButtonY - 10
                && VintageHorizonsConfigLayout.RowSwitchSize <= VintageHorizonsConfigLayout.GridRowHeight - 2,
            "the features end above the action row, with room to breathe");
        c.True(VintageHorizonsConfigLayout.VersionTopX
                    >= VintageHorizonsConfigLayout.PresetButtonX(LodPreset.All.Length)
                        + VintageHorizonsConfigLayout.PresetButtonWidth + 8
                && VintageHorizonsConfigLayout.VersionTopX + 80
                    <= VintageHorizonsConfigLayout.Width - VintageHorizonsConfigLayout.Margin
                && dialog.Contains("Y(VintageHorizonsConfigLayout.VersionTopY)", StringComparison.Ordinal),
            "on General the version sits after Custom at the end of the preset row (owner, 2026-11-03)");
        c.True(VintageHorizonsConfigLayout.VisualHeadingY + 22 <= VintageHorizonsConfigLayout.VisualRowsY - 18
                && dialog.Contains("HeadingFont().WithOrientation(EnumTextOrientation.Center)", StringComparison.Ordinal),
            "Visual features is centred, and the Cost captions sit just over their rows, clear of it");
        // Lora Bold runs about 6.2 units a point for \"Performance\", the longest name (2026-11-03 review).
        c.True(VintageHorizonsConfigLayout.PresetButtonWidth >= 6.2 * VintageHorizonsConfigLayout.PresetFontSize + 16,
            "every preset name fits its button: at 24 points \"Performance\" was cut to \"Performan\"");
        c.True(VintageHorizonsConfigLayout.SwitchX + 32
                == VintageHorizonsConfigLayout.Width - VintageHorizonsConfigLayout.Margin,
            "the switches end on the same right edge as the bar, the rules and Save");
    }

    static string Source(params string[] parts) => File.ReadAllText(
        Path.Combine(new[] { GameAssemblies.RepoRoot, "VintageHorizons", "src" }.Concat(parts).ToArray()))
        .Replace("\r\n", "\n");
}
