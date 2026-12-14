using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

namespace Taildrop.Core;

/// <summary>A link or some text on its way between the phone and the PC. Lives in memory only, until it is used.</summary>
/// <param name="From">"phone" or "computer": who sent it. The other side is the one that copies it.</param>
/// <param name="Url">The text as an absolute http(s) address when the whole clip is one link, otherwise null.</param>
public sealed record Clip(string Id, string Text, string From, DateTimeOffset Created, string? Url);

/// <summary>A clip (or a file for the phone) that was just used up, so the side that sent it can say what happened to it.</summary>
/// <param name="How">"copied", "opened" or "dismissed"; for files "downloaded", "shared", "copied", "done", "dismissed" or "missing".</param>
/// <param name="By">"phone" or "computer": who used it up.</param>
public sealed record ClipDone(string Id, string From, string How, string By, DateTimeOffset At);

/// <summary>
/// One-time clipboard between the phone and the PC. Each clip is shown on the side it was sent to and disappears
/// (everywhere) as soon as it is copied, opened or dismissed. Nothing is written to disk; closing the app forgets
/// everything.
///
///   GET    /api/clips?after={version}   current clips (and files for the phone, see TaildropServer.Outbox);
///                                        waits up to 25 s for a change when {version} is current
///   POST   /api/clips  {text}           phone sends a clip to the PC                  -> 201 clip
///   DELETE /api/clips/{id}?how=copied   phone used up a clip (copied|opened|dismissed) -> 200
///
/// State-changing calls require an <c>X-Taildrop</c> header. Every call must name this computer by address (or by
/// its Tailscale name) in Host, so a web page that re-points its own domain at this address can't read clips.
/// </summary>
public sealed partial class TaildropServer
{
    public const int MaxClipLength = 100_000;
    const int MaxClipBody = 1024 * 1024;
    const int MaxClips = 50;
    static readonly TimeSpan ClipWait = TimeSpan.FromSeconds(25);
    static readonly TimeSpan DoneMemory = TimeSpan.FromMinutes(2);
    static readonly Regex ClipIdPattern = new("^[a-f0-9]{32}$", RegexOptions.Compiled);
    static readonly HashSet<string> ClipEndings = new(StringComparer.Ordinal) { "copied", "opened", "dismissed" };

    readonly object _clipLock = new();
    readonly List<Clip> _clips = new();       // oldest first
    readonly List<ClipDone> _clipsDone = new();
    long _clipVersion = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); // differs per run, so a phone never mistakes a restarted PC for the old one
    TaskCompletionSource _clipsChanged = NewSignal();
    CancellationTokenSource _stopping = new(); // ends waiting long polls so the server can stop at once

    sealed class ClipPost
    {
        public string? Text { get; set; }
    }

    static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Raised on a server thread whenever a clip, or a file for the phone, is added or used up.</summary>
    public event Action? ClipsChanged;

    /// <summary>Clips waiting to be used, newest first.</summary>
    public IReadOnlyList<Clip> Clips
    {
        get { lock (_clipLock) return _clips.AsEnumerable().Reverse().ToList(); }
    }

    /// <summary>Clips and files for the phone used up in the last couple of minutes, newest first.</summary>
    public IReadOnlyList<ClipDone> RecentlyDoneClips
    {
        get { lock (_clipLock) { PruneDone(); return _clipsDone.AsEnumerable().Reverse().ToList(); } }
    }

    /// <summary>The desktop sends text (usually its clipboard) to the phone.</summary>
    /// <exception cref="ArgumentException">Empty, or longer than <see cref="MaxClipLength"/>.</exception>
    /// <exception cref="InvalidOperationException">Too many clips are already waiting.</exception>
    public Clip SendClipToPhone(string text) => AddClip(text, "computer");

    /// <summary>The desktop used up a clip. Returns false when it was already gone.</summary>
    public bool FinishClip(string id, string how) => RemoveClip(id, how, "computer");

    Clip AddClip(string text, string from)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("Nothing to send.");
        if (text.Length > MaxClipLength) throw new ArgumentException($"Too long to send (over {MaxClipLength:N0} characters).");

        var clip = new Clip(Guid.NewGuid().ToString("N"), text, from, DateTimeOffset.UtcNow, AsLink(text));
        lock (_clipLock)
        {
            if (_clips.Count >= MaxClips) throw new InvalidOperationException("Too many waiting. Copy or dismiss a few first.");
            _clips.Add(clip);
            Signal();
        }
        RaiseClipsChanged();
        return clip;
    }

    bool RemoveClip(string id, string how, string by)
    {
        if (!ClipEndings.Contains(how)) how = "dismissed";
        lock (_clipLock)
        {
            var index = _clips.FindIndex(clip => clip.Id == id);
            if (index < 0) return false;
            var clip = _clips[index];
            _clips.RemoveAt(index);
            PruneDone();
            _clipsDone.Add(new ClipDone(clip.Id, clip.From, how, by, DateTimeOffset.UtcNow));
            Signal();
        }
        RaiseClipsChanged();
        return true;
    }

    void RaiseClipsChanged()
    {
        try { ClipsChanged?.Invoke(); }
        catch (Exception error) { Console.Error.WriteLine(error); } // a UI hiccup must not fail the phone's request
    }

    /// <summary>Under <see cref="_clipLock"/>: bumps the version and wakes every waiting request.</summary>
    void Signal()
    {
        _clipVersion++;
        var previous = _clipsChanged;
        _clipsChanged = NewSignal();
        previous.TrySetResult();
    }

    void PruneDone()
    {
        var cutoff = DateTimeOffset.UtcNow - DoneMemory;
        _clipsDone.RemoveAll(done => done.At < cutoff);
        if (_clipsDone.Count > MaxClips) _clipsDone.RemoveRange(0, _clipsDone.Count - MaxClips);
    }

    /// <summary>The address when the whole text is a single http(s) link, so both sides can offer "Open".</summary>
    public static string? AsLink(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0 || trimmed.Length > 8000 || trimmed.Any(char.IsWhiteSpace)) return null;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
        if (string.IsNullOrEmpty(uri.Host)) return null;
        return uri.AbsoluteUri;
    }

    async Task ClipsAsync(HttpContext context, string rest)
    {
        var req = context.Request;
        var res = context.Response;

        if (!IsOwnHost(req.Host.Host))
        {
            await JsonAsync(res, 403, new { error = "Open Taildrop by this computer's address." });
            return;
        }

        if (rest is "" or "/")
        {
            if (req.Method == "GET") { await ListClipsAsync(context); return; }
            if (req.Method == "POST") { await PostClipAsync(context); return; }
            await JsonAsync(res, 405, new { error = "Method not allowed" });
            return;
        }

        var id = rest.TrimStart('/');
        if (!ClipIdPattern.IsMatch(id))
        {
            await JsonAsync(res, 404, new { error = "Not found" });
            return;
        }
        if (req.Method != "DELETE")
        {
            await JsonAsync(res, 405, new { error = "Method not allowed" });
            return;
        }
        if (req.Headers["X-Taildrop"].Count == 0)
        {
            await JsonAsync(res, 403, new { error = "Missing X-Taildrop header" });
            return;
        }
        var found = RemoveClip(id, req.Query["how"].ToString(), "phone");
        await JsonAsync(res, found ? 200 : 404, found ? new { ok = true } : new { error = "Already gone" });
    }

    async Task ListClipsAsync(HttpContext context)
    {
        Task changed;
        long version;
        lock (_clipLock)
        {
            version = _clipVersion;
            changed = _clipsChanged.Task;
        }

        // Long poll: a client that already has the current version waits here until something changes.
        if (long.TryParse(context.Request.Query["after"], out var after) && after == version)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, _stopping.Token);
            wait.CancelAfter(ClipWait);
            try { await changed.WaitAsync(wait.Token); }
            catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested) { /* timed out or stopping: answer as is */ }
        }

        object body;
        lock (_clipLock)
        {
            PruneDone();
            body = new
            {
                version = _clipVersion,
                clips = _clips.AsEnumerable().Reverse().Select(ClipJson).ToList(),
                files = _offers.AsEnumerable().Reverse().Select(offer => FileJson(offer.File)).ToList(),
                done = _clipsDone.Select(done => new { done.Id, done.From, done.How, done.By }).ToList()
            };
        }
        await JsonAsync(context.Response, 200, body);
    }

    async Task PostClipAsync(HttpContext context)
    {
        var req = context.Request;
        var res = context.Response;
        if (req.Headers["X-Taildrop"].Count == 0)
        {
            await JsonAsync(res, 403, new { error = "Missing X-Taildrop header" });
            return;
        }
        if (req.ContentLength > MaxClipBody)
        {
            await JsonAsync(res, 413, new { error = $"Too long to send (over {MaxClipLength:N0} characters)." });
            return;
        }

        ClipPost? post;
        try
        {
            using var limited = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await req.Body.ReadAsync(buffer, context.RequestAborted)) > 0)
            {
                if (limited.Length + read > MaxClipBody)
                {
                    await JsonAsync(res, 413, new { error = $"Too long to send (over {MaxClipLength:N0} characters)." });
                    return;
                }
                limited.Write(buffer, 0, read);
            }
            limited.Position = 0;
            post = await JsonSerializer.DeserializeAsync<ClipPost>(limited, JsonOptions, context.RequestAborted);
        }
        catch (JsonException)
        {
            await JsonAsync(res, 400, new { error = "Invalid request" });
            return;
        }

        try
        {
            var clip = AddClip(post?.Text ?? "", "phone");
            await JsonAsync(res, 201, ClipJson(clip));
        }
        catch (ArgumentException error)
        {
            await JsonAsync(res, error.Message.StartsWith("Too long", StringComparison.Ordinal) ? 413 : 400, new { error = error.Message });
        }
        catch (InvalidOperationException error)
        {
            await JsonAsync(res, 429, new { error = error.Message });
        }
    }

    /// <summary>The phone's view of a clip; <c>created</c> is Unix milliseconds (Safari can't parse 7-digit ISO fractions).</summary>
    static object ClipJson(Clip clip) => new { clip.Id, clip.Text, clip.From, Created = clip.Created.ToUnixTimeMilliseconds(), clip.Url };

    /// <summary>
    /// True for an IP address, a single-label name (MagicDNS short name, localhost) or a *.ts.net name: names an
    /// outside web page can't point at this computer. Anything else is a DNS-rebinding attempt.
    /// </summary>
    internal static bool IsOwnHost(string host)
    {
        if (string.IsNullOrEmpty(host)) return false;
        var bare = host.Trim('[', ']').TrimEnd('.');
        if (IPAddress.TryParse(bare, out _)) return true;
        if (!bare.Contains('.')) return true;
        return bare.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase);
    }
}
