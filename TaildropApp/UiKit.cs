using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace TaildropApp;

/// <summary>Shared fonts. Static on purpose: they live as long as the app, and controls never dispose a font they were handed.</summary>
static class UiFonts
{
    public static readonly Font Body = new("Segoe UI", 10f);
    public static readonly Font BodyStrong = new("Segoe UI Semibold", 10f);
    public static readonly Font Small = new("Segoe UI", 9f);
    public static readonly Font Caption = new("Segoe UI", 8.5f);
    public static readonly Font CaptionStrong = new("Segoe UI Semibold", 8f);
    public static readonly Font Tile = new("Segoe UI Semibold", 7f);
    public static readonly Font Heading = new("Segoe UI Semibold", 12.5f);
    public static readonly Font Display = new("Segoe UI Semibold", 20f);
    public static readonly Font Button = new("Segoe UI Semibold", 10f);
}

static class UiKit
{
    /// <summary>Converts a 96-dpi design value to real pixels. Only for custom painting and runtime sizes; the form's AutoScaleMode already scales designed control sizes.</summary>
    public static int Px(this Control control, int logical) => (int)Math.Round(logical * control.DeviceDpi / 96.0);

    public static GraphicsPath RoundedRect(RectangleF bounds, float radius)
    {
        var path = new GraphicsPath();
        var d = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
        if (d <= 0)
        {
            path.AddRectangle(bounds);
            return path;
        }
        path.AddArc(bounds.Left, bounds.Top, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Top, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>The colour behind a control (first opaque ancestor), so anti-aliased corners blend into it.</summary>
    public static Color BackdropOf(Control control)
    {
        for (var parent = control.Parent; parent is not null; parent = parent.Parent)
        {
            if (parent.BackColor.A == 255) return parent.BackColor;
        }
        return Palette.Background;
    }
}

static class Native
{
    const uint FLASHW_TRAY = 0x2;
    const uint FLASHW_TIMERNOFG = 0xC;
    const int LVM_GETEDITCONTROL = 0x1018;
    const int EM_SETSEL = 0xB1;

    [StructLayout(LayoutKind.Sequential)]
    struct FLASHWINFO
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    [DllImport("user32.dll")]
    static extern bool FlashWindowEx(ref FLASHWINFO info);

    [DllImport("user32.dll")]
    static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    static extern int SetWindowTheme(IntPtr hWnd, string subAppName, string? subIdList);

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    const int DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1 = 19;

    /// <summary>Dark or light title bar to match the theme (Windows 10 1809 and later; ignored elsewhere).</summary>
    public static void UseDarkTitleBar(Form form, bool dark)
    {
        if (!form.IsHandleCreated) return;
        try
        {
            var value = dark ? 1 : 0;
            if (DwmSetWindowAttribute(form.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, ref value, sizeof(int)) != 0)
                DwmSetWindowAttribute(form.Handle, DWMWA_USE_IMMERSIVE_DARK_MODE_BEFORE_20H1, ref value, sizeof(int));
        }
        catch { /* cosmetic only */ }
    }

    /// <summary>Highlights the taskbar button until the window comes to the foreground.</summary>
    public static void FlashTaskbar(Form form)
    {
        if (!form.IsHandleCreated) return;
        var info = new FLASHWINFO
        {
            cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
            hwnd = form.Handle,
            dwFlags = FLASHW_TRAY | FLASHW_TIMERNOFG,
            uCount = uint.MaxValue,
            dwTimeout = 0
        };
        FlashWindowEx(ref info);
    }

    /// <summary>Modern scroll bars (dark ones in the dark theme) for a list or scrolling panel.</summary>
    public static void UseExplorerTheme(Control control)
    {
        if (!control.IsHandleCreated) return;
        try { SetWindowTheme(control.Handle, Palette.Current.IsDark && !Palette.Current.IsHighContrast ? "DarkMode_Explorer" : "Explorer", null); }
        catch { /* cosmetic only */ }
    }

    /// <summary>Selects the first <paramref name="length"/> characters of the list view's in-place label editor, if one is open.</summary>
    public static void SelectInLabelEditor(IntPtr listViewHandle, int length)
    {
        var edit = SendMessage(listViewHandle, LVM_GETEDITCONTROL, IntPtr.Zero, IntPtr.Zero);
        if (edit != IntPtr.Zero) SendMessage(edit, EM_SETSEL, IntPtr.Zero, (IntPtr)length);
    }
}

enum ButtonKind { Primary, Secondary, Plain }

/// <summary>
/// Owner-painted button: an anti-aliased rounded shape filled over the parent's colour, with hover, pressed,
/// disabled and keyboard-focus states. The shape is inset from the control edge to leave room for the focus ring,
/// so a 46px control paints a 40px button.
/// </summary>
sealed class RoundedButton : Button
{
    const int Inset = 3;

    ButtonKind _kind;
    bool _hover;
    bool _mouseDown;
    bool _spaceDown;

    public RoundedButton(string text, ButtonKind kind, int width = 120)
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        _kind = kind;
        Text = text;
        AccessibleName = text;
        Font = UiFonts.Button;
        Cursor = Cursors.Hand;
        FlatStyle = FlatStyle.Flat;
        UseVisualStyleBackColor = false;
        Margin = Padding.Empty;
        Size = new Size(width, 46);
    }

    public ButtonKind Kind
    {
        get => _kind;
        set { _kind = value; Invalidate(); }
    }

    (Color Fill, Color Text, Color Border) CurrentColors()
    {
        var t = Palette.Current;
        if (!Enabled)
        {
            return _kind == ButtonKind.Plain
                ? (t.Surface, t.DisabledText, t.Border)
                : (t.DisabledFill, t.DisabledText, t.IsHighContrast ? t.DisabledText : Color.Transparent);
        }

        var down = _spaceDown || (_mouseDown && _hover);
        var outline = _hover || down ? t.ControlBorderHover : t.ButtonOutline;
        return _kind switch
        {
            ButtonKind.Primary => (
                down ? t.AccentPressed : _hover ? t.AccentHover : t.Accent,
                t.OnAccent,
                t.IsHighContrast ? outline : Color.Transparent),
            ButtonKind.Secondary => (
                down ? t.AccentSoftPressed : _hover ? t.AccentSoftHover : t.AccentSoft,
                t.AccentText,
                t.IsHighContrast ? outline : Color.Transparent),
            _ => (
                down ? t.Pressed : _hover ? t.Hover : t.Surface,
                t.Text,
                _hover || down ? t.ControlBorderHover : t.ControlBorder)
        };
    }

    protected override void OnPaintBackground(PaintEventArgs pevent)
    {
        // OnPaint clears to the parent's colour itself.
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(UiKit.BackdropOf(this));

        var inset = this.Px(Inset);
        var shape = new RectangleF(inset + 0.5f, inset + 0.5f, Width - 2 * inset - 1f, Height - 2 * inset - 1f);
        if (shape.Width < 4 || shape.Height < 4) return;

        var (fill, textColor, border) = CurrentColors();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var path = UiKit.RoundedRect(shape, this.Px(Corners.Button)))
        using (var brush = new SolidBrush(fill))
        {
            g.FillPath(brush, path);
            if (border.A != 0)
            {
                using var pen = new Pen(border);
                g.DrawPath(pen, path);
            }
        }

        if (Enabled && Focused && ShowFocusCues)
        {
            var ringWidth = Math.Max(2f, this.Px(2));
            var ring = new RectangleF(ringWidth / 2, ringWidth / 2, Width - ringWidth, Height - ringWidth);
            using var ringPath = UiKit.RoundedRect(ring, this.Px(Corners.Button + Inset - 1));
            using var ringPen = new Pen(Palette.Current.FocusRing, ringWidth);
            g.DrawPath(ringPen, ringPath);
        }
        g.SmoothingMode = SmoothingMode.Default;

        var textBounds = Rectangle.Round(shape);
        if (Enabled && (_spaceDown || (_mouseDown && _hover))) textBounds.Offset(0, 1);
        TextRenderer.DrawText(g, Text, Font, textBounds, textColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine |
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnMouseDown(MouseEventArgs mevent)
    {
        if (mevent.Button == MouseButtons.Left) { _mouseDown = true; Invalidate(); }
        base.OnMouseDown(mevent);
    }

    protected override void OnMouseUp(MouseEventArgs mevent)
    {
        _mouseDown = false;
        Invalidate();
        base.OnMouseUp(mevent);
    }

    protected override void OnKeyDown(KeyEventArgs kevent)
    {
        if (kevent.KeyCode == Keys.Space) { _spaceDown = true; Invalidate(); }
        base.OnKeyDown(kevent);
    }

    protected override void OnKeyUp(KeyEventArgs kevent)
    {
        if (kevent.KeyCode == Keys.Space) { _spaceDown = false; Invalidate(); }
        base.OnKeyUp(kevent);
    }

    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { _spaceDown = false; Invalidate(); base.OnLostFocus(e); }
    protected override void OnTextChanged(EventArgs e) { Invalidate(); base.OnTextChanged(e); }

    protected override void OnEnabledChanged(EventArgs e)
    {
        _hover = _mouseDown = _spaceDown = false;
        Invalidate();
        base.OnEnabledChanged(e);
    }
}

/// <summary>Anti-aliased round status indicator, with an optional soft halo.</summary>
sealed class StatusDot : Control
{
    Tone _tone = Tone.Secondary;
    bool _halo;

    public StatusDot()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
        Size = new Size(18, 18);
    }

    /// <summary>Grey while starting, accent when ready, danger on an error; painted in the current theme's colour.</summary>
    public Tone Tone
    {
        get => _tone;
        set { _tone = value; Invalidate(); }
    }

    public bool Halo
    {
        get => _halo;
        set { _halo = value; Invalidate(); }
    }

    protected override void OnPaintBackground(PaintEventArgs pevent) { }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(UiKit.BackdropOf(this));
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var cx = Width / 2f;
        var cy = Height / 2f;
        var dot = this.Px(10) / 2f;
        var color = Palette.Of(_tone);
        if (_halo && !Palette.Current.IsHighContrast)
        {
            var halo = Math.Min(Math.Min(Width, Height) / 2f, dot + this.Px(4));
            using var haloBrush = new SolidBrush(Color.FromArgb(54, color));
            g.FillEllipse(haloBrush, cx - halo, cy - halo, halo * 2, halo * 2);
        }
        using var brush = new SolidBrush(color);
        g.FillEllipse(brush, cx - dot, cy - dot, dot * 2, dot * 2);
    }
}

/// <summary>Rounded surface with a hairline border. Children sit inside its Padding.</summary>
sealed class CardPanel : Panel
{
    public CardPanel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        this.Back(t => t.Surface);
    }

    protected override void OnPaintBackground(PaintEventArgs e) => e.Graphics.Clear(UiKit.BackdropOf(this));

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = UiKit.RoundedRect(new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f), this.Px(Corners.Card));
        using var brush = new SolidBrush(BackColor);
        using var pen = new Pen(Palette.Border);
        g.FillPath(brush, path);
        g.DrawPath(pen, path);
        base.OnPaint(e);
    }
}

/// <summary>
/// Shows the QR code as a rounded white tile (white in every theme, for the camera) (largest square that fits, capped at <see cref="MaxSide"/>),
/// or a neutral placeholder. When clickable it offers a hover hint and acts like a button.
/// </summary>
sealed class QrView : Control
{
    Image? _image;
    string _placeholder = "";
    bool _hover;
    bool _clickable = true;

    public QrView()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        TabStop = true;
        AccessibleRole = AccessibleRole.PushButton;
        AccessibleName = "QR code. Activate to enlarge.";
        UpdateInteraction();
    }

    /// <summary>Largest side in 96-dpi pixels.</summary>
    public int MaxSide { get; set; } = 220;

    public bool Clickable
    {
        get => _clickable;
        set { _clickable = value; UpdateInteraction(); }
    }

    /// <summary>The picture to show; not owned (the caller disposes it).</summary>
    public Image? Image
    {
        get => _image;
        set { _image = value; UpdateInteraction(); Invalidate(); }
    }

    public string Placeholder
    {
        get => _placeholder;
        set { _placeholder = value; Invalidate(); }
    }

    bool Interactive => Clickable && _image is not null;

    void UpdateInteraction()
    {
        Cursor = Interactive ? Cursors.Hand : Cursors.Default;
        TabStop = Interactive;
    }

    protected override void OnPaintBackground(PaintEventArgs pevent) { }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(UiKit.BackdropOf(this));

        var side = Math.Min(Math.Min(ClientSize.Width, ClientSize.Height), this.Px(MaxSide)) - 2;
        if (side < 24) return;
        var tile = new RectangleF((Width - side) / 2f + 0.5f, (Height - side) / 2f + 0.5f, side - 1f, side - 1f);

        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var path = UiKit.RoundedRect(tile, this.Px(Corners.Card)))
        using (var brush = new SolidBrush(_image is null ? Palette.Current.Placeholder : Palette.QrPaper))
        using (var pen = new Pen(Palette.Border))
        {
            g.FillPath(brush, path);
            g.DrawPath(pen, path);
        }

        if (_image is null)
        {
            g.SmoothingMode = SmoothingMode.Default;
            TextRenderer.DrawText(g, _placeholder, UiFonts.Small, Rectangle.Round(tile), Palette.TextSecondary,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            return;
        }

        var pad = this.Px(8);
        var picture = new RectangleF(tile.X + pad, tile.Y + pad, tile.Width - 2 * pad, tile.Height - 2 * pad);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        using (var attributes = new System.Drawing.Imaging.ImageAttributes())
        {
            attributes.SetWrapMode(WrapMode.TileFlipXY);
            g.DrawImage(_image, Rectangle.Round(picture), 0, 0, _image.Width, _image.Height, GraphicsUnit.Pixel, attributes);
        }

        if (Interactive && (_hover || (Focused && ShowFocusCues)))
        {
            const string hint = "Click to enlarge";
            var text = TextRenderer.MeasureText(g, hint, UiFonts.CaptionStrong, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding);
            var chip = new RectangleF(0, 0, text.Width + this.Px(20), text.Height + this.Px(10));
            chip.X = tile.X + (tile.Width - chip.Width) / 2;
            chip.Y = tile.Bottom - chip.Height - this.Px(10);
            using var chipPath = UiKit.RoundedRect(chip, chip.Height / 2);
            using var chipBrush = new SolidBrush(Palette.QrChip);
            g.FillPath(chipBrush, chipPath);
            g.SmoothingMode = SmoothingMode.Default;
            TextRenderer.DrawText(g, hint, UiFonts.CaptionStrong, Rectangle.Round(chip), Palette.QrChipText,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        if (Interactive && Focused && ShowFocusCues)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var ringRect = RectangleF.Inflate(tile, 2f, 2f);
            using var ringPath = UiKit.RoundedRect(ringRect, this.Px(Corners.Card + 2));
            using var ringPen = new Pen(Palette.Current.FocusRing, Math.Max(2f, this.Px(2)));
            g.DrawPath(ringPen, ringPath);
        }
    }

    protected override void OnClick(EventArgs e)
    {
        if (Interactive) base.OnClick(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (Interactive && (e.KeyCode == Keys.Enter || e.KeyCode == Keys.Space))
        {
            e.Handled = true;
            OnClick(EventArgs.Empty);
        }
        base.OnKeyDown(e);
    }

    protected override void OnMouseEnter(EventArgs e) { _hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { _hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
}

/// <summary>Centered "nothing here yet" message with a small tray icon; fills whatever space it is given.</summary>
sealed class EmptyState : Control
{
    readonly string _title;
    readonly string _body;

    public EmptyState(string title, string body)
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
        this.Back(t => t.Surface);
        _title = title;
        _body = body;
    }

    protected override void OnPaintBackground(PaintEventArgs pevent) { }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);

        var maxWidth = Math.Max(this.Px(120), Width - this.Px(48));
        const TextFormatFlags flags = TextFormatFlags.HorizontalCenter | TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
        var titleSize = TextRenderer.MeasureText(g, _title, UiFonts.BodyStrong, new Size(maxWidth, int.MaxValue), flags);
        var bodySize = TextRenderer.MeasureText(g, _body, UiFonts.Small, new Size(maxWidth, int.MaxValue), flags);
        var icon = this.Px(56);
        var gap = this.Px(14);
        var tight = this.Px(4);

        var showIcon = Height >= icon + gap + titleSize.Height + tight + bodySize.Height + this.Px(16);
        var total = (showIcon ? icon + gap : 0) + titleSize.Height + tight + bodySize.Height;
        var top = Math.Max(0, (Height - total) / 2);

        if (showIcon)
        {
            DrawTrayIcon(g, new PointF(Width / 2f, top + icon / 2f), icon);
            top += icon + gap;
        }
        TextRenderer.DrawText(g, _title, UiFonts.BodyStrong, new Rectangle((Width - maxWidth) / 2, top, maxWidth, titleSize.Height), Palette.Text, flags);
        top += titleSize.Height + tight;
        TextRenderer.DrawText(g, _body, UiFonts.Small, new Rectangle((Width - maxWidth) / 2, top, maxWidth, bodySize.Height), Palette.TextSecondary, flags);
    }

    static void DrawTrayIcon(Graphics g, PointF center, int diameter)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var disc = new SolidBrush(Palette.AccentSoft))
        {
            g.FillEllipse(disc, center.X - diameter / 2f, center.Y - diameter / 2f, diameter, diameter);
        }

        var k = diameter / 56f;
        using var pen = new Pen(Palette.AccentText, Math.Max(2f, 2.4f * k)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        PointF P(float x, float y) => new(center.X + x * k, center.Y + y * k);
        g.DrawLine(pen, P(0, -12), P(0, 4));
        g.DrawLines(pen, new[] { P(-6, -2), P(0, 4), P(6, -2) });
        g.DrawLines(pen, new[] { P(-11, 3), P(-11, 11), P(11, 11), P(11, 3) });
        g.SmoothingMode = SmoothingMode.Default;
    }
}

/// <summary>
/// Details-view list whose rows are painted by the owner (see MainForm.FileList_DrawItem). Adds double buffering,
/// hover tracking, fixed column widths and access to the in-place label editor.
/// </summary>
sealed class InboxListView : ListView, IThemed
{
    bool _settingColumns;

    public InboxListView()
    {
        DoubleBuffered = true;
    }

    public ListViewItem? HotItem { get; private set; }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Native.UseExplorerTheme(this);
    }

    public void ApplyTheme() => Native.UseExplorerTheme(this);

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        SetHot(HitTest(e.Location).Item);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        SetHot(null);
    }

    void SetHot(ListViewItem? item)
    {
        if (ReferenceEquals(item, HotItem)) return;
        var previous = HotItem;
        HotItem = item;
        Redraw(previous);
        Redraw(item);
    }

    void Redraw(ListViewItem? item)
    {
        if (item is not null && ReferenceEquals(item.ListView, this) && item.Index >= 0) RedrawItems(item.Index, item.Index, false);
    }

    /// <summary>Columns are sized by the form to fill the list; the user cannot drag them.</summary>
    public void SetColumnWidths(params int[] widths)
    {
        _settingColumns = true;
        try
        {
            for (var i = 0; i < widths.Length && i < Columns.Count; i++)
            {
                if (Columns[i].Width != widths[i]) Columns[i].Width = widths[i];
            }
        }
        finally { _settingColumns = false; }
    }

    protected override void OnColumnWidthChanging(ColumnWidthChangingEventArgs e)
    {
        if (!_settingColumns) e.Cancel = true;
        base.OnColumnWidthChanging(e);
    }

    public void SelectLabelEditorPrefix(int length) => Native.SelectInLabelEditor(Handle, length);
}

/// <summary>
/// One clip in the Clipboard card: a LINK/TEXT tile (like the inbox's file-type tiles), a one-line preview with a
/// muted line under it, and its buttons on the right. A highlighted row sits on a pale-accent plate, like a newly
/// arrived file; the row under the pointer gets the inbox's hover plate; other rows get a hairline under them.
/// Lays its children out itself, in device pixels.
/// </summary>
sealed class ClipRow : Panel, IThemed
{
    readonly List<(RoundedButton Button, int Width)> _buttons = new();
    bool _highlight;
    bool _hover;

    public ClipRow(string tileText)
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        TileText = tileText;
        Preview = new Label { AutoSize = false, AutoEllipsis = true, UseMnemonic = false, Font = UiFonts.Body, TextAlign = ContentAlignment.MiddleLeft }.Fore(Tone.Text);
        Meta = new Label { AutoSize = false, AutoEllipsis = true, UseMnemonic = false, Font = UiFonts.Small, TextAlign = ContentAlignment.TopLeft }.Fore(Tone.Secondary);
        Controls.Add(Preview);
        Controls.Add(Meta);
        foreach (var part in new Control[] { this, Preview, Meta }) part.DoubleClick += (_, _) => DefaultAction?.Invoke();
        ApplyTheme();
    }

    public string TileText { get; }
    public Label Preview { get; }
    public Label Meta { get; }

    /// <summary>What a double-click on the row does (Copy, for something from the phone).</summary>
    public Action? DefaultAction { get; set; }

    /// <summary>Hairline under the row (off for the last one).</summary>
    public bool Separator { get; set; } = true;

    public bool Highlight
    {
        get => _highlight;
        set
        {
            if (_highlight == value) return;
            _highlight = value;
            ApplyTheme();
            Invalidate(true);
        }
    }

    /// <summary>The row's plate colour; the labels and buttons take their background from this.</summary>
    public void ApplyTheme() => BackColor = _highlight ? Palette.AccentSoft : _hover ? Palette.Current.Hover : Palette.Surface;

    /// <summary>Adds a button; buttons line up left to right in the order added, against the right edge.</summary>
    public RoundedButton AddButton(string text, ButtonKind kind, int logicalWidth, Action onClick)
    {
        var button = new RoundedButton(text, kind, logicalWidth) { AccessibleDescription = Preview.Text };
        button.Click += (_, _) => onClick();
        _buttons.Add((button, logicalWidth));
        Controls.Add(button);
        PerformLayout();
        return button;
    }

    // Hover follows the pointer over the row and anything on it (a button on the row still counts as the row).
    protected override void OnControlAdded(ControlEventArgs e)
    {
        base.OnControlAdded(e);
        e.Control!.MouseEnter += (_, _) => UpdateHover();
        e.Control.MouseLeave += (_, _) => UpdateHover();
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); UpdateHover(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); UpdateHover(); }

    void UpdateHover()
    {
        var hover = !IsDisposed && ClientRectangle.Contains(PointToClient(Cursor.Position));
        if (hover == _hover) return;
        _hover = hover;
        ApplyTheme();
        Invalidate(true);
    }

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        var height = ClientSize.Height;
        var right = ClientSize.Width - this.Px(4);
        var buttonHeight = Math.Min(height, this.Px(40));
        var buttonTop = (height - buttonHeight) / 2;
        for (var i = _buttons.Count - 1; i >= 0; i--)
        {
            var width = this.Px(_buttons[i].Width);
            right -= width;
            _buttons[i].Button.Bounds = new Rectangle(right, buttonTop, width, buttonHeight);
        }

        var textLeft = this.Px(4 + 10 + 32 + 10);
        var textWidth = Math.Max(0, right - this.Px(8) - textLeft);
        var previewHeight = this.Px(22);
        var metaHeight = this.Px(18);
        var textTop = (height - previewHeight - metaHeight) / 2;
        Preview.Bounds = new Rectangle(textLeft, textTop, textWidth, previewHeight);
        Meta.Bounds = new Rectangle(textLeft, textTop + previewHeight, textWidth, metaHeight);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        var g = e.Graphics;
        var theme = Palette.Current;
        g.Clear(UiKit.BackdropOf(this));
        var plate = Rectangle.Inflate(ClientRectangle, -this.Px(4), -this.Px(2));

        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (_highlight || _hover)
        {
            using var path = UiKit.RoundedRect(plate, this.Px(Corners.Row));
            using var brush = new SolidBrush(BackColor);
            g.FillPath(brush, path);
        }

        var tile = new Rectangle(plate.Left + this.Px(10), (Height - this.Px(24)) / 2, this.Px(32), this.Px(24));
        using (var path = UiKit.RoundedRect(tile, this.Px(Corners.Tile)))
        using (var brush = new SolidBrush(_highlight ? theme.Surface : theme.AccentSoft))
        {
            g.FillPath(brush, path);
        }
        g.SmoothingMode = SmoothingMode.Default;
        TextRenderer.DrawText(g, TileText, UiFonts.Tile, tile, theme.AccentText,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);

        if (Separator && !_highlight && !_hover)
        {
            using var line = new Pen(theme.Separator);
            g.DrawLine(line, plate.Left + this.Px(10), Height - 1, plate.Right - this.Px(10), Height - 1);
        }
    }
}
