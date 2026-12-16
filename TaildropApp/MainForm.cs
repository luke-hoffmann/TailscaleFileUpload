using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Win32;
using Taildrop.Core;

namespace TaildropApp;

sealed partial class MainForm : Form
{
    const int Port = 8787;
    const int NewFileTintMs = 3500;
    const int StatusClearMs = 20000;

    static readonly HashSet<string> RiskyExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".bat", ".cmd", ".com", ".scr", ".pif", ".ps1", ".vbs", ".vbe", ".js", ".jse",
        ".wsf", ".wsh", ".hta", ".lnk", ".reg", ".cpl", ".jar", ".msc"
    };

    // Connect card
    readonly StatusDot _statusDot = new();
    readonly Label _statusLabel = NewLabel("Starting…", UiFonts.BodyStrong, Tone.Secondary);
    readonly Label _captionLabel = NewLabel("", UiFonts.Small, Tone.Secondary);
    readonly QrView _qrView = new() { Placeholder = "Starting…" };
    readonly Label _messageLabel = NewLabel("Finding your Tailscale address…", UiFonts.Body, Tone.Secondary);
    // Doubles as "Try again" when the receiver could not start.
    readonly RoundedButton _copyButton = new("Copy link", ButtonKind.Primary);

    // Inbox pane
    readonly InboxListView _fileList = new();
    readonly EmptyState _emptyState = new("Your inbox is empty", "Files and scans sent from your phone will appear here.");
    readonly RoundedButton _saveSelectedButton = new("Save selected", ButtonKind.Primary, 140);
    readonly RoundedButton _saveAllButton = new("Save all", ButtonKind.Secondary, 100);
    readonly RoundedButton _removeButton = new("Remove", ButtonKind.Plain, 100);
    readonly Label _resultLabel = NewLabel("", UiFonts.Small, Tone.Secondary);
    readonly LinkLabel _revealLink = new();
    readonly ContextMenuStrip _menu = new() { Font = UiFonts.Body, ShowImageMargin = false };
    readonly ToolStripMenuItem _openItem = new("Open");
    readonly ToolStripMenuItem _saveItem = new("Save…");
    readonly ToolStripMenuItem _renameItem = new("Rename") { ShortcutKeyDisplayString = "F2" };
    readonly ToolStripMenuItem _removeItem = new("Remove from inbox") { ShortcutKeyDisplayString = "Del" };
    readonly ImageList _rowSizer = new() { ColorDepth = ColorDepth.Depth32Bit };

    // The inbox is watched for changes (shown at once); the slow timer is a safety net for missed events and
    // fades the "new" tint.
    readonly System.Windows.Forms.Timer _inboxTimer = new() { Interval = 2000 };
    readonly System.Windows.Forms.Timer _inboxSoon = new() { Interval = 120 };
    FileSystemWatcher? _inboxWatcher;
    readonly System.Windows.Forms.Timer _copyTimer = new() { Interval = 1400 };
    readonly StatusLine _inboxStatus;

    readonly Dictionary<string, long> _recent = new(StringComparer.OrdinalIgnoreCase); // file name -> tint expiry (TickCount64)
    HashSet<string> _knownNames = new(StringComparer.OrdinalIgnoreCase);

    TaildropServer? _server;
    TailscaleServe? _serve;
    CancellationTokenSource? _warmUp;
    bool _secure;
    bool _cleanupWatcherStarted;
    Bitmap? _qrBitmap;
    string? _taildropUrl;
    string? _inboxPath;
    string? _revealPath;
    IReadOnlyCollection<string>? _pendingSelect; // after a rename: the names to select once the list is rebuilt
    string? _pendingFocus;
    int? _pendingIndex;
    string _lastSignature = "";
    string _lastSaveFolder = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    bool _cleanupStarted;
    bool _starting;
    bool _failed;
    bool _saving;
    /// <summary>The save in progress, if any: closing waits for it, or the copy would be cut off half-written.</summary>
    Task _saveTask = Task.CompletedTask;
    bool _editing;
    bool _rebuilding;

    public MainForm()
    {
        SuspendLayout();
        Text = "Taildrop";
        // Title bar and taskbar: WinForms windows don't pick up the exe's icon by themselves.
        using (var icon = typeof(MainForm).Assembly.GetManifestResourceStream("TaildropApp.app.ico"))
            if (icon is not null) Icon = new Icon(icon);
        this.Back(t => t.Background).Fore(t => t.Text);
        Font = UiFonts.Body;
        DoubleBuffered = true;
        StartPosition = FormStartPosition.CenterScreen;
        Padding = new Padding(24, 16, 24, 20);

        _rowSizer.ImageSize = new Size(1, this.Px(40)); // gives list rows a roomy, easy-to-hit height

        // WinForms docks in reverse z-order: the fill pane is added first, edge panels after it.
        var inbox = BuildInboxPane();
        var gap = new Panel { Dock = DockStyle.Left, Width = 20 };
        var connect = BuildConnectCard();
        var header = BuildHeader();
        connect.TabIndex = 0;
        inbox.TabIndex = 1;
        Controls.Add(inbox);
        Controls.Add(gap);
        Controls.Add(connect);
        Controls.Add(header);

        _copyTimer.Tick += (_, _) => { _copyButton.Text = "Copy link"; _copyTimer.Stop(); };
        _inboxTimer.Tick += (_, _) => RefreshTemporaryInbox();
        _inboxSoon.Tick += (_, _) => { _inboxSoon.Stop(); RefreshTemporaryInbox(); };
        _inboxStatus = new StatusLine(_resultLabel, "", StatusClearMs);
        _inboxStatus.Cleared += () => { _revealPath = null; _revealLink.Visible = false; };
        _clipStatus = new StatusLine(_clipHint, ClipHintDefault, ClipNoteMs);

        // Everything above is authored at 96 dpi; the form scales it. Custom painting scales itself (UiKit.Px).
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        ResumeLayout(false);

        EnableFileDrop(this); // files dropped anywhere on the window go to the phone
        Shown += MainForm_Shown;
        FormClosing += MainForm_FormClosing;
        SystemEvents.UserPreferenceChanged += SystemEvents_UserPreferenceChanged;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Native.UseDarkTitleBar(this, Palette.Current.IsDark);
    }

    // Windows' light/dark app mode, accent and High Contrast changes all arrive here; recolour in place.
    void SystemEvents_UserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color or
            UserPreferenceCategory.VisualStyle or UserPreferenceCategory.Accessibility)) return;
        try
        {
            if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(ApplyTheme));
        }
        catch (InvalidOperationException) { /* closing */ }
    }

    void ApplyTheme()
    {
        if (IsDisposed || !Palette.Refresh()) return;
        SuspendLayout();
        Theming.Reapply(this);
        StyleRevealLink();
        Native.UseDarkTitleBar(this, Palette.Current.IsDark);
        Native.UseExplorerTheme(_clipRows);
        ResumeLayout(true);
        Invalidate(true);
    }

    protected override void OnLoad(EventArgs e)
    {
        // Sized here, in real pixels: a 1080p screen at 150% only has ~720 logical px of height.
        var area = Screen.FromPoint(MousePosition).WorkingArea;
        MinimumSize = new Size(Math.Min(this.Px(800), area.Width), Math.Min(this.Px(560), area.Height));
        var width = Math.Min(this.Px(980), area.Width - this.Px(32));
        var height = Math.Min(this.Px(720), area.Height - this.Px(32));
        Size = new Size(Math.Max(width, MinimumSize.Width), Math.Max(height, MinimumSize.Height));
        CenterToScreen();
        base.OnLoad(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.UserPreferenceChanged -= SystemEvents_UserPreferenceChanged; // a static event: would keep the form alive
            _inboxTimer.Dispose();
            _inboxSoon.Dispose();
            _inboxWatcher?.Dispose();
            _copyTimer.Dispose();
            _inboxStatus.Dispose();
            _clipStatus.Dispose();
            _clipTimer.Dispose();
            _clipTips.Dispose();
        }
        base.Dispose(disposing); // disposes the child controls first, so nothing still points at the items below
        if (disposing)
        {
            _menu.Dispose();
            _rowSizer.Dispose();
            _qrBitmap?.Dispose();
            _qrBitmap = null;
        }
    }

    static Label NewLabel(string text, Font font, Tone tone) => new Label
    {
        Text = text,
        Font = font,
        AutoSize = true,
        UseMnemonic = false
    }.Fore(tone);

    #region Layout

    Control BuildHeader()
    {
        var title = NewLabel("Taildrop", UiFonts.Display, Tone.Text);
        title.Dock = DockStyle.Left;
        title.TextAlign = ContentAlignment.MiddleLeft;

        var subtitle = NewLabel("Your phone and this computer, privately over Tailscale", UiFonts.Small, Tone.Secondary);
        subtitle.AutoSize = false;
        subtitle.Dock = DockStyle.Fill;
        subtitle.TextAlign = ContentAlignment.BottomLeft;
        subtitle.Padding = new Padding(12, 0, 0, 10);

        var header = new Panel { Dock = DockStyle.Top, Height = 52 };
        header.Controls.Add(subtitle);
        header.Controls.Add(title);
        return header;
    }

    Control BuildConnectCard()
    {
        var card = new CardPanel { Dock = DockStyle.Left, Width = 340, Padding = new Padding(18) };

        var heading = NewLabel("Connect your phone", UiFonts.Heading, Tone.Text);
        heading.AutoSize = false;
        heading.Dock = DockStyle.Top;
        heading.Height = 28;
        heading.TextAlign = ContentAlignment.MiddleLeft;

        _statusLabel.AutoSize = false;
        _statusLabel.Dock = DockStyle.Fill;
        _statusLabel.TextAlign = ContentAlignment.MiddleLeft;
        _statusLabel.Padding = new Padding(6, 0, 0, 0);
        _statusDot.Dock = DockStyle.Left;
        var statusRow = new Panel { Dock = DockStyle.Top, Height = 26 };
        statusRow.Controls.Add(_statusLabel);
        statusRow.Controls.Add(_statusDot);

        _captionLabel.AutoSize = false;
        _captionLabel.Dock = DockStyle.Top;
        _captionLabel.Height = 24;
        _captionLabel.TextAlign = ContentAlignment.MiddleLeft;
        _captionLabel.Click += (_, _) => OpenHttpsSettings();

        _qrView.Dock = DockStyle.Fill;
        _qrView.Click += (_, _) => ShowQrDialog();

        _messageLabel.AutoSize = false;
        _messageLabel.Dock = DockStyle.Bottom;
        _messageLabel.Height = 52;
        _messageLabel.TextAlign = ContentAlignment.MiddleCenter;
        _messageLabel.Padding = new Padding(0, 4, 0, 4);
        _messageLabel.AutoEllipsis = true;

        _copyButton.Dock = DockStyle.Bottom;
        _copyButton.Enabled = false;
        _copyButton.Click += CopyButton_Click;

        // Fill first, then edge docks; the last one added is laid out first (heading topmost, Copy lowest).
        card.Controls.Add(_qrView);
        card.Controls.Add(_messageLabel);
        card.Controls.Add(_copyButton);
        card.Controls.Add(_captionLabel);
        card.Controls.Add(statusRow);
        card.Controls.Add(heading);
        return card;
    }

    Control BuildInboxPane()
    {
        var pane = new Panel { Dock = DockStyle.Fill };

        var title = NewLabel("Inbox", UiFonts.Heading, Tone.Text);
        title.Dock = DockStyle.Left;
        title.TextAlign = ContentAlignment.MiddleLeft;
        var hint = NewLabel("Double-click to open  ·  drag files out to Explorer", UiFonts.Small, Tone.Secondary);
        hint.AutoSize = false;
        hint.Dock = DockStyle.Fill;
        hint.TextAlign = ContentAlignment.MiddleRight;
        hint.AutoEllipsis = true;
        var headingRow = new Panel { Dock = DockStyle.Top, Height = 34 };
        headingRow.Controls.Add(hint);
        headingRow.Controls.Add(title);

        ConfigureList();
        var listCard = new CardPanel { Dock = DockStyle.Fill, Padding = new Padding(6) };
        _fileList.Dock = DockStyle.Fill;
        _emptyState.Dock = DockStyle.Fill;
        listCard.Controls.Add(_fileList);
        listCard.Controls.Add(_emptyState);

        var spacer = new Panel { Dock = DockStyle.Bottom, Height = 12 };

        var actions = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 46, WrapContents = false, FlowDirection = FlowDirection.LeftToRight };
        foreach (var button in new[] { _saveSelectedButton, _saveAllButton, _removeButton })
        {
            button.Margin = new Padding(0, 0, 8, 0);
            button.Enabled = false;
            actions.Controls.Add(button);
        }
        _saveSelectedButton.Click += async (_, _) => await SaveInboxItemsAsync(SelectedItems());
        _saveAllButton.Click += async (_, _) => await SaveInboxItemsAsync(_fileList.Items.Cast<ListViewItem>());
        _removeButton.Click += (_, _) => RemoveSelected();

        _resultLabel.Margin = new Padding(0, 6, 0, 0);
        _revealLink.Text = "Show in folder";
        _revealLink.LinkArea = new LinkArea(0, _revealLink.Text.Length); // the whole label is the link
        _revealLink.Font = UiFonts.Small;
        _revealLink.AutoSize = true;
        _revealLink.Margin = new Padding(6, 6, 0, 0);
        StyleRevealLink();
        _revealLink.LinkBehavior = LinkBehavior.HoverUnderline;
        _revealLink.UseMnemonic = false;
        _revealLink.Visible = false;
        _revealLink.LinkClicked += (_, _) => RevealInExplorer();
        var statusRow = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 28, WrapContents = false, FlowDirection = FlowDirection.LeftToRight };
        statusRow.Controls.Add(_resultLabel);
        statusRow.Controls.Add(_revealLink);

        var footer = NewLabel("Closing Taildrop permanently deletes anything left here.", UiFonts.Caption, Tone.Secondary);
        footer.AutoSize = false;
        footer.Dock = DockStyle.Bottom;
        footer.Height = 24;
        footer.TextAlign = ContentAlignment.MiddleLeft;

        // Fill first; bottom stack is laid out last-added-first (footer lowest, then status, actions, gap).
        pane.Controls.Add(listCard);
        pane.Controls.Add(spacer);
        pane.Controls.Add(actions);
        pane.Controls.Add(statusRow);
        pane.Controls.Add(footer);
        pane.Controls.Add(headingRow);
        pane.Controls.Add(BuildClipboardSection()); // the Share card; added last, so it sits above the inbox
        pane.Resize += (_, _) => LayoutClipboard();

        BuildMenu();
        return pane;
    }

    void StyleRevealLink()
    {
        var theme = Palette.Current;
        _revealLink.LinkColor = theme.IsHighContrast ? SystemColors.HotTrack : theme.AccentText;
        _revealLink.ActiveLinkColor = theme.IsHighContrast ? SystemColors.HotTrack : theme.AccentPressed;
        _revealLink.VisitedLinkColor = _revealLink.LinkColor;
    }

    void ConfigureList()
    {
        _fileList.View = View.Details;
        _fileList.FullRowSelect = true;
        _fileList.MultiSelect = true;
        _fileList.HideSelection = false;
        _fileList.GridLines = false;
        _fileList.BorderStyle = BorderStyle.None;
        _fileList.Back(t => t.Surface).Fore(t => t.Text);
        _fileList.Font = UiFonts.Body;
        _fileList.HeaderStyle = ColumnHeaderStyle.Nonclickable;
        _fileList.OwnerDraw = true;
        _fileList.LabelEdit = true;
        _fileList.SmallImageList = _rowSizer;
        _fileList.AccessibleName = "Inbox files";
        _fileList.Visible = false; // the empty state shows until the first file arrives
        _fileList.Columns.Add("Name", 300);
        _fileList.Columns.Add("Size", 90);
        _fileList.Columns.Add("Received", 110);

        _fileList.ItemDrag += FileList_ItemDrag;
        _fileList.SelectedIndexChanged += (_, _) => { if (!_rebuilding) UpdateActionStates(); };
        _fileList.MouseDoubleClick += FileList_MouseDoubleClick;
        _fileList.MouseDown += FileList_MouseDown;
        _fileList.KeyDown += FileList_KeyDown;
        _fileList.BeforeLabelEdit += FileList_BeforeLabelEdit;
        _fileList.AfterLabelEdit += FileList_AfterLabelEdit;
        _fileList.DrawColumnHeader += FileList_DrawColumnHeader;
        _fileList.DrawItem += FileList_DrawItem;
        _fileList.ClientSizeChanged += (_, _) => LayoutColumns();
        _fileList.GotFocus += (_, _) => _fileList.Invalidate();
        _fileList.LostFocus += (_, _) => _fileList.Invalidate();
        _fileList.ContextMenuStrip = _menu;
    }

    void BuildMenu()
    {
        _openItem.Font = UiFonts.BodyStrong;
        _openItem.Click += (_, _) => OpenItems(SelectedItems());
        _saveItem.Click += async (_, _) => await SaveInboxItemsAsync(SelectedItems());
        _renameItem.Click += (_, _) => BeginRename();
        _removeItem.Click += (_, _) => RemoveSelected();
        _menu.Items.AddRange(new ToolStripItem[] { _openItem, _saveItem, _renameItem, new ToolStripSeparator(), _removeItem });
        Theming.StyleMenu(_menu);
        _menu.Opening += (_, e) =>
        {
            if (_editing || _fileList.SelectedItems.Count == 0) e.Cancel = true; // Rename works on several files too, as in Explorer
        };
    }

    void LayoutColumns()
    {
        var total = _fileList.ClientSize.Width;
        if (total <= 0) return;
        var size = this.Px(90);
        var received = this.Px(110);
        _fileList.SetColumnWidths(Math.Max(this.Px(160), total - size - received), size, received);
    }

    #endregion

    #region Startup, shutdown, server

    async void MainForm_Shown(object? sender, EventArgs e)
    {
        try
        {
            _inboxPath = NewTemporaryInbox();
            await StartTaildropAsync();
            RefreshTemporaryInbox();
            WatchInbox();
            _inboxTimer.Start();
        }
        catch (Exception ex)
        {
            SetErrorState(ex.Message);
        }
    }

    async void MainForm_FormClosing(object? sender, FormClosingEventArgs e)
    {
        if (_cleanupStarted) return;
        _cleanupStarted = true;
        e.Cancel = true;
        _inboxTimer.Stop();
        _inboxSoon.Stop();
        if (_inboxWatcher is not null) _inboxWatcher.EnableRaisingEvents = false;
        _inboxStatus.Stop();
        _clipStatus.Stop();
        _clipTimer.Stop();
        try
        {
            if (!_saveTask.IsCompleted) ShowStatus("Finishing the save before closing…", Tone.Secondary);
            await _saveTask;
            await StopTaildropAsync();
        }
        catch { /* closing anyway */ }
        RemoveTemporaryInbox();
        Close();
    }

    /// <summary>Refreshes the list moments after anything in the inbox changes (a burst of events is one refresh).</summary>
    void WatchInbox()
    {
        if (_inboxPath is null) return;
        try
        {
            _inboxWatcher = new FileSystemWatcher(_inboxPath)
            {
                IncludeSubdirectories = false,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite,
                SynchronizingObject = this
            };
            void Soon() { if (!_inboxSoon.Enabled) _inboxSoon.Start(); }
            _inboxWatcher.Created += (_, _) => Soon();
            _inboxWatcher.Changed += (_, _) => Soon();
            _inboxWatcher.Deleted += (_, _) => Soon();
            _inboxWatcher.Renamed += (_, _) => Soon();
            _inboxWatcher.Error += (_, _) => Soon();   // too many changes at once: just look again
            _inboxWatcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            _inboxTimer.Interval = 400;   // can't watch: look often instead
        }
    }

    static string NewTemporaryInbox()
    {
        var path = Path.Combine(Path.GetTempPath(), "Taildrop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    void RemoveTemporaryInbox()
    {
        if (_inboxPath is null) return;
        var tempRoot = Path.GetFullPath(Path.GetTempPath());
        var candidate = Path.GetFullPath(_inboxPath);
        if (candidate.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileName(candidate).StartsWith("Taildrop-", StringComparison.Ordinal))
        {
            try { Directory.Delete(candidate, recursive: true); } catch { /* the watcher process will retry */ }
        }
        _inboxPath = null;
    }

    /// <summary>
    /// A second copy of Taildrop that deletes the temporary inbox once this one ends, however it ends. If it can't
    /// start (antivirus, say), the receiver still runs; the inbox is then only cleaned up on a normal close.
    /// </summary>
    void StartCleanupWatcher(int ownerPid)
    {
        if (_cleanupWatcherStarted || Environment.ProcessPath is not { } exePath) return;
        var startInfo = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        startInfo.ArgumentList.Add("--cleanup-watcher");
        startInfo.ArgumentList.Add(ownerPid.ToString());
        startInfo.ArgumentList.Add(_inboxPath!);
        try
        {
            using var watcher = Process.Start(startInfo);
            _cleanupWatcherStarted = watcher is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { /* see above */ }
    }

    async Task StartTaildropAsync()
    {
        _starting = true;
        try
        {
            SetStartingState();
            await StopTaildropAsync();

            var tailscale = Tailscale.FindExecutable();
            var status = tailscale is null ? null : await Tailscale.GetStatusAsync(tailscale);
            var tailscaleIp = status?.IPv4 ?? await Task.Run(TailscaleIPv4FromAdapters);
            if (tailscaleIp is null)
            {
                SetErrorState("Connect Tailscale on this computer, then click Try again.");
                return;
            }

            // With HTTPS certificates on in the tailnet, the receiver listens on this computer only and `tailscale
            // serve` publishes it at https://<this computer>.ts.net. Only a secure page may hand a file to the
            // phone's share sheet or put a picture on its clipboard. Otherwise it listens on the Tailscale address
            // over plain HTTP, as before, and the phone falls back to touch-and-hold and Download.
            try
            {
                if (tailscale is not null && status is { HttpsEnabled: true, DnsName: { } dnsName })
                {
                    _server = new TaildropServer(_inboxPath!);
                    _server.ClipsChanged += Server_ClipsChanged;
                    await _server.StartAsync(IPAddress.Loopback, 0);
                    _serve = await TailscaleServe.StartAsync(tailscale, dnsName, _server.Port);
                    if (_serve is null) await StopTaildropAsync();
                }
                if (_serve is null)
                {
                    _server = new TaildropServer(_inboxPath!);
                    _server.ClipsChanged += Server_ClipsChanged;
                    await _server.StartAsync(IPAddress.Parse(tailscaleIp), Port);
                }
            }
            catch (Exception ex)
            {
                await StopTaildropAsync();
                SetErrorState(_serve is null && ex.Message.Contains("already in use", StringComparison.OrdinalIgnoreCase)
                    ? $"Port {Port} is busy. Close any other program using it, then click Try again."
                    : $"The receiver could not start: {ex.Message}");
                return;
            }
            StartCleanupWatcher(Environment.ProcessId);

            if (_serve is { } serve)
            {
                _taildropUrl = serve.Url;
                serve.Stopped += () =>
                {
                    if (IsDisposed || !IsHandleCreated || _cleanupStarted) return;
                    try
                    {
                        BeginInvoke(async () =>
                        {
                            if (_serve != serve || _cleanupStarted) return;
                            await StopTaildropAsync();
                            SetErrorState("The secure Tailscale link stopped (was Tailscale restarted or logged out?). Click Try again.");
                        });
                    }
                    catch (InvalidOperationException) { /* the window is closing */ }
                };
                SetReadyState(_taildropUrl, secure: true);
                WarmUpSecureLink(serve);
            }
            else
            {
                _taildropUrl = $"http://{tailscaleIp}:{Port}";
                SetReadyState(_taildropUrl, secure: false);
            }
        }
        finally
        {
            _starting = false;
        }
    }

    /// <summary>The first visit to a new HTTPS name waits for its certificate; fetch it now, while nobody is waiting.</summary>
    async void WarmUpSecureLink(TailscaleServe serve)
    {
        _warmUp?.Cancel();
        var warmUp = _warmUp = new CancellationTokenSource();
        _captionLabel.Text = "Preparing the secure link…";
        var ready = await serve.WarmUpAsync(warmUp.Token);
        if (warmUp.IsCancellationRequested || _serve != serve) return;
        // If this computer can't reach its own name, the phone still can; the certificate then comes on its first visit.
        _captionLabel.Text = ready ? "Scan with your phone's camera" : "Scan with your phone (the first load can take a moment)";
    }

    async Task StopTaildropAsync()
    {
        _warmUp?.Cancel();
        _warmUp = null;
        if (_serve is not null)
        {
            await _serve.DisposeAsync();
            _serve = null;
        }
        if (_server is not null)
        {
            _server.ClipsChanged -= Server_ClipsChanged;
            try { await _server.StopAsync(); } catch { /* best effort */ }
            _server = null;
            RefreshClips(); // clips lived in the receiver's memory; they are gone with it
        }
        _taildropUrl = null;
        if (_inboxPath is not null && Directory.Exists(_inboxPath))
        {
            foreach (var file in Directory.EnumerateFiles(_inboxPath, FileNames.PartPrefix + "*.part"))
            {
                try { File.Delete(file); } catch { /* best effort */ }
            }
        }
    }

    #endregion

    #region Connect card state

    void SetStartingState()
    {
        _failed = false;
        _statusDot.Tone = Tone.Secondary;
        _statusDot.Halo = false;
        _statusLabel.Text = "Starting…";
        _statusLabel.Fore(Tone.Secondary);
        _captionLabel.Text = "";
        _captionLabel.Cursor = Cursors.Default;
        SetQr(null, "Starting…");
        _messageLabel.Font = UiFonts.Body;
        _messageLabel.Text = "Finding your Tailscale address…";
        _messageLabel.Fore(Tone.Secondary);
        _copyTimer.Stop();
        _copyButton.Text = "Copy link";
        _copyButton.Enabled = false;
        SetShareEnabled(false);
    }

    void SetReadyState(string url, bool secure)
    {
        _failed = false;
        _secure = secure;
        _statusDot.Tone = Tone.Accent;
        _statusDot.Halo = true;
        _statusLabel.Text = "Ready — keep this window open";
        _statusLabel.Fore(Tone.Accent);
        // Over plain HTTP everything works, but the phone can't Share or Copy files in one tap; say how to get that.
        _captionLabel.Text = secure ? "Scan with your phone's camera" : "One-tap Share: turn on HTTPS in Tailscale ›";
        _captionLabel.Cursor = secure ? Cursors.Default : Cursors.Hand;
        _captionLabel.Fore(secure ? Tone.Secondary : Tone.Accent);
        try
        {
            SetQr(CreateQrBitmap(url), "");
        }
        catch
        {
            SetQr(null, "QR code unavailable. Use the link below.");
        }
        _messageLabel.Font = UiFonts.BodyStrong;
        _messageLabel.Text = url;
        _messageLabel.Fore(Tone.Text);
        _copyButton.Text = "Copy link";
        _copyButton.Enabled = true;
        SetShareEnabled(true);
    }

    void SetErrorState(string message)
    {
        _failed = true;
        _statusDot.Tone = Tone.Danger;
        _statusDot.Halo = false;
        _statusLabel.Text = "Not running";
        _statusLabel.Fore(Tone.Danger);
        _captionLabel.Text = "";
        _captionLabel.Cursor = Cursors.Default;
        SetQr(null, "No QR code yet");
        _messageLabel.Font = UiFonts.Small;
        _messageLabel.Text = message;
        _messageLabel.Fore(Tone.Danger);
        _copyTimer.Stop();
        _copyButton.Text = "Try again";
        _copyButton.Enabled = true;
        SetShareEnabled(false);
    }

    void SetQr(Bitmap? bitmap, string placeholder)
    {
        _qrView.Image = bitmap;
        _qrView.Placeholder = placeholder;
        _qrBitmap?.Dispose();
        _qrBitmap = bitmap;
    }

    static Bitmap CreateQrBitmap(string url)
    {
        using var stream = new MemoryStream(QrCode.GeneratePng(url));
        using var source = Image.FromStream(stream);
        return new Bitmap(source); // detached copy: the stream can go away
    }

    async void CopyButton_Click(object? sender, EventArgs e)
    {
        if (_failed)
        {
            if (_starting || _inboxPath is null) return;
            try { await StartTaildropAsync(); }
            catch (Exception ex) { SetErrorState(ex.Message); }
            return;
        }

        if (_taildropUrl is null) return;
        try { Clipboard.SetText(_taildropUrl); }
        catch
        {
            ShowStatus("Could not reach the clipboard. Please try again.", Tone.Danger);
            return;
        }
        _copyButton.Text = "Copied";
        _copyTimer.Stop();
        _copyTimer.Start();
    }

    void ShowQrDialog()
    {
        if (_qrBitmap is null || _taildropUrl is null) return;
        // Its own copy: the link can stop (and the window's QR code be freed) while the dialog is open.
        using var image = new Bitmap(_qrBitmap);
        using var dialog = new QrDialog(image, _taildropUrl);
        dialog.ShowDialog(this);
    }

    #endregion

    #region Inline status

    /// <summary>One status line under the inbox actions: replaces modal "done" dialogs. With a path it adds a "Show in folder" link.</summary>
    void ShowStatus(string text, Tone tone, string? revealPath = null)
    {
        _inboxStatus.Show(revealPath is null ? text : text + "  ·", tone); // the link's left margin supplies the space after the dot
        _revealPath = revealPath;
        _revealLink.Visible = revealPath is not null;
    }

    void RevealInExplorer()
    {
        if (_revealPath is not { } path) return;
        try
        {
            // One Arguments string on purpose: ArgumentList would escape the quotes and break /select,.
            var arguments = File.Exists(path)
                ? $"/select,\"{path}\""
                : $"\"{Path.GetDirectoryName(path)}\"";
            using var explorer = Process.Start(new ProcessStartInfo("explorer.exe") { Arguments = arguments, UseShellExecute = false });
        }
        catch (Exception ex)
        {
            ShowStatus($"Could not open File Explorer: {ex.Message}", Tone.Danger);
        }
    }

    #endregion

    #region Tailscale discovery

    /// <summary>Over plain HTTP the caption under the QR code links to where HTTPS certificates are turned on (once per tailnet).</summary>
    void OpenHttpsSettings()
    {
        if (_failed || _secure || _taildropUrl is null) return;
        try { Process.Start(new ProcessStartInfo("https://login.tailscale.com/admin/dns") { UseShellExecute = true }); }
        catch (Exception ex) { ShowStatus($"Could not open the browser: {ex.Message}", Tone.Danger); return; }
        ShowStatus("Under HTTPS Certificates, click Enable HTTPS, then restart Taildrop.", Tone.Accent);
    }

    /// <summary>When the Tailscale CLI can't say: this computer's address in Tailscale's range (100.64.0.0/10).</summary>
    static string? TailscaleIPv4FromAdapters()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            foreach (var addrInfo in nic.GetIPProperties().UnicastAddresses)
            {
                if (addrInfo.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var bytes = addrInfo.Address.GetAddressBytes();
                if (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127) return addrInfo.Address.ToString();
            }
        }
        return null;
    }

    #endregion
}
