using System.Diagnostics;
using System.Drawing.Imaging;
using System.Text.RegularExpressions;
using Taildrop.Core;

namespace TaildropApp;

// The Share card above the inbox, for everything that isn't a file arriving from the phone (the inbox handles that,
// and stays the main thing). From here: Send files (or drop files on the window) and Send clipboard (or Ctrl+V: copied
// text, a link, a picture or files) put things on the phone; links and text sent from the phone wait here with
// Copy / Open / Dismiss. The phone only shows a "From Your PC" section while something is waiting for it.
// Everything is one-time: once it is copied, opened, downloaded or dismissed (on either side) it disappears from both
// screens.
sealed partial class MainForm
{
    const int ClipRowHeight = 56;
    const int ClipNoteMs = 6000;
    const int MaxClipRowsShown = 3;
    const int MinInboxListHeight = 150;
    const string ClipHintDefault = "One-time: gone once used";

    readonly Panel _clipSection = new() { Dock = DockStyle.Top, Height = 140 };
    readonly Panel _clipHeading = new() { Dock = DockStyle.Top, Height = 44 };
    readonly Panel _clipGap = new() { Dock = DockStyle.Top, Height = 6 };
    readonly Panel _clipBottomGap = new() { Dock = DockStyle.Bottom, Height = 18 };
    readonly CardPanel _clipCard = new() { Dock = DockStyle.Fill, Padding = new Padding(6) };
    readonly Panel _clipRows = new Panel { Dock = DockStyle.Fill, AutoScroll = true, Visible = false }.Back(t => t.Surface);
    readonly Label _clipEmpty = NewLabel(
        "Send files, photos, links or text to your phone: click a button above, press Ctrl+V, or drop files on this window. Text you send from your phone shows up here.",
        UiFonts.Small, Tone.Secondary);
    readonly Label _clipHint = NewLabel(ClipHintDefault, UiFonts.Small, Tone.Secondary);
    readonly StatusLine _clipStatus;
    readonly RoundedButton _sendFilesButton = new("Send files…", ButtonKind.Secondary, 112);
    readonly RoundedButton _sendClipButton = new("Send clipboard", ButtonKind.Secondary, 136);
    readonly ToolTip _clipTips = new() { InitialDelay = 400, AutoPopDelay = 20000 };
    readonly System.Windows.Forms.Timer _clipTimer = new() { Interval = 1000 };

    readonly Dictionary<string, long> _newClips = new(StringComparer.Ordinal); // clip id -> tint expiry (TickCount64)
    HashSet<string> _knownClips = new(StringComparer.Ordinal);
    Dictionary<string, string> _knownFiles = new(StringComparer.Ordinal);        // file id -> name, while it waits for the phone
    readonly Dictionary<string, string> _offeredPaths = new(StringComparer.Ordinal); // file id -> full path on this PC
    string _lastSendFolder = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
    bool _draggingOut; // an inbox file is being dragged out of this window: dropping it back here sends nothing
    int _clipTicks;

    Control BuildClipboardSection()
    {
        var title = NewLabel("Share", UiFonts.Heading, Tone.Text);
        title.Dock = DockStyle.Left;
        title.TextAlign = ContentAlignment.MiddleLeft;

        _clipHint.AutoSize = false;
        _clipHint.Dock = DockStyle.Fill;
        _clipHint.TextAlign = ContentAlignment.MiddleLeft;
        _clipHint.Padding = new Padding(10, 2, 8, 0);
        _clipHint.AutoEllipsis = true;

        _sendFilesButton.Dock = DockStyle.Right;
        _sendFilesButton.Height = 44;
        _sendFilesButton.TabIndex = 0;
        _sendFilesButton.AccessibleDescription = "Pick files or photos on this PC to send to Taildrop on your phone. You can also drop files on this window.";
        _sendFilesButton.Click += (_, _) => PickFilesForPhone();
        _clipTips.SetToolTip(_sendFilesButton, "Pick files or photos to send to your phone (or drop them on this window)");

        _sendClipButton.Dock = DockStyle.Right;
        _sendClipButton.Height = 44;
        _sendClipButton.TabIndex = 1;
        _sendClipButton.AccessibleDescription = "Sends what you copied on this PC (text, a link, a picture or files) to Taildrop on your phone. Shortcut: Ctrl+V.";
        _sendClipButton.Click += (_, _) => SendClipboardToPhone();
        _clipTips.SetToolTip(_sendClipButton, "Sends what you copied (text, a link, a picture or files) to your phone (Ctrl+V)");
        SetShareEnabled(false); // until the receiver is running

        // Right-docked: the last added goes furthest right, so this reads [Send files…] [Send clipboard].
        _clipHeading.Controls.Add(_clipHint);
        _clipHeading.Controls.Add(_sendFilesButton);
        _clipHeading.Controls.Add(new Panel { Dock = DockStyle.Right, Width = 8 });
        _clipHeading.Controls.Add(_sendClipButton);
        _clipHeading.Controls.Add(title);

        _clipEmpty.AutoSize = false;
        _clipEmpty.Dock = DockStyle.Fill;
        _clipEmpty.TextAlign = ContentAlignment.MiddleCenter;
        _clipEmpty.Padding = new Padding(16, 0, 16, 0);
        _clipEmpty.Back(t => t.Surface);
        _clipRows.HandleCreated += (_, _) => Native.UseExplorerTheme(_clipRows); // dark scroll bar in the dark theme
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

    void SetShareEnabled(bool enabled)
    {
        _sendFilesButton.Enabled = enabled;
        _sendClipButton.Enabled = enabled;
    }

    /// <summary>
    /// Sends whatever was copied: files copied in Explorer, else text or a link, else a picture (a screenshot, an
    /// image copied in a browser). Text wins over a picture because apps like Word put both on the clipboard.
    /// </summary>
    void SendClipboardToPhone()
    {
        if (_server is null)
        {
            ShowClipNote("Taildrop isn't running yet.", Tone.Danger);
            return;
        }

        string[] files;
        string text;
        byte[]? picture;
        try
        {
            files = Clipboard.ContainsFileDropList() ? Clipboard.GetFileDropList().Cast<string>().ToArray() : Array.Empty<string>();
            text = files.Length == 0 && Clipboard.ContainsText() ? Clipboard.GetText() : "";
            picture = files.Length == 0 && string.IsNullOrWhiteSpace(text) ? ClipboardPicture() : null;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.ExternalException or ThreadStateException or ArgumentException)
        {
            ShowClipNote("Couldn't read the clipboard. Try again.", Tone.Danger);
            return;
        }

        if (files.Length > 0)
        {
            SendFilesToPhone(files);
            return;
        }
        if (picture is not null)
        {
            SendPictureToPhone(picture);
            return;
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            ShowClipNote("Nothing to send. Copy some text, a link, a picture or files first.", Tone.Danger);
            return;
        }
        if (_server.Clips.Any(clip => clip.From == "computer" && clip.Text == text))
        {
            ShowClipNote("Already waiting on your phone.", Tone.Secondary);
            return;
        }

        try
        {
            _server.SendClipToPhone(text);
            ShowClipNote(TaildropServer.AsLink(text) is null ? "Sent to your phone." : "Link sent to your phone.", Tone.Accent);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            ShowClipNote(ex.Message, Tone.Danger);
        }
    }

    /// <summary>A picture on the clipboard as PNG bytes, or null. Prefers the app's own PNG (keeps transparency).</summary>
    static byte[]? ClipboardPicture()
    {
        if (Clipboard.ContainsData("PNG") && Clipboard.GetData("PNG") is MemoryStream png && png.Length > 0) return png.ToArray();
        if (!Clipboard.ContainsImage()) return null;
        using var image = Clipboard.GetImage();
        if (image is null) return null;
        using var stream = new MemoryStream();
        image.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    void SendPictureToPhone(byte[] png)
    {
        if (_server is null) return;
        try
        {
            var file = _server.SendDataToPhone($"Picture {DateTime.Now:yyyy-MM-dd HH.mm.ss}.png", png);
            ShowClipNote("Sent the copied picture to your phone.", Tone.Accent);
            _knownFiles[file.Id] = file.Name;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            ShowClipNote(ex.Message, Tone.Danger);
        }
    }

    void PickFilesForPhone()
    {
        if (_server is null) return;
        using var picker = new OpenFileDialog
        {
            Title = "Send to your phone",
            Multiselect = true,
            CheckFileExists = true,
            Filter = "All files (*.*)|*.*|Photos and videos|*.jpg;*.jpeg;*.png;*.heic;*.gif;*.webp;*.mp4;*.mov",
            InitialDirectory = Directory.Exists(_lastSendFolder) ? _lastSendFolder : ""
        };
        if (picker.ShowDialog(this) != DialogResult.OK || picker.FileNames.Length == 0) return;
        _lastSendFolder = Path.GetDirectoryName(picker.FileNames[0]) ?? _lastSendFolder;
        SendFilesToPhone(picker.FileNames);
    }

    /// <summary>Offers files to the phone (read from where they are when the phone downloads them). Folders are skipped.</summary>
    void SendFilesToPhone(IReadOnlyCollection<string> paths)
    {
        if (_server is null)
        {
            ShowClipNote("Taildrop isn't running yet.", Tone.Danger);
            return;
        }

        var waiting = _offeredPaths.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);
        int sent = 0, already = 0, folders = 0;
        string? name = null;
        string? problem = null;
        foreach (var path in paths)
        {
            if (Directory.Exists(path)) { folders++; continue; }
            try
            {
                var full = Path.GetFullPath(path);
                if (!waiting.Add(full)) { already++; continue; }
                var file = _server.SendFileToPhone(full);
                _offeredPaths[file.Id] = full;
                _knownFiles[file.Id] = file.Name;
                name = file.Name;
                sent++;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or NotSupportedException)
            {
                problem ??= ex.Message;
                if (ex is InvalidOperationException) break; // too many waiting: the rest would fail the same way
            }
        }

        if (sent > 0)
        {
            var what = sent == 1 ? name : $"{sent} files";
            var extra = problem is not null ? $" {problem}" : folders > 0 ? " Folders were skipped." : "";
            ShowClipNote($"Sent {what} to your phone.{extra}", extra.Length == 0 ? Tone.Accent : Tone.Danger);
        }
        else if (problem is not null) ShowClipNote(problem, Tone.Danger);
        else if (folders > 0) ShowClipNote("Folders can't be sent. Pick the files inside.", Tone.Danger);
        else if (already > 0) ShowClipNote("Already waiting on your phone.", Tone.Secondary);
    }

    void CancelFile(PhoneFile file)
    {
        _server?.FinishFile(file.Id);
        ShowClipNote("Taken back.", Tone.Secondary);
    }

    #endregion

    #region Dropping files on the window

    /// <summary>Lets files dropped anywhere on the window go to the phone. Call again for controls added later.</summary>
    void EnableFileDrop(Control control)
    {
        control.AllowDrop = true;
        control.DragEnter += Window_DragEnter;
        control.DragOver += Window_DragOver;
        control.DragDrop += Window_DragDrop;
        foreach (Control child in control.Controls) EnableFileDrop(child);
    }

    bool CanTakeDrop(IDataObject? data) =>
        !_draggingOut && _server is not null && data?.GetDataPresent(DataFormats.FileDrop) == true;

    void Window_DragEnter(object? sender, DragEventArgs e)
    {
        e.Effect = CanTakeDrop(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;
        if (e.Effect == DragDropEffects.Copy && _clipHint.Text != DropHint) ShowClipNote(DropHint, Tone.Accent);
    }

    const string DropHint = "Drop to send to your phone";

    void Window_DragOver(object? sender, DragEventArgs e) =>
        e.Effect = CanTakeDrop(e.Data) ? DragDropEffects.Copy : DragDropEffects.None;

    void Window_DragDrop(object? sender, DragEventArgs e)
    {
        if (!CanTakeDrop(e.Data) || e.Data!.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0) return;
        // After the drop returns, so Explorer isn't kept waiting.
        BeginInvoke(new Action(() => SendFilesToPhone(paths)));
    }

    #endregion

    #region Using clips from the phone

    void CopyClip(Clip clip)
    {
        try
        {
            Clipboard.SetText(clip.Text.ReplaceLineEndings("\r\n"));
        }
        catch
        {
            ShowClipNote("Couldn't reach the clipboard. Try again.", Tone.Danger);
            return;
        }
        _server?.FinishClip(clip.Id, "copied");
        ShowClipNote(clip.Url is null ? "Copied. Paste with Ctrl+V." : "Link copied. Paste with Ctrl+V.", Tone.Accent);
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
            ShowClipNote($"Couldn't open the link. {ex.Message}", Tone.Danger);
            return;
        }
        _server?.FinishClip(clip.Id, "opened");
        ShowClipNote("Opened in your browser.", Tone.Accent);
    }

    void DismissClip(Clip clip)
    {
        _server?.FinishClip(clip.Id, "dismissed");
        ShowClipNote(clip.From == "computer" ? "Cancelled." : "Dismissed.", Tone.Secondary);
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
        var files = _server?.FilesForPhone ?? Array.Empty<PhoneFile>();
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
            }, ended.How == "dismissed" ? Tone.Secondary : Tone.Accent);
        }
        _knownClips = current;
        foreach (var stale in _newClips.Keys.Where(id => !current.Contains(id)).ToList()) _newClips.Remove(stale);

        // A file this PC offered is gone: say whether the phone took it.
        var waitingFiles = files.ToDictionary(file => file.Id, file => file.Name, StringComparer.Ordinal);
        foreach (var (id, name) in _knownFiles.Where(known => !waitingFiles.ContainsKey(known.Key)))
        {
            var ended = done.FirstOrDefault(entry => entry.Id == id);
            if (ended is null || ended.By == "computer" && ended.How != "missing") continue; // taken back here: already said so
            ShowClipNote(ended.How switch
            {
                "shared" => $"Your phone shared {name}.",
                "copied" => $"Your phone copied {name}.",
                "downloaded" => $"Your phone downloaded {name}.",
                "done" => $"Your phone is done with {name}.",
                "missing" => $"{name} was moved or deleted on this PC, so it was taken off your phone.",
                _ => $"{name} was dismissed on your phone."
            }, ended.How switch { "shared" or "copied" or "downloaded" or "done" => Tone.Accent, "missing" => Tone.Danger, _ => Tone.Secondary });
        }
        _knownFiles = waitingFiles;
        foreach (var gone in _offeredPaths.Keys.Where(id => !waitingFiles.ContainsKey(id)).ToList()) _offeredPaths.Remove(gone);

        var focusWasInRows = _clipRows.ContainsFocus;
        _clipRows.SuspendLayout();
        try
        {
            var old = _clipRows.Controls.Cast<Control>().ToList();
            _clipRows.Controls.Clear();
            foreach (var control in old) control.Dispose();
            // Docked to the top, last added on top: add oldest first so the newest leads.
            var ordered = clips.Select(clip => (clip.Created, Make: (Func<bool, ClipRow>)(separator => MakeClipRow(clip, separator))))
                .Concat(files.Select(file => (file.Created, Make: (Func<bool, ClipRow>)(separator => MakeFileRow(file, separator)))))
                .OrderBy(entry => entry.Created)
                .ToList();
            for (var i = 0; i < ordered.Count; i++)
            {
                var row = ordered[i].Make(i > 0);
                EnableFileDrop(row);
                _clipRows.Controls.Add(row);
            }
        }
        finally
        {
            _clipRows.ResumeLayout(true);
        }

        var any = _clipRows.Controls.Count > 0;
        _clipRows.Visible = any;
        _clipEmpty.Visible = !any;
        LayoutClipboard();
        if (focusWasInRows)
        {
            if (_clipRows.Controls.Count > 0) _clipRows.Controls[^1].SelectNextControl(null, true, true, true, false);
            else _sendFilesButton.Focus();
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

    ClipRow MakeFileRow(PhoneFile file, bool separator)
    {
        var row = new ClipRow(ExtensionLabel(file.Name))
        {
            Dock = DockStyle.Top,
            Height = this.Px(ClipRowHeight),
            Separator = separator,
            Tag = file
        };
        row.Preview.Text = file.Name;
        row.Meta.Text = $"{FormatFileSize(file.Size)} · waiting on your phone";
        row.AddButton("Cancel", ButtonKind.Plain, 88, () => CancelFile(file));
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

    /// <summary>A short note in the Share heading; it goes back to the one-time hint after a few seconds.</summary>
    void ShowClipNote(string text, Tone tone) => _clipStatus.Show(text, tone);

    void ClipTimer_Tick()
    {
        var now = Environment.TickCount64;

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
