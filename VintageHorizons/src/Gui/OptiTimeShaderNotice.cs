using Vintagestory.API.Client;

namespace VintageHorizons;

/// <summary>
/// The one field we read from OptiTime's own config, <c>ModConfig/OptiTime.json</c>. OptiTime
/// defaults it to on, so a file without the field also reads as on.
/// </summary>
public class OptiTimeShaderSwitch
{
    public bool ShaderOptimizations = true;
}

/// <summary>
/// Login notice for OptiTime's shader option (owner, 2026-12-12). OptiTime's replacement world
/// shaders interrupt our handoff to vanilla terrain at the edge of the view distance; turning
/// them off with OptiTime's own <c>.optitime shaders off</c> command fixes it, and OptiTime then
/// asks for a restart. The button runs exactly that command, so OptiTime saves its own setting.
/// Shown at every login while OptiTime is switched on with its shaders on, like a named LOD-mod
/// conflict: once the shaders are off it no longer shows.
/// </summary>
internal sealed class OptiTimeShaderNotice : GuiDialog
{
    internal const string ModId = "optitime";
    internal const string ConfigFile = "OptiTime.json";
    internal const string FixCommand = ".optitime shaders off";

    const double Width = 600;
    const double TextHeight = 200;
    const double TitleBar = 30;
    const double Margin = 20;

    internal const string Title = "Doden's Landscapes: OptiTime shaders";

    internal const string Text =
        "OptiTime's shader optimizations replace the game's terrain shaders, which breaks how "
        + "Doden's Landscapes hands distant terrain over to the game's own terrain at the edge of "
        + "your view distance. You may see gaps or seams there.\n\n"
        + "Turn off OptiTime's shaders to fix this. The rest of OptiTime keeps working. The button "
        + "below runs OptiTime's own command, " + FixCommand + ". You must restart your client "
        + "for these changes to take effect.";

    internal const string AfterFixText =
        "[Landscapes] OptiTime's shaders are now off. You must restart your client for these changes to take effect.";

    readonly Action runFix;
    readonly Action onClosed;
    bool closedOnce;

    public OptiTimeShaderNotice(ICoreClientAPI capi, Action runFix, Action onClosed) : base(capi)
    {
        this.runFix = runFix;
        this.onClosed = onClosed;
        Compose();
    }

    public override string? ToggleKeyCombinationCode => null;

    public override string DebugName => "dodenslandscapes-optitime-notice";

    /// <summary>True when OptiTime is loaded and its shader option is on (or unreadable).</summary>
    internal static bool NeedsFix(Func<string, bool> isLoaded, Func<bool?> shadersOn) =>
        isLoaded(ModId) && shadersOn() != false;

    void Compose()
    {
        double buttonY = TitleBar + 10 + TextHeight + 10;
        ElementBounds dialogBounds = ElementBounds.Fixed(0, 0, Width, buttonY + 34 + Margin)
            .WithAlignment(EnumDialogArea.CenterMiddle);
        ElementBounds text = ElementBounds.Fixed(Margin, TitleBar + 10, Width - 2 * Margin, TextHeight);

        SingleComposer = capi.Gui
            .CreateCompo(DebugName, dialogBounds)
            .AddShadedDialogBG(ElementBounds.Fill, true)
            .AddDialogTitleBar(Title, () => TryClose())
            .BeginChildElements()
            .AddStaticText(Text, CairoFont.WhiteSmallText(), text)
            // Two steps down from the default button size, on a slightly wider button, so the long
            // label sits inside it with room to spare (owner, 2026-12-13: one step was not enough).
            .AddButton("Turn off OptiTime shaders", OnFix,
                ElementBounds.Fixed(Margin, buttonY, 280, 34),
                CairoFont.ButtonText().WithFontSize((float)GuiStyle.SmallishFontSize),
                EnumButtonStyle.Normal, "fix")
            .AddButton("Not now", () => TryClose(),
                ElementBounds.Fixed(Width - Margin - 140, buttonY, 140, 34), EnumButtonStyle.Normal, "later")
            .EndChildElements()
            .Compose();
    }

    bool OnFix()
    {
        TryClose();
        runFix();
        return true;
    }

    public override void OnGuiClosed()
    {
        base.OnGuiClosed();
        if (closedOnce) return;
        closedOnce = true;
        onClosed();
    }
}
