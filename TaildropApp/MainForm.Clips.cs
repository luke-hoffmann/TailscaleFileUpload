using System.Diagnostics;
using System.Text.RegularExpressions;
using Taildrop.Core;

namespace TaildropApp;

// The Clipboard card above the inbox: one click sends this PC's clipboard to the phone, and links or text sent from
// the phone wait here with Copy / Open / Dismiss. Every clip is one-time: once it is copied, opened or dismissed
// (on either side) it disappears from both screens. Clips live in the receiver's memory only.
sealed partial class MainForm
{
    const int ClipRowHeight = 56;
    const int ClipNoteMs = 6000;
    const int MaxClipRowsShown = 3;
    const int MinInboxListHeight = 150;
    const string ClipHintDefault = "One-time: gone once copied";

    readonly Panel _clipSection = new() { Dock = DockStyle.Top, Height = 140 };
    readonly Panel _clipHeading = new() { Dock = DockStyle.Top, Height = 44 };
    readonly Panel _clipGap = new() { Dock = DockStyle.Top, Height = 6 };
    readonly Panel _clipBottomGap = new() { Dock = DockStyle.Bottom, Height = 18 };
    readonly CardPanel _clipCard = new() { Dock = DockStyle.Fill, Padding = new Padding(6) };
    readonly Panel _clipRows = new() { Dock = DockStyle.Fill, AutoScroll = true, BackColor = Palette.Surface, Visible = false };
    readonly Label _clipEmpty = NewLabel(
        "Copy a link or some text on this PC, then click Send clipboard to phone (or press Ctrl+V here). Anything you send from your phone shows up here.",
        UiFonts.Small, Palette.Muted);
    readonly Label _clipHint = NewLabel(ClipHintDefault, UiFonts.Small, Palette.Muted);
    readonly RoundedButton _sendClipButton = new("Send clipboard to phone", ButtonKind.Secondary, 214);
    readonly ToolTip _clipTips = new() { InitialDelay = 400, AutoPopDelay = 20000 };
    readonly System.Windows.Forms.Timer _clipTimer = new() { Interval = 1000 };

    readonly Dictionary<string, long> _newClips = new(StringComparer.Ordinal); // clip id -> tint expiry (TickCount64)
    HashSet<string> _knownClips = new(StringComparer.Ordinal);
    long _clipNoteUntil;
    int _clipTicks;

    Control BuildClipboardSection()
    {
        var title = NewLabel("Clipboard", UiFonts.Heading, Palette.Ink);
        title.Dock = DockStyle.Left;
        title.TextAlign = ContentAlignment.MiddleLeft;

        _clipHint.AutoSize = false;
        _clipHint.Dock = DockStyle.Fill;
        _clipHint.TextAlign = ContentAlignment.MiddleLeft;
        _clipHint.Padding = new Padding(10, 2, 8, 0);
        _clipHint.AutoEllipsis = true;

        _sendClipButton.Dock = DockStyle.Right;
        _sendClipButton.Height = 44;
        _sendClipButton.Enabled = false; // until the receiver is running
        _sendClipButton.AccessibleDescription = "Sends the text or link on this PC's clipboard to Taildrop on your phone. Shortcut: Ctrl+V.";
        _sendClipButton.Click += (_, _) => SendClipboardToPhone();
        _clipTips.SetToolTip(_sendClipButton, "Sends what you copied on this PC to your phone (Ctrl+V)");

        _clipHeading.Controls.Add(_clipHint);
        _clipHeading.Controls.Add(_sendClipButton);
        _clipHeading.Controls.Add(title);

        _clipEmpty.AutoSize = false;
        _clipEmpty.Dock = DockStyle.Fill;
        _clipEmpty.TextAlign = ContentAlignment.MiddleCenter;
        _clipEmpty.Padding = new Padding(16, 0, 16, 0);
        _clipEmpty.BackColor = Palette.Surface;
        _clipCard.Controls.Add(_clipRows);
        _clipCard.Controls.Add(_clipEmpty);

        // Fill first; then the edges, last added laid out first (heading on top, the gap above the inbox at the bottom).
        _clipSection.Controls.Add(_clipCard);
        _clipSection.Controls.Add(_clipBottomGap);
        _clipSection.Controls.Add(_clipGap);
        _clipSection.Controls.Add(_clipHeading);

        _clipTimer.Tick += (_, _) => ClipTimer_Tick();
        _clipTimer.Start();
        return _clipSection;
    }

    /// <summary>Ctrl+V anywhere in the window (except while renaming a file) sends the clipboard to the phone.</summary>
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.V) && !_editing && _server is not null)
        {
            SendClipboardToPhone();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    #region Sending and using clips

    void SendClipboardToPhone()
    {
        if (_server is null)
        {
            ShowClipNote("Taildrop isn't running yet.", Palette.Red);
            return;
        }

        string text;
        bool hasFiles;
        try
        {
            text = Clipboard.ContainsText() ? Clipboard.GetText() : "";
            hasFiles = Clipboard.ContainsFileDropList() || Clipboard.ContainsImage();
        }
        catch
        {
            ShowClipNote("Couldn't read the clipboard. Try again.", Palette.Red);
            return;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            ShowClipNote(hasFiles ? "Only text and links can be sent." : "Nothing to send. Copy some text first.", Palette.Red);
            return;
        }
        if (_server.Clips.Any(clip => clip.From == "computer" && clip.Text == text))
        {
            ShowClipNote("Already waiting on your phone.", Palette.Muted);
            return;
        }

        try
        {
            _server.SendClipToPhone(text);
            ShowClipNote(TaildropServer.AsLink(text) is null ? "Sent to your phone." : "Link sent to your phone.", Palette.Green);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            ShowClipNote(ex.Message, Palette.Red);
        }
    }

    void CopyClip(Clip clip)
    {
        try
        {
            Clipboard.SetText(clip.Text.ReplaceLineEndings("\r\n"));
        }
        catch
        {
            ShowClipNote("Couldn't reach the clipboard. Try again.", Palette.Red);
            return;
        }
        _server?.FinishClip(clip.Id, "copied");
        ShowClipNote(clip.Url is null ? "Copied. Paste with Ctrl+V." : "Link copied. Paste with Ctrl+V.", Palette.Green);
    }

    void OpenClip(Clip clip)
    {
        // Only ever hand a plain web address to the shell (the server already checked; check again here).
        if (!Uri.TryCreate(clip.Url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return;
        try
        {
            using var browser = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ShowClipNote($"Couldn't open the link. {ex.Message}", Palette.Red);
            return;
        }
        _server?.FinishClip(clip.Id, "opened");
        ShowClipNote("Opened in your browser.", Palette.Green);
    }

    void DismissClip(Clip clip)
    {
        _server?.FinishClip(clip.Id, "dismissed");
        ShowClipNote(clip.From == "computer" ? "Cancelled." : "Dismissed.", Palette.Muted);
    }

    #endregion

    #region Showing clips

    void Server_ClipsChanged()
    {
        // Raised on a server thread (or inside a click here); always repaint on the UI thread, after the current event.
        try
        {
            if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(RefreshClips));
        }
        catch (InvalidOperationException) { /* closing */ }
    }

    void RefreshClips()
    {
        if (IsDisposed) return;
        var clips = _server?.Clips ?? Array.Empty<Clip>();
        var done = _server?.RecentlyDoneClips ?? Array.Empty<ClipDone>();

        // Something from the phone: tint it for a moment and flash the taskbar, like a new file.
        var arrivals = clips.Where(clip => clip.From == "phone" && !_knownClips.Contains(clip.Id)).ToList();
        if (arrivals.Count > 0)
        {
            var until = Environment.TickCount64 + NewFileTintMs;
            foreach (var clip in arrivals) _newClips[clip.Id] = until;
            if (!ReferenceEquals(ActiveForm, this)) Native.FlashTaskbar(this);
        }

        // Something this PC sent was used up on the phone: say what happened.
        var current = clips.Select(clip => clip.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var id in _knownClips.Where(id => !current.Contains(id)))
        {
            var ended = done.FirstOrDefault(entry => entry.Id == id);
            if (ended is not { From: "computer", By: "phone" }) continue;
            ShowClipNote(ended.How switch
            {
                "copied" => "Your phone copied it.",
                "opened" => "Your phone opened the link.",
                _ => "Dismissed on your phone."
            }, ended.How == "dismissed" ? Palette.Muted : Palette.Green);
        }
        _knownClips = current;
        foreach (var stale in _newClips.Keys.Where(id => !current.Contains(id)).ToList()) _newClips.Remove(stale);

        var focusWasInRows = _clipRows.ContainsFocus;
        _clipRows.SuspendLayout();
        try
        {
            var old = _clipRows.Controls.Cast<Control>().ToList();
            _clipRows.Controls.Clear();
            foreach (var control in old) control.Dispose();
            // Docked to the top, last added on top: add oldest first so the newest clip leads.
            var ordered = clips.Reverse().ToList();
            for (var i = 0; i < ordered.Count; i++)
                _clipRows.Controls.Add(MakeClipRow(ordered[i], separator: i > 0));
        }
        finally
        {
            _clipRows.ResumeLayout(true);
        }

        _clipRows.Visible = clips.Count > 0;
        _clipEmpty.Visible = clips.Count == 0;
        LayoutClipboard();
        if (focusWasInRows)
        {
            if (_clipRows.Controls.Count > 0) _clipRows.Controls[^1].SelectNextControl(null, true, true, true, false);
            else _sendClipButton.Focus();
        }
    }

    ClipRow MakeClipRow(Clip clip, bool separator)
    {
        var fromPhone = clip.From != "computer";
        var row = new ClipRow(clip.Url is null ? "TEXT" : "LINK")
        {
            Dock = DockStyle.Top,
            Height = this.Px(ClipRowHeight),
            Separator = separator,
            Highlight = fromPhone && IsNewClip(clip.Id),
            Tag = clip
        };
        row.Preview.Text = Preview(clip.Text);
        row.Meta.Text = MetaText(clip);

        if (fromPhone)
        {
            row.AddButton("Copy", ButtonKind.Primary, 84, () => CopyClip(clip));
            if (clip.Url is not null) row.AddButton("Open", ButtonKind.Secondary, 80, () => OpenClip(clip));
            row.AddButton("Dismiss", ButtonKind.Plain, 92, () => DismissClip(clip));
            row.DefaultAction = () => CopyClip(clip);
        }
        else
        {
            row.AddButton("Cancel", ButtonKind.Plain, 88, () => DismissClip(clip));
        }
        return row;
    }

    static string Preview(string text)
    {
        var flat = Regex.Replace(text.Length > 400 ? text[..400] : text, @"\s+", " ").Trim();
        return flat.Length == 0 ? "(blank)" : flat;
    }

    static string MetaText(Clip clip)
    {
        if (clip.From == "computer") return "Sent to your phone · waiting for it to be copied there";
        var lines = clip.Text.AsSpan().Count('\n') + 1;
        var size = clip.Url is not null ? "" : lines > 1 ? $" · {lines} lines" : clip.Text.Length > 80 ? $" · {clip.Text.Length:N0} characters" : "";
        return $"From your phone · {Ago(clip.Created)}{size}";
    }

    static string Ago(DateTimeOffset created)
    {
        var seconds = (DateTimeOffset.UtcNow - created).TotalSeconds;
        if (seconds < 45) return "just now";
        var minutes = (int)Math.Round(seconds / 60);
        if (minutes < 60) return $"{minutes} min ago";
        var hours = (int)Math.Round(minutes / 60.0);
        return hours == 1 ? "1 hour ago" : $"{hours} hours ago";
    }

    bool IsNewClip(string id) => _newClips.TryGetValue(id, out var until) && until > Environment.TickCount64;

    /// <summary>Sizes the card to its rows (up to three, fewer when the window is short), keeping the inbox usable.</summary>
    void LayoutClipboard()
    {
        var count = _clipRows.Controls.Count;
        var cardHeight = count == 0
            ? this.Px(64)
            : Math.Min(count, MaxClipRowsFitting()) * this.Px(ClipRowHeight) + _clipCard.Padding.Vertical;
        var height = _clipHeading.Height + _clipGap.Height + cardHeight + _clipBottomGap.Height;
        if (_clipSection.Height != height) _clipSection.Height = height;
    }

    int MaxClipRowsFitting()
    {
        if (_clipSection.Parent is not { } pane) return MaxClipRowsShown;
        var others = pane.Controls.Cast<Control>()
            .Where(c => c != _clipSection && c.Visible && c.Dock is DockStyle.Top or DockStyle.Bottom)
            .Sum(c => c.Height);
        var room = pane.ClientSize.Height - others - this.Px(MinInboxListHeight)
                   - _clipHeading.Height - _clipGap.Height - _clipBottomGap.Height - _clipCard.Padding.Vertical;
        return Math.Clamp(room / this.Px(ClipRowHeight), 1, MaxClipRowsShown);
    }

    void ShowClipNote(string text, Color color)
    {
        _clipHint.Text = text;
        _clipHint.ForeColor = color;
        _clipNoteUntil = Environment.TickCount64 + ClipNoteMs;
    }

    void ClipTimer_Tick()
    {
        var now = Environment.TickCount64;
        if (_clipNoteUntil != 0 && _clipNoteUntil <= now)
        {
            _clipNoteUntil = 0;
            _clipHint.Text = ClipHintDefault;
            _clipHint.ForeColor = Palette.Muted;
        }

        // Fade the "new" tint and keep "2 min ago" current, in place (a rebuild would steal keyboard focus).
        var refreshTimes = ++_clipTicks % 30 == 0;
        foreach (var row in _clipRows.Controls.OfType<ClipRow>())
        {
            if (row.Tag is not Clip clip) continue;
            if (row.Highlight && !IsNewClip(clip.Id)) row.Highlight = false;
            if (refreshTimes) row.Meta.Text = MetaText(clip);
        }
        foreach (var expired in _newClips.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList()) _newClips.Remove(expired);
    }

    #endregion
}
