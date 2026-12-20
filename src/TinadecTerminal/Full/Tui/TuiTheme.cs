#if TINADEC_FULL_PROFILE
using Terminal.Gui.Drawing;
using GuiAttribute = Terminal.Gui.Drawing.Attribute;

namespace TinadecTerminal.Full.Tui;

/// <summary>
/// Modern Tinadec dark color palette and semantic visual attributes for Terminal.Gui v2.6.0.
/// Uses true-color RGB hex values that degrade gracefully on 256/16-color terminals.
/// </summary>
internal static class TuiTheme
{
    public const string CanvasBg = "#0E1117";
    public const string SurfaceBg = "#151A23";
    public const string ComposerBg = "#1A202C";
    public const string CodeBg = "#161B26";
    public const string SelectionBg = "#26334A";
    public const string BorderFg = "#303A4D";

    public const string TextPrimary = "#E6EDF3";
    public const string TextSecondary = "#A9B4C4";
    public const string TextMuted = "#6E7B91";

    public const string AccentBrand = "#818CF8";
    public const string AccentCyan = "#38BDF8";
    public const string AccentAmber = "#F59E0B";
    public const string AccentEmerald = "#34D399";
    public const string AccentRose = "#F87171";
    public const string AccentViolet = "#C084FC";

    public static Scheme CanvasScheme { get; } = new()
    {
        Normal = new GuiAttribute(TextPrimary, CanvasBg),
        Focus = new GuiAttribute(TextPrimary, SelectionBg),
        Active = new GuiAttribute(AccentCyan, SelectionBg, TextStyle.Bold),
        HotNormal = new GuiAttribute(AccentBrand, CanvasBg, TextStyle.Bold),
        HotFocus = new GuiAttribute(AccentCyan, SelectionBg, TextStyle.Bold),
        Editable = new GuiAttribute(TextPrimary, ComposerBg),
        ReadOnly = new GuiAttribute(TextPrimary, CanvasBg),
        Disabled = new GuiAttribute(TextMuted, CanvasBg),
    };

    public static Scheme SidebarScheme { get; } = new()
    {
        Normal = new GuiAttribute(TextSecondary, SurfaceBg),
        Focus = new GuiAttribute(TextPrimary, SelectionBg, TextStyle.Bold),
        Active = new GuiAttribute(AccentCyan, SelectionBg, TextStyle.Bold),
        HotNormal = new GuiAttribute(AccentBrand, SurfaceBg, TextStyle.Bold),
        HotFocus = new GuiAttribute(AccentCyan, SelectionBg, TextStyle.Bold),
        ReadOnly = new GuiAttribute(TextSecondary, SurfaceBg),
        Disabled = new GuiAttribute(TextMuted, SurfaceBg),
    };

    public static Scheme HeaderScheme { get; } = new()
    {
        Normal = new GuiAttribute(TextPrimary, SurfaceBg, TextStyle.Bold),
        Focus = new GuiAttribute(AccentCyan, SurfaceBg, TextStyle.Bold),
        HotNormal = new GuiAttribute(AccentBrand, SurfaceBg, TextStyle.Bold),
    };

    public static Scheme ComposerScheme { get; } = new()
    {
        Normal = new GuiAttribute(TextPrimary, ComposerBg),
        Focus = new GuiAttribute(TextPrimary, ComposerBg),
        Active = new GuiAttribute(AccentCyan, SelectionBg, TextStyle.Bold),
        HotNormal = new GuiAttribute(AccentCyan, ComposerBg, TextStyle.Bold),
        HotFocus = new GuiAttribute(TextPrimary, AccentBrand, TextStyle.Bold),
        Editable = new GuiAttribute(TextPrimary, ComposerBg),
        Disabled = new GuiAttribute(TextMuted, ComposerBg),
    };

    public static Scheme PopupScheme { get; } = new()
    {
        Normal = new GuiAttribute(TextPrimary, SurfaceBg),
        Focus = new GuiAttribute(TextPrimary, SelectionBg, TextStyle.Bold),
        HotNormal = new GuiAttribute(AccentCyan, SurfaceBg, TextStyle.Bold),
        HotFocus = new GuiAttribute(AccentAmber, SelectionBg, TextStyle.Bold),
    };

    public static Scheme StatusBarScheme { get; } = new()
    {
        Normal = new GuiAttribute(TextSecondary, SurfaceBg),
        Focus = new GuiAttribute(TextPrimary, SelectionBg),
        HotNormal = new GuiAttribute(AccentCyan, SurfaceBg, TextStyle.Bold),
        HotFocus = new GuiAttribute(AccentAmber, SelectionBg, TextStyle.Bold),
    };

    public static Scheme ActivityScheme { get; } = new()
    {
        Normal = new GuiAttribute(AccentAmber, SurfaceBg, TextStyle.Bold),
        Focus = new GuiAttribute(AccentAmber, SurfaceBg, TextStyle.Bold),
    };

    // Semantic text span attributes for RichTranscriptView
    public static GuiAttribute BodyAttr { get; } = new(TextPrimary, CanvasBg);
    public static GuiAttribute MutedAttr { get; } = new(TextMuted, CanvasBg);
    public static GuiAttribute BoldAttr { get; } = new(TextPrimary, CanvasBg, TextStyle.Bold);
    public static GuiAttribute HeadingAttr { get; } = new(AccentCyan, CanvasBg, TextStyle.Bold);
    public static GuiAttribute SubHeadingAttr { get; } = new(AccentBrand, CanvasBg, TextStyle.Bold);
    public static GuiAttribute InlineCodeAttr { get; } = new(AccentAmber, CodeBg);
    public static GuiAttribute CodeLineAttr { get; } = new("#CBD5E1", CodeBg);
    public static GuiAttribute CodeFenceAttr { get; } = new(TextMuted, CodeBg, TextStyle.Italic);
    public static GuiAttribute UserBadgeAttr { get; } = new(AccentCyan, CanvasBg, TextStyle.Bold);
    public static GuiAttribute AssistantBadgeAttr { get; } = new(AccentBrand, CanvasBg, TextStyle.Bold);
    public static GuiAttribute SystemAttr { get; } = new(TextMuted, CanvasBg, TextStyle.Italic);
    public static GuiAttribute ErrorAttr { get; } = new(AccentRose, CanvasBg, TextStyle.Bold);
    public static GuiAttribute SuccessAttr { get; } = new(AccentEmerald, CanvasBg, TextStyle.Bold);
    public static GuiAttribute ToolHeaderAttr { get; } = new(AccentViolet, SurfaceBg, TextStyle.Bold);
    public static GuiAttribute ToolBodyAttr { get; } = new(TextSecondary, SurfaceBg);
    public static GuiAttribute DiffAddAttr { get; } = new(AccentEmerald, "#10261E");
    public static GuiAttribute DiffDelAttr { get; } = new(AccentRose, "#2A1419");
    public static GuiAttribute DiffHunkAttr { get; } = new(AccentCyan, "#132234", TextStyle.Bold);
    public static GuiAttribute DiffHeaderAttr { get; } = new(AccentAmber, SurfaceBg, TextStyle.Bold);
    public static GuiAttribute RuleAttr { get; } = new(BorderFg, CanvasBg);
}
#endif
