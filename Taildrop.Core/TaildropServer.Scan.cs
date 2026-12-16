using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Taildrop.Core.Scanning;

namespace Taildrop.Core;

/// <summary>
/// Document scanning endpoints. The phone uploads a photo; the PC finds the page, flattens it and drops the
/// finished JPEG into the inbox. The original photo stays in a hidden per-scan folder so the phone can
/// re-render the same file with a corrected outline, another filter or a rotation, or retake it.
///
///   POST   /api/scan                 raw photo body (X-Scan-Filter optional)  -> 201 scan
///   PUT    /api/scan/{id}            {outline?, filter?, rotate?}             -> 200 scan (file replaced)
///   DELETE /api/scan/{id}            removes the scan and its inbox file      -> 200
///   GET    /api/scan/{id}/preview    ~900 px JPEG of the result
///   GET    /api/scan/{id}/source     ~1600 px JPEG of the photo (EXIF applied) the outline's coordinates refer to
///
/// State-changing calls require an <c>X-Taildrop</c> header, which no cross-site form or simple request can send.
/// Pages of a multi-page PDF go through the same endpoints; see TaildropServer.Pdf.cs.
/// </summary>
public sealed partial class TaildropServer
{
    const long MaxScanPhotoSize = 64L * 1024 * 1024;
    const long MaxScanUpdateSize = 64L * 1024;
    const int MaxScanSessions = 30;

    sealed class ScanSession
    {
        public required string Id { get; init; }
        public required string Directory { get; init; }
        public required DateTime Created { get; init; }
        public string FileName { get; set; } = "";
        public ScanOutline Outline { get; set; } = new();
        public ScanFilter Filter { get; set; }
        public int Rotate { get; set; }
        public int Version { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public long Size { get; set; }
        /// <summary>Set when this scan is a page of a multi-page PDF rather than its own JPEG.</summary>
        public PdfSession? Pdf { get; init; }
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public string OriginalPath => Path.Combine(Directory, "original.jpg");
        public string SourcePath => Path.Combine(Directory, "source.jpg");
        public string PreviewPath => Path.Combine(Directory, "preview.jpg");
    }

    sealed class ScanUpdate
    {
        public ScanOutline? Outline { get; set; }
        public string? Filter { get; set; }
        public int? Rotate { get; set; }
    }

    readonly ConcurrentDictionary<string, ScanSession> _scans = new(StringComparer.Ordinal);

    static readonly Lazy<bool> ScanEngineAvailable = new(() =>
    {
        try
        {
            using var probe = new OpenCvSharp.Mat(2, 2, OpenCvSharp.MatType.CV_8UC3);
            return true;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("Document scanning unavailable: " + error.Message);
            return false;
        }
    });

    /// <summary>False when the native OpenCV library could not be loaded (the phone then offers plain file sending only).</summary>
    public static bool ScanAvailable => ScanEngineAvailable.Value;

    /// <summary>The desktop UI renamed an inbox file; keep the scan that produced it pointing at the new name.</summary>
    public void OnInboxFileRenamed(string oldName, string newName) => OnInboxFilesRenamed(new[] { (oldName, newName) });

    /// <summary>
    /// The desktop UI renamed several inbox files at once. Applied as one change, so files that traded names
    /// ("Trip (1)" and "Trip (2)") each keep their own scan.
    /// </summary>
    public void OnInboxFilesRenamed(IEnumerable<(string OldName, string NewName)> renames)
    {
        var newNames = renames.ToDictionary(r => r.OldName, r => r.NewName, StringComparer.Ordinal);
        foreach (var session in _scans.Values)
            if (newNames.TryGetValue(session.FileName, out var newName)) session.FileName = newName;
        foreach (var pdf in _pdfs.Values)
            if (newNames.TryGetValue(pdf.FileName, out var newName)) pdf.FileName = newName;
    }

    /// <summary>The desktop UI deleted an inbox file; drop the scan session (and its stored photo) behind it.</summary>
    public void OnInboxFileRemoved(string name)
    {
        foreach (var session in _scans.Values.Where(s => string.Equals(s.FileName, name, StringComparison.Ordinal)).ToList())
            DiscardScan(session);
        foreach (var pdf in _pdfs.Values.Where(p => string.Equals(p.FileName, name, StringComparison.Ordinal)).ToList())
            DiscardPdf(pdf);
    }

    async Task ScanAsync(HttpContext context, string rest)
    {
        var req = context.Request;
        var res = context.Response;
        var parts = rest.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (!ScanAvailable)
            throw new UploadException(503, "Scanning isn't available on this computer. You can still send photos and files.");

        if (req.Method is "POST" or "PUT" or "DELETE" && !req.Headers.ContainsKey("X-Taildrop"))
            throw new UploadException(400, "Missing X-Taildrop header");

        if (parts.Length == 0 && req.Method == "POST")
        {
            await CreateScanAsync(context);
            return;
        }

        if (parts.Length is 1 or 2 && IdPattern.IsMatch(parts[0]))
        {
            if (!_scans.TryGetValue(parts[0], out var session))
                throw new UploadException(404, "That scan is no longer available");

            switch (parts.Length, req.Method)
            {
                case (1, "PUT"):
                    await UpdateScanAsync(context, session);
                    return;
                case (1, "DELETE") when session.Pdf is { } pdf:
                    await RemovePdfPageAsync(context, session, pdf);
                    return;
                case (1, "DELETE"):
                    await DiscardScanAsync(session, deleteInboxFile: true);
                    await JsonAsync(res, 200, new { ok = true });
                    return;
                case (2, "GET") when parts[1] == "preview":
                    await SendImageAsync(context, session.PreviewPath);
                    return;
                case (2, "GET") when parts[1] == "source":
                    await SendImageAsync(context, session.SourcePath);
                    return;
            }
        }

        throw new UploadException(404, "Not found");
    }

    async Task CreateScanAsync(HttpContext context)
    {
        var ct = context.RequestAborted;
        var filter = ParseFilter(context.Request.Headers["X-Scan-Filter"].ToString(), ScanFilter.Auto);
        var pdfTarget = context.Request.Headers["X-Scan-Pdf"].ToString();
        if (pdfTarget.Length > 0)
        {
            await CreatePdfPageAsync(context, filter, pdfTarget);
            return;
        }

        var data = await ReadBodyAsync(context.Request, MaxScanPhotoSize, "That photo is larger than 64 MB", ct);

        using var photo = ScanPipeline.Decode(data);
        var outline = await Task.Run(() => ScanPipeline.Detect(photo), ct);
        var render = await ScanPipeline.RenderAsync(photo, outline, filter, null, ct);   // turned so the text is upright
        var source = ScanPipeline.EncodeSource(photo);

        var id = Guid.NewGuid().ToString("N");
        var session = new ScanSession
        {
            Id = id,
            Directory = Path.Combine(_inboxDir, ".scans", id),
            Created = DateTime.UtcNow,
            Outline = outline,
            Filter = filter,
            Rotate = render.Rotate
        };

        try
        {
            Directory.CreateDirectory(session.Directory);
            await File.WriteAllBytesAsync(session.OriginalPath, data, ct);
            await File.WriteAllBytesAsync(session.SourcePath, source, ct);
            await File.WriteAllBytesAsync(session.PreviewPath, render.Preview, ct);
            session.FileName = await WriteNewInboxFileAsync(ScanFileStem(DateTime.Now) + ".jpg", render.Jpeg, ct);
        }
        catch
        {
            try { Directory.Delete(session.Directory, recursive: true); } catch { /* best effort */ }
            throw;
        }

        ApplyRender(session, render);
        _scans[id] = session;
        EvictOldScans();
        await JsonAsync(context.Response, 201, DescribeScan(session));
    }

    async Task UpdateScanAsync(HttpContext context, ScanSession session)
    {
        var ct = context.RequestAborted;
        var body = await ReadBodyAsync(context.Request, MaxScanUpdateSize, "That request is too large", ct);
        ScanUpdate? update;
        try { update = JsonSerializer.Deserialize<ScanUpdate>(body, JsonOptions); }
        catch (JsonException) { throw new UploadException(400, "That request isn't valid"); }
        if (update is null) throw new UploadException(400, "That request isn't valid");

        await session.Gate.WaitAsync(ct);
        try
        {
            StillThere(session);

            var outline = session.Outline;
            if (update.Outline is not null)
                outline = ScanOutline.Sanitize(update.Outline) ?? throw new UploadException(400, "That outline isn't valid");
            var filter = update.Filter is null ? session.Filter : ParseFilter(update.Filter, session.Filter, strict: true);
            var rotate = update.Rotate ?? session.Rotate;
            if (rotate is not (0 or 90 or 180 or 270)) throw new UploadException(400, "Rotation must be 0, 90, 180 or 270");

            byte[] original;
            try { original = await File.ReadAllBytesAsync(session.OriginalPath, ct); }
            catch (IOException) { throw new UploadException(404, "That scan is no longer available"); }

            using var photo = ScanPipeline.Decode(original);
            // The preview changes only once the file did, so a refused save (file open on the PC) shows the old page.
            if (session.Pdf is { } pdf)
            {
                var page = await ScanPipeline.RenderPdfPageAsync(photo, outline, filter, rotate, ct);
                StillThere(session);
                await ReplacePdfPageAsync(pdf, session.Id, page.Page, ct);
                await File.WriteAllBytesAsync(session.PreviewPath, page.Preview, CancellationToken.None);
                ApplyRender(session, page.Page);
            }
            else
            {
                var render = await ScanPipeline.RenderAsync(photo, outline, filter, rotate, ct);
                StillThere(session);
                session.FileName = await ReplaceInboxFileAsync(session.FileName, ScanFileStem(DateTime.Now) + ".jpg", render.Jpeg, ct);
                await File.WriteAllBytesAsync(session.PreviewPath, render.Preview, CancellationToken.None);
                ApplyRender(session, render);
            }

            session.Outline = outline;
            session.Filter = filter;
            session.Rotate = rotate;
            session.Version++;
        }
        finally
        {
            session.Gate.Release();
        }

        await JsonAsync(context.Response, 200, DescribeScan(session));
    }

    static void ApplyRender(ScanSession session, ScanRender render)
    {
        session.Width = render.Width;
        session.Height = render.Height;
        session.Size = render.Jpeg.Length;
    }

    static object DescribeScan(ScanSession session) => new
    {
        id = session.Id,
        name = session.Pdf?.FileName ?? session.FileName,
        width = session.Width,
        height = session.Height,
        size = session.Size,
        confident = session.Outline.Confident,
        filter = FilterName(session.Filter),
        rotate = session.Rotate,
        version = session.Version,
        outline = session.Outline,
        previewUrl = $"/api/scan/{session.Id}/preview?v={session.Version}",
        sourceUrl = $"/api/scan/{session.Id}/source",
        pdf = session.Pdf is null ? null : DescribePdf(session.Pdf, session.Id)
    };

    static async Task SendImageAsync(HttpContext context, string path)
    {
        byte[] bytes;
        try { bytes = await File.ReadAllBytesAsync(path, context.RequestAborted); }
        catch (IOException) { throw new UploadException(404, "That scan is no longer available"); }

        var res = context.Response;
        res.StatusCode = 200;
        res.ContentType = "image/jpeg";
        res.ContentLength = bytes.Length;
        // Scans are private: don't let the phone's browser keep copies around.
        res.Headers.CacheControl = "no-store";
        await res.Body.WriteAsync(bytes, context.RequestAborted);
    }

    /// <summary>"Scan 2026-10-02 at 14.31.05", the name of a scan file before its extension.</summary>
    static string ScanFileStem(DateTime time) => string.Create(CultureInfo.InvariantCulture, $"Scan {time:yyyy-MM-dd} at {time:HH.mm.ss}");

    /// <summary>Writes a brand-new scan file into the inbox under <paramref name="wanted"/> (made unique) and returns its name.</summary>
    async Task<string> WriteNewInboxFileAsync(string wanted, byte[] data, CancellationToken ct)
    {
        using var body = new MemoryStream(data, writable: false);
        return (await SaveToInboxAsync(wanted, body, ct)).Name;
    }

    /// <summary>
    /// Replaces a scan's inbox file in place and returns its name. If the PC user already removed it, the scan
    /// comes back as a new file (named <paramref name="wanted"/>) rather than being silently lost.
    /// </summary>
    async Task<string> ReplaceInboxFileAsync(string fileName, string wanted, byte[] data, CancellationToken ct)
    {
        var existing = fileName.Length > 0 ? SafeInboxPath(fileName) : null;
        if (existing is null || !File.Exists(existing))
            return await WriteNewInboxFileAsync(wanted, data, ct);

        var temp = TempPartPath();
        try
        {
            await File.WriteAllBytesAsync(temp, data, ct);
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temp, existing, overwrite: true);
                    return fileName;
                }
                catch (IOException) when (attempt < 4)
                {
                    await Task.Delay(150, ct); // briefly held open by Explorer's preview, antivirus, ...
                }
                catch (IOException)
                {
                    throw new UploadException(409, "That file is open on the computer. Close it and try again.");
                }
            }
        }
        finally
        {
            try { File.Delete(temp); } catch { /* already moved, or best effort */ }
        }
    }

    /// <summary>For an edit: the scan was discarded meanwhile (its file deleted on the PC, say), so nothing is written.</summary>
    void StillThere(ScanSession session)
    {
        if (!_scans.ContainsKey(session.Id)) throw new UploadException(404, "That scan is no longer available");
    }

    /// <summary>Forgets a scan at once; its files go once any edit in progress has finished.</summary>
    void DiscardScan(ScanSession session, bool deleteInboxFile = false) => _ = DiscardScanAsync(session, deleteInboxFile);

    async Task DiscardScanAsync(ScanSession session, bool deleteInboxFile = false)
    {
        _scans.TryRemove(session.Id, out _);
        await session.Gate.WaitAsync();
        try { DeleteScanFiles(session, deleteInboxFile); }
        finally { session.Gate.Release(); }
    }

    /// <summary>The caller holds the scan's gate (or nobody else can have it).</summary>
    void DeleteScanFiles(ScanSession session, bool deleteInboxFile)
    {
        if (deleteInboxFile && session.FileName.Length > 0)
        {
            try { File.Delete(SafeInboxPath(session.FileName)); } catch { /* best effort */ }
        }
        try { Directory.Delete(session.Directory, recursive: true); } catch { /* best effort */ }
    }

    /// <summary>
    /// Keeps disk use bounded: only the most recent single-page scans stay editable. Pages of a PDF are kept as
    /// long as their PDF is (see <see cref="EvictOldPdfs"/>), so a long PDF never loses its first pages.
    /// </summary>
    void EvictOldScans()
    {
        var singles = _scans.Values.Where(s => s.Pdf is null).OrderBy(s => s.Created).ToList();
        foreach (var oldest in singles.Take(Math.Max(0, singles.Count - MaxScanSessions)))
            DiscardScan(oldest);
    }

    static async Task<byte[]> ReadBodyAsync(HttpRequest req, long maxBytes, string tooLargeMessage, CancellationToken ct)
    {
        var length = req.ContentLength;
        if (length is > 0 && length > maxBytes) throw new UploadException(413, tooLargeMessage);

        if (length is > 0)
        {
            var exact = new byte[length.Value];
            try { await req.Body.ReadExactlyAsync(exact, ct); }
            catch (EndOfStreamException) { throw new UploadException(400, "The upload was cut short"); }
            return exact;
        }

        using var stream = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = await req.Body.ReadAsync(buffer, ct)) > 0)
        {
            if (stream.Length + read > maxBytes) throw new UploadException(413, tooLargeMessage);
            stream.Write(buffer, 0, read);
        }
        return stream.ToArray();
    }

    static ScanFilter ParseFilter(string? text, ScanFilter fallback, bool strict = false) => text?.Trim().ToLowerInvariant() switch
    {
        null or "" => fallback,
        "auto" => ScanFilter.Auto,
        "gray" or "grey" => ScanFilter.Gray,
        "bw" => ScanFilter.BlackWhite,
        "original" => ScanFilter.Original,
        _ when strict => throw new UploadException(400, "Unknown filter"),
        _ => fallback
    };

    static string FilterName(ScanFilter filter) => filter switch
    {
        ScanFilter.Gray => "gray",
        ScanFilter.BlackWhite => "bw",
        ScanFilter.Original => "original",
        _ => "auto"
    };
}
