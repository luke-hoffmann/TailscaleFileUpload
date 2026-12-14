using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Net.Http.Headers;

namespace Taildrop.Core;

/// <summary>A file the PC is offering to the phone. Shown on the phone until it is downloaded or dismissed.</summary>
/// <param name="IsPicture">A photo or image the phone's browser can show, so the phone page previews it.</param>
public sealed record PhoneFile(string Id, string Name, long Size, DateTimeOffset Created, bool IsPicture);

/// <summary>
/// Files from the PC to the phone, the other way round from the inbox. The PC offers a file; the phone page shows it
/// (and only then: with nothing offered, the phone page looks exactly as before). Like clips, every file is one-time:
/// once the phone has downloaded all of it, or either side dismisses it, it disappears from both screens.
///
/// A file picked on the PC is read from where it is, never copied; data with no file of its own (a picture on the
/// clipboard) is written to a hidden ".outbox" folder in the temporary inbox and deleted when it is done.
///
///   (the clip long poll, GET /api/clips, also lists these files under "files")
///   GET    /api/outbox/{id}           the file, as a download; finishing it uses the file up -> 200 bytes
///   GET    /api/outbox/{id}/preview   a picture to show on the page (pictures only)        -> 200 image
///   GET    /api/outbox/{id}/data      the file for the page itself to Share or Copy; does not use it up -> 200 bytes
///   DELETE /api/outbox/{id}?how=shared  phone is done with it (shared|copied|done|dismissed) -> 200
///
/// Share and Copy are the main path on a secure (HTTPS) page: the page fetches /data, hands the file to the phone's
/// share sheet or clipboard, then says how it went. Download is the fallback where a browser can do neither.
///
/// Same safety rules as clips: the Host check on every call, X-Taildrop on DELETE and /data, and ids nobody can guess.
/// </summary>
public sealed partial class TaildropServer
{
    const int MaxPhoneFiles = 50;
    const long MaxPreviewBytes = 40L * 1024 * 1024;
    const long MaxDataBytes = 512L * 1024 * 1024;
    static readonly HashSet<string> PictureExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".heic", ".heif", ".avif", ".bmp"
    };
    // Types a browser could run as a page; always sent as plain bytes (they are downloads anyway).
    static readonly HashSet<string> ActiveTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "text/html", "application/xhtml+xml", "image/svg+xml", "text/xml", "application/xml", "text/javascript", "application/javascript"
    };
    static readonly FileExtensionContentTypeProvider ContentTypes = new();
    static readonly Dictionary<string, string> PictureTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".heic"] = "image/heic", [".heif"] = "image/heif", [".avif"] = "image/avif", [".webp"] = "image/webp"
    };

    /// <summary>A file on offer and where its bytes are. <paramref name="Owned"/> files were written by Taildrop and are deleted when done.</summary>
    sealed record Offer(PhoneFile File, string Path, bool Owned);

    readonly List<Offer> _offers = new(); // oldest first; guarded by _clipLock, and versioned with the clips

    string OutboxDir => Path.Combine(_inboxDir, ".outbox");

    /// <summary>Files waiting for the phone, newest first.</summary>
    public IReadOnlyList<PhoneFile> FilesForPhone
    {
        get { lock (_clipLock) return _offers.Select(offer => offer.File).Reverse().ToList(); }
    }

    /// <summary>Offers a file on this PC to the phone. The file is read from where it is when the phone downloads it.</summary>
    /// <exception cref="ArgumentException">Not a file (missing, or a folder).</exception>
    /// <exception cref="InvalidOperationException">Too many files are already waiting.</exception>
    public PhoneFile SendFileToPhone(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
            throw new ArgumentException(Directory.Exists(path) ? "Folders can't be sent. Pick the files inside." : "That file isn't there any more.");
        return AddOffer(info.Name, info.FullName, info.Length, owned: false);
    }

    /// <summary>Offers some bytes with no file of their own (a picture from the clipboard) to the phone, under <paramref name="name"/>.</summary>
    /// <exception cref="ArgumentException">Empty or too large.</exception>
    /// <exception cref="InvalidOperationException">Too many files are already waiting.</exception>
    public PhoneFile SendDataToPhone(string name, ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) throw new ArgumentException("Nothing to send.");
        if (data.Length > MaxDataBytes) throw new ArgumentException("Too large to send from the clipboard. Save it as a file first.");
        Directory.CreateDirectory(OutboxDir);
        var path = Path.Combine(OutboxDir, Guid.NewGuid().ToString("N"));
        File.WriteAllBytes(path, data.ToArray());
        try
        {
            return AddOffer(SanitizeName(name), path, data.Length, owned: true);
        }
        catch
        {
            TryDeleteFile(path);
            throw;
        }
    }

    /// <summary>The desktop took a file back before the phone got it. Returns false when it was already gone.</summary>
    public bool FinishFile(string id) => RemoveOffer(id, "dismissed", "computer");

    PhoneFile AddOffer(string name, string path, long size, bool owned)
    {
        var file = new PhoneFile(Guid.NewGuid().ToString("N"), name, size, DateTimeOffset.UtcNow,
            PictureExtensions.Contains(Path.GetExtension(name)));
        lock (_clipLock)
        {
            if (_offers.Count >= MaxPhoneFiles) throw new InvalidOperationException("Too many files waiting. Let your phone download or dismiss a few first.");
            _offers.Add(new Offer(file, path, owned));
            Signal();
        }
        RaiseClipsChanged();
        return file;
    }

    /// <param name="how">"downloaded", "shared" (handed to an app through the phone's share sheet), "copied" (put on the
    /// phone's clipboard), "done" (used in place, e.g. copied with touch and hold), "dismissed" or "missing" (the file
    /// left this PC before the phone got it).</param>
    bool RemoveOffer(string id, string how, string by)
    {
        Offer offer;
        lock (_clipLock)
        {
            var index = _offers.FindIndex(o => o.File.Id == id);
            if (index < 0) return false;
            offer = _offers[index];
            _offers.RemoveAt(index);
            PruneDone();
            _clipsDone.Add(new ClipDone(id, "computer", how, by, DateTimeOffset.UtcNow));
            Signal();
        }
        if (offer.Owned) TryDeleteFile(offer.Path);
        RaiseClipsChanged();
        return true;
    }

    /// <summary>On stop: nothing stays on offer, and files Taildrop wrote for the phone are deleted.</summary>
    void ForgetOffers()
    {
        List<Offer> offers;
        lock (_clipLock)
        {
            offers = _offers.ToList();
            _offers.Clear();
            Signal();
        }
        foreach (var offer in offers.Where(o => o.Owned)) TryDeleteFile(offer.Path);
        try { if (Directory.Exists(OutboxDir)) Directory.Delete(OutboxDir, recursive: true); } catch { /* the cleanup watcher removes the inbox anyway */ }
    }

    static void TryDeleteFile(string path)
    {
        try { File.Delete(path); } catch { /* best effort; the inbox folder goes when Taildrop closes */ }
    }

    /// <summary>The phone's view of a file; <c>created</c> is Unix milliseconds, like clips.</summary>
    static object FileJson(PhoneFile file) => new { file.Id, file.Name, file.Size, Created = file.Created.ToUnixTimeMilliseconds(), file.IsPicture };

    async Task OutboxAsync(HttpContext context, string rest)
    {
        var req = context.Request;
        var res = context.Response;

        if (!IsOwnHost(req.Host.Host))
        {
            await JsonAsync(res, 403, new { error = "Open Taildrop by this computer's address." });
            return;
        }

        var parts = rest.Trim('/').Split('/');
        var view = parts.Length == 1 ? OfferView.Download
            : parts.Length == 2 && parts[1] == "preview" ? OfferView.Preview
            : parts.Length == 2 && parts[1] == "data" ? OfferView.Data
            : (OfferView?)null;
        if (view is null || !ClipIdPattern.IsMatch(parts[0]))
        {
            await JsonAsync(res, 404, new { error = "Not found" });
            return;
        }
        var id = parts[0];

        // Deleting, and fetching the bytes for the page's own Share and Copy, are only for Taildrop's page (a custom
        // header is something a link or a form on another site can't add).
        if ((req.Method == "DELETE" || view == OfferView.Data) && req.Headers["X-Taildrop"].Count == 0)
        {
            await JsonAsync(res, 403, new { error = "Missing X-Taildrop header" });
            return;
        }
        if (req.Method == "DELETE" && view == OfferView.Download)
        {
            var asked = req.Query["how"].ToString();
            var how = asked is "shared" or "copied" or "done" ? asked : "dismissed";
            var found = RemoveOffer(id, how, "phone");
            await JsonAsync(res, found ? 200 : 404, found ? new { ok = true } : new { error = "Already gone" });
            return;
        }
        if (!HttpMethods.IsGet(req.Method) && !HttpMethods.IsHead(req.Method))
        {
            await JsonAsync(res, 405, new { error = "Method not allowed" });
            return;
        }

        Offer? offer;
        lock (_clipLock) offer = _offers.FirstOrDefault(o => o.File.Id == id);
        if (offer is null || (view == OfferView.Preview && (!offer.File.IsPicture || offer.File.Size > MaxPreviewBytes)))
        {
            await JsonAsync(res, 404, new { error = "This file is no longer waiting for you." });
            return;
        }
        await SendOfferAsync(context, offer, view.Value);
    }

    /// <summary>How the phone asked for a file: to keep (a download uses it up), to look at, or to Share or Copy.</summary>
    enum OfferView { Download, Preview, Data }

    async Task SendOfferAsync(HttpContext context, Offer offer, OfferView view)
    {
        var res = context.Response;
        FileStream stream;
        try
        {
            stream = new FileStream(offer.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, useAsync: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            RemoveOffer(offer.File.Id, "missing", "computer");
            await JsonAsync(res, 410, new { error = "That file was moved or deleted on your PC." });
            return;
        }

        await using (stream)
        {
            res.StatusCode = 200;
            res.ContentType = ContentTypeOf(offer.File.Name);
            res.ContentLength = stream.Length;
            res.Headers.CacheControl = "no-store"; // nothing is kept on the phone unless the user saves it
            var disposition = new ContentDispositionHeaderValue(view == OfferView.Preview ? "inline" : "attachment");
            disposition.SetHttpFileName(offer.File.Name);
            res.Headers.ContentDisposition = disposition.ToString();
            if (HttpMethods.IsHead(context.Request.Method)) return;

            try
            {
                await stream.CopyToAsync(res.Body, 64 * 1024, context.RequestAborted);
                await res.Body.FlushAsync(context.RequestAborted);
            }
            catch (Exception error) when (error is OperationCanceledException or IOException)
            {
                context.Abort(); // the phone stopped the download (or the file changed under it): it stays on offer
                return;
            }
        }

        // A preview is only a look, and the page says itself when it has shared or copied a file; a whole download is
        // the phone taking the file.
        if (view == OfferView.Download) RemoveOffer(offer.File.Id, "downloaded", "phone");
    }

    static string ContentTypeOf(string name)
    {
        if (PictureTypes.TryGetValue(Path.GetExtension(name), out var picture)) return picture;
        if (!ContentTypes.TryGetContentType(name, out var type)) return "application/octet-stream";
        return ActiveTypes.Contains(type) ? "application/octet-stream" : type;
    }
}
