using System.Runtime.CompilerServices;
using Microsoft.Win32;

namespace TaildropApp;

/// <summary>What a piece of text means, so it takes the right colour in every theme. Matches the phone page's names.</summary>
enum Tone { Text, Secondary, Accent, Danger }

/// <summary>
/// Every colour the window uses, by role. Three sets: light, dark (follows Windows' app mode) and High Contrast
/// (built from the user's system colours). The names line up with the phone page's CSS tokens
/// (--bg, --surface, --label, --label-2, --tint, --tint-soft, --danger), and the light/dark accents and reds are the
/// same values, so both halves of Taildrop look like one product. Text pairs meet WCAG AA (4.5:1), control edges 3:1.
/// </summary>
sealed record Theme
{
    public required string Name { get; init; }
    public bool IsDark { get; init; }
    public bool IsHighContrast { get; init; }

    public required Color Background { get; init; }
    public required Color Surface { get; init; }
    public required Color Text { get; init; }
    public required Color TextSecondary { get; init; }

    /// <summary>Filled accent: primary buttons, the focused selection, the "ready" dot.</summary>
    public required Color Accent { get; init; }
    public required Color AccentHover { get; init; }
    public required Color AccentPressed { get; init; }
    /// <summary>Accent used as text or a line on Surface (links, the secondary button's label, tile letters).</summary>
    public required Color AccentText { get; init; }
    public required Color OnAccent { get; init; }
    public required Color OnAccentSecondary { get; init; }
    /// <summary>Pale accent: secondary buttons, newly arrived rows, file-type tiles.</summary>
    public required Color AccentSoft { get; init; }
    public required Color AccentSoftHover { get; init; }
    public required Color AccentSoftPressed { get; init; }
    public required Color TileOnAccent { get; init; }

    public required Color Danger { get; init; }

    /// <summary>Card hairlines (decorative: cards also differ from the page by fill).</summary>
    public required Color Border { get; init; }
    /// <summary>Edge of a control that has no fill of its own (the plain button): at least 3:1 against Surface.</summary>
    public required Color ControlBorder { get; init; }
    public required Color ControlBorderHover { get; init; }
    /// <summary>Outline drawn round filled buttons too. Transparent except in High Contrast, where fills are not enough.</summary>
    public required Color ButtonOutline { get; init; }
    public required Color FocusRing { get; init; }

    public required Color Hover { get; init; }
    public required Color Pressed { get; init; }
    public required Color Separator { get; init; }
    public required Color SelectionIdle { get; init; }
    public required Color DisabledFill { get; init; }
    public required Color DisabledText { get; init; }
    public required Color Placeholder { get; init; }

    public Color Of(Tone tone) => tone switch
    {
        Tone.Secondary => TextSecondary,
        Tone.Accent => AccentText,
        Tone.Danger => Danger,
        _ => Text
    };

    public static readonly Theme Light = new()
    {
        Name = "light",
        Background = Color.FromArgb(246, 247, 244),
        Surface = Color.White,
        Text = Color.FromArgb(25, 28, 24),
        TextSecondary = Color.FromArgb(94, 102, 92),          // 5.5:1 on Background, 4.9:1 on SelectionIdle
        Accent = Color.FromArgb(30, 106, 61),                 // phone --tint
        AccentHover = Color.FromArgb(38, 124, 72),
        AccentPressed = Color.FromArgb(20, 80, 44),
        AccentText = Color.FromArgb(30, 106, 61),
        OnAccent = Color.White,
        OnAccentSecondary = Color.FromArgb(222, 241, 229),
        AccentSoft = Color.FromArgb(224, 244, 231),
        AccentSoftHover = Color.FromArgb(207, 236, 218),
        AccentSoftPressed = Color.FromArgb(184, 224, 199),
        TileOnAccent = Color.FromArgb(60, 255, 255, 255),
        Danger = Color.FromArgb(180, 35, 24),                 // phone --danger (#b42318)
        Border = Color.FromArgb(222, 227, 219),
        ControlBorder = Color.FromArgb(135, 143, 132),        // 3.3:1 on Surface
        ControlBorderHover = Color.FromArgb(105, 113, 102),
        ButtonOutline = Color.Transparent,
        FocusRing = Color.FromArgb(30, 106, 61),              // solid accent: 6.6:1 on Surface
        Hover = Color.FromArgb(242, 245, 240),
        Pressed = Color.FromArgb(231, 235, 228),
        Separator = Color.FromArgb(236, 239, 233),
        SelectionIdle = Color.FromArgb(225, 236, 229),
        DisabledFill = Color.FromArgb(232, 235, 230),
        DisabledText = Color.FromArgb(152, 160, 150),
        Placeholder = Color.FromArgb(240, 242, 238)
    };

    public static readonly Theme Dark = new()
    {
        Name = "dark",
        IsDark = true,
        Background = Color.FromArgb(28, 30, 28),
        Surface = Color.FromArgb(40, 43, 40),
        Text = Color.FromArgb(240, 242, 239),
        TextSecondary = Color.FromArgb(172, 180, 170),
        Accent = Color.FromArgb(76, 208, 128),                // phone dark --tint (#4cd080)
        AccentHover = Color.FromArgb(104, 220, 150),
        AccentPressed = Color.FromArgb(58, 178, 106),
        AccentText = Color.FromArgb(76, 208, 128),
        OnAccent = Color.FromArgb(4, 33, 15),                 // phone dark --tint-contrast
        OnAccentSecondary = Color.FromArgb(18, 72, 40),
        AccentSoft = Color.FromArgb(46, 69, 54),
        AccentSoftHover = Color.FromArgb(51, 78, 60),
        AccentSoftPressed = Color.FromArgb(37, 56, 44),
        TileOnAccent = Color.FromArgb(50, 0, 0, 0),
        Danger = Color.FromArgb(255, 107, 94),                // phone dark --danger (#ff6b5e)
        Border = Color.FromArgb(60, 64, 59),
        ControlBorder = Color.FromArgb(128, 136, 126),
        ControlBorderHover = Color.FromArgb(158, 166, 156),
        ButtonOutline = Color.Transparent,
        FocusRing = Color.FromArgb(76, 208, 128),
        Hover = Color.FromArgb(50, 54, 50),
        Pressed = Color.FromArgb(60, 65, 60),
        Separator = Color.FromArgb(54, 58, 53),
        SelectionIdle = Color.FromArgb(47, 66, 53),
        DisabledFill = Color.FromArgb(52, 56, 52),
        DisabledText = Color.FromArgb(110, 118, 108),
        Placeholder = Color.FromArgb(48, 52, 48)
    };

    /// <summary>High Contrast: only the user's system colours, outlines instead of tints, no hover tints.</summary>
    public static Theme HighContrast()
    {
        var window = SystemColors.Window;
        var text = SystemColors.WindowText;
        var highlight = SystemColors.Highlight;
        return new Theme
        {
            Name = $"hc:{window.ToArgb()}:{text.ToArgb()}:{highlight.ToArgb()}:{SystemColors.HighlightText.ToArgb()}:{SystemColors.GrayText.ToArgb()}:{SystemColors.HotTrack.ToArgb()}",
            IsHighContrast = true,
            IsDark = window.GetBrightness() < 0.5f,
            Background = window,
            Surface = window,
            Text = text,
            TextSecondary = text,
            Accent = highlight,
            AccentHover = highlight,
            AccentPressed = highlight,
            AccentText = text,
            OnAccent = SystemColors.HighlightText,
            OnAccentSecondary = SystemColors.HighlightText,
            AccentSoft = window,
            AccentSoftHover = window,
            AccentSoftPressed = window,
            TileOnAccent = Color.Transparent,
            Danger = text,
            Border = text,
            ControlBorder = text,
            ControlBorderHover = highlight,
            ButtonOutline = text,
            FocusRing = text,
            Hover = window,
            Pressed = window,
            Separator = SystemColors.GrayText,
            SelectionIdle = highlight,
            DisabledFill = window,
            DisabledText = SystemColors.GrayText,
            Placeholder = window
        };
    }
}

/// <summary>The theme in use. Shorthand properties read the current theme, so paint code stays short.</summary>
static class Palette
{
    public static Theme Current { get; private set; } = Detect();

    public static Color Background => Current.Background;
    public static Color Surface => Current.Surface;
    public static Color Text => Current.Text;
    public static Color TextSecondary => Current.TextSecondary;
    public static Color Accent => Current.Accent;
    public static Color AccentText => Current.AccentText;
    public static Color AccentSoft => Current.AccentSoft;
    public static Color Danger => Current.Danger;
    public static Color Border => Current.Border;
    public static Color Separator => Current.Separator;
    public static Color Of(Tone tone) => Current.Of(tone);

    // The QR code is always dark on white, whatever the theme: phone cameras need it that way round.
    public static readonly Color QrPaper = Color.White;
    public static readonly Color QrChip = Color.FromArgb(215, 25, 28, 24);
    public static readonly Color QrChipText = Color.White;

    /// <summary>Re-reads the Windows settings. True if the theme changed.</summary>
    public static bool Refresh()
    {
        var next = Detect();
        if (next.Name == Current.Name) return false;
        Current = next;
        return true;
    }

    static Theme Detect()
    {
        if (SystemInformation.HighContrast) return Theme.HighContrast();
        return AppsUseDarkMode() ? Theme.Dark : Theme.Light;
    }

    static bool AppsUseDarkMode()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>Corner radii, in 96-dpi pixels (scale with <see cref="UiKit.Px"/>).</summary>
static class Corners
{
    public const int Button = 10;
    public const int Card = 14;
    public const int Row = 8;
    public const int Tile = 6;
}

/// <summary>Implemented by custom controls whose colours depend on their own state, not just a stored role.</summary>
interface IThemed
{
    void ApplyTheme();
}

/// <summary>
/// Remembers which theme colour each control's BackColor / ForeColor plays, so a theme switch can recolour the
/// whole window in place (<see cref="Reapply"/>). Assign colours with <c>.Back(...)</c> / <c>.Fore(...)</c>
/// rather than setting BackColor / ForeColor directly.
/// </summary>
static class Theming
{
    sealed class Roles
    {
        public Func<Theme, Color>? Back;
        public Func<Theme, Color>? Fore;
    }

    static readonly ConditionalWeakTable<Control, Roles> RolesOf = new();

    public static T Back<T>(this T control, Func<Theme, Color> role) where T : Control
    {
        RolesOf.GetOrCreateValue(control).Back = role;
        control.BackColor = role(Palette.Current);
        return control;
    }

    public static T Fore<T>(this T control, Func<Theme, Color> role) where T : Control
    {
        RolesOf.GetOrCreateValue(control).Fore = role;
        control.ForeColor = role(Palette.Current);
        return control;
    }

    public static T Fore<T>(this T control, Tone tone) where T : Control => control.Fore(theme => theme.Of(tone));

    /// <summary>Recolours <paramref name="root"/> and everything inside it for the current theme.</summary>
    public static void Reapply(Control root)
    {
        if (RolesOf.TryGetValue(root, out var roles))
        {
            if (roles.Back is { } back) root.BackColor = back(Palette.Current);
            if (roles.Fore is { } fore) root.ForeColor = fore(Palette.Current);
        }
        if (root is IThemed themed) themed.ApplyTheme();
        if (root.ContextMenuStrip is { } menu) StyleMenu(menu);
        foreach (Control child in root.Controls) Reapply(child);
        root.Invalidate();
    }

    public static void StyleMenu(ToolStrip menu)
    {
        menu.Renderer = Palette.Current.IsHighContrast ? new ToolStripSystemRenderer() : new ThemedMenuRenderer();
        menu.BackColor = Palette.Surface;
        menu.ForeColor = Palette.Text;
    }
}

/// <summary>Context menus in the window's colours (the stock renderer is always light).</summary>
sealed class ThemedMenuRenderer : ToolStripProfessionalRenderer
{
    public ThemedMenuRenderer() : base(new Colors()) => RoundedEdges = false;

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? Palette.Text : Palette.Current.DisabledText;
        base.OnRenderItemText(e);
    }

    sealed class Colors : ProfessionalColorTable
    {
        public Colors() => UseSystemColors = false;

        public override Color ToolStripDropDownBackground => Palette.Surface;
        public override Color ImageMarginGradientBegin => Palette.Surface;
        public override Color ImageMarginGradientMiddle => Palette.Surface;
        public override Color ImageMarginGradientEnd => Palette.Surface;
        public override Color MenuBorder => Palette.Current.ControlBorder;
        public override Color MenuItemBorder => Palette.Current.Hover;
        public override Color MenuItemSelected => Palette.Current.Hover;
        public override Color MenuItemSelectedGradientBegin => Palette.Current.Hover;
        public override Color MenuItemSelectedGradientEnd => Palette.Current.Hover;
        public override Color MenuItemPressedGradientBegin => Palette.Current.Pressed;
        public override Color MenuItemPressedGradientEnd => Palette.Current.Pressed;
        public override Color SeparatorDark => Palette.Separator;
        public override Color SeparatorLight => Palette.Separator;
    }
}

/// <summary>
/// One line of feedback next to the thing it is about: shows a message in a tone for a while, then goes back to
/// its resting text. The inbox status line and the Clipboard hint both use it, so messages behave the same everywhere.
/// </summary>
sealed class StatusLine : IDisposable
{
    readonly Label _label;
    readonly string _restingText;
    readonly System.Windows.Forms.Timer _timer;

    public StatusLine(Label label, string restingText, int showMs)
    {
        _label = label;
        _restingText = restingText;
        _timer = new System.Windows.Forms.Timer { Interval = showMs };
        _timer.Tick += (_, _) => Clear();
        Clear();
    }

    /// <summary>Raised when a message times out (or is cleared) and the resting text is back.</summary>
    public event Action? Cleared;

    public void Show(string text, Tone tone)
    {
        _timer.Stop();
        _label.Text = text;
        _label.Fore(tone);
        _timer.Start();
    }

    public void Clear()
    {
        _timer.Stop();
        _label.Text = _restingText;
        _label.Fore(Tone.Secondary);
        Cleared?.Invoke();
    }

    public void Stop() => _timer.Stop();

    public void Dispose() => _timer.Dispose();
}
