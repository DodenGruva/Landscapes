using System.Globalization;
using Vintagestory.API.Client;
using VintageHorizons.Net;
using VintageHorizons.Render;

namespace VintageHorizons;

/// <summary>
/// <summary>
/// What the Developer tab's anti-aliasing dials need from the mod: the dials in force when the window opened and
/// whether the tint was showing, a way to show a change at once, and the screen's block scale
/// for turning the reach into distances.
/// </summary>
internal sealed record TaaTuning(LodTaaDials Initial, bool ShowInitial,
    Action<LodTaaDials, bool> Preview, Func<float> BlockScale);

/// <summary>
/// Vanilla owns this setting. The editor mirrors its Graphics slider and asks for refreshed
/// automatic LOD values after a committed drag so the whole map stays truthful.
/// </summary>
internal sealed record VanillaDistanceTuning(int Initial, Func<int, int[]> Apply);

/// <summary>
/// Automatic LOD distances' target: the on-screen size every level hands over at, and what the
/// distances would be at another target, so a preset or the Developer slider can show them.
/// </summary>
internal sealed record DetailTuning(float InitialTarget, Func<float, float, int[]> Preview);

/// <summary>
/// General's all-cores garbage collection switch (<see cref="GameCollectorSetting"/>):
/// what the settings say, whether this session runs it, and Save, which edits the game's
/// start-up file and reports what happened.
/// </summary>
internal sealed record CollectorTuning(bool Initial, Func<bool> InEffect, Func<bool, string> Save);

/// <summary>
/// Whether the Developer tab is shown, and how the choice is remembered: at once, not on Save,
/// because it is how the window looks rather than a setting of the mod (owner, 2026-10-19).
/// </summary>
internal sealed record DeveloperOptionsTuning(bool Initial, Action<bool> Remember);

/// <summary>
/// Developer > Clouds (owner, 2026-11-17): Far Clouds, its far-weather fill and its shadows as they
/// stand when the window opens, what `.dlclouds` would report, and Save, which applies all three.
/// </summary>
/// The look (shadow depth, rain tone and the rest) moves at once as its dials move: Save keeps it,
/// closing without Save puts back <paramref name="Look"/>.
internal sealed record CloudTuning(bool FarClouds, bool Fill, bool Shadows, bool Rain, int CloudReach, int RainReach,
    Func<string> Status, Action<bool, bool, bool, bool, int, int> Save, CloudLook Look,
    Action<CloudLook> PreviewLook, Action<CloudLook> SaveLook,
    float? SunDiscSessionOverride = null, Action<float?>? SetSunDiscSessionOverride = null);

/// <summary>
/// <summary>
/// One set of coordinates for both the standalone command window and the page embedded in
/// vanilla Settings. Keeping the row edges here makes clipping a testable rule instead of a
/// collection of unrelated literals.
/// </summary>
internal static class VintageHorizonsConfigLayout
{
    internal const double Width = 900;

    /// <summary>
    /// 640 tall so the window fits a 1080-pixel screen at GUI scale 1.5 with the tab strip above
    /// it, and inside vanilla Settings below its 78-unit header (718 x 1.5 = 1077), and a
    /// 768-pixel laptop screen at 1.0. It was 820: at 1.5 on 1080p the title, tabs and the
    /// Save row were off-screen (sandbox screen check, 2026-10-16; owner chose the tighter
    /// layout over scrolling).
    /// </summary>
    internal const double Height = 640;
    internal const double Margin = 32;
    internal const double SwitchX = 836;
    internal const double ButtonY = Height - 48;

    /// <summary>The mod's version, dim and right-aligned just above Save (owner, 2026-11-03).</summary>
    internal const double VersionY = ButtonY - 26;
    internal const double TabsWidth = 760;
    internal const int PlannedTabCount = 3;

    /// <summary>
    /// The presets head the page as a row of buttons, with Custom lit when nothing matches, and a
    /// rule under them like the one under the bar (owner, 2026-11-03; a drop-down over the visual
    /// features until then). The LOD title below them shrank to the row labels' size to make room.
    /// </summary>
    internal const double PresetRowY = 38;
    internal const double PresetButtonsX = Margin + 70;
    internal const double PresetButtonWidth = 128;
    internal const double PresetButtonGap = 8;
    internal const double PresetButtonHeight = 28;

    /// <summary>The preset buttons' text: the game's button face at 18, so "Performance" fits.</summary>
    internal const float PresetFontSize = 18;
    internal const double PresetRuleY = 74;

    /// <summary>
    /// On General the version sits at the right end of the preset row (owner, 2026-11-03), in the
    /// room after Custom. The other tabs keep it above Save, where their own headers leave space.
    /// </summary>
    internal const double VersionTopX = PresetButtonsX + 5 * PresetButtonWidth + 4 * PresetButtonGap + 10;
    internal const double VersionTopY = PresetRowY + 6;
    internal static double PresetButtonX(int i) => PresetButtonsX + i * (PresetButtonWidth + PresetButtonGap);

    /// <summary>
    /// One title over the bar, "LOD Thresholds (Drag to adjust)", beside the Automatic switch
    /// (owner, 2026-10-19). Until 0.4.173 a draw-distance heading with its readout, a distances
    /// title and a help line stood here; the bar's Cache box already shows the draw distance, and
    /// the help line is the title's hover.
    /// </summary>
    internal const double LodTitleY = 84;

    /// <summary>
    /// A small line under the title saying why Automatic is recommended (owner, 2026-10-19).
    /// </summary>
    internal const double AutoNoteY = 112;
    internal const double ScaleY = 136;

    /// <summary>
    /// 202 so the uniform 20-tall distance handles have 10 units of stem clear of the bar itself
    /// and 4 units between stacked lanes, down to the Farseer box at BandOffsetY + 68 + 22 = 200.
    /// </summary>
    internal const double ScaleHeight = 202;

    /// <summary>
    /// A horizontal rule under the bar parts the distances from the switches (owner, 2026-10-19),
    /// where the draw distance heading used to be.
    /// </summary>
    internal const double RuleY = 342;
    internal const double RuleHeight = 4;

    /// <summary>
    /// Visual features head everything under the rule (owner, 2026-10-19).
    /// </summary>
    internal const double VisualHeadingY = 350;
    internal const double VisualRowsY = 394;

    /// <summary>
    /// Both section titles, LOD Thresholds and Visual features, at one size between the row labels
    /// and the old large heading (2026-11-03 window review), in a 28-unit box.
    /// </summary>
    internal const float HeadingFontSize = 22;

    /// <summary>The Developer pages' switch rows (General's grid has its own, below).</summary>
    internal const double VisualRowHeight = 28;

    /// <summary>
    /// The feature switches as a grid of three columns and five rows (owner, 2026-11-23; 0.5.3-dev.101):
    /// fifteen switches, Clouds, Rain and Shadows with the twelve before them, under shorter names.
    /// Two columns of six until then. The rows are roomier than the Developer pages' 28.
    /// </summary>
    internal const int GridColumns = 3;
    internal const int GridRows = 5;
    internal const double GridRowHeight = 36;
    internal const double GridColumnWidth = (SwitchX + 32 - Margin - (GridColumns - 1) * ColumnGap) / GridColumns;
    internal const double GridCostWidth = 62;
    internal static double GridColumnX(int column) => Margin + column * (GridColumnWidth + ColumnGap);
    internal static double GridSwitchX(int column) => GridColumnX(column) + GridColumnWidth - RowSwitchSize - 3;
    internal static double GridCostX(int column) => GridSwitchX(column) - 6 - GridCostWidth;
    internal static double GridRowY(int row) => VisualRowsY + row * GridRowHeight;


    /// <summary>
    /// Paused loading and Developer options sit in the action row between Defaults and Cancel
    /// (owner, 2026-10-19): they change how the mod works rather than what it draws.
    /// </summary>
    internal const double FooterButtonWidth = 124;
    internal const double FooterButtonGap = 10;
    internal const double FooterLeft = Margin + FooterButtonWidth + 16;
    internal const double FooterRight = Width - Margin - 2 * FooterButtonWidth - FooterButtonGap - 16;

    /// <summary>The rows' switches, sized to their 28-unit pitch.</summary>
    internal const double RowSwitchSize = 26;

    /// <summary>
    /// The two columns span the window from the margin to the right edge of the Automatic
    /// switch, so the right column's switches line up under it.
    /// </summary>
    // Developer > Plants (owner, 2026-11-03; a tab of its own until then, with Plant Detail now on
    // General): the leaf shape and its note, then the plant switches in two columns.
    internal const double LeafShapeY = 118;
    internal const double LeafShapeNoteY = 158;
    internal const double PlantRowsY = 236;

    internal const double ColumnGap = 32;
    internal const double ColumnWidth = (SwitchX + 32 - Margin - ColumnGap) / 2;
    internal const double CostWidth = 70;
    internal static double ColumnX(int column) => Margin + column * (ColumnWidth + ColumnGap);
    internal static double ColumnSwitchX(int column) => ColumnX(column) + ColumnWidth - RowSwitchSize - 3;
    internal static double ColumnCostX(int column) => ColumnSwitchX(column) - 6 - CostWidth;

    // The Developer tab's anti-aliasing rows: where each slider starts, how wide it is, and the
    // row pitch, under the group drop-down, the explainer and the reach help.
    internal const double DialSliderX = 330;
    internal const double DialSliderWidth = 400;
    internal const double DialRowsY = 146;
    // 52 rather than 58, so the LOD detail target fits as a seventh row above the tint switch.
    internal const double DialRowHeight = 52;
    internal const double ShowTaaY = 510;

    internal const double EmbeddedTabsY = 82;
    // Vanilla's header ends at 75. The editor's own tabs begin below that edge, with their
    // content following beneath, instead of sitting through the header's bottom rule.
    internal const double EmbeddedContentY = 78;
    internal const double EmbeddedHeight = Height + EmbeddedContentY;
}

/// <summary>
/// Client-only settings editor shared by the in-game Settings page and .dlconfig window.
///
/// <para>
/// Three tabs, four with Developer options on. General is how far and how finely cached terrain
/// is drawn, and which of the optional passes are drawn at all, Farseer and its fog included -
/// the settings a machine that cannot afford them needs to be able to give up, each one measured
/// rather than guessed - with the all-cores collector beside them. Plants holds one switch over
/// every plant feature and one for each of them. Generate controls the
/// server-owned, explicitly confirmed savegame generator and remains read-only when the player
/// lacks permission. Developer holds every tuning dial, in four groups picked from sub-tabs,
/// and shows only while General's Developer options switch is on.
/// </para>
/// <para>
/// The dials sat behind an Advanced switch, on an Anti-Aliasing tab and Farseer's own tab, until
/// 0.4.166. The owner dropped the switch and moved them to the Developer tab, with Farseer's two
/// switches on General (2026-10-19). All of them together do not fit the 640-tall window, so the
/// drop-down shows one group at a time.
/// </para>
/// <para>
/// Each feature is a title and a control, with what it does on hover. The descriptions were
/// printed under the titles for one build and it did not work: a medium-weight title is taller
/// than its box, so every row overran the two lines beneath it. That build also had tabs, and
/// its strip clipped the labels to "Det" and "Visual fe". A tab here is as wide as its label,
/// and the strip sits above the window, as vanilla's character window has it, with room for both.
/// </para>
/// <para>
/// The LOD distances are either the player's own, dragged on the scale, or automatic - chosen
/// from the field of view and render resolution so every level hands over at the same size on
/// screen. Automatic shows its live values on the scale and does not let them move; the player's
/// own distances are kept underneath and come back when it is switched off.
/// </para>
/// <para>
/// On General no MOD setting is applied until Save. Vanilla render distance is the deliberate
/// exception: it is a second copy of the game's own control and commits on mouse-up whether this
/// editor is later saved or cancelled. The Farseer switches and every Developer dial show their
/// effect at once, because judging the dials by eye is the point: Save keeps them, and Cancel or
/// closing the window any other way puts back what was in force when it opened. The pending values below are the whole mod state of the window, so
/// switching tabs re-composes freely without losing an edit.
/// </para>
/// </summary>
internal sealed class VintageHorizonsConfigDialog : GuiDialog
{
    const int MinDrawDistance = LodThresholdScaleLayout.MinDrawDistance;
    const int MaxDrawDistance = LodThresholdScaleLayout.MaxDrawDistance;
    const int DrawDistanceStep = LodThresholdScaleLayout.DrawDistanceStep;


    const double Width = VintageHorizonsConfigLayout.Width;
    const double Height = VintageHorizonsConfigLayout.Height;
    const double Margin = VintageHorizonsConfigLayout.Margin;
    const double SwitchX = VintageHorizonsConfigLayout.SwitchX;
    const double RowHeight = VintageHorizonsConfigLayout.VisualRowHeight;
    const double FooterButtonWidth = VintageHorizonsConfigLayout.FooterButtonWidth;
    const double FooterButtonGap = VintageHorizonsConfigLayout.FooterButtonGap;

    /// <summary>A section title: LOD Thresholds, Visual features, Generate real terrain.</summary>
    static CairoFont HeadingFont() =>
        CairoFont.WhiteSmallishText().WithFontSize(VintageHorizonsConfigLayout.HeadingFontSize);

    const int GeneralTab = 0;
    const int GenerateTab = 1;
    const int DeveloperTab = 2;

    // The Developer tab's groups, one at a time from the sub-tabs at the top of its page. Each
    // group's id is its position in the strip.
    const int AntiAliasingGroup = 0;
    const int FarseerLookGroup = 1;
    const int SeamFogGroup = 2;
    const int SeamBandGroup = 3;
    const int PlantsGroup = 4;
    const int CloudsGroup = 5;
    const int ShadowsGroup = 6;
    const int HazeGroup = 7;
    const int LightningGroup = 8;
    static readonly string[] DeveloperGroupNames = { "Anti-aliasing", "Farseer", "Seam fog", "Seam band", "Plants", "Clouds", "Shadows", "Haze", "Lightning" };

    // The anti-aliasing rows: where each slider starts, how wide it is, and the row pitch.
    const double DialSliderX = VintageHorizonsConfigLayout.DialSliderX;
    const double DialSliderWidth = VintageHorizonsConfigLayout.DialSliderWidth;
    const double DialRowHeight = VintageHorizonsConfigLayout.DialRowHeight;

    const string AutomaticTip =
        "Chooses L1-L6 from your field of view and render resolution, so every level hands over "
        + "at the same size on screen and follows those settings when you change them. Off uses "
        + "the distances you drag on the scale.";

    const string PausedLoadingTip =
        "Keeps cache loading, LOD preparation and bounded terrain updates moving while the "
        + "singleplayer pause menu is open. It does not unpause the game simulation.";

    const string AllCoresTip =
        "Runs the game's garbage collection on every core instead of one, and far less often. "
        + "Those collections are the small freezes behind stutter while exploring: about 20 times "
        + "fewer in the owner's tests. Uses more memory. It adds one line to the game's own start-up "
        + "file, so it applies from the next start; switch it off here before removing Vintage "
        + "Horizons, or the game keeps it until its next update.";

    const string ShowTip =
        "Tints anti-aliased terrain magenta, stronger where it is fully applied, to show what the "
        + "sliders reach. For this session only; it is never saved. (.dltaa show)";

    readonly Action<int[], bool, int, bool, LodVisualSettings, LodTaaDials,
        LodSilhouetteSettings, float> save;
    readonly DetailTuning detail;
    float pendingTargetPixels;
    readonly TaaTuning taa;
    readonly VanillaDistanceTuning vanilla;
    readonly WorldGenTuning worldGen;
    readonly SilhouetteTuning silhouettes;
    readonly CollectorTuning collector;
    readonly DeveloperOptionsTuning developerOptions;
    readonly CloudTuning clouds;
    HorizonSunDiscMath.SunDiscEditorSession sunDiscSession;
    bool pendingFarClouds;
    bool pendingCloudFill;
    bool pendingCloudShadows;
    bool pendingRainShafts;
    int pendingCloudReach;
    int pendingRainReach;
    CloudLook pendingCloudLook;
    bool showDeveloper;
    readonly bool embedded;
    readonly Action? requestEmbeddedRecompose;
    readonly Action? requestEmbeddedClose;
    readonly int[] pendingThresholds;
    readonly int[] automaticThresholds;
    bool pendingAutomatic;
    int pendingFarCap;
    bool pendingLoadWhilePaused;
    int vanillaViewDistance;
    LodVisualSettings pendingVisuals;
    LodTaaDials pendingTaa;
    LodSilhouetteSettings pendingSilhouettes;
    bool pendingShowTaa;

    // The page's hover tips and drop-downs, by key, for the frame hook: an open drop-down list
    // lies over rows whose tips would otherwise show through it.
    readonly List<string> tipKeys = new();
    readonly List<string> dropDownKeys = new();
    bool tipsHidden;

    /// <summary>When a locked L1-L6 handle was last grabbed, or -1: the Automatic label flashes red.</summary>
    long automaticFlashStartMs = -1;
    bool automaticLabelRed;
    bool automaticLabelComposed;

    /// <summary>The Developer group on show; for this window only.</summary>
    int developerGroup = AntiAliasingGroup;
    LodWorldGenPreferences pendingWorldGen;
    bool pendingAllCores;

    /// <summary>Whether the Generate page was last composed with its progress rows.</summary>
    bool composedWithProgress;
    LodThresholdScaleElement? scale;
    GuiComposer? activeComposer;
    bool sessionClosed;
    double contentTop;

    /// <summary>Which editor tab is showing.</summary>
    int shownTab = GeneralTab;

    /// <summary>Set by Save, so closing afterwards keeps the switches and dials rather than putting them back.</summary>
    bool saved;

    public override string DebugName => "dodenslandscapes-config";
    public override string? ToggleKeyCombinationCode => null;
    public override bool PrefersUngrabbedMouse => true;

    /// <param name="thresholds">The player's own distances, kept whether or not automatic is on.</param>
    /// <param name="automaticThresholds">What automatic mode would use right now, for display.</param>
    public VintageHorizonsConfigDialog(ICoreClientAPI capi, IReadOnlyList<int> thresholds,
        IReadOnlyList<int> automaticThresholds, bool automatic, int farCap,
        bool loadWhilePaused, LodVisualSettings visuals, VanillaDistanceTuning vanilla,
        DetailTuning detail, TaaTuning taa, SilhouetteTuning silhouettes, WorldGenTuning worldGen,
        CollectorTuning collector, DeveloperOptionsTuning developerOptions, CloudTuning clouds,
        Action<int[], bool, int, bool, LodVisualSettings, LodTaaDials,
            LodSilhouetteSettings, float> save)
        : this(capi, thresholds, automaticThresholds, automatic, farCap, loadWhilePaused,
            visuals, vanilla, detail, taa, silhouettes, worldGen, collector, developerOptions, clouds, false,
            null, null, save)
    {
        ComposeDialog();
    }

    /// <summary>
    /// The same stateful editor without its own dialog chrome. The vanilla Settings adapter
    /// owns the surrounding composer and asks us to fill it, re-compose it, or leave it.
    /// </summary>
    internal VintageHorizonsConfigDialog(ICoreClientAPI capi, IReadOnlyList<int> thresholds,
        IReadOnlyList<int> automaticThresholds, bool automatic, int farCap,
        bool loadWhilePaused, LodVisualSettings visuals, VanillaDistanceTuning vanilla,
        DetailTuning detail, TaaTuning taa, SilhouetteTuning silhouettes, WorldGenTuning worldGen,
        CollectorTuning collector, DeveloperOptionsTuning developerOptions, CloudTuning clouds,
        Action requestRecompose, Action requestClose,
        Action<int[], bool, int, bool, LodVisualSettings, LodTaaDials,
            LodSilhouetteSettings, float> save)
        : this(capi, thresholds, automaticThresholds, automatic, farCap, loadWhilePaused,
            visuals, vanilla, detail, taa, silhouettes, worldGen, collector, developerOptions, clouds, true,
            requestRecompose, requestClose, save)
    {
    }

    VintageHorizonsConfigDialog(ICoreClientAPI capi, IReadOnlyList<int> thresholds,
        IReadOnlyList<int> automaticThresholds, bool automatic, int farCap,
        bool loadWhilePaused, LodVisualSettings visuals, VanillaDistanceTuning vanilla,
        DetailTuning detail, TaaTuning taa, SilhouetteTuning silhouettes, WorldGenTuning worldGen,
        CollectorTuning collector, DeveloperOptionsTuning developerOptions, CloudTuning clouds, bool embedded,
        Action? requestRecompose, Action? requestClose,
        Action<int[], bool, int, bool, LodVisualSettings, LodTaaDials,
            LodSilhouetteSettings, float> save) : base(capi)
    {
        this.save = save;
        this.taa = taa;
        this.detail = detail;
        pendingTargetPixels = detail.InitialTarget;
        this.silhouettes = silhouettes;
        this.vanilla = vanilla;
        this.worldGen = worldGen;
        this.collector = collector;
        this.developerOptions = developerOptions;
        this.clouds = clouds;
        sunDiscSession = new HorizonSunDiscMath.SunDiscEditorSession(clouds.SunDiscSessionOverride);
        pendingFarClouds = clouds.FarClouds;
        pendingCloudFill = clouds.Fill;
        pendingCloudShadows = clouds.Shadows;
        pendingRainShafts = clouds.Rain;
        pendingCloudReach = clouds.CloudReach;
        pendingRainReach = clouds.RainReach;
        pendingCloudLook = clouds.Look;
        showDeveloper = developerOptions.Initial;
        pendingAllCores = collector.Initial;
        vanillaViewDistance = Math.Clamp(vanilla.Initial,
            LodThresholdScaleLayout.MinVanillaDistance,
            LodThresholdScaleLayout.MaxVanillaDistance);
        this.embedded = embedded;
        requestEmbeddedRecompose = requestRecompose;
        requestEmbeddedClose = requestClose;
        pendingThresholds = LodWorld.NormalizeLevelThresholds(
            thresholds, LodWorld.DefaultLevelThresholds[0]);
        this.automaticThresholds = LodWorld.NormalizeLevelThresholds(
            automaticThresholds, LodWorld.DefaultLevelThresholds[0]);
        pendingAutomatic = automatic;
        pendingFarCap = Math.Clamp(farCap <= 0 ? MaxDrawDistance : farCap,
            MinDrawDistance, MaxDrawDistance);
        pendingLoadWhilePaused = loadWhilePaused;
        pendingVisuals = visuals;
        pendingTaa = taa.Initial;
        pendingSilhouettes = silhouettes.Initial.Normalize();
        pendingShowTaa = taa.ShowInitial;
        pendingWorldGen = worldGen.Initial.Normalize(ServerWorldGenMaxRadius());
        if (worldGen.Client != null)
            worldGen.Client.WorldGenStatusChanged += OnWorldGenStatus;
    }

    /// <summary>
    /// One switchable feature: the name on the row, the tip that explains it on hover, a
    /// coarse word for what it costs, and how it reads and writes the settings value.
    ///
    /// The cost words are deliberately coarse, because what a feature costs depends on what is on
    /// screen, so a number here would be more precise than it is true. Each word is a measured
    /// range of frame time (owner, 2026-11-03, from Session 124's benchmarks on an RX 9070 XT):
    /// Minimal under 0.05 ms, too small for the bench to see; Low 0.05-0.15; Moderate 0.15-0.5;
    /// High over 0.5. Not "Free": one strong card measured them. Water used to say "Varies",
    /// which told a player nothing (owner, 2026-10-19); its tip says when it costs more.
    /// </summary>
    internal readonly record struct VisualRow(
        string Key, string Title, string Tip, string Cost,
        Func<LodVisualSettings, bool> Read,
        Func<LodVisualSettings, bool, LodVisualSettings> Write);

    internal static readonly VisualRow[] Rows =
    {
        new("seam-blending", "Seam Blending",
            "Blends the vanilla terrain with LOD terrain using vanilla textures and speckle "
            + "effects.",
            "Low",
            v => v.BlendPipeline,
            (v, on) => v with { BlendPipeline = on, SeamBand = on, BlockTextures = on }),

        // Close (L0-L2) and Far (L3-L6) are the two ends of ONE shader threshold, not two
        // independent switches, so Far implies Close and turning Close off takes Far with it.
        // "Far but not close" would mean near ground wearing the biome you are standing in
        // while distant ground wore its own - a state nobody would choose, and one the
        // renderer cannot express.
        new("climate-tint", "Close Biome Colors",
            "Applies seasonal colors to LOD L0-L2 terrain based on the location of those "
            + "chunks - Off makes the season colors based off the chunk you are standing in.",
            "Low",
            v => v.ClimateTint,
            (v, on) => v with
            {
                ClimateTint = on,
                ClimateTintRange = on
                    ? v.ClimateTintRange
                    : LodVisualSettings.CloseClimateTintRange,
            }),

        new("climate-range", "Far Biome Colors",
            "Applies seasonal colors to LOD L3-L6 terrain based on the location of those "
            + "chunks - Off makes the season colors based off the chunk you are standing in.",
            "Minimal",
            v => v.FarBiomeColours,
            (v, on) => v with
            {
                ClimateTint = on || v.ClimateTint,
                ClimateTintRange = on
                    ? LodVisualSettings.FullClimateTintRange
                    : LodVisualSettings.CloseClimateTintRange,
            }),

        new("leaf-season", "Varied Tree Colors",
            "Applies seasonal colors to trees individually.",
            "Minimal",
            v => v.LeafSeasonColours,
            (v, on) => v with { LeafSeasonColours = on }),

        new("half-blocks", "Slab Terrain",
            "Implements LOD rendering of slabs - turn on with Terrain Slabs.",
            "Minimal",
            v => v.HalfBlockTerrain,
            (v, on) => v with { HalfBlockTerrain = on }),

        // Paid only by pixels that show water: nothing visible in the owner's own switch test
        // (Session 77), more with a lake or coastline filling the view.
        new("water-effects", "Water Effects",
            "Adds glint and foam to distant water. Costs only where water is on screen, so most "
            + "with a large lake or coastline in view.",
            "Minimal",
            v => v.WaterEffects,
            (v, on) => v with { WaterEffects = on }),

        new("distant-aa", "Anti-Aliasing",
            "Stops distant terrain shimmering as you move by blending it over several frames.",
            "Low",
            v => v.DistantAntiAliasing,
            (v, on) => v with { DistantAntiAliasing = on }),

        new("distant-lights", "Distant Lights",
            "Lamps, torches and lava light the ground around them on cached terrain, seen most at "
            + "night. Land already cached gains its lights when you next load it. Off, cached terrain "
            + "is lit by the sky alone.",
            "Minimal",
            v => v.DistantLights,
            (v, on) => v with { DistantLights = on }),
    };

    /// <summary>Developer > Plants' switches. Each off draws the cheaper form; see each one's tip.</summary>
    internal static readonly VisualRow[] PlantRows =
    {
        new("fruit-tree-colors", "Fruit Tree Colors",
            "Draws each fruit tree in its own species' colors: in leaf, in blossom or in fruit. "
            + "A tree shows what it was doing when it was last loaded, so one you left in blossom "
            + "stays in blossom until you see it again. Off draws every fruit tree in plain leaf color. "
            + "Bare and dead trees show only their trunk and branches either way.",
            "Minimal",
            v => v.FruitTreeColors,
            (v, on) => v with { FruitTreeColors = on }),

        new("crop-shapes", "Crop Shapes",
            "Stands nearby crops up on crossed planes. Off draws a flat patch of their color.",
            "Minimal",
            v => v.CropShapes,
            (v, on) => v with { CropShapes = on }),

        new("reed-shapes", "Reed and Fern Shapes",
            "Stands nearby reeds and ferns up on crossed planes. Off draws a flat patch of their color.",
            "Minimal",
            v => v.ReedShapes,
            (v, on) => v with { ReedShapes = on }),

        new("vine-shapes", "Vine Sheets",
            "Hangs vines as flat sheets against what holds them, as the game does. Off draws a flat "
            + "patch of their color. Needs Plant Textures.",
            "Minimal",
            v => v.VineShapes,
            (v, on) => v with { VineShapes = on }),

        new("forage-markers", "Forage Markers",
            "Marks mushrooms, loose flint, loose ore and resin with a tiny square that always faces "
            + "you, kept big enough to see. Off draws mushrooms, flint and ore as a flat patch of "
            + "their color, and resin logs as plain logs. Land already explored shows new finds as "
            + "its chunks load again; resin shows at once.",
            "Minimal",
            v => v.ForageMarkers,
            (v, on) => v with { ForageMarkers = on }),

        new("flower-sheets", "Flower Sheets",
            "Purely for the look: stands each nearby flower up as its own picture. On in every preset. Off "
            + "draws a flat patch of its color. Needs Plant Textures.",
            "Minimal",
            v => v.FlowerSheets,
            (v, on) => v with { FlowerSheets = on }),

        new("plant-textures", "Plant Textures",
            "Puts the game's own pictures on crop, reed and fern planes, and cuts leaf planes out. "
            + "Off draws those planes in plain color, and leaves as cubes whatever Leaf Shape says.",
            "Low",
            v => v.PlantTextures,
            (v, on) => v with { PlantTextures = on }),

        new("bush-textures", "Berry Bush Sheets",
            "Stands berry bushes up as see-through sheets of leaves, as the game builds them. Off "
            + "draws a plain block of their color. Needs Plant Textures.",
            "Minimal",
            v => v.BushTextures,
            (v, on) => v with { BushTextures = on }),

        new("dense-leaves", "Dense Leaves",
            "Layers each leaf picture with copies of itself so leaf planes are about three quarters "
            + "leaf instead of half, closer to how solid the game's own trees look. The same cost per "
            + "pixel. Off wears the game's own picture. Needs Plant Textures.",
            "Minimal",
            v => v.DenseLeaves,
            (v, on) => v with { DenseLeaves = on }),

        new("finds-stay-visible", "Finds Stay Visible",
            "Keeps resin, mushrooms, loose flint and loose ore at least two or three pixels across at "
            + "any distance, so they can be spotted from far away. Off, they shrink with distance "
            + "like everything around them and vanish when too small to see. Needs Forage Markers.",
            "Minimal",
            v => v.FindsStayVisible,
            (v, on) => v with { FindsStayVisible = on }),
    };

    /// <summary>The leaf shapes, in the order the drop-down shows them.</summary>
    static readonly LodLeafShape[] LeafShapes = Enum.GetValues<LodLeafShape>();

    internal static string LeafShapeName(LodLeafShape shape) => shape switch
    {
        LodLeafShape.Planes => "Crossed Planes",
        LodLeafShape.PlanesWithTops => "Crossed Planes with Tops",
        LodLeafShape.Clusters => "Leaf Clusters",
        LodLeafShape.ClustersWithTops => "Leaf Clusters with Tops",
        LodLeafShape.VanillaStyle => "Vanilla Style",
        _ => "Cubes",
    };

    static string LeafShapeNote(LodLeafShape shape) => shape switch
    {
        LodLeafShape.Planes =>
            "Two see-through planes through each visible leaf block. Thin from straight above.",
        LodLeafShape.PlanesWithTops =>
            "The same, with a see-through layer across the top of the canopy.",
        LodLeafShape.Clusters =>
            "Two planes across each two-block patch of leaves. Far fewer faces, chunkier up close.",
        LodLeafShape.ClustersWithTops =>
            "The same, with a flat plane through each patch's top.",
        LodLeafShape.VanillaStyle =>
            "Each leaf block its own pair of planes at varied angles, as the game draws far leaves. Too High Cost: no preset uses it.",
        _ => "Solid blocks, as the game has always drawn them here. The cheapest to shade.",
    };

    const string PlantDetailTip =
        "Every plant feature at once: leaf shapes, crops, reeds, ferns, vines, flowers, bushes, fruit "
        + "trees and forage markers. Off draws leaves as cubes, crops, reeds and ferns as flat patches "
        + "of color, bushes in plain color, and every fruit tree in plain leaf color. Each feature has "
        + "its own switch under Developer &gt; Plants, which keep their positions.";

    const string LeafShapeTip =
        "What leaves are drawn as, out to the end of the nearest detail level; past that they are "
        + "cubes. See-through shapes cost more to shade than their face count suggests, so "
        + "compare your frame rate at one spot. Needs Plant Textures.";

    static readonly string[] PresetCodes =
        LodPreset.All.Select(preset => preset.Code).Append("custom").ToArray();
    static readonly string[] PresetNames =
        LodPreset.All.Select(preset => preset.Name).Append("Custom").ToArray();

    internal readonly record struct SilhouetteRow(
        string Key, string Title, string Tip, int Min, int Max, int Step,
        Func<LodSilhouetteSettings, int> Read,
        Func<LodSilhouetteSettings, int, LodSilhouetteSettings> Write,
        Func<int, string> Label);

    internal static readonly SilhouetteRow[] SilhouetteRows =
    {
        new("sil-sky", "Sky-height tint", "How strongly height above or below sea level changes the sampled sky colour.",
            0, 100, 1, s => (int)MathF.Round(s.SkyTint * 10),
            (s, v) => s with { SkyTint = v / 10f }, v => (v / 10f).ToString("0.0")),
        new("sil-red", "Tint red", "Red channel of Farseer's colour tint.",
            0, 100, 1, s => (int)MathF.Round(s.TintRed * 100),
            (s, v) => s with { TintRed = v / 100f }, v => (v / 100f).ToString("0.00")),
        new("sil-green", "Tint green", "Green channel of Farseer's colour tint.",
            0, 100, 1, s => (int)MathF.Round(s.TintGreen * 100),
            (s, v) => s with { TintGreen = v / 100f }, v => (v / 100f).ToString("0.00")),
        new("sil-blue", "Tint blue", "Blue channel of Farseer's colour tint.",
            0, 100, 1, s => (int)MathF.Round(s.TintBlue * 100),
            (s, v) => s with { TintBlue = v / 100f }, v => (v / 100f).ToString("0.00")),
        new("sil-strength", "Tint strength", "How far the sampled sky colour is mixed toward the tint.",
            0, 100, 1, s => (int)MathF.Round(s.TintStrength * 100),
            (s, v) => s with { TintStrength = v / 100f }, v => (v / 100f).ToString("0.00")),
        new("sil-light", "Light bias", "Shapes daylight response. Higher values retain more low light.",
            51, 99, 1, s => (int)MathF.Round(s.LightLevelBias * 100),
            (s, v) => s with { LightLevelBias = v / 100f }, v => (v / 100f).ToString("0.00")),
        new("sil-fade", "Far fade bias", "Shapes how Farseer terrain fades back into the real sky at its reach.",
            5, 95, 1, s => (int)MathF.Round(s.FadeBias * 100),
            (s, v) => s with { FadeBias = v / 100f }, v => (v / 100f).ToString("0.00")),
        new("sil-globe", "Globe curve", "Gently lowers only far Farseer terrain to hide the finite horizon edge.",
            0, 200, 1, s => (int)MathF.Round(s.GlobeEffect * 1000),
            (s, v) => s with { GlobeEffect = v / 1000f }, v => (v / 1000f).ToString("0.000")),
        // No LOD edge depth or width: fixed at the owner's values since 0.4.146 (see
        // LodSilhouetteField.DefaultUnderlayDepthBlocks).
        new("sil-detail", "Geometry detail", "Controls only how dense the drawn Farseer mesh is. Lower is lighter; hill softness controls the outline shape.",
            0, 100, 1, s => (int)MathF.Round(s.OutlineDetail * 100),
            (s, v) => s with { OutlineDetail = v / 100f }, OutlineDetailLabel),
        new("sil-softness", "Hill softness", "Rounds and feathers the distant height profile. Higher produces broader rolling hills; regeneration is gradual and runs off-thread.",
            0, 100, 1, s => (int)MathF.Round(s.HillSoftness * 100),
            (s, v) => s with { HillSoftness = v / 100f }, HillSoftnessLabel),
        new("sil-fog-seam", "Seam strip density", "How thick the shallow strip of fog lying on the Farseer/LOD seam is. It is what hides the stepped edge: 100% hides it from every angle, lower lets it show through.",
            0, 200, 5, s => (int)MathF.Round(s.FogSeamStrength * 100),
            (s, v) => s with { FogSeamStrength = v / 100f }, v => $"{v}%"),
        new("sil-fog-strip-height", "Seam strip height", "How deep the seam strip lies over the ground. The stepped edge is at ground level, so a few blocks hide it; raise it if taller edges show through.",
            (int)LodSilhouetteFogVolume.MinStripHeightBlocks,
            (int)LodSilhouetteFogVolume.MaxStripHeightBlocks, 1,
            s => (int)MathF.Round(s.FogStripHeightBlocks),
            (s, v) => s with { FogStripHeightBlocks = v }, v => $"{v} blocks"),
        new("sil-fog-strength", "Fog density", "How thick the fog bank above and around the strip is. At 100% Farseer terrain behind it shows through, veiled; higher makes a solid wall.",
            0, 200, 5, s => (int)MathF.Round(s.FogStrength * 100),
            (s, v) => s with { FogStrength = v / 100f }, v => $"{v}%"),
        new("sil-fog-coverage", "Fog coverage", "How solid the bank is. Lower breaks it into separate billows and strands; higher makes one continuous blanket. The seam itself stays covered either way.",
            0, 100, 5, s => (int)MathF.Round(s.FogCoverage * 100),
            (s, v) => s with { FogCoverage = v / 100f }, v => $"{v}%"),
        new("sil-fog-spill", "Fog spread", "How far the fog thins out from the seam on each side. It reaches further over Farseer than over real terrain.",
            (int)LodSilhouetteFogVolume.MinSpillBlocks,
            (int)LodSilhouetteFogVolume.MaxSpillBlocks, 4,
            s => (int)MathF.Round(s.FogSpillBlocks),
            (s, v) => s with { FogSpillBlocks = v }, v => $"{v} blocks"),
        new("sil-fog-height", "Fog height", "How tall the bank stands over the seam. It is lower toward its edges and densest at the ground; height does not change how well the seam is hidden.",
            (int)LodSilhouetteFogVolume.MinHeightBlocks,
            (int)LodSilhouetteFogVolume.MaxHeightBlocks, 4,
            s => (int)MathF.Round(s.FogHeightBlocks),
            (s, v) => s with { FogHeightBlocks = v }, v => $"{v} blocks"),
        new("sil-fog-floor", "Fog floor depth", "How far the fog extends below the sampled terrain surface to cover cliffs, shores and vertical gaps.",
            (int)LodSilhouetteFogVolume.MinFloorDepthBlocks,
            (int)LodSilhouetteFogVolume.MaxFloorDepthBlocks, 2,
            s => (int)MathF.Round(s.FogFloorDepthBlocks),
            (s, v) => s with { FogFloorDepthBlocks = v }, v => $"{v} blocks"),
        new("sil-fog-billow", "Fog billow size", "Size of the billows and wisps. Higher gives larger, slower-changing shapes; lower gives finer ones.",
            (int)LodSilhouetteFogVolume.MinBillowSizeBlocks,
            (int)LodSilhouetteFogVolume.MaxBillowSizeBlocks, 4,
            s => (int)MathF.Round(s.FogBillowSizeBlocks),
            (s, v) => s with { FogBillowSizeBlocks = v }, v => $"{v} blocks"),
        new("sil-fog-drift", "Fog drift speed", "How quickly the world-anchored billows move. Zero keeps their shape stationary.",
            0, 300, 5, s => (int)MathF.Round(s.FogDriftSpeed * 100),
            (s, v) => s with { FogDriftSpeed = v / 100f }, v => $"{v}%"),
        new("sil-fog-fade", "Fog fade time", "When terrain loads in and the seam moves on, how long the fog left behind takes to dissolve. Zero makes it vanish at once.",
            (int)(LodSilhouetteFogVolume.MinFadeSeconds * 10),
            (int)(LodSilhouetteFogVolume.MaxFadeSeconds * 10), 1,
            s => (int)MathF.Round(s.FogFadeSeconds * 10),
            (s, v) => s with { FogFadeSeconds = v / 10f }, v => $"{v / 10f:0.0} s"),
        new("sil-fog-edge", "Fog edge softness", "How wispy the edges are: how much they fray into strands and wander in and out. Zero gives a smooth, even fade.",
            0, 100, 5, s => (int)MathF.Round(s.FogEdgeSoftness * 100),
            (s, v) => s with { FogEdgeSoftness = v / 100f }, v => $"{v}%"),
        new("sil-fog-detail", "Fog quality", "Raymarch precision through the fog. Higher keeps finer detail and smoother gradients but costs more GPU time; the Seam fog switch shows its whole cost.",
            0, 100, 1, s => (int)MathF.Round(s.FogLayerDetail * 100),
            (s, v) => s with { FogLayerDetail = v / 100f }, FogQualityLabel),
        new("sil-fog-terrain-shade", "Terrain shade", "How much of the ground's shade the fog takes: cloud shadows, overcast skies and mountain shadows darken it as they darken the land under it. Zero keeps the fog lit as if the sky were clear, and skips the work.",
            0, 100, 5, s => (int)MathF.Round(s.FogTerrainShade * 100),
            (s, v) => s with { FogTerrainShade = v / 100f }, v => $"{v}%"),
    };

    static string OutlineDetailLabel(int value) => $"{value}% " + (value switch
    {
        <= 20 => "Lightest",
        <= 40 => "Light",
        <= 60 => "Balanced",
        <= 80 => "Fine",
        _ => "Finest",
    });

    static string HillSoftnessLabel(int value) => $"{value}% " + (value switch
    {
        <= 20 => "Angular",
        <= 45 => "Gentle",
        <= 75 => "Rolling",
        _ => "Very soft",
    });

    static string FogQualityLabel(int value) => $"{value}% " + (value switch
    {
        <= 20 => "Low",
        <= 55 => "Medium",
        <= 80 => "High",
        _ => "Highest",
    });

    /// <summary>The Farseer look dials, or the seam fog ones: the fog's keys all start "sil-fog".</summary>
    static SilhouetteRow[] GroupRows(bool fog) => Array.FindAll(SilhouetteRows,
        row => row.Key.StartsWith("sil-fog", StringComparison.Ordinal) == fog);

    void ComposeDialog()
    {
        if (sessionClosed) return;
        ElementBounds dialogBounds = ElementBounds.Fixed(0, 0, Width, Height)
            .WithAlignment(EnumDialogArea.CenterMiddle);

        // A re-compose on a tab switch needs no disposal of its own: the engine's CreateCompo
        // disposes the composer already registered under this dialog's name (GuiComposerManager,
        // decompiled 1.22.7), which is why the switch waits until the click that asked for it
        // has finished with the old one.
        GuiComposer composer = capi.Gui
            .CreateCompo(DebugName, dialogBounds)
            .AddShadedDialogBG(ElementBounds.Fill, true)
            .AddDialogTitleBar("Doden's Landscapes", OnTitleClose)
            .BeginChildElements();

        activeComposer = composer;
        ComposePage(composer, 0);

        // Added after the children, so the strip hangs off the window itself and sits above it.
        AddTabs(composer.EndChildElements(), ElementBounds.Fixed(
            12, -28, VintageHorizonsConfigLayout.TabsWidth, 28));

        SingleComposer = composer.Compose();
        activeComposer = SingleComposer;
        CompleteComposition();
    }

    /// <summary>Add this editor to the composer made by vanilla's Settings header.</summary>
    internal void ComposeEmbedded(GuiComposer composer)
    {
        if (!embedded || sessionClosed)
            throw new InvalidOperationException("This Doden's Landscapes editor is not active in Settings.");

        activeComposer = composer;
        AddTabs(composer, ElementBounds.Fixed(Margin,
            VintageHorizonsConfigLayout.EmbeddedTabsY,
            VintageHorizonsConfigLayout.TabsWidth, 28));
        ComposePage(composer, VintageHorizonsConfigLayout.EmbeddedContentY);
    }

    internal void CompleteEmbeddedComposition() => CompleteComposition();

    internal void CloseEmbedded() => CloseSession();

    void ComposePage(GuiComposer composer, double top)
    {
        contentTop = top;
        scale = null;
        tipKeys.Clear();
        dropDownKeys.Clear();
        tipsHidden = false;
        automaticLabelComposed = false;
        automaticLabelRed = false;
        automaticFlashStartMs = -1;
        if (shownTab == GenerateTab) ComposeGenerate(composer);
        else if (shownTab == DeveloperTab) ComposeDeveloper(composer);
        else ComposeGeneral(composer);
        composer.AddInteractiveElement(new FrameHook(capi, OnFrame), "frame-hook");

        // The version number alone, small and dim (owner, 2026-11-03), as the game loaded it: after
        // the preset buttons on General, above Save elsewhere.
        string version = capi.ModLoader.GetMod("dodenslandscapes")?.Info?.Version ?? "";
        CairoFont versionFont = CairoFont.WhiteDetailText().WithColor(new[] { 1.0, 1.0, 1.0, 0.4 })
            .WithOrientation(EnumTextOrientation.Right);
        // Shrunk to its box on General, where "0.5.3-dev.100" broke onto a second line (dev.101).
        if (shownTab == GeneralTab)
            versionFont = FittedFont(version, Width - Margin - VintageHorizonsConfigLayout.VersionTopX, versionFont);
        composer.AddStaticText(version, versionFont, shownTab == GeneralTab
            ? ElementBounds.Fixed(VintageHorizonsConfigLayout.VersionTopX, Y(VintageHorizonsConfigLayout.VersionTopY),
                Width - Margin - VintageHorizonsConfigLayout.VersionTopX, 18)
            : ElementBounds.Fixed(Width - Margin - 300, Y(VintageHorizonsConfigLayout.VersionY), 300, 18));

        // Generate works through its own buttons. Save, Cancel and Defaults there invited the
        // question whether a generation had been saved.
        if (shownTab == GenerateTab) return;

        composer.AddButton("Defaults", OnDefaults,
            ElementBounds.Fixed(Margin, Y(VintageHorizonsConfigLayout.ButtonY), FooterButtonWidth, 38),
            EnumButtonStyle.Normal, "defaults");
        ComposeFooterToggles(composer);
        composer.AddButton("Cancel", OnCancel,
            ElementBounds.Fixed(Width - Margin - 2 * FooterButtonWidth - FooterButtonGap,
                Y(VintageHorizonsConfigLayout.ButtonY), FooterButtonWidth, 38),
            EnumButtonStyle.Normal, "cancel");
        composer.AddButton("Save", OnSave,
            ElementBounds.Fixed(Width - Margin - FooterButtonWidth, Y(VintageHorizonsConfigLayout.ButtonY),
                FooterButtonWidth, 38),
            EnumButtonStyle.Normal, "save");
    }

    /// <summary>The tabs on show, in order. Each tab's id is its position.</summary>
    internal static int[] VisibleTabs(bool showDeveloper) => showDeveloper
        ? new[] { GeneralTab, GenerateTab, DeveloperTab }
        : new[] { GeneralTab, GenerateTab };

    /// <summary>
    /// The tab a `.dlconfig` argument names, or null. Farseer, Performance and Anti-Aliasing had
    /// tabs of their own: Farseer's and Performance's switches are on General now, and the
    /// anti-aliasing dials open Developer, whose first group they are.
    /// </summary>
    internal static int? TabNamed(string name) => name.Trim().ToLowerInvariant() switch
    {
        "general" or "farseer" or "performance" => GeneralTab,
        "plants" or "plant" or "leaves" => DeveloperTab,
        "clouds" or "cloud" => DeveloperTab,
        "shadows" or "shadow" => DeveloperTab,
        "haze" => DeveloperTab,
        "lightning" => DeveloperTab,
        "generate" => GenerateTab,
        "developer" or "dev" or "antialiasing" or "anti-aliasing" or "aa" => DeveloperTab,
        _ => null,
    };

    /// <summary>The Developer group a `.dlconfig` argument names, or null: the plant switches have one.</summary>
    internal static int? DeveloperGroupNamed(string name) => name.Trim().ToLowerInvariant() switch
    {
        "plants" or "plant" or "leaves" => PlantsGroup,
        "clouds" or "cloud" => CloudsGroup,
        "shadows" or "shadow" => ShadowsGroup,
        "haze" => HazeGroup,
        "lightning" => LightningGroup,
        "antialiasing" or "anti-aliasing" or "aa" => AntiAliasingGroup,
        _ => null,
    };

    /// <summary>Shows a tab, as a click on it would; false when it is hidden.</summary>
    internal bool ShowTab(int tab)
    {
        if (Array.IndexOf(VisibleTabs(showDeveloper), tab) < 0) return false;
        if (tab != shownTab) OnTabClicked(tab);
        return true;
    }

    /// <summary>Shows a Developer group, as a click on its sub-tab would.</summary>
    internal void ShowDeveloperGroup(int group) => OnDeveloperGroupClicked(group);

    static string TabName(int tab) => tab switch
    {
        DeveloperTab => "Developer",
        GenerateTab => "Generate",
        _ => "General",
    };

    void AddTabs(GuiComposer composer, ElementBounds bounds)
    {
        composer.AddHorizontalTabs(
            VisibleTabs(showDeveloper)
                .Select(tab => new GuiTab { Name = TabName(tab), DataInt = tab })
                .ToArray(),
            bounds, OnTabClicked,
            CairoFont.WhiteSmallText(), CairoFont.WhiteSmallText().WithColor(GuiStyle.ActiveButtonTextColor),
            "tabs");
    }

    void CompleteComposition()
    {
        if (activeComposer?.Composed != true) return;
        // The highlight is a position in the strip, the click handler's value a tab id.
        activeComposer.GetHorizontalTabs("tabs").activeElement =
            Math.Max(0, Array.IndexOf(VisibleTabs(showDeveloper), shownTab));

        if (shownTab == GenerateTab) SetGenerateValues();
        else if (shownTab == DeveloperTab) SetDeveloperValues();
        else SetGeneralValues();
        SetFooterValues();
    }

    double Y(double y) => contentTop + y;

    void ComposeGeneral(GuiComposer composer)
    {
        ComposePresetButtons(composer);
        AddRule(composer, VintageHorizonsConfigLayout.PresetRuleY);

        const double titleY = VintageHorizonsConfigLayout.LodTitleY;
        composer.AddStaticText("LOD Thresholds (Drag to adjust)",
            HeadingFont(), ElementBounds.Fixed(Margin, Y(titleY), 560, 28));
        AddTip(composer, ScaleHelp, CairoFont.WhiteSmallText(), 420,
            ElementBounds.Fixed(Margin, Y(titleY - 2), 560, 34), "tip-scale-help");
        composer.AddStaticText(AutoNote,
            FittedFont(AutoNote, Width - 2 * Margin, CairoFont.WhiteSmallText()),
            ElementBounds.Fixed(Margin, Y(VintageHorizonsConfigLayout.AutoNoteY), Width - 2 * Margin, 22));
        // One line, shrinking if it must: at 180 wide it wrapped onto the line under the title
        // (owner screenshot, 0.4.174).
        // Dynamic, so it can flash red when a locked handle is grabbed (owner, 2026-11-03).
        composer.AddDynamicText(AutomaticLabel, AutomaticLabelFont(false),
            ElementBounds.Fixed(SwitchX - 250, Y(titleY + 4), 240, 22), "auto-label");
        automaticLabelComposed = true;
        composer.AddSwitch(OnAutomaticChanged,
            ElementBounds.Fixed(SwitchX, Y(titleY - 4), 32, 32), "auto-thresholds");
        // Over the label and the switch alike. GuiElementHoverText handles no mouse-down, so it
        // cannot swallow the click on the switch underneath it.
        AddTip(composer, AutomaticTip, CairoFont.WhiteSmallText(), 380,
            ElementBounds.Fixed(SwitchX - 250, Y(titleY - 2), 282, 36), "tip-auto-thresholds");

        scale = new LodThresholdScaleElement(capi, DisplayedThresholds(),
            vanillaViewDistance, pendingFarCap, pendingSilhouettes.ReachBlocks,
            pendingSilhouettes.Enabled, pendingFarClouds ? pendingCloudReach : 0,
            pendingFarClouds && pendingRainShafts ? pendingRainReach : 0, OnThresholdChanged, OnVanillaDistanceChanged,
            blocks => OnDrawDistanceChanged(blocks), OnSilhouetteReachChanged,
            blocks =>
            {
                pendingFarClouds = blocks > 0;
                if (pendingFarClouds) pendingCloudReach = blocks;
                RefreshWeatherSwitches();
                if (activeComposer != null) SetPresetButtons(activeComposer);
            },
            blocks =>
            {
                pendingRainReach = blocks;
                pendingRainShafts = blocks > 0;
                RefreshWeatherSwitches();
                if (activeComposer != null) SetPresetButtons(activeComposer);
            },
            ElementBounds.Fixed(Margin, Y(VintageHorizonsConfigLayout.ScaleY),
                Width - 2 * Margin, VintageHorizonsConfigLayout.ScaleHeight))
        {
            ReadOnly = pendingAutomatic,
            OnLockedMarkerGrabbed = FlashAutomatic,
        };
        composer.AddInteractiveElement(scale, "lod-threshold-scale");

        AddRule(composer, VintageHorizonsConfigLayout.RuleY);

        // Centred over the columns (owner, 2026-11-03).
        composer.AddStaticText("Visual features", HeadingFont().WithOrientation(EnumTextOrientation.Center),
            ElementBounds.Fixed(Margin, Y(VintageHorizonsConfigLayout.VisualHeadingY), Width - 2 * Margin, 28));
        // The cost words are a column in each third, so each gets a column heading. It sits over
        // the same box the words themselves use and shares their right edge, because a
        // right-aligned word under a left-aligned heading does not read as one column.
        for (int column = 0; column < VintageHorizonsConfigLayout.GridColumns; column++)
        {
            composer.AddStaticText("Cost", CairoFont.WhiteDetailText().WithColor(new[] { 1.0, 1.0, 1.0, 0.6 }),
                EnumTextOrientation.Right,
                ElementBounds.Fixed(VintageHorizonsConfigLayout.GridCostX(column),
                    Y(VintageHorizonsConfigLayout.VisualRowsY - 18),
                    VintageHorizonsConfigLayout.GridCostWidth, 22));
        }

        // Farseer and its seam fog lead the list. The fog is its own switch, not Farseer's: it is
        // also drawn with Farseer off, over the cached terrain's edge.
        // Without a sampler mod Farseer builds slowly. A short red note beside its title says so and
        // the row's hover carries the whole warning (owner, 2026-11-03; a line under the features
        // until then).
        // Three columns of five (owner, 2026-11-23; 0.5.3-dev.101): Farseer beside its seam fog and
        // Clouds across the top, the terrain looks down the left, the effects down the middle, and
        // the sky's own switches, then Plant Detail and the all-cores collector, down the right.
        bool noSampler = silhouettes.NoSampler();
        AddGridToggle(composer, 0, 0, "silhouette-enabled", FarseerTitle, FarseerCost,
            noSampler ? FarseerTip + "\n\n" + NoSamplerWarning : FarseerTip, OnSilhouetteEnabledChanged);
        if (noSampler)
        {
            double titleEnd = VintageHorizonsConfigLayout.GridColumnX(0)
                + CairoFont.WhiteSmallishText().GetTextExtents(FarseerTitle).Width / GuiElement.scaled(1);
            double noteX = titleEnd + 8;
            // Up to the cost word, which is right-aligned at the end of its box.
            double noteWidth = Math.Max(20, VintageHorizonsConfigLayout.GridCostX(0)
                + VintageHorizonsConfigLayout.GridCostWidth - 30 - noteX);
            composer.AddStaticText(NoSamplerNote, FittedFont(NoSamplerNote, noteWidth, NoSamplerFont()),
                ElementBounds.Fixed(noteX, Y(VintageHorizonsConfigLayout.GridRowY(0) + 5), noteWidth, 22));
        }
        AddGridToggle(composer, 1, 0, "silhouette-fog", "Seam fog", SeamFogCost, SeamFogTip, OnSilhouetteFogChanged);

        foreach (VisualRow row in Rows)
        {
            (int column, int line) = GridPlace(row.Key);
            AddGridToggle(composer, column, line, row.Key, row.Title, row.Cost, row.Tip, on => OnVisualChanged(row, on));
        }

        AddGridToggle(composer, 2, 0, "general-clouds", "Clouds", CloudsCost, CloudsTip, OnCloudsSwitch);
        AddGridToggle(composer, 2, 1, "general-rain", "Rain", RainCost, RainTip, OnRainSwitch);
        AddGridToggle(composer, 2, 2, "general-shadows", "Shadows", ShadowsCost, ShadowsTip, OnShadowsSwitch);
        // Plant Detail over every plant feature (owner, 2026-11-03); the features themselves are
        // under Developer > Plants. Low: all plants off saved 0.10-0.11 ms in Session 124's presets,
        // most of it leaf shapes.
        AddGridToggle(composer, 2, 3, "plant-detail", "Plant Detail", "Low", PlantDetailTip, OnPlantDetailChanged);
        // It applies only from the next start, which the hover says along with what this session
        // runs; Save says so in chat too. Last: it is how the game runs, not what it draws.
        AddGridToggle(composer, 2, 4, "all-cores-gc", "All-Cores GC", "More RAM", AllCoresTipText(), OnAllCoresChanged);
    }

    /// <summary>Where each of <see cref="Rows"/> sits in General's grid: column, then row.</summary>
    internal static (int Column, int Row) GridPlace(string key) => key switch
    {
        "seam-blending" => (0, 1),
        "climate-tint" => (0, 2),
        "climate-range" => (0, 3),
        "leaf-season" => (0, 4),
        "water-effects" => (1, 1),
        "distant-aa" => (1, 2),
        "distant-lights" => (1, 3),
        "half-blocks" => (1, 4),
        _ => throw new ArgumentOutOfRangeException(nameof(key), key, "no place on General's grid"),
    };

    /// <summary>
    /// Clouds, Rain and Shadows' cost words (dev.101), provisional: none has been priced alone. Far
    /// Clouds with its shadows read about 0.07 ms on one ridge view (Session 129), distant rain about
    /// 0.3 ms in a heavy storm at 1440p (Session 134), terrain shadows' maps a fraction of a
    /// millisecond to build and nothing between builds (Session 132).
    /// </summary>
    const string CloudsCost = "Minimal";
    const string RainCost = "Low";
    const string ShadowsCost = "Low";

    const string CloudsTip =
        "Clouds past vanilla's, out to the Clouds handle on the bar, following the weather of the land "
        + "under them, with their shadows on distant land. Rain and distant lightning need them. Off, the "
        + "sky past vanilla's clouds is clear.";

    const string RainTip =
        "Rain, snow and hail falling from distant clouds, out to the Rain handle on the bar. Needs Clouds.";

    const string ShadowsTip =
        "Hills, mountains and forests cast shadows across distant land, and the seam fog in them. "
        + "Developer &gt; Shadows sets how dark they are, how much small hills and trees add, and how much "
        + "top-to-side block contrast stays visible inside shadows. Off, no shadow maps are built.";

    /// <summary>Clouds on General: Far Clouds itself, the same setting as Developer > Clouds' switch.</summary>
    void OnCloudsSwitch(bool on)
    {
        pendingFarClouds = on;
        if (on && pendingCloudReach <= 0) pendingCloudReach = FarClouds.DefaultReachBlocks;
        RefreshWeatherSwitches();
        RefreshVisuals();
    }

    /// <summary>Rain on General: the falling precipitation switch. It needs clouds, so it waits greyed while they are off.</summary>
    void OnRainSwitch(bool on)
    {
        pendingRainShafts = on;
        if (on && pendingRainReach == 0) pendingRainReach = FarRainTable.DefaultReachBlocks;
        RefreshWeatherSwitches();
        RefreshVisuals();
    }

    void OnShadowsSwitch(bool on)
    {
        pendingCloudLook = pendingCloudLook with { Shadows = on };
        clouds.PreviewLook(pendingCloudLook);
        RefreshVisuals();
    }

    /// <summary>The bar's weather handles and the Rain switch after Clouds or Rain changes.</summary>
    void RefreshWeatherSwitches()
    {
        scale?.SetWeather(pendingFarClouds ? pendingCloudReach : 0,
            pendingFarClouds && pendingRainShafts ? pendingRainReach : 0);
        if (activeComposer?.Composed != true || shownTab != GeneralTab) return;
        GuiElementSwitch rain = activeComposer.GetSwitch("general-rain");
        rain.Enabled = pendingFarClouds;
        bool rainShown = pendingFarClouds && pendingRainShafts;
        if (rain.On != rainShown) rain.On = rainShown;
        GuiElementSwitch cloudsSwitch = activeComposer.GetSwitch("general-clouds");
        if (cloudsSwitch.On != pendingFarClouds) cloudsSwitch.On = pendingFarClouds;
        GuiElementSwitch shadows = activeComposer.GetSwitch("general-shadows");
        if (shadows.On != pendingCloudLook.Shadows) shadows.On = pendingCloudLook.Shadows;
    }

    /// <summary>
    /// The leaf shape and a switch for each plant feature, under Plant Detail on General. A
    /// plant's cheaper form is what it drew before it had the feature, and nothing here keeps a
    /// cost when it is off (owner, 2026-11-01). A tab of its own until 2026-11-03 (owner).
    /// </summary>
    void ComposePlantDials(GuiComposer composer)
    {
        double dropDownX = VintageHorizonsConfigLayout.ColumnX(0) + 130;
        composer.AddStaticText("Leaf Shape", CairoFont.WhiteSmallishText(),
            ElementBounds.Fixed(Margin, Y(VintageHorizonsConfigLayout.LeafShapeY + 4), 124, 26));
        composer.AddDropDown(LeafShapes.Select(shape => shape.ToString()).ToArray(),
            LeafShapes.Select(LeafShapeName).ToArray(),
            Array.IndexOf(LeafShapes, pendingVisuals.LeafShape), OnLeafShapeSelected,
            ElementBounds.Fixed(dropDownX, Y(VintageHorizonsConfigLayout.LeafShapeY), 300, 32),
            "leaf-shape");
        dropDownKeys.Add("leaf-shape");
        AddTip(composer, LeafShapeTip, CairoFont.WhiteSmallText(), 420,
            ElementBounds.Fixed(Margin, Y(VintageHorizonsConfigLayout.LeafShapeY), 124, 32), "tip-leaf-shape");
        composer.AddDynamicText(LeafShapeNote(pendingVisuals.LeafShape), CairoFont.WhiteSmallText(),
            ElementBounds.Fixed(Margin, Y(VintageHorizonsConfigLayout.LeafShapeNoteY), Width - 2 * Margin, 44),
            "leaf-shape-note");

        for (int column = 0; column < 2; column++)
        {
            composer.AddStaticText("Cost", CairoFont.WhiteDetailText(), EnumTextOrientation.Right,
                ElementBounds.Fixed(VintageHorizonsConfigLayout.ColumnCostX(column),
                    Y(VintageHorizonsConfigLayout.PlantRowsY - 24),
                    VintageHorizonsConfigLayout.CostWidth, 22));
        }

        for (int i = 0; i < PlantRows.Length; i++)
        {
            VisualRow row = PlantRows[i];
            AddToggle(composer, i % 2, VintageHorizonsConfigLayout.PlantRowsY + i / 2 * RowHeight,
                row.Key, row.Title, row.Cost, row.Tip, on => OnVisualChanged(row, on));
        }
    }

    void SetPlantValues()
    {
        if (!ShowingGroup(PlantsGroup)) return;
        foreach (VisualRow row in PlantRows)
        {
            activeComposer.GetSwitch(row.Key).On = row.Read(pendingVisuals);
        }
        activeComposer.GetDropDown("leaf-shape")
            .SetSelectedIndex(Array.IndexOf(LeafShapes, pendingVisuals.LeafShape));
        activeComposer.GetDynamicText("leaf-shape-note")
            .SetNewText(LeafShapeNote(pendingVisuals.LeafShape), false, true, false);
    }

    const string FarCloudsTip =
        "Uses the Clouds distance on the Thresholds scale, up to 5,000 blocks. "
        + "Only in the game's volumetric cloud mode. (.dlclouds)";

    const string FarWeatherTip =
        "Where the game has no weather, past the land the server has sent, far clouds follow the "
        + "land's climate: rain fronts are the game's own, and each region gets a weather type from "
        + "its climate. Off leaves that sky empty. Needs Far Clouds. (.dlclouds fill)";

    const string CloudShadowsTip =
        "Distant cached ground and water darken under the clouds above them: at most as dark as a "
        + "vanilla shadow, fading out toward vanilla terrain, at low sun and at night. Independent "
        + "of the game's own shadow setting. Needs Far Clouds. (.dlshadows clouds)";

    const string RainShaftsTip =
        "Shows distant rain, snow and hail with Far Clouds, up to the Rain distance on the Thresholds scale. "
        + "Vanilla's nearby particles still draw. The blue rain diagnostic uses .dlclouds columns on.";

    /// <summary>
    /// One dial of the clouds' look: a whole-percent slider over one <see cref="CloudLook"/> number
    /// (the number times 100), from <paramref name="Min"/> to <paramref name="Max"/>, shown as a
    /// percentage unless <paramref name="Label"/> says otherwise.
    /// </summary>
    sealed record CloudDial(string Key, string Title, string Tip, int Max,
        Func<CloudLook, float> Read, Func<CloudLook, float, CloudLook> Write, int Min = 0,
        Func<int, string>? Label = null, int Step = 1);

    /// <summary>Developer > Haze (dev.20): distance haze's two dials.</summary>
    static readonly CloudDial[] HazeDials =
    {
        new("haze-strength", "Distance haze",
            "How far distant land goes toward the colour of the air at the horizon, so nearer hills stand "
            + "out in front of further ones. It starts at nothing where vanilla terrain ends, grows with "
            + "distance and is thinner from high up. In the seam fog's colour. 0% is off. (.dlclouds haze)",
            100, look => look.HazeStrength, (look, v) => look with { HazeStrength = v }),
        new("haze-distance", "Haze distance",
            "How quickly the haze builds: how far past vanilla terrain it reaches about two thirds of its "
            + "strength. Shorter is hazier, as on a humid day. (.dlclouds hazedistance, in kilometres)",
            1600, look => look.HazeDistanceKm, (look, v) => look with { HazeDistanceKm = v }, Min: 50,
            Label: value => string.Create(CultureInfo.InvariantCulture, $"{value / 100f:0.0} km")),
    };

    /// <summary>
    /// Developer > Haze, under the haze (dev.43): the ground under far weather.
    /// </summary>
    static readonly CloudDial[] GroundDials =
    {
        new("wet-ground", "Wet ground under rain",
            "How much darker distant ground gets where it is raining, so you can see where a far storm "
            + "actually falls. 0% is off. Needs Far Clouds. (.dlclouds wetground)",
            100, look => look.WetGround, (look, v) => look with { WetGround = v }),
        new("snow-ground", "Ground under snow",
            "How much lighter distant ground gets where snow is falling. 0% is off. Needs Far Clouds. "
            + "(.dlclouds snowground)",
            100, look => look.SnowGround, (look, v) => look with { SnowGround = v }),
        new("hail-ground", "Ground under hail",
            "How much lighter, with a slight blue tint, distant ground gets where hail is falling. 0% is off. "
            + "Needs Far Clouds. (.dlclouds hailground)",
            100, look => look.HailGround, (look, v) => look with { HailGround = v }),
    };

    void ComposeHazeDials(GuiComposer composer)
    {
        double y = VintageHorizonsConfigLayout.DialRowsY;
        foreach (CloudDial dial in HazeDials.Concat(GroundDials))
        {
            composer.AddStaticText(dial.Title, CairoFont.WhiteSmallishText(),
                ElementBounds.Fixed(Margin, Y(y + 3), DialSliderX - Margin - 12, 26));
            AddTip(composer, dial.Tip, CairoFont.WhiteSmallText(), 380,
                ElementBounds.Fixed(Margin, Y(y - 2), DialSliderX - Margin - 12, 34), $"tip-{dial.Key}");
            composer.AddSlider(value => OnCloudDialChanged(dial, value),
                ElementBounds.Fixed(DialSliderX, Y(y), DialSliderWidth, 30), dial.Key);
            composer.AddDynamicText(CloudDialLabel(dial), CairoFont.WhiteSmallText(),
                ElementBounds.Fixed(DialSliderX + DialSliderWidth + 15, Y(y + 4), 110, 22), $"{dial.Key}-label");
            y += DialRowHeight;
        }
    }

    const string LightningTip =
        "Flashes that roll through distant storm clouds and light them from inside, where the game has a "
        + "thunderstorm: warm, heavy rain. Best at dusk and at night; faint by day. Off computes and lights "
        + "nothing. Needs Far Clouds. (.dlclouds lightning on|off; .dlclouds lightning test lights one ahead)";

    /// <summary>Developer > Lightning (dev.82): how often, how bright and how big the flashes are.</summary>
    static readonly CloudDial[] LightningDials =
    {
        new("lightning-rate", "Lightning rate",
            "How often strokes come in a thunderstorm, as a share of the default. The default is a stroke "
            + "every few seconds for each 512-block stretch of heavy storm. (.dlclouds lightningrate)",
            400, look => look.LightningRate, (look, v) => look with { LightningRate = v }),
        new("lightning-brightness", "Flash brightness",
            "How bright a flash lights its cloud. (.dlclouds lightningbrightness)",
            300, look => look.LightningBrightness, (look, v) => look with { LightningBrightness = v }),
        new("lightning-size", "Flash size",
            "How far a flash spreads through the cloud, and how far a stroke rolls from one pulse to the "
            + "next. (.dlclouds lightningsize)",
            300, look => look.LightningSize, (look, v) => look with { LightningSize = v }, Min: 25),
        new("lightning-bolts", "Ground bolts",
            "The share of strokes that end in a bolt to the ground, in storms beyond the game's own weather; "
            + "nearer storms keep the game's own bolts. 0% keeps all the lightning in the clouds. (.dlclouds lightningbolts)",
            100, look => look.LightningBolts, (look, v) => look with { LightningBolts = v }),
        new("lightning-ground", "Ground glow",
            "How brightly distant ground under a flash or a bolt lights up for a moment. 0% is off. "
            + "(.dlclouds groundglow)",
            600, look => look.GroundGlow, (look, v) => look with { GroundGlow = v }),
        new("lightning-ground-area", "Flash glow area",
            "How far the ground glow spreads under a flash in the cloud: Ground glow sets how bright it is, this how "
            + "wide. (.dlclouds glowarea)",
            1000, look => look.GroundGlowArea, (look, v) => look with { GroundGlowArea = v }, Min: 25),
        new("lightning-bolt-area", "Bolt glow area",
            "How far the ground glow spreads around a bolt where it strikes, apart from the cloud flashes. "
            + "(.dlclouds boltglowarea)",
            1000, look => look.BoltGlowArea, (look, v) => look with { BoltGlowArea = v }, Min: 25),
        new("lightning-thunder", "Thunder volume",
            "Thunder for distant strokes: it arrives about three seconds a kilometre after the flash, quieter and "
            + "deeper the further away. Nearer storms keep the game's own thunder. 0% is silent. (.dlclouds thunder)",
            200, look => look.ThunderVolume, (look, v) => look with { ThunderVolume = v }),
        new("lightning-sky", "Sky glow",
            "How much the whole dark landscape, sky and clouds light up for a moment when lightning flashes, "
            + "faintly even for a storm kilometres away. Only after dusk; 0% is off. (.dlclouds skyglow)",
            300, look => look.SkyGlow, (look, v) => look with { SkyGlow = v }),
    };

    void ComposeLightningDials(GuiComposer composer)
    {
        double y = VintageHorizonsConfigLayout.DialRowsY;
        AddToggle(composer, 0, y, "distant-lightning", "Distant lightning", "", LightningTip, on =>
        {
            pendingCloudLook = pendingCloudLook with { Lightning = on };
            clouds.PreviewLook(pendingCloudLook);
        });
        y += RowHeight + 18;
        foreach (CloudDial dial in LightningDials)
        {
            composer.AddStaticText(dial.Title, CairoFont.WhiteSmallishText(),
                ElementBounds.Fixed(Margin, Y(y + 3), DialSliderX - Margin - 12, 26));
            AddTip(composer, dial.Tip, CairoFont.WhiteSmallText(), 380,
                ElementBounds.Fixed(Margin, Y(y - 2), DialSliderX - Margin - 12, 34), $"tip-{dial.Key}");
            composer.AddSlider(value => OnCloudDialChanged(dial, value),
                ElementBounds.Fixed(DialSliderX, Y(y), DialSliderWidth, 30), dial.Key);
            composer.AddDynamicText(CloudDialLabel(dial), CairoFont.WhiteSmallText(),
                ElementBounds.Fixed(DialSliderX + DialSliderWidth + 15, Y(y + 4), 110, 22), $"{dial.Key}-label");
            y += LightningDialRowHeight;
        }
    }

    /// <summary>Nine dials under the switch (dev.90): closer than the other pages so the last still ends
    /// above the version line in the 640-unit window.</summary>
    internal const double LightningDialRowHeight = 40;

    void SetLightningValues()
    {
        if (!ShowingGroup(LightningGroup)) return;
        activeComposer!.GetSwitch("distant-lightning").On = pendingCloudLook.Lightning;
        SetDialValues(LightningDials);
    }

    void SetHazeValues()
    {
        if (!ShowingGroup(HazeGroup)) return;
        SetDialValues(HazeDials);
        SetDialValues(GroundDials);
    }

    void SetDialValues(CloudDial[] dials)
    {
        foreach (CloudDial dial in dials)
        {
            GuiElementSlider slider = activeComposer!.GetSlider(dial.Key);
            slider.SetValues(CloudDialPercent(dial, pendingCloudLook), dial.Min, dial.Max, dial.Step);
            slider.ShowTextWhenResting = false;
            CloudDial shown = dial;
            slider.OnSliderTooltip = value => shown.Label?.Invoke(value) ?? $"{value}%";
            activeComposer.GetDynamicText($"{dial.Key}-label").SetNewText(CloudDialLabel(dial), false, true, false);
        }
    }

    /// <summary>
    /// Developer > Clouds' rain dials. Percent dials show 100% for a multiplier of 1;
    /// fall speed is shown in whole blocks per second.
    /// </summary>
    static readonly CloudDial[] CloudDials =
    {
        new("rain-tone", "Rain tone",
            "Brightness of liquid rain with the ordered volume enabled. (.dlclouds raintone)",
            150, look => look.RainTone, (look, v) => look with { RainTone = v }),
        new("rain-density", "Rain density",
            "Density of rain, snow and hail with the ordered volume enabled. (.dlclouds raindensity)",
            400, look => look.RainDensity, (look, v) => look with { RainDensity = v }),
        new("rain-tufts", "Rain tufts",
            "Strength of the falling detail in distant rain. (.dlclouds tufts)",
            100, look => look.RainTuftGain, (look, v) => look with { RainTuftGain = v }),
        new("rain-tuft-speed", "Rain tuft fall",
            "How fast the tufts fall, in whole blocks per second. (.dlclouds tuftspeed)",
            12800, look => look.RainTuftFallSpeed, (look, v) => look with { RainTuftFallSpeed = v },
            Label: value => $"{value / 100} b/s", Step: 100),
        new("rain-tuft-bend", "Rain tuft bend",
            "How far the tufts bend as they fall. Vertical bend gently caps above about 150% to avoid folding. (.dlclouds tuftbend)",
            200, look => look.RainTuftBend, (look, v) => look with { RainTuftBend = v }),
        new("rain-eddy-speed", "Rain eddy speed",
            "How fast rain tufts and broad shafts bunch together and part. (.dlclouds eddies)",
            300, look => look.RainEddySpeed, (look, v) => look with { RainEddySpeed = v }),
        new("rain-shaft-weave", "Rain shaft weave",
            "How far broad rain shafts weave sideways inside a storm. 0% keeps the broad shafts static. (.dlclouds shaftweave)",
            200, look => look.RainShaftWeave, (look, v) => look with { RainShaftWeave = v }),
    };

    /// <summary>
    /// Developer > Shadows: cloud shadows, terrain/mountain shadows, and sky-dome top-vs-side face
    /// contrast inside shadows.
    /// </summary>
    static readonly CloudDial[] ShadowDials =
    {
        new("cloud-shadow-depth", "Cloud shadow depth",
            "How much light a cloud that fully covers the sky takes from ground while the sun is up. "
            + "55% is the default. (.dlshadows depth)",
            100, look => look.ShadowDepth, (look, v) => look with { ShadowDepth = v }),
        new("cloud-shadow-seam", "Shadow fade at seam",
            "How much of a cloud's shadow fades out across the seam band toward vanilla terrain. "
            + "0% keeps it to the seam, so shaded ground does not brighten as you come near; raise it "
            + "if a hard edge shows at the seam. (.dlshadows seamfade)",
            100, look => look.ShadowSeamFade, (look, v) => look with { ShadowSeamFade = v }),
        new("terrain-shadows", "Terrain shadows",
            "How dark ground gets where hills, mountains or forests stand between it and the sun. "
            + "They stay until the sun is nearly down, longest at sunrise and sunset, and fade under a cloud "
            + "that hides the sun there. 0% is off. Works without Far Clouds. (.dlshadows terrain)",
            100, look => look.TerrainShadows, (look, v) => look with { TerrainShadows = v }),
        new("small-shadows", "Small terrain shadows",
            "Shadows of small hills, bumps and trees on distant ground within level 0 (about the first "
            + "kilometre past vanilla), as a share of Terrain shadows. Trees cast canopy-sized blobs. "
            + "0% is off and saves their extra work. (.dlshadows small)",
            100, look => look.SmallShadows, (look, v) => look with { SmallShadows = v }),
        new("shadow-contrast", "Shadow face contrast",
            "Keeps block tops brighter than side walls, and subtly separates north/south walls from "
            + "east/west walls, inside cloud and terrain shadows so blocks do not blend into a flat sheet. "
            + "Sunlit surfaces are untouched. 0% is off. (.dlshadows contrast)",
            100, look => look.ShadowContrast, (look, v) => look with { ShadowContrast = v }),
        new("low-sun-shadows", "Low-sun shadows",
            "Keeps drop shadows visible near sunrise and sunset instead of fading them out as the sun "
            + "drops toward the horizon. 80% is the default (40% shadow darkening; noon is 50%). "
            + "0% restores vanilla's low-sun fade. (.dlshadows lowsun)",
            100, look => look.LowSunShadows, (look, v) => look with { LowSunShadows = v }),
        new("sun-disc-softness", "Sun-disc softness",
            "Treats the sun as a disc instead of a point for distant ridge shadows, so land brightens as the "
            + "sun's edge clears a ridge. 0 restores the point sun. (.dlshadows sundisc)",
            350, look => look.SunDiscSoftnessDeg, (look, v) => look with { SunDiscSoftnessDeg = v },
            Label: value => value <= 0 ? "Off" : string.Create(CultureInfo.InvariantCulture, $"{value / 100f:0.0#}°"),
            Step: 10),
    };

    void ComposeShadowDials(GuiComposer composer)
    {
        double y = VintageHorizonsConfigLayout.DialRowsY;
        AddToggle(composer, 0, y, "cloud-shadows", "Cloud shadows", "", CloudShadowsTip,
            on => pendingCloudShadows = on);
        AddToggle(composer, 1, y, "terrain-shadows-on", "Terrain shadows", "", ShadowsTip, on =>
        {
            pendingCloudLook = pendingCloudLook with { Shadows = on };
            clouds.PreviewLook(pendingCloudLook);
        });
        y += RowHeight + 18;
        foreach (CloudDial dial in ShadowDials)
        {
            composer.AddStaticText(dial.Title, CairoFont.WhiteSmallishText(),
                ElementBounds.Fixed(Margin, Y(y + 3), DialSliderX - Margin - 12, 26));
            AddTip(composer, dial.Tip, CairoFont.WhiteSmallText(), 380,
                ElementBounds.Fixed(Margin, Y(y - 2), DialSliderX - Margin - 12, 34), $"tip-{dial.Key}");
            composer.AddSlider(value => OnCloudDialChanged(dial, value),
                ElementBounds.Fixed(DialSliderX, Y(y), DialSliderWidth, 30), dial.Key);
            composer.AddDynamicText(CloudDialLabel(dial), CairoFont.WhiteSmallText(),
                ElementBounds.Fixed(DialSliderX + DialSliderWidth + 15, Y(y + 4), 110, 22), $"{dial.Key}-label");
            y += DialRowHeight;
        }
    }

    void SetShadowValues()
    {
        if (!ShowingGroup(ShadowsGroup)) return;
        activeComposer!.GetSwitch("cloud-shadows").On = pendingCloudShadows;
        activeComposer.GetSwitch("terrain-shadows-on").On = pendingCloudLook.Shadows;
        SetDialValues(ShadowDials);
    }

    static readonly CloudDial[] StormCloudDials =
    {
        new("rain-clouds", "Storm clouds",
            "Overall strength of the cloud added above rain, snow and hail. 0% leaves the game's clouds as they are. "
            + "Needs Far Clouds. (.dlclouds rainclouds)",
            100, look => look.RainClouds, (look, v) => look with { RainClouds = v }),
        new("storm-darkening", "Storm darkening",
            "Darkens storm cloud bases and cores. At 100%, full-strength rain and hail can dim them by up to 75%, "
            + "and snow by up to 18%. (.dlclouds stormdarkening)",
            125, look => look.StormDarkening, (look, v) => look with { StormDarkening = v }),
        new("storm-coverage", "Storm coverage",
            "How much precipitation lifts cloud coverage and fills in thin or missing clouds. (.dlclouds stormcoverage)",
            100, look => look.StormCoverage, (look, v) => look with { StormCoverage = v }),
        new("storm-thickness", "Storm thickness",
            "How much thickness and shape the storm adds to the cloud above it. (.dlclouds stormthickness)",
            100, look => look.StormThickness, (look, v) => look with { StormThickness = v }),
    };

    internal const double CloudDialRowHeight = 42;

    /// <summary>
    /// Developer > Clouds: the cloud/weather switches in two columns and the cloud/rain dials under them.
    /// </summary>
    void ComposeCloudSwitches(GuiComposer composer)
    {
        double y = VintageHorizonsConfigLayout.DialRowsY;
        AddToggle(composer, 0, y, "far-clouds", "Far Clouds", "", FarCloudsTip,
            on => pendingFarClouds = on);
        AddToggle(composer, 1, y, "far-weather", "Far weather", "", FarWeatherTip,
            on => pendingCloudFill = on);
        AddToggle(composer, 0, y + RowHeight, "rain-shafts", "Falling precipitation", "", RainShaftsTip,
            on =>
            {
                pendingRainShafts = on;
                if (on && pendingRainReach == 0) pendingRainReach = FarRainTable.DefaultReachBlocks;
            });

        y += 2 * RowHeight + 18;
        for (int i = 0; i < CloudDials.Length; i++)
        {
            double x = VintageHorizonsConfigLayout.ColumnX(i % 2);
            ComposeCloudDial(composer, CloudDials[i], y + i / 2 * CloudDialRowHeight, x, x + 168, 165);
        }
        y += ((CloudDials.Length + 1) / 2) * CloudDialRowHeight;
        for (int i = 0; i < StormCloudDials.Length; i++)
        {
            double x = VintageHorizonsConfigLayout.ColumnX(i % 2);
            ComposeCloudDial(composer, StormCloudDials[i], y + i / 2 * CloudDialRowHeight, x, x + 168, 165);
        }
    }

    void ComposeCloudDial(GuiComposer composer, CloudDial dial, double y, double x, double sliderX, double sliderWidth)
    {
        composer.AddStaticText(dial.Title, CairoFont.WhiteSmallishText(),
            ElementBounds.Fixed(x, Y(y + 3), sliderX - x - 12, 26));
        AddTip(composer, dial.Tip, CairoFont.WhiteSmallText(), 380,
            ElementBounds.Fixed(x, Y(y - 2), sliderX - x - 12, 34), $"tip-{dial.Key}");
        composer.AddSlider(value => OnCloudDialChanged(dial, value),
            ElementBounds.Fixed(sliderX, Y(y), sliderWidth, 30), dial.Key);
        composer.AddDynamicText(CloudDialLabel(dial), CairoFont.WhiteSmallText(),
            ElementBounds.Fixed(sliderX + sliderWidth + 10, Y(y + 4), 58, 22), $"{dial.Key}-label");
    }

    static int CloudDialPercent(CloudDial dial, CloudLook look) => (int)MathF.Round(dial.Read(look) * 100);

    string CloudDialLabel(CloudDial dial)
    {
        int value = CloudDialPercent(dial, pendingCloudLook);
        return dial.Label?.Invoke(value) ?? $"{value}%";
    }

    /// <summary>The look shows at once as a dial moves; Save keeps it, closing without Save puts it back.</summary>
    bool OnCloudDialChanged(CloudDial dial, int percent)
    {
        pendingCloudLook = dial.Write(pendingCloudLook, Math.Clamp(percent, dial.Min, dial.Max) / 100f).Normalize();
        if (dial.Key == "sun-disc-softness")
        {
            sunDiscSession.MarkEdited();
            clouds.SetSunDiscSessionOverride?.Invoke(sunDiscSession.PreviewOverride());
        }
        clouds.PreviewLook(pendingCloudLook);
        if (ShowingGroup(CloudsGroup) || ShowingGroup(ShadowsGroup) || ShowingGroup(HazeGroup) || ShowingGroup(LightningGroup))
            activeComposer!.GetDynamicText($"{dial.Key}-label").SetNewText(CloudDialLabel(dial), false, true, false);
        return true;
    }

    void SetCloudValues()
    {
        if (!ShowingGroup(CloudsGroup)) return;
        activeComposer!.GetSwitch("far-clouds").On = pendingFarClouds;
        activeComposer.GetSwitch("far-weather").On = pendingCloudFill;
        activeComposer.GetSwitch("rain-shafts").On = pendingRainShafts;
        SetDialValues(CloudDials);
        SetDialValues(StormCloudDials);
    }

    void OnPlantDetailChanged(bool on)
    {
        pendingVisuals = pendingVisuals with { PlantDetail = on };
        RefreshVisuals();
    }

    void OnLeafShapeSelected(string code, bool selected)
    {
        if (!selected || !Enum.TryParse(code, out LodLeafShape shape)) return;
        pendingVisuals = pendingVisuals with { LeafShape = shape };
        SetPlantValues();
    }

    /// <summary>
    /// Paused loading and Developer options in the action row, on General and Developer alike, so
    /// Developer options can hide the tab from the tab itself. Small text, each label shrinking
    /// if it would not fit beside its switch.
    /// </summary>
    void ComposeFooterToggles(GuiComposer composer)
    {
        const double size = VintageHorizonsConfigLayout.RowSwitchSize;
        const double left = VintageHorizonsConfigLayout.FooterLeft;
        const double right = VintageHorizonsConfigLayout.FooterRight;
        const double gap = 24;
        const string paused = "Load terrain while paused";
        const string developer = "Developer options";
        double y = VintageHorizonsConfigLayout.ButtonY + 6;
        // The room split in proportion to each label's own width, so neither shrinks before it must.
        double pausedText = CairoFont.WhiteSmallText().GetTextExtents(paused).Width;
        double developerText = CairoFont.WhiteSmallText().GetTextExtents(developer).Width;
        double labels = right - left - gap - 2 * (size + 8);
        double pausedWidth = labels * pausedText / Math.Max(1, pausedText + developerText) + size + 8;
        AddFooterToggle(composer, left, pausedWidth, y, "load-while-paused", paused,
            PausedLoadingTip, OnPausedLoadingChanged);
        AddFooterToggle(composer, left + pausedWidth + gap, right - left - pausedWidth - gap, y,
            "developer-options", developer, DeveloperOptionsTip, OnDeveloperOptionsChanged);

        void AddFooterToggle(GuiComposer c, double x, double width, double top, string key, string title,
            string tip, Action<bool> onToggle)
        {
            double labelWidth = width - size - 8;
            c.AddStaticText(title, FittedFont(title, labelWidth, CairoFont.WhiteSmallText()),
                ElementBounds.Fixed(x, Y(top + 4), labelWidth, 22));
            c.AddSwitch(onToggle, ElementBounds.Fixed(x + width - size, Y(top), size, size), key, size);
            AddTip(c, tip, CairoFont.WhiteSmallText(), 380,
                ElementBounds.Fixed(x, Y(top - 2), width, size + 4), $"tip-{key}");
        }
    }

    void SetFooterValues()
    {
        if (activeComposer?.Composed != true || shownTab == GenerateTab) return;
        activeComposer.GetSwitch("load-while-paused").On = pendingLoadWhilePaused;
        activeComposer.GetSwitch("developer-options").On = showDeveloper;
    }


    /// <summary>
    /// Farseer: nothing measurable on the bench since 0.5.2-dev.31 remembers its coverage, but it
    /// still draws about 126,000 triangles of distant ground at reach 8,192, and there is no GPU
    /// timing, so a weaker card may feel it. Low, not Minimal (owner, 2026-11-03).
    /// </summary>
    const string FarseerCost = "Low";

    /// <summary>
    /// The seam fog: measured by the owner at 0.52-0.68 ms a frame at 1440p (490 to 390 FPS in
    /// 0.4.155, 550 to 400 in 0.4.123), the largest single switch here. The 2026-11-02 bench read
    /// 0.05-0.11 with the seam 8 km out and small; the cost follows how much fog is on screen, so
    /// it says Varies, and its tip says when it costs most (owner, 2026-11-03).
    /// </summary>
    const string SeamFogCost = "Varies";

    /// <summary>
    /// One switch in a column: its title on the left, an optional cost word right-aligned before
    /// the switch, and one hover region over the whole cell, so the tip appears from the title,
    /// the cost word or the switch alike. GuiElementHoverText handles no mouse-down, so it cannot
    /// swallow the click that lands on the switch underneath it.
    /// </summary>
    void AddToggle(GuiComposer composer, int column, double y, string key, string title,
        string cost, string tip, Action<bool> onToggle) =>
        AddToggleAt(composer, VintageHorizonsConfigLayout.ColumnX(column), VintageHorizonsConfigLayout.ColumnCostX(column),
            VintageHorizonsConfigLayout.CostWidth, VintageHorizonsConfigLayout.ColumnSwitchX(column), y, RowHeight,
            key, title, cost, tip, onToggle);

    /// <summary>One switch in General's three-column grid (dev.101): its column and row there.</summary>
    void AddGridToggle(GuiComposer composer, int column, int row, string key, string title,
        string cost, string tip, Action<bool> onToggle) =>
        AddToggleAt(composer, VintageHorizonsConfigLayout.GridColumnX(column), VintageHorizonsConfigLayout.GridCostX(column),
            VintageHorizonsConfigLayout.GridCostWidth, VintageHorizonsConfigLayout.GridSwitchX(column),
            VintageHorizonsConfigLayout.GridRowY(row), VintageHorizonsConfigLayout.GridRowHeight,
            key, title, cost, tip, onToggle);

    void AddToggleAt(GuiComposer composer, double x, double costX, double costWidth, double switchX, double y,
        double rowHeight, string key, string title, string cost, string tip, Action<bool> onToggle)
    {
        const double size = VintageHorizonsConfigLayout.RowSwitchSize;
        composer.AddStaticText(title, FittedFont(title, costX - 4 - x, CairoFont.WhiteSmallishText()),
            ElementBounds.Fixed(x, Y(y + 2), costX - 4 - x, 26));
        if (cost.Length > 0)
        {
            composer.AddStaticText(cost,
                FittedFont(cost, costWidth, CairoFont.WhiteDetailText()),
                EnumTextOrientation.Right,
                ElementBounds.Fixed(costX, Y(y + 5), costWidth, 22));
        }
        composer.AddSwitch(onToggle, ElementBounds.Fixed(switchX, Y(y + 1), size, size), key, size);
        AddTip(composer, tip, CairoFont.WhiteSmallText(), 380,
            ElementBounds.Fixed(x, Y(y), switchX + size - x, rowHeight - 2), $"tip-{key}");
    }

    /// <summary>A rule across the page: a dark line over a faint light one, the groove look of the game's own insets.</summary>
    void AddRule(GuiComposer composer, double top)
    {
        composer.AddStaticCustomDraw(ElementBounds.Fixed(Margin, Y(top),
            Width - 2 * Margin, VintageHorizonsConfigLayout.RuleHeight), (ctx, surface, bounds) =>
        {
            double line = Math.Max(1, Math.Round(GuiElement.scaled(1)));
            double y = Math.Round(bounds.drawY + bounds.InnerHeight / 2 - line);
            ctx.SetSourceRGBA(0, 0, 0, 0.45);
            ctx.Rectangle(bounds.drawX, y, bounds.InnerWidth, line);
            ctx.Fill();
            ctx.SetSourceRGBA(1, 1, 1, 0.16);
            ctx.Rectangle(bounds.drawX, y + line, bounds.InnerWidth, line);
            ctx.Fill();
        });
    }

    void SetGeneralValues()
    {
        if (activeComposer?.Composed != true) return;
        activeComposer.GetSwitch("auto-thresholds").On = pendingAutomatic;
        activeComposer.GetSwitch("silhouette-enabled").On = pendingSilhouettes.Enabled;
        activeComposer.GetSwitch("silhouette-fog").On = pendingSilhouettes.FogEnabled;
        activeComposer.GetSwitch("all-cores-gc").On = pendingAllCores;
        activeComposer.GetSwitch("plant-detail").On = pendingVisuals.PlantDetail;
        foreach (VisualRow row in Rows)
        {
            activeComposer.GetSwitch(row.Key).On = row.Read(pendingVisuals);
        }
        RefreshWeatherSwitches();
    }

    const string DeveloperOptionsTip =
        "Shows the Developer tab: every tuning dial for distant anti-aliasing, Farseer's look, the "
        + "seam fog and the seam band, and a switch for each plant feature. Hiding it keeps their values.";

    void OnDeveloperOptionsChanged(bool on)
    {
        if (on == showDeveloper) return;
        showDeveloper = on;
        developerOptions.Remember(on);
        // The tint's only switch is on Developer, so hiding the tab puts it away too, and a window
        // showing Developer moves to General.
        if (!on && pendingShowTaa)
        {
            pendingShowTaa = false;
            taa.Preview(pendingTaa, pendingShowTaa);
        }
        if (!on && shownTab == DeveloperTab) shownTab = GeneralTab;
        RequestRecompose();
    }

    /// <summary>
    /// The font, made smaller only when the text would not sit on one line in its box with room
    /// to spare. At GUI scale 1.0 on 1440p "Vanilla and LOD Seam Blending" and "More RAM" wrapped
    /// onto a second line (owner screenshots, 0.4.167 and 0.4.168); the labels stay as written
    /// (owner: labels are fine). 0.4.168 fitted to the box exactly and still wrapped: the line
    /// breaker counted it a pixel or two wider than the measure did, so it now aims for 92%.
    /// </summary>
    static CairoFont FittedFont(string text, double width, CairoFont font)
    {
        double available = GuiElement.scaled(width) * 0.92;
        double needed = font.GetTextExtents(text).Width;
        if (needed > available && needed > 0)
            font.UnscaledFontsize *= available / needed;
        return font;
    }

    /// <summary>A hover tip, remembered by key so the frame hook can hold it back.</summary>
    GuiComposer AddTip(GuiComposer composer, string text, CairoFont font, int width,
        ElementBounds bounds, string key)
    {
        tipKeys.Add(key);
        return composer.AddHoverText(text, font, width, bounds, key);
    }

    /// <summary>
    /// Every frame the page is drawn. An open drop-down list is drawn over the rows below it, and
    /// their tips still answered the mouse through it (owner, 2026-11-03), so while any list is open
    /// no tip on the page shows. Also runs the Automatic label's flash.
    /// </summary>
    void OnFrame()
    {
        if (activeComposer?.Composed != true) return;
        bool listOpen = dropDownKeys.Exists(key => activeComposer.GetDropDown(key)?.listMenu?.IsOpened == true);
        if (listOpen != tipsHidden)
        {
            tipsHidden = listOpen;
            foreach (string key in tipKeys)
                activeComposer.GetHoverText(key)?.SetAutoDisplay(!listOpen);
        }
        UpdateAutomaticFlash();
    }

    const string AutomaticLabel = "Automatic (Recommended)";

    // One line, shrinking if it must: at 180 wide it wrapped onto the line under the title
    // (owner screenshot, 0.4.174).
    static CairoFont AutomaticLabelFont(bool red)
    {
        CairoFont font = FittedFont(AutomaticLabel, 240, CairoFont.WhiteSmallText())
            .WithOrientation(EnumTextOrientation.Right);
        return red ? font.WithColor(GuiStyle.ErrorTextColor) : font;
    }

    /// <summary>A locked L1-L6 handle was grabbed while Automatic is on: say why it will not move.</summary>
    void FlashAutomatic() => automaticFlashStartMs = capi.ElapsedMilliseconds;

    /// <summary>Two red pulses over 0.9 s, then the label's own colour again.</summary>
    void UpdateAutomaticFlash()
    {
        if (automaticFlashStartMs < 0 || !automaticLabelComposed) return;
        long elapsed = capi.ElapsedMilliseconds - automaticFlashStartMs;
        bool red = elapsed < AutomaticFlashMs && elapsed % (AutomaticFlashMs / 2) < AutomaticFlashMs * 2 / 6;
        if (elapsed >= AutomaticFlashMs) automaticFlashStartMs = -1;
        if (red == automaticLabelRed) return;
        automaticLabelRed = red;
        GuiElementDynamicText label = activeComposer!.GetDynamicText("auto-label");
        label.Font = AutomaticLabelFont(red);
        label.RecomposeText();
    }

    const long AutomaticFlashMs = 900;

    /// <summary>Calls back once a frame from inside the composer, in the settings page and the window alike.</summary>
    sealed class FrameHook : GuiElement
    {
        readonly Action onFrame;

        public FrameHook(ICoreClientAPI api, Action onFrame) : base(api, ElementBounds.Fixed(0, 0, 0, 0)) =>
            this.onFrame = onFrame;

        public override void RenderInteractiveElements(float deltaTime) => onFrame();
    }

    const string FarseerTip =
        "A light outline of the land beyond your cached terrain, out to the blue Farseer reach on the "
        + "bar above. Needs Doden's Landscapes on the server. Off releases its tiles and GPU meshes.";

    /// <summary>
    void OnAllCoresChanged(bool on)
    {
        pendingAllCores = on;
        RefreshAllCoresStatus();
    }

    /// <summary>
    /// The tip under the all-cores switch, with what this session runs. It applies from the next
    /// start only, and the page has no room for a status line, so the hover says it.
    /// </summary>
    string AllCoresTipText() => AllCoresTip + "\n\n" + AllCoresStatus();

    void RefreshAllCoresStatus()
    {
        if (activeComposer?.Composed != true || shownTab != GeneralTab) return;
        ((GuiElementHoverText)activeComposer.GetElement("tip-all-cores-gc"))
            .SetNewText(AllCoresTipText());
    }

    string AllCoresStatus()
    {
        string now = collector.InEffect()
            ? "This session runs all-cores garbage collection."
            : "This session runs the game's default garbage collection.";
        return pendingAllCores == collector.InEffect()
            ? now
            : now + " Save, then restart the game, to switch.";
    }

    internal const string NoSamplerWarning =
        "NO SAMPLER: neither Algernon's Terrain Sampler nor Watersheds was found. Farseer needs the height "
        + "of land nobody has explored yet. A sampler mod works those heights out straight from the world "
        + "generator, quickly and in fine detail. Without one, Farseer asks the game for terrain previews at "
        + "a limited pace, and they share the server's time with world generation, so the horizon fills in "
        + "slowly and coarser. Install either mod where Doden's Landscapes runs on the server; in "
        + "singleplayer that is your own game. Algernon's Terrain Sampler is needed on clients too. "
        + "Neither is required.";

    /// <summary>What fits beside Farseer's title; the row's hover adds <see cref="NoSamplerWarning"/>.</summary>
    internal const string NoSamplerNote = "NO SAMPLER";

    const string FarseerTitle = "Farseer Horizon";

    static CairoFont NoSamplerFont() => CairoFont.WhiteDetailText().WithColor(GuiStyle.ErrorTextColor);

    /// <summary>
    /// Every tuning dial, one group at a time from the sub-tabs at the top of the page:
    /// anti-aliasing, Farseer's look and reach, the seam fog (a drop-down until 0.4.170, owner), or
    /// the seam band's reach (0.5.2-dev.28, owner).
    /// They show their effect as they move; Defaults resets only the group on show.
    /// </summary>
    void ComposeDeveloper(GuiComposer composer)
    {
        composer.AddHorizontalTabs(
            DeveloperGroupNames.Select((name, group) => new GuiTab { Name = name, DataInt = group }).ToArray(),
            ElementBounds.Fixed(Margin, Y(40), Width - 2 * Margin, 30), OnDeveloperGroupClicked,
            CairoFont.WhiteSmallishText(),
            CairoFont.WhiteSmallishText().WithColor(GuiStyle.ActiveButtonTextColor),
            "developer-groups");
        composer.AddStaticText(developerGroup == PlantsGroup
                ? "Each plant feature on its own, under Plant Detail on General. Save applies them, Defaults resets this group."
                : developerGroup == CloudsGroup || developerGroup == ShadowsGroup
                ? "Switches apply on Save. Dials show at once: Save keeps them, Cancel puts them back, Defaults resets this group."
                : "Tuning dials. Changes show at once: Save keeps them, Cancel puts them back, Defaults resets this group.",
            CairoFont.WhiteSmallText(), ElementBounds.Fixed(Margin, Y(78), Width - 2 * Margin, 22));

        if (developerGroup == AntiAliasingGroup) ComposeAntiAliasingDials(composer);
        else if (developerGroup == SeamBandGroup) ComposeSeamBandDials(composer);
        else if (developerGroup == PlantsGroup) ComposePlantDials(composer);
        else if (developerGroup == CloudsGroup) ComposeCloudSwitches(composer);
        else if (developerGroup == ShadowsGroup) ComposeShadowDials(composer);
        else if (developerGroup == HazeGroup) ComposeHazeDials(composer);
        else if (developerGroup == LightningGroup) ComposeLightningDials(composer);
        else ComposeSilhouetteDials(composer, developerGroup == SeamFogGroup);
    }

    const string BandReachTip =
        "How far the seam band reaches past vanilla's edge, as a share of level 0: the strip where "
        + "distant ground wears the game's textures and speckle and blends into vanilla terrain. "
        + "Further hides the change of look further out and costs more. The presets set it: "
        + "Balanced 33%, Quality 66%, Max 100%, which is as far as the band's textures go. Has no "
        + "effect while the band is off. Save keeps it. (.dlband reach)";

    /// <summary>
    /// The seam band's reach (owner, 2026-11-02: a slider, on the Developer tab only). Like the
    /// detail target it is a preset's number, so it waits for Save rather than showing at once.
    /// </summary>
    void ComposeSeamBandDials(GuiComposer composer)
    {
        double y = VintageHorizonsConfigLayout.DialRowsY;
        composer.AddStaticText("Band reach", CairoFont.WhiteSmallishText(),
            ElementBounds.Fixed(Margin, Y(y + 3), DialSliderX - Margin - 12, 26));
        AddTip(composer, BandReachTip, CairoFont.WhiteSmallText(), 380,
            ElementBounds.Fixed(Margin, Y(y - 2), DialSliderX - Margin - 12, 34), "tip-band-reach");
        composer.AddSlider(OnBandReachChanged,
            ElementBounds.Fixed(DialSliderX, Y(y), DialSliderWidth, 30), "band-reach");
        composer.AddDynamicText(BandReachLabel(), CairoFont.WhiteSmallText(),
            ElementBounds.Fixed(DialSliderX + DialSliderWidth + 15, Y(y + 4), 110, 22),
            "band-reach-label");

        // Level 0's own handover size sits with the band: both say how far level 0 goes.
        y += DialRowHeight;
        composer.AddStaticText("Level 0 detail target", CairoFont.WhiteSmallishText(),
            ElementBounds.Fixed(Margin, Y(y + 3), DialSliderX - Margin - 12, 26));
        AddTip(composer, Level0TargetTip, CairoFont.WhiteSmallText(), 380,
            ElementBounds.Fixed(Margin, Y(y - 2), DialSliderX - Margin - 12, 34), "tip-level0-target");
        composer.AddSlider(OnLevel0TargetChanged,
            ElementBounds.Fixed(DialSliderX, Y(y), DialSliderWidth, 30), "level0-target");
        composer.AddDynamicText(Level0TargetLabel(), CairoFont.WhiteSmallText(),
            ElementBounds.Fixed(DialSliderX + DialSliderWidth + 15, Y(y + 4), 110, 22),
            "level0-target-label");
    }

    /// <summary>The band reach in the slider's whole percent; the presets' shares land on its steps.</summary>
    int BandReachPercent() => (int)MathF.Round(pendingVisuals.BandReach * 100);

    string BandReachLabel() => $"{BandReachPercent()}% of L0";

    bool OnBandReachChanged(int percent)
    {
        pendingVisuals = pendingVisuals with { BandReach = Math.Clamp(percent, 0, 100) / 100f };
        if (ShowingGroup(SeamBandGroup))
            activeComposer!.GetDynamicText("band-reach-label")
                .SetNewText(BandReachLabel(), false, true, false);
        return true;
    }

    const string Level0TargetTip =
        "How wide a level-0 column is on screen where L1 begins, when that is finer than the LOD "
        + "detail target; every later level keeps the target. Lower carries full detail further out "
        + "and draws more geometry. Quality sets 1 px; the other presets leave level 0 on the "
        + "target. Used while Automatic is on; Save keeps it.";

    string Level0TargetLabel() => pendingVisuals.Level0Pixels >= pendingTargetPixels
        ? "as the target"
        : string.Create(CultureInfo.InvariantCulture, $"{pendingVisuals.Level0Pixels:0.00} px");

    bool OnLevel0TargetChanged(int value)
    {
        pendingVisuals = pendingVisuals with { Level0Pixels = value / 100f };
        RefreshAutomaticValues();
        if (ShowingGroup(SeamBandGroup))
            activeComposer!.GetDynamicText("level0-target-label")
                .SetNewText(Level0TargetLabel(), false, true, false);
        return true;
    }

    void ComposeAntiAliasingDials(GuiComposer composer)
    {
        composer.AddDynamicText(ReachHelp(), CairoFont.WhiteSmallText(),
            ElementBounds.Fixed(Margin, Y(104), Width - 2 * Margin, 22), "taa-reach-help");

        double y = VintageHorizonsConfigLayout.DialRowsY;
        foreach (LodTaaSliders.Row row in LodTaaSliders.All)
        {
            composer.AddStaticText(row.Title, CairoFont.WhiteSmallishText(),
                ElementBounds.Fixed(Margin, Y(y + 3), DialSliderX - Margin - 12, 26));
            // Over the title only. A slider is dragged by mouse moves, and a tip region lying over
            // it could be the element that gets them.
            AddTip(composer, row.Tip, CairoFont.WhiteSmallText(), 380,
                ElementBounds.Fixed(Margin, Y(y - 2), DialSliderX - Margin - 12, 34),
                $"tip-{row.Key}");
            composer.AddSlider(value => OnDialChanged(row, value),
                ElementBounds.Fixed(DialSliderX, Y(y), DialSliderWidth, 30), row.Key);
            composer.AddDynamicText(row.Label(row.Read(pendingTaa)), CairoFont.WhiteSmallText(),
                ElementBounds.Fixed(DialSliderX + DialSliderWidth + 15, Y(y + 4), 110, 22),
                $"{row.Key}-label");
            y += DialRowHeight;
        }

        // Not an anti-aliasing dial but the same kind of number, an on-screen size; the presets
        // set it, and it waits for Save like the rest of General's distances.
        composer.AddStaticText("LOD detail target", CairoFont.WhiteSmallishText(),
            ElementBounds.Fixed(Margin, Y(y + 3), DialSliderX - Margin - 12, 26));
        AddTip(composer, DetailTargetTip, CairoFont.WhiteSmallText(), 380,
            ElementBounds.Fixed(Margin, Y(y - 2), DialSliderX - Margin - 12, 34), "tip-detail-target");
        composer.AddSlider(OnDetailTargetChanged,
            ElementBounds.Fixed(DialSliderX, Y(y), DialSliderWidth, 30), "detail-target");
        composer.AddDynamicText(DetailTargetLabel(), CairoFont.WhiteSmallText(),
            ElementBounds.Fixed(DialSliderX + DialSliderWidth + 15, Y(y + 4), 110, 22),
            "detail-target-label");

        composer.AddStaticText("Show Anti-Aliased Area", CairoFont.WhiteSmallishText(),
            ElementBounds.Fixed(Margin, Y(VintageHorizonsConfigLayout.ShowTaaY + 4), 650, 26));
        composer.AddSwitch(OnShowChanged,
            ElementBounds.Fixed(SwitchX, Y(VintageHorizonsConfigLayout.ShowTaaY), 32, 32),
            "taa-show");
        AddTip(composer, ShowTip, CairoFont.WhiteSmallText(), 380,
            ElementBounds.Fixed(Margin, Y(VintageHorizonsConfigLayout.ShowTaaY),
                SwitchX + 32 - Margin, 26), "tip-taa-show");
    }

    /// <summary>
    /// Farseer's look (with its reach, a second copy of the distance bar's) or the seam fog: a grid
    /// of three columns, title over slider.
    /// </summary>
    void ComposeSilhouetteDials(GuiComposer composer, bool fog)
    {
        double top = 118;
        if (!fog)
        {
            composer.AddStaticText("Reach", CairoFont.WhiteSmallishText(),
                ElementBounds.Fixed(Margin, Y(118), 100, 26));
            // The report `.dlsilhouette stats` prints is several lines long, so it is a hover over
            // the Reach title rather than printed, where it ran into the dials.
            AddTip(composer, SilhouetteStatusTip(), CairoFont.WhiteSmallText(), 500,
                ElementBounds.Fixed(Margin, Y(114), 100, 34), "silhouette-status");
            composer.AddSlider(OnSilhouetteReachSlider,
                ElementBounds.Fixed(135, Y(114), 545, 28), "silhouette-reach");
            composer.AddDynamicText(SilhouetteReachLabel(), CairoFont.WhiteSmallText(),
                ElementBounds.Fixed(700, Y(118), 160, 24), "silhouette-reach-label");
            top = 166;
        }

        const double columnWidth = 250;
        const double columnGap = 29;
        // The readout beside each slider carries a word as well as a number ("50% Balanced"); at
        // GUI scale 1.25 and above a 92-wide box wrapped the word onto a hidden second line.
        const double sliderWidth = 140;
        const double readoutWidth = 120;
        const double rowHeight = 54;
        SilhouetteRow[] rows = GroupRows(fog);
        for (int i = 0; i < rows.Length; i++)
        {
            SilhouetteRow row = rows[i];
            double x = Margin + i % 3 * (columnWidth + columnGap);
            double y = top + i / 3 * rowHeight;
            composer.AddStaticText(row.Title, CairoFont.WhiteSmallishText(),
                ElementBounds.Fixed(x, Y(y), columnWidth, 26));
            AddTip(composer, row.Tip, CairoFont.WhiteSmallText(), 330,
                ElementBounds.Fixed(x, Y(y - 2), columnWidth, 28), $"tip-{row.Key}");
            composer.AddSlider(value => OnSilhouetteDialChanged(row, value),
                ElementBounds.Fixed(x, Y(y + 25), sliderWidth, 26), row.Key);
            composer.AddDynamicText(row.Label(row.Read(pendingSilhouettes)), CairoFont.WhiteSmallText(),
                ElementBounds.Fixed(x + sliderWidth + 12, Y(y + 28), readoutWidth, 22), $"{row.Key}-label");
        }
    }

    void SetDeveloperValues()
    {
        if (activeComposer?.Composed != true) return;
        activeComposer.GetHorizontalTabs("developer-groups").activeElement = developerGroup;
        if (developerGroup == PlantsGroup)
        {
            SetPlantValues();
            return;
        }
        if (developerGroup == CloudsGroup)
        {
            SetCloudValues();
            return;
        }
        if (developerGroup == ShadowsGroup)
        {
            SetShadowValues();
            return;
        }
        if (developerGroup == HazeGroup)
        {
            SetHazeValues();
            return;
        }
        if (developerGroup == LightningGroup)
        {
            SetLightningValues();
            return;
        }
        if (developerGroup == AntiAliasingGroup)
        {
            foreach (LodTaaSliders.Row row in LodTaaSliders.All)
            {
                GuiElementSlider slider = activeComposer.GetSlider(row.Key);
                slider.SetValues(row.ToSlider(row.Read(pendingTaa)), row.Min, row.Max, row.Step);
                slider.ShowTextWhenResting = false;
                slider.OnSliderTooltip = value => row.Label(row.FromSlider(value));
            }
            GuiElementSlider target = activeComposer.GetSlider("detail-target");
            target.SetValues((int)MathF.Round(pendingTargetPixels * 100),
                (int)(LodAutoThresholds.MinTargetPixels * 100), (int)(LodAutoThresholds.MaxTargetPixels * 100), 5);
            target.ShowTextWhenResting = false;
            target.OnSliderTooltip = value => $"{value / 100f:0.00} px";
            activeComposer.GetSwitch("taa-show").On = pendingShowTaa;
            return;
        }

        if (developerGroup == SeamBandGroup)
        {
            GuiElementSlider reach = activeComposer.GetSlider("band-reach");
            reach.SetValues(BandReachPercent(), 0, 100, 1);
            reach.ShowTextWhenResting = false;
            reach.OnSliderTooltip = value => $"{value}% of L0";
            GuiElementSlider level0 = activeComposer.GetSlider("level0-target");
            level0.SetValues((int)MathF.Round(pendingVisuals.Level0Pixels * 100),
                (int)(LodAutoThresholds.MinTargetPixels * 100), (int)(LodAutoThresholds.MaxTargetPixels * 100), 5);
            level0.ShowTextWhenResting = false;
            level0.OnSliderTooltip = value => value / 100f >= pendingTargetPixels
                ? "as the target"
                : $"{value / 100f:0.00} px";
            return;
        }

        if (developerGroup == FarseerLookGroup)
        {
            GuiElementSlider reach = activeComposer.GetSlider("silhouette-reach");
            reach.SetValues(pendingSilhouettes.ReachBlocks, LodSilhouetteSettings.MinReachBlocks,
                LodSilhouetteSettings.MaxReachBlocks, LodSilhouetteSettings.ReachStepBlocks, " blocks");
            reach.ShowTextWhenResting = false;
        }
        foreach (SilhouetteRow row in GroupRows(developerGroup == SeamFogGroup))
        {
            GuiElementSlider slider = activeComposer.GetSlider(row.Key);
            slider.SetValues(row.Read(pendingSilhouettes), row.Min, row.Max, row.Step);
            slider.ShowTextWhenResting = false;
            slider.OnSliderTooltip = value => row.Label(value);
        }
    }

    void OnDeveloperGroupClicked(int group)
    {
        if (group < 0 || group >= DeveloperGroupNames.Length || group == developerGroup) return;
        developerGroup = group;
        RequestRecompose();
    }

    /// <summary>Whether that Developer group is the page on show, so its elements exist.</summary>
    bool ShowingGroup(int group) => activeComposer?.Composed == true
        && shownTab == DeveloperTab && developerGroup == group;

    string SilhouetteStatusTip() => silhouettes.Status() + " (.dlsilhouette stats)";

    string SilhouetteReachLabel() => $"{FormatBlocks(pendingSilhouettes.ReachBlocks)} blocks";

    bool OnDialChanged(LodTaaSliders.Row row, int value)
    {
        pendingTaa = row.Write(pendingTaa, row.FromSlider(value));
        taa.Preview(pendingTaa, pendingShowTaa);
        if (ShowingGroup(AntiAliasingGroup))
        {
            activeComposer!.GetDynamicText($"{row.Key}-label")
                .SetNewText(row.Label(row.Read(pendingTaa)), false, true, false);
            activeComposer.GetDynamicText("taa-reach-help")
                .SetNewText(ReachHelp(), false, true, false);
        }
        return true;
    }

    const string DetailTargetTip =
        "How wide a level-0 column is on screen, in pixels, where L1 begins; every later level hands "
        + "over at the same width. Lower keeps finer detail further out and draws more geometry. The "
        + "presets set it: Max 1, Quality 1.5, Balanced 2, Performance 3. Used while Automatic is on; Save "
        + "keeps it. (.dldetail target)";

    string DetailTargetLabel() => string.Create(CultureInfo.InvariantCulture, $"{pendingTargetPixels:0.00} px");

    bool OnDetailTargetChanged(int value)
    {
        pendingTargetPixels = value / 100f;
        RefreshAutomaticValues();
        if (ShowingGroup(AntiAliasingGroup))
            activeComposer!.GetDynamicText("detail-target-label")
                .SetNewText(DetailTargetLabel(), false, true, false);
        return true;
    }

    /// <summary>
    /// What automatic distances would be at the pending target, kept for the distance bar, which
    /// shows them while Automatic is on.
    /// </summary>
    void RefreshAutomaticValues()
    {
        int[] values = LodWorld.NormalizeLevelThresholds(
            detail.Preview(pendingTargetPixels, pendingVisuals.Level0Pixels), LodWorld.DefaultLevelThresholds[0]);
        Array.Copy(values, automaticThresholds, automaticThresholds.Length);
        if (pendingAutomatic) scale?.SetValues(automaticThresholds);
    }

    void OnShowChanged(bool on)
    {
        pendingShowTaa = on;
        taa.Preview(pendingTaa, pendingShowTaa);
    }

    /// <summary>The reach as distances, at the field of view and resolution of the last frame drawn.</summary>
    string ReachHelp()
    {
        float blockScale = taa.BlockScale();
        if (!(blockScale > 0f)) return "Distances show once a frame has been drawn.";
        float reach = LodTaaMath.ClampReach(pendingTaa.Reach);
        int begins = (int)MathF.Round(LodScreenScale.DepthForBlockPixels(blockScale, reach));
        int full = (int)MathF.Round(LodScreenScale.DepthForBlockPixels(blockScale,
            LodTaaMath.FullPixels(reach)));
        return $"At this FOV and resolution: starts about {FormatBlocks(begins)} blocks out, "
            + $"full strength past {FormatBlocks(full)}, or from vanilla's edge if that is nearer.";
    }

    bool OnSilhouetteReachSlider(int blocks)
    {
        OnSilhouetteReachChanged(blocks);
        return true;
    }

    bool OnSilhouetteDialChanged(SilhouetteRow row, int value)
    {
        pendingSilhouettes = row.Write(pendingSilhouettes, value).Normalize();
        silhouettes.Preview(pendingSilhouettes);
        bool fog = row.Key.StartsWith("sil-fog", StringComparison.Ordinal);
        if (ShowingGroup(fog ? SeamFogGroup : FarseerLookGroup))
            activeComposer!.GetDynamicText($"{row.Key}-label")
                .SetNewText(row.Label(row.Read(pendingSilhouettes)), false, true, false);
        return true;
    }

    void RefreshSilhouetteStatus()
    {
        if (!ShowingGroup(FarseerLookGroup)) return;
        ((GuiElementHoverText)activeComposer!.GetElement("silhouette-status"))
            .SetNewText(SilhouetteStatusTip());
    }

    static readonly string[] WorldGenCentreCodes = { "here", "spawn", "coordinates" };
    static readonly string[] WorldGenCentreNames = { "My position", "World spawn", "Coordinates (blocks)" };
    static readonly string[] WorldGenShapeCodes = { "circle", "square" };
    static readonly string[] WorldGenShapeNames = { "Circle", "Square" };

    void ComposeGenerate(GuiComposer composer)
    {
        composer.AddStaticText("Generate real terrain", HeadingFont(),
            ElementBounds.Fixed(Margin, Y(42), 500, 28));
        composer.AddDynamicText(WorldGenAvailability(), CairoFont.WhiteSmallText(),
            ElementBounds.Fixed(Margin, Y(74), Width - 2 * Margin, 42), "wg-availability");

        composer.AddStaticText("Centre", CairoFont.WhiteSmallishText(),
            ElementBounds.Fixed(Margin, Y(124), 100, 28));
        composer.AddDropDown(WorldGenCentreCodes, WorldGenCentreNames,
            (int)pendingWorldGen.CentreMode, OnWorldGenCentreChanged,
            ElementBounds.Fixed(135, Y(118), 220, 32), "wg-centre");
        dropDownKeys.Add("wg-centre");
        composer.AddStaticText("X", CairoFont.WhiteSmallText(),
            ElementBounds.Fixed(382, Y(124), 22, 26));
        composer.AddNumberInput(ElementBounds.Fixed(406, Y(118), 155, 32),
            OnWorldGenXChanged, CairoFont.WhiteSmallText(), "wg-x");
        composer.AddStaticText("Z", CairoFont.WhiteSmallText(),
            ElementBounds.Fixed(588, Y(124), 22, 26));
        composer.AddNumberInput(ElementBounds.Fixed(612, Y(118), 155, 32),
            OnWorldGenZChanged, CairoFont.WhiteSmallText(), "wg-z");

        composer.AddStaticText("Radius", CairoFont.WhiteSmallishText(),
            ElementBounds.Fixed(Margin, Y(174), 100, 28));
        // "32 chunks / 1,024 blocks" needs about 200 wide: at GUI scale 1.25 a 170-wide box
        // dropped "blocks" onto a hidden second line.
        composer.AddSlider(OnWorldGenRadiusChanged,
            ElementBounds.Fixed(135, Y(168), 505, 30), "wg-radius");
        composer.AddDynamicText(WorldGenRadiusLabel(),
            CairoFont.WhiteSmallText().WithOrientation(EnumTextOrientation.Right),
            ElementBounds.Fixed(650, Y(174), Width - Margin - 650, 24),
            "wg-radius-label");

        composer.AddStaticText("Shape", CairoFont.WhiteSmallishText(),
            ElementBounds.Fixed(Margin, Y(220), 100, 28));
        composer.AddDropDown(WorldGenShapeCodes, WorldGenShapeNames,
            pendingWorldGen.Shape == EnumWorldGenShape.Circle ? 0 : 1,
            OnWorldGenShapeChanged, ElementBounds.Fixed(135, Y(214), 220, 32), "wg-shape");
        dropDownKeys.Add("wg-shape");
        // No preset line: it named the engine's default in a place that looked like a choice,
        // and there is nothing to choose.

        composer.AddDynamicText(LodWorldGenPageMath.Estimate(pendingWorldGen),
            CairoFont.WhiteSmallText(), ElementBounds.Fixed(Margin, Y(266), Width - 2 * Margin, 28),
            "wg-estimate");
        composer.AddStaticText(
            "This permanently adds terrain to the savegame. Prepare shows the exact area, time "
            + "and disk estimate; Confirm is a separate click. Back up important worlds first.",
            CairoFont.WhiteSmallText(), ElementBounds.Fixed(Margin, Y(304), Width - 2 * Margin, 52));

        // Progress only while there is a job to report on. At rest the bar sat at 0% over two
        // copies of the server's idle message, which told the player to type a command for what
        // the buttons below already do (owner screenshot, 2026-10-13).
        composedWithProgress = ShowsWorldGenProgress(worldGen.Client?.WorldGenStatus);
        double messageY = 374;
        if (composedWithProgress)
        {
            composer.AddStaticText("Progress", CairoFont.WhiteSmallishText(),
                ElementBounds.Fixed(Margin, Y(374), 100, 28));
            composer.AddSlider(_ => false,
                ElementBounds.Fixed(135, Y(368), 545, 30), "wg-progress");
            composer.AddDynamicText(WorldGenPercentLabel(),
                CairoFont.WhiteSmallText().WithOrientation(EnumTextOrientation.Right),
                ElementBounds.Fixed(695, Y(374), 170, 24),
                "wg-progress-label");
            composer.AddDynamicText(LodWorldGenPageMath.Progress(worldGen.Client?.WorldGenStatus),
                CairoFont.WhiteSmallText(), ElementBounds.Fixed(Margin, Y(414), Width - 2 * Margin, 76),
                "wg-progress-text");
            messageY = 494;
        }
        composer.AddDynamicText(WorldGenLastMessage(), CairoFont.WhiteSmallText(),
            ElementBounds.Fixed(Margin, Y(messageY), Width - 2 * Margin, 66), "wg-message");

        // Paused in Settings, the page's one action is to leave for the live window, unpausing the
        // game on the way (owner, 2026-10-19); the generation buttons could do nothing here, and
        // the longer label needs their room.
        if (NeedsLiveWorldGenWindow())
        {
            composer.AddButton(LiveControlsLabel, OnWorldGenPrepare,
                ElementBounds.Fixed(Margin, Y(VintageHorizonsConfigLayout.ButtonY), 420, 38),
                EnumButtonStyle.Normal, "wg-prepare");
            worldGen.Client?.SetWorldGenPageOpen(false);
            return;
        }
        composer.AddButton("Prepare", OnWorldGenPrepare,
            ElementBounds.Fixed(Margin, Y(VintageHorizonsConfigLayout.ButtonY), 178, 38), EnumButtonStyle.Normal, "wg-prepare");
        composer.AddButton("Confirm", OnWorldGenConfirm,
            ElementBounds.Fixed(Margin + 188, Y(VintageHorizonsConfigLayout.ButtonY), 178, 38), EnumButtonStyle.Normal, "wg-confirm");
        composer.AddButton("Pause", OnWorldGenPause,
            ElementBounds.Fixed(Margin + 376, Y(VintageHorizonsConfigLayout.ButtonY), 146, 38), EnumButtonStyle.Normal, "wg-pause");
        composer.AddButton("Resume", OnWorldGenResume,
            ElementBounds.Fixed(Margin + 532, Y(VintageHorizonsConfigLayout.ButtonY), 146, 38), EnumButtonStyle.Normal, "wg-resume");
        composer.AddButton("Stop", OnWorldGenStop,
            ElementBounds.Fixed(Margin + 688, Y(VintageHorizonsConfigLayout.ButtonY), 148, 38), EnumButtonStyle.Normal, "wg-stop");

        worldGen.Client?.SetWorldGenPageOpen(true);
    }

    internal const string LiveControlsLabel = "Open Live Controls + Unpause";

    void SetGenerateValues()
    {
        if (activeComposer?.Composed != true) return;
        int maxRadius = ServerWorldGenMaxRadius();
        pendingWorldGen = pendingWorldGen.Normalize(maxRadius);
        GuiElementSlider radius = activeComposer.GetSlider("wg-radius");
        radius.SetValues(pendingWorldGen.RadiusChunks, 1, maxRadius, 1, " chunks");
        radius.ShowTextWhenResting = false;
        if (composedWithProgress)
        {
            GuiElementSlider progress = activeComposer.GetSlider("wg-progress");
            progress.SetValues(LodWorldGenPageMath.Percent(worldGen.Client?.WorldGenStatus), 0, 100, 1, "%");
            progress.ShowTextWhenResting = false;
            progress.Enabled = false;
        }

        GuiElementNumberInput x = activeComposer.GetNumberInput("wg-x");
        GuiElementNumberInput z = activeComposer.GetNumberInput("wg-z");
        x.IntMode = z.IntMode = true;
        x.SetValue(pendingWorldGen.X);
        z.SetValue(pendingWorldGen.Z);
        RefreshWorldGenControls();
    }

    int ServerWorldGenMaxRadius() => Math.Max(1,
        worldGen.Client?.WorldGenStatus?.MaxRadiusChunks
        ?? worldGen.Client?.ServerSettings?.WorldGenMaxRadiusChunks
        ?? 256);

    int ServerWorldGenDefaultRadius() => Math.Clamp(
        worldGen.Client?.WorldGenStatus?.DefaultRadiusChunks
        ?? worldGen.Client?.ServerSettings?.WorldGenDefaultRadiusChunks
        ?? LodWorldGenPreferences.Default.RadiusChunks,
        1, ServerWorldGenMaxRadius());

    string WorldGenAvailability()
    {
        LodAssistClient? client = worldGen.Client;
        if (client == null || !client.WorldGenerationAvailable)
            return "Unavailable: load a world on a server running a current Doden's Landscapes build.";
        if (NeedsLiveWorldGenWindow())
            return "Singleplayer is paused in Settings. " + LiveControlsLabel + " to start or manage generation.";
        if (client.WorldGenStatus?.Available == false)
            return "Temporarily unavailable: " + client.WorldGenStatus.Message;
        return client.CanControlWorldGeneration
            ? "Available. The server owns generation and enforces its radius and resource limits."
            : "Read-only: you can watch progress, but controlserver permission is required to change it.";
    }

    string WorldGenRadiusLabel() => $"{pendingWorldGen.RadiusChunks:N0} chunks / "
        + $"{pendingWorldGen.RadiusChunks * 32:N0} blocks";

    string WorldGenPercentLabel() =>
        LodWorldGenPageMath.Percent(worldGen.Client?.WorldGenStatus) + "%";

    string WorldGenLastMessage()
    {
        LodAssistClient? client = worldGen.Client;
        if (!string.IsNullOrWhiteSpace(client?.LastWorldGenControlError))
            return client.LastWorldGenControlError;
        if (NeedsLiveWorldGenWindow())
            return "The button below leaves Settings, unpauses the game so the world can generate, and opens the live window.";
        AssistWorldGenStatus? status = client?.WorldGenStatus;
        if (status == null) return "Open this tab after joining a world to request server status.";
        return WorldGenPageMessage(status.State, status.Message);
    }

    internal const string WorldGenIdleHint =
        "Choose the centre, radius and shape, then Prepare to see exactly what it will do.";

    /// <summary>
    /// The page's message line for a server status. At rest it is a hint about the buttons, not
    /// the server's own idle text, which is written for the chat command. While progress shows,
    /// the progress text already ends with the server's message, so it is not repeated.
    /// </summary>
    internal static string WorldGenPageMessage(EnumWorldGenRemoteState state, string? message) =>
        state == EnumWorldGenRemoteState.Idle ? WorldGenIdleHint
        : ShowsWorldGenProgress(state) ? ""
        : LodWorldGenPageMath.PageText(message);

    /// <summary>Whether the page shows its progress rows: from the start of a run until the next Prepare.</summary>
    internal static bool ShowsWorldGenProgress(EnumWorldGenRemoteState state) =>
        state is EnumWorldGenRemoteState.Running or EnumWorldGenRemoteState.Paused
            or EnumWorldGenRemoteState.Interrupted or EnumWorldGenRemoteState.Faulted
            or EnumWorldGenRemoteState.Complete;

    static bool ShowsWorldGenProgress(AssistWorldGenStatus? status) =>
        status != null && ShowsWorldGenProgress(status.State);

    void OnWorldGenStatus(AssistWorldGenStatus status)
    {
        if (sessionClosed || activeComposer?.Composed != true || shownTab != GenerateTab) return;

        // A job starting, or a new Prepare replacing a finished one, changes which rows exist.
        if (ShowsWorldGenProgress(status) != composedWithProgress)
        {
            RequestRecompose();
            return;
        }

        activeComposer.GetDynamicText("wg-availability")
            .SetNewText(WorldGenAvailability(), false, true, false);
        activeComposer.GetDynamicText("wg-message")
            .SetNewText(WorldGenLastMessage(), false, true, false);
        if (composedWithProgress)
        {
            activeComposer.GetDynamicText("wg-progress-text")
                .SetNewText(LodWorldGenPageMath.Progress(status), false, true, false);
            activeComposer.GetDynamicText("wg-progress-label")
                .SetNewText(WorldGenPercentLabel(), false, true, false);
            activeComposer.GetSlider("wg-progress").SetValue(LodWorldGenPageMath.Percent(status));
        }
        RefreshWorldGenControls();
    }

    void RefreshWorldGenControls()
    {
        if (activeComposer?.Composed != true || shownTab != GenerateTab) return;
        LodAssistClient? client = worldGen.Client;
        AssistWorldGenStatus? status = client?.WorldGenStatus;
        bool available = client?.WorldGenerationAvailable == true && status?.Available != false;
        bool canControl = available && client!.CanControlWorldGeneration;
        EnumWorldGenRemoteState state = status?.State ?? EnumWorldGenRemoteState.Idle;
        bool openLive = NeedsLiveWorldGenWindow();
        bool areaLocked = state is EnumWorldGenRemoteState.Prepared
            or EnumWorldGenRemoteState.Running or EnumWorldGenRemoteState.Paused
            or EnumWorldGenRemoteState.Interrupted or EnumWorldGenRemoteState.Faulted;
        bool coordinates = pendingWorldGen.CentreMode == EnumWorldGenCentreMode.Coordinates;

        activeComposer.GetDropDown("wg-centre").Enabled = canControl && !areaLocked;
        activeComposer.GetDropDown("wg-shape").Enabled = canControl && !areaLocked;
        activeComposer.GetSlider("wg-radius").Enabled = canControl && !areaLocked;
        activeComposer.GetNumberInput("wg-x").Enabled = canControl && !areaLocked && coordinates;
        activeComposer.GetNumberInput("wg-z").Enabled = canControl && !areaLocked && coordinates;
        // The generation buttons are not on the page while it offers only the live window.
        SetButtonEnabled("wg-prepare", canControl && (openLive
            || (!areaLocked && status?.PendingConfirmation != true)));
        SetButtonEnabled("wg-confirm", !openLive && canControl
            && status?.PendingConfirmation == true);
        SetButtonEnabled("wg-pause", !openLive && canControl
            && state == EnumWorldGenRemoteState.Running);
        SetButtonEnabled("wg-resume", !openLive && canControl
            && state is EnumWorldGenRemoteState.Paused or EnumWorldGenRemoteState.Interrupted);
        SetButtonEnabled("wg-stop", !openLive && canControl && areaLocked);
    }

    void SetButtonEnabled(string key, bool enabled)
    {
        if (activeComposer?.GetElement(key) is GuiElementTextButton button) button.Enabled = enabled;
    }

    internal static bool NeedsLiveWorldGenWindow(
        bool embedded, bool singlePlayer, bool gamePaused) =>
        embedded && singlePlayer && gamePaused;

    bool NeedsLiveWorldGenWindow() => NeedsLiveWorldGenWindow(
        embedded, capi.IsSinglePlayer, capi.IsGamePaused);

    void OnWorldGenCentreChanged(string code, bool selected)
    {
        if (!selected) return;
        EnumWorldGenCentreMode centre = code switch
        {
            "spawn" => EnumWorldGenCentreMode.Spawn,
            "coordinates" => EnumWorldGenCentreMode.Coordinates,
            _ => EnumWorldGenCentreMode.Here,
        };
        pendingWorldGen = pendingWorldGen with { CentreMode = centre };
        RefreshWorldGenControls();
    }

    void OnWorldGenShapeChanged(string code, bool selected)
    {
        if (!selected) return;
        pendingWorldGen = pendingWorldGen with
        {
            Shape = code == "square" ? EnumWorldGenShape.Square : EnumWorldGenShape.Circle,
        };
        RefreshWorldGenEstimate();
    }

    bool OnWorldGenRadiusChanged(int radius)
    {
        pendingWorldGen = pendingWorldGen with
        {
            RadiusChunks = Math.Clamp(radius, 1, ServerWorldGenMaxRadius()),
        };
        if (activeComposer?.Composed == true && shownTab == GenerateTab)
        {
            activeComposer.GetDynamicText("wg-radius-label")
                .SetNewText(WorldGenRadiusLabel(), false, true, false);
            RefreshWorldGenEstimate();
        }
        return true;
    }

    // The coordinates the game shows, measured from spawn, so they may be negative.
    void OnWorldGenXChanged(string value)
    {
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int x))
            pendingWorldGen = pendingWorldGen with { X = x };
    }

    void OnWorldGenZChanged(string value)
    {
        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int z))
            pendingWorldGen = pendingWorldGen with { Z = z };
    }

    void RefreshWorldGenEstimate()
    {
        if (activeComposer?.Composed != true || shownTab != GenerateTab) return;
        activeComposer.GetDynamicText("wg-estimate")
            .SetNewText(LodWorldGenPageMath.Estimate(pendingWorldGen), false, true, false);
    }

    bool OnWorldGenPrepare()
    {
        if (NeedsLiveWorldGenWindow() && worldGen.OpenLive != null)
        {
            worldGen.Client?.SetWorldGenPageOpen(false);
            worldGen.OpenLive(pendingWorldGen.Normalize(ServerWorldGenMaxRadius()));
            return true;
        }

        // The tab has no Save button, so the area is remembered when it is used.
        worldGen.Save(pendingWorldGen.Normalize(ServerWorldGenMaxRadius()));

        int x = pendingWorldGen.CentreMode == EnumWorldGenCentreMode.Coordinates
            ? pendingWorldGen.X : -1;
        int z = pendingWorldGen.CentreMode == EnumWorldGenCentreMode.Coordinates
            ? pendingWorldGen.Z : -1;
        worldGen.Client?.RequestWorldGen(EnumWorldGenControlAction.Prepare,
            pendingWorldGen.RadiusChunks, pendingWorldGen.Shape,
            pendingWorldGen.CentreMode, x, z, pendingWorldGen.Preset);
        return true;
    }

    bool OnWorldGenConfirm() { worldGen.Client?.RequestWorldGen(EnumWorldGenControlAction.Confirm); return true; }
    bool OnWorldGenPause() { worldGen.Client?.RequestWorldGen(EnumWorldGenControlAction.Pause); return true; }
    bool OnWorldGenResume() { worldGen.Client?.RequestWorldGen(EnumWorldGenControlAction.Resume); return true; }
    bool OnWorldGenStop() { worldGen.Client?.RequestWorldGen(EnumWorldGenControlAction.Stop); return true; }

    void OnTabClicked(int tab)
    {
        if (tab == shownTab) return;
        worldGen.Client?.SetWorldGenPageOpen(
            tab == GenerateTab && !NeedsLiveWorldGenWindow());
        shownTab = tab;
        RequestRecompose();
    }

    /// <summary>
    /// Compose the page again once the click or status update that asked for it has finished
    /// with the composer it came from, not in the middle of it: the re-compose disposes that
    /// composer.
    /// </summary>
    void RequestRecompose()
    {
        capi.Event.EnqueueMainThreadTask(() =>
        {
            if (sessionClosed) return;
            if (embedded) requestEmbeddedRecompose?.Invoke();
            else if (IsOpened()) ComposeDialog();
        }, "dodenslandscapes-config-tab");
    }

    void OnSilhouetteEnabledChanged(bool on)
    {
        pendingSilhouettes = pendingSilhouettes with { Enabled = on };
        silhouettes.Preview(pendingSilhouettes);
        scale?.SetSilhouette(pendingSilhouettes.ReachBlocks, on);
        RefreshPresetReadout();
    }

    const string SeamFogTip = "Fog over the seam between Farseer and real terrain, or with Farseer "
        + "off, over the edge of the cached terrain. The most expensive switch here: up to about half "
        + "a millisecond a frame at 1440p when the fog fills much of the view, little when the seam is "
        + "far away. Off draws no fog and builds nothing for it. .dlfog toggles "
        + "it without saving.";

    void OnSilhouetteFogChanged(bool on)
    {
        pendingSilhouettes = pendingSilhouettes with { FogEnabled = on };
        silhouettes.Preview(pendingSilhouettes);
        RefreshPresetReadout();
    }

    void OnSilhouetteReachChanged(int blocks)
    {
        int reach = LodSilhouetteSettings.ClampReach(blocks);
        pendingSilhouettes = pendingSilhouettes with { ReachBlocks = reach };
        scale?.SetSilhouette(reach, pendingSilhouettes.Enabled);
        silhouettes.Preview(pendingSilhouettes);
        if (ShowingGroup(FarseerLookGroup))
            activeComposer!.GetDynamicText("silhouette-reach-label")
                .SetNewText(SilhouetteReachLabel(), false, true, false);
        RefreshSilhouetteStatus();
        RefreshPresetReadout();
    }

    /// <summary>Which preset the current combination is, or the trailing "Custom" entry.</summary>
    int PresetIndex() => LodPreset.Matching(pendingVisuals, pendingFarCap, pendingSilhouettes,
            pendingAutomatic, pendingTargetPixels, pendingFarClouds, pendingRainShafts, pendingCloudLook) is { } preset
        ? Array.IndexOf(LodPreset.All, preset)
        : LodPreset.All.Length;

    /// <summary>
    /// The presets as a row of buttons across the top, then Custom, dimmer, which lights when the
    /// settings match none of them (owner, 2026-11-03). Each button's hover is its summary.
    /// </summary>
    void ComposePresetButtons(GuiComposer composer)
    {
        const double rowY = VintageHorizonsConfigLayout.PresetRowY;
        composer.AddStaticText("Preset", CairoFont.WhiteSmallishText(),
            ElementBounds.Fixed(Margin, Y(rowY + 2), 66, 26));
        for (int i = 0; i < PresetCodes.Length; i++)
        {
            int index = i;
            bool custom = i == LodPreset.All.Length;
            ElementBounds bounds = ElementBounds.Fixed(VintageHorizonsConfigLayout.PresetButtonX(i), Y(rowY),
                VintageHorizonsConfigLayout.PresetButtonWidth, VintageHorizonsConfigLayout.PresetButtonHeight);
            CairoFont font = CairoFont.ButtonText().WithFontSize(VintageHorizonsConfigLayout.PresetFontSize);
            if (custom) font = font.WithColor(new[] { 1.0, 1.0, 1.0, 0.55 });
            composer.AddToggleButton(PresetNames[i], font, on => OnPresetButton(index), bounds,
                "preset-" + PresetCodes[i]);
            AddTip(composer, custom ? CustomPresetTip : LodPreset.All[i].Summary, CairoFont.WhiteSmallText(), 360,
                bounds.FlatCopy(), "tip-preset-" + PresetCodes[i]);
        }
        SetPresetButtons(composer);
    }

    const string CustomPresetTip =
        "Lit when your settings match none of the presets. Pick a preset to start from it.";

    /// <summary>
    /// A button press toggles that button, so every press redraws the whole row from what the
    /// settings now are: Custom is a readout, and pressing the lit preset leaves it lit.
    /// </summary>
    void OnPresetButton(int index)
    {
        if (index < LodPreset.All.Length) ApplyPreset(LodPreset.All[index]);
        if (activeComposer != null) SetPresetButtons(activeComposer);
    }

    void SetPresetButtons(GuiComposer composer)
    {
        int shown = PresetIndex();
        for (int i = 0; i < PresetCodes.Length; i++)
            composer.GetToggleButton("preset-" + PresetCodes[i])?.SetValue(i == shown);
    }

    /// <summary>
    /// A preset's switches, draw distance, Farseer reach and detail target, with Automatic on so
    /// the target is what sets the LOD distances; the player's own distances are kept for when
    /// Automatic goes off again. The Farseer switches show at once, as they do when clicked; the
    /// rest waits for Save.
    /// </summary>
    void ApplyPreset(LodPreset preset)
    {
        pendingAutomatic = true;
        pendingTargetPixels = preset.TargetPixels;
        // Before the distances: the visuals carry level 0's own on-screen size.
        pendingVisuals = preset.Visuals;
        RefreshAutomaticValues();
        RefreshThresholds();
        pendingSilhouettes = preset.ApplyTo(pendingSilhouettes);
        silhouettes.Preview(pendingSilhouettes);
        pendingFarCap = preset.DrawDistance;
        scale?.SetDrawDistance(pendingFarCap);
        ApplyPresetWeather(preset);
        RefreshVisuals();
    }

    /// <summary>A preset's clouds, rain and shadows (dev.101); the reaches and the other dials stay.</summary>
    void ApplyPresetWeather(LodPreset preset)
    {
        pendingFarClouds = preset.Clouds;
        if (preset.Clouds && pendingCloudReach <= 0) pendingCloudReach = FarClouds.DefaultReachBlocks;
        pendingRainShafts = preset.Rain;
        if (preset.Rain && pendingRainReach == 0) pendingRainReach = FarRainTable.DefaultReachBlocks;
        pendingCloudLook = preset.ApplyTo(pendingCloudLook);
        clouds.PreviewLook(pendingCloudLook);
        RefreshWeatherSwitches();
    }

    void OnVisualChanged(VisualRow row, bool on)
    {
        pendingVisuals = row.Write(pendingVisuals, on);

        // One switch can move another - the seam row carries the band and the block textures
        // with it, and Far biome colour implies Close. Rewriting every switch from the value
        // keeps what is on screen equal to what will be saved, which is the only thing that
        // makes the preset readout trustworthy.
        RefreshVisuals();
    }

    void RefreshVisuals()
    {
        SetPlantValues();
        if (activeComposer?.Composed != true || shownTab != GeneralTab) return;
        GuiElementSwitch plants = activeComposer.GetSwitch("plant-detail");
        if (plants.On != pendingVisuals.PlantDetail) plants.On = pendingVisuals.PlantDetail;
        foreach (VisualRow other in Rows)
        {
            GuiElementSwitch element = activeComposer.GetSwitch(other.Key);
            bool wanted = other.Read(pendingVisuals);
            if (element.On != wanted) element.On = wanted;
        }
        GuiElementSwitch farseer = activeComposer.GetSwitch("silhouette-enabled");
        if (farseer.On != pendingSilhouettes.Enabled) farseer.On = pendingSilhouettes.Enabled;
        GuiElementSwitch fog = activeComposer.GetSwitch("silhouette-fog");
        if (fog.On != pendingSilhouettes.FogEnabled) fog.On = pendingSilhouettes.FogEnabled;
        RefreshWeatherSwitches();
        SetPresetButtons(activeComposer);
        scale?.SetSilhouette(pendingSilhouettes.ReachBlocks, pendingSilhouettes.Enabled);
    }

    /// <summary>The preset readout after a Farseer switch, draw distance or reach, which the presets also set.</summary>
    void RefreshPresetReadout()
    {
        if (activeComposer?.Composed != true || shownTab != GeneralTab) return;
        SetPresetButtons(activeComposer);
    }

    /// <summary>What the scale shows: automatic's live values, or the player's own.</summary>
    int[] DisplayedThresholds() => pendingAutomatic ? automaticThresholds : pendingThresholds;

    /// <summary>Why Automatic is recommended, in one line under the title.</summary>
    internal const string AutoNote =
        "Automatic sets each level by how big its blocks look on your screen, keeping detail where you can see it.";

    /// <summary>The help line that used to stand under the title, now its hover.</summary>
    const string ScaleHelp =
        "Drag Vanilla (it applies immediately), Cache for how far cached terrain is drawn, or Farseer "
        + "for its reach. L1-L6 can be dragged while Automatic is off. Drag Clouds to set the cloud grid "
        + "size or select Vanilla at the far left. Rain sets how far falling rain, snow and hail draw "
        + "with Far Clouds. Save to apply both weather distances.";

    void OnAutomaticChanged(bool on)
    {
        pendingAutomatic = on;
        RefreshThresholds();
        RefreshPresetReadout();
    }

    void RefreshThresholds()
    {
        if (activeComposer?.Composed != true || shownTab != GeneralTab) return;
        if (scale != null)
        {
            scale.ReadOnly = pendingAutomatic;
            scale.SetValues(DisplayedThresholds());
        }
        GuiElementSwitch automatic = activeComposer.GetSwitch("auto-thresholds");
        if (automatic.On != pendingAutomatic) automatic.On = pendingAutomatic;
    }

    void OnThresholdChanged(int index, int value)
    {
        // The scale is read-only while automatic is on, so a drag can only be the player's own.
        if (pendingAutomatic) return;
        pendingThresholds[index] = value;
    }

    void OnVanillaDistanceChanged(int value)
    {
        vanillaViewDistance = Math.Clamp(value,
            LodThresholdScaleLayout.MinVanillaDistance,
            LodThresholdScaleLayout.MaxVanillaDistance);
        // Applied first, so the automatic values below see the new vanilla edge.
        vanilla.Apply(vanillaViewDistance);
        scale?.SetVanillaDistance(vanillaViewDistance);
        RefreshAutomaticValues();
    }

    void OnPausedLoadingChanged(bool on) => pendingLoadWhilePaused = on;

    bool OnDrawDistanceChanged(int blocks)
    {
        pendingFarCap = Math.Clamp(blocks, MinDrawDistance, MaxDrawDistance);
        scale?.SetDrawDistance(pendingFarCap);
        scale?.SetSilhouette(pendingSilhouettes.ReachBlocks, pendingSilhouettes.Enabled);
        RefreshPresetReadout();
        return true;
    }

    /// <summary>
    /// The tab that is showing, back to what a fresh install draws; on Developer, only the group on
    /// show. The Farseer switches and the dials show at once, as they do when moved; nothing else
    /// applies until Save.
    /// </summary>
    bool OnDefaults()
    {
        if (shownTab == DeveloperTab && developerGroup == CloudsGroup)
        {
            // What a fresh install has: Far Clouds on (since dev.101, as Quality), its fill and rain on.
            pendingFarClouds = true;
            pendingCloudFill = true;
            pendingRainShafts = true;
            pendingCloudReach = FarClouds.DefaultReachBlocks;
            pendingRainReach = FarRainTable.DefaultReachBlocks;
            pendingCloudLook = pendingCloudLook.WithCloudDefaults();
            clouds.PreviewLook(pendingCloudLook);
            SetCloudValues();
            return true;
        }

        if (shownTab == DeveloperTab && developerGroup == ShadowsGroup)
        {
            pendingCloudShadows = true;
            pendingCloudLook = pendingCloudLook.WithShadowDefaults();
            sunDiscSession.MarkEdited();
            clouds.SetSunDiscSessionOverride?.Invoke(sunDiscSession.PreviewOverride());
            clouds.PreviewLook(pendingCloudLook);
            SetShadowValues();
            return true;
        }

        if (shownTab == DeveloperTab && developerGroup == HazeGroup)
        {
            pendingCloudLook = pendingCloudLook.WithHazeDefaults();
            clouds.PreviewLook(pendingCloudLook);
            SetHazeValues();
            return true;
        }

        if (shownTab == DeveloperTab && developerGroup == LightningGroup)
        {
            pendingCloudLook = pendingCloudLook.WithLightningDefaults();
            clouds.PreviewLook(pendingCloudLook);
            SetLightningValues();
            return true;
        }

        if (shownTab == DeveloperTab && developerGroup != PlantsGroup)
        {
            if (developerGroup == AntiAliasingGroup)
            {
                pendingTaa = LodTaaDials.Default;
                taa.Preview(pendingTaa, pendingShowTaa);
                pendingTargetPixels = LodPreset.Quality.TargetPixels;
                RefreshAutomaticValues();
            }
            else if (developerGroup == SeamBandGroup)
            {
                pendingVisuals = pendingVisuals with
                {
                    BandReach = LodPreset.Quality.Visuals.BandReach,
                    Level0Pixels = LodPreset.Quality.Visuals.Level0Pixels,
                };
                RefreshAutomaticValues();
            }
            else
            {
                // Only this group's dials; Farseer's switches are General's.
                LodSilhouetteSettings defaults = LodSilhouetteSettings.Default;
                foreach (SilhouetteRow row in GroupRows(developerGroup == SeamFogGroup))
                    pendingSilhouettes = row.Write(pendingSilhouettes, row.Read(defaults));
                if (developerGroup == FarseerLookGroup)
                    pendingSilhouettes = pendingSilhouettes with { ReachBlocks = defaults.ReachBlocks };
                pendingSilhouettes = pendingSilhouettes.Normalize();
                silhouettes.Preview(pendingSilhouettes);
            }
            RequestRecompose();
            return true;
        }

        if (shownTab == DeveloperTab && developerGroup == PlantsGroup)
        {
            LodVisualSettings plants = LodPreset.Quality.Visuals;
            pendingVisuals = pendingVisuals with
            {
                PlantTextures = plants.PlantTextures,
                ReedShapes = plants.ReedShapes,
                VineShapes = plants.VineShapes,
                ForageMarkers = plants.ForageMarkers,
                FlowerSheets = plants.FlowerSheets,
                CropShapes = plants.CropShapes,
                BushTextures = plants.BushTextures,
                DenseLeaves = plants.DenseLeaves,
                FindsStayVisible = plants.FindsStayVisible,
                FruitTreeColors = plants.FruitTreeColors,
                LeafShape = plants.LeafShape,
            };
            RefreshVisuals();
            return true;
        }

        if (shownTab == GenerateTab)
        {
            pendingWorldGen = (LodWorldGenPreferences.Default with
            {
                RadiusChunks = ServerWorldGenDefaultRadius(),
            }).Normalize(ServerWorldGenMaxRadius());
            if (activeComposer?.Composed != true) return true;
            activeComposer.GetDropDown("wg-centre").SetSelectedIndex((int)pendingWorldGen.CentreMode);
            activeComposer.GetDropDown("wg-shape").SetSelectedIndex(
                pendingWorldGen.Shape == EnumWorldGenShape.Circle ? 0 : 1);
            activeComposer.GetNumberInput("wg-x").SetValue(pendingWorldGen.X);
            activeComposer.GetNumberInput("wg-z").SetValue(pendingWorldGen.Z);
            activeComposer.GetSlider("wg-radius").SetValue(pendingWorldGen.RadiusChunks);
            activeComposer.GetDynamicText("wg-radius-label")
                .SetNewText(WorldGenRadiusLabel(), false, true, false);
            RefreshWorldGenEstimate();
            RefreshWorldGenControls();
            return true;
        }

        // What a fresh install draws: the Quality preset (owner, 2026-10-19).
        Array.Copy(LodWorld.DefaultLevelThresholds, pendingThresholds,
            pendingThresholds.Length);
        pendingAutomatic = true;
        pendingTargetPixels = LodPreset.Quality.TargetPixels;
        pendingVisuals = LodPreset.Quality.Visuals;
        RefreshAutomaticValues();
        pendingFarCap = LodPreset.Quality.DrawDistance;
        pendingLoadWhilePaused = true;
        // Not the all-cores collector: it is how this machine runs the game, applies only after a
        // restart, and is not part of what is drawn (owner, 2026-10-19). Developer options is left
        // alone for the same kind of reason.
        pendingSilhouettes = LodPreset.Quality.ApplyTo(pendingSilhouettes);
        silhouettes.Preview(pendingSilhouettes);
        ApplyPresetWeather(LodPreset.Quality);

        RefreshThresholds();
        if (activeComposer?.Composed != true) return true;
        scale?.SetDrawDistance(pendingFarCap);
        scale?.SetSilhouette(pendingSilhouettes.ReachBlocks, pendingSilhouettes.Enabled);
        activeComposer.GetSwitch("load-while-paused").On = pendingLoadWhilePaused;
        RefreshVisuals();
        return true;
    }

    bool OnSave()
    {
        if (sessionClosed) return true;
        saved = true;
        worldGen.Save(pendingWorldGen.Normalize(ServerWorldGenMaxRadius()));
        collector.Save(pendingAllCores);
        clouds.Save(pendingFarClouds, pendingCloudFill, pendingCloudShadows, pendingRainShafts,
            pendingCloudReach, pendingRainReach);
        clouds.SetSunDiscSessionOverride?.Invoke(sunDiscSession.SaveOverride());
        clouds.SaveLook(pendingCloudLook);
        save(pendingThresholds, pendingAutomatic, pendingFarCap, pendingLoadWhilePaused,
            pendingVisuals, pendingTaa, pendingSilhouettes.Normalize(), pendingTargetPixels);
        if (embedded)
        {
            CloseSession();
            requestEmbeddedClose?.Invoke();
        }
        else
        {
            TryClose();
        }
        return true;
    }

    bool OnCancel()
    {
        if (embedded)
        {
            CloseSession();
            requestEmbeddedClose?.Invoke();
        }
        else
        {
            TryClose();
        }
        return true;
    }

    void OnTitleClose() => TryClose();

    /// <summary>
    /// Closing without Save - Cancel, the title bar's cross, or Escape - puts the Farseer switches,
    /// the dials and the anti-aliasing tint back to what was in force when the window opened,
    /// because they showed their effect as they moved.
    /// </summary>
    public override void OnGuiClosed()
    {
        CloseSession();
        base.OnGuiClosed();
    }

    public override void Dispose()
    {
        CloseSession();
        base.Dispose();
    }

    void CloseSession()
    {
        if (sessionClosed) return;
        sessionClosed = true;
        worldGen.Client?.SetWorldGenPageOpen(false);
        if (worldGen.Client != null)
            worldGen.Client.WorldGenStatusChanged -= OnWorldGenStatus;
        activeComposer = null;
        if (!saved) taa.Preview(taa.Initial, taa.ShowInitial);
        if (!saved) silhouettes.Preview(silhouettes.Initial);
        if (!saved) clouds.SetSunDiscSessionOverride?.Invoke(sunDiscSession.CancelOverride());
        if (!saved) clouds.PreviewLook(clouds.Look);
    }

    static string FormatBlocks(int blocks) => blocks.ToString("N0", CultureInfo.InvariantCulture);
}
