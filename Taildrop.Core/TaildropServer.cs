using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Taildrop.Core.Scanning;

namespace Taildrop.Core;

/// <summary>A request the server turns down; the message is shown to the phone as is.</summary>
sealed class UploadException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

public sealed partial class TaildropServer : IAsyncDisposable
{
    const long MaxFileSize = 5L * 1024 * 1024 * 1024;
    const string MaxFileSizeText = "5 GB";
    static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    /// <summary>Scan, clip and offer ids: 32 lowercase hex digits (a GUID "N").</summary>
    static readonly Regex IdPattern = new("^[a-f0-9]{32}$", RegexOptions.Compiled);

    readonly string _inboxDir;
    /// <summary>Names handed to uploads still being written; Windows names ignore case, so these do too.</summary>
    readonly HashSet<string> _reservedNames = new(StringComparer.OrdinalIgnoreCase);
    WebApplication? _app;

    public TaildropServer(string inboxDir)
    {
        _inboxDir = inboxDir;
    }

    public async Task StartAsync(IPAddress address, int port)
    {
        DeleteStaleScanFolders();

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options =>
        {
            options.Listen(address, port);
            options.Limits.MaxRequestBodySize = null;
        });

        _app = builder.Build();
        _app.Use(HandleRequestAsync);
        if (_stopping.IsCancellationRequested) _stopping = new CancellationTokenSource();

        await _app.StartAsync();
        var bound = _app.Urls.Select(url => new Uri(url.Replace("*", "localhost").Replace("+", "localhost"))).FirstOrDefault();
        Port = bound?.Port ?? port;
    }

    /// <summary>Scans are remembered in memory only: photos an earlier run kept for editing can never be used again.</summary>
    void DeleteStaleScanFolders()
    {
        try
        {
            foreach (var folder in Directory.EnumerateDirectories(Path.Combine(_inboxDir, ".scans")))
                if (!_scans.ContainsKey(Path.GetFileName(folder)))
                    try { Directory.Delete(folder, recursive: true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* in use; next time */ }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { /* no scans yet */ }
    }

    /// <summary>The port the server listens on (useful after starting on port 0, "any free port").</summary>
    public int Port { get; private set; }

    public async Task StopAsync()
    {
        if (_app is null) return;
        _stopping.Cancel(); // waiting clip requests answer now instead of holding up the shutdown
        await _app.StopAsync();
        await _app.DisposeAsync();
        _app = null;
        ForgetOffers(); // files offered to the phone end with the receiver, like clips
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
    }

    async Task HandleRequestAsync(HttpContext context, Func<Task> next)
    {
        var req = context.Request;
        var res = context.Response;
        SetSecurityHeaders(res);
        try
        {
            // DNS rebinding: a web page elsewhere could point its own name at this computer. Every API call must
            // come by an address that can only mean this computer.
            if (req.Path.StartsWithSegments("/api") && !IsOwnHost(req.Host.Host))
            {
                await JsonAsync(res, 403, new { error = "Open Taildrop by this computer's address." });
                return;
            }
            if (req.Method == "GET" && req.Path == "/api/health")
            {
                await JsonAsync(res, 200, new { ready = true, scan = ScanAvailable });
                return;
            }
            if (req.Method == "POST" && req.Path == "/api/upload")
            {
                await UploadAsync(context);
                return;
            }
            if (req.Method == "POST" && req.Path == "/api/share")
            {
                await ShareAsync(context);
                return;
            }
            if (req.Path.StartsWithSegments("/api/scan", out var scanRest))
            {
                await ScanAsync(context, scanRest.Value ?? "");
                return;
            }
            if (req.Path.StartsWithSegments("/api/clips", out var clipsRest))
            {
                await ClipsAsync(context, clipsRest.Value ?? "");
                return;
            }
            if (req.Path.StartsWithSegments("/api/outbox", out var outboxRest))
            {
                await OutboxAsync(context, outboxRest.Value ?? "");
                return;
            }
            if (req.Path.StartsWithSegments("/api"))
            {
                await JsonAsync(res, 404, new { error = "Not found" });
                return;
            }
            if (req.Method != "GET" && req.Method != "HEAD")
            {
                await JsonAsync(res, 405, new { error = "Method not allowed" });
                return;
            }
            await ServeStaticAsync(context);
        }
        catch (Exception error) when (error is UploadException or ScanException)
        {
            var status = error is UploadException upload ? upload.StatusCode : ((ScanException)error).StatusCode;
            if (!res.HasStarted) await JsonAsync(res, status, new { error = error.Message });
            else context.Abort();
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Console.Error.WriteLine(error);
            if (!res.HasStarted) await JsonAsync(res, 500, new { error = "Upload failed" });
            else context.Abort();
        }
    }

    async Task UploadAsync(HttpContext context)
    {
        var req = context.Request;
        var res = context.Response;

        var rawName = DecodeHeader(req.Headers["X-File-Name"]);
        if (string.IsNullOrEmpty(rawName))
        {
            await JsonAsync(res, 400, new { error = "Missing file name" });
            return;
        }

        if (req.ContentLength > MaxFileSize)
        {
            await JsonAsync(res, 413, new { error = $"File exceeds {MaxFileSizeText} limit" });
            return;
        }

        var (name, size) = await SaveToInboxAsync(rawName, req.Body, context.RequestAborted);
        await JsonAsync(res, 201, new { name, size });
    }

    /// <summary>
    /// Streams one file into the inbox under a safe name that never overwrites anything (same-named files get
    /// "(1)", "(2)", ...). It only appears under that name once complete; until then it is a hidden .part file.
    /// </summary>
    async Task<(string Name, long Size)> SaveToInboxAsync(string rawName, Stream body, CancellationToken ct)
    {
        var name = ReserveAvailableName(SanitizeName(rawName));
        try
        {
            var finalPath = SafeInboxPath(name);
            var tempPath = TempPartPath();
            long received = 0;
            try
            {
                // Errors reading the body mean the upload broke off; errors writing are the PC's disk, and say so.
                await using (var fileStream = OnDisk(() => new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, useAsync: true)))
                {
                    var buffer = new byte[1024 * 1024];
                    int read;
                    while ((read = await body.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
                    {
                        received += read;
                        if (received > MaxFileSize)
                            throw new UploadException(413, $"File exceeds {MaxFileSizeText} limit");
                        try { await fileStream.WriteAsync(buffer.AsMemory(0, read), ct); }
                        catch (IOException error) { throw DiskError(error); }
                    }
                    try { await fileStream.FlushAsync(ct); }
                    catch (IOException error) { throw DiskError(error); }
                }
                OnDisk(() => { File.Move(tempPath, finalPath); return 0; });
                return (name, received);
            }
            catch
            {
                try { File.Delete(tempPath); } catch { /* best effort */ }
                throw;
            }
        }
        finally
        {
            ReleaseName(name);
        }
    }

    static UploadException DiskError(IOException error) => new(500, $"The computer couldn't save the file: {error.Message}");

    static T OnDisk<T>(Func<T> action)
    {
        try { return action(); }
        catch (IOException error) { throw DiskError(error); }
    }

    string TempPartPath() => Path.Combine(_inboxDir, $"{FileNames.PartPrefix}{Guid.NewGuid():N}.part");

    async Task ServeStaticAsync(HttpContext context)
    {
        var req = context.Request;
        var res = context.Response;
        var requested = req.Path == "/" ? "index.html" : req.Path.ToString().TrimStart('/');
        if (!StaticAssets.TryGet(requested, out var bytes, out var contentType, out var etag))
        {
            await JsonAsync(res, 404, new { error = "Not found" });
            return;
        }
        res.ContentType = contentType;
        res.Headers.CacheControl = "no-cache";
        res.Headers.ETag = etag;
        if (req.Headers.IfNoneMatch.ToString().Contains(etag, StringComparison.Ordinal))
        {
            res.StatusCode = 304;
            return;
        }
        res.StatusCode = 200;
        res.ContentLength = bytes.Length;
        if (req.Method == "HEAD") return;
        await res.Body.WriteAsync(bytes, context.RequestAborted);
    }

    /// <summary>A safe inbox name for whatever the phone sent (never empty).</summary>
    static string SanitizeName(string name)
    {
        var cleaned = FileNames.Clean(name);
        return cleaned.Length > 0 ? cleaned : $"upload-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
    }

    /// <summary>The full path of an inbox file, refusing any name that isn't already safe.</summary>
    string SafeInboxPath(string name)
    {
        if (name.Length == 0 || name != FileNames.Clean(name)) throw new UploadException(400, "Invalid file name");
        var path = Path.GetFullPath(Path.Combine(_inboxDir, name));
        if (!path.StartsWith(_inboxDir + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new UploadException(400, "Invalid file name");
        return path;
    }

    /// <summary>
    /// <paramref name="name"/>, or "name (1)", "name (2)", ... when taken by a file or by another upload in flight;
    /// held for the caller until <see cref="ReleaseName"/>.
    /// </summary>
    string ReserveAvailableName(string name)
    {
        lock (_reservedNames)
        {
            for (var i = 0; i < 10000; i++)
            {
                var candidate = i == 0 ? name : FileNames.Numbered(name, i);
                if (_reservedNames.Contains(candidate)) continue;
                var path = Path.Combine(_inboxDir, candidate);
                if (File.Exists(path) || Directory.Exists(path)) continue;
                _reservedNames.Add(candidate);
                return candidate;
            }
            var fallback = FileNames.Numbered(name, Random.Shared.Next(10000, int.MaxValue));
            _reservedNames.Add(fallback);
            return fallback;
        }
    }

    void ReleaseName(string name)
    {
        lock (_reservedNames) _reservedNames.Remove(name);
    }

    static void SetSecurityHeaders(HttpResponse res)
    {
        res.Headers["X-Content-Type-Options"] = "nosniff";
        res.Headers["X-Frame-Options"] = "DENY";
        res.Headers["Referrer-Policy"] = "no-referrer";
        res.Headers["Content-Security-Policy"] = "default-src 'self'; img-src 'self' data: blob:; style-src 'self'; script-src 'self'; connect-src 'self'";
    }

    static async Task JsonAsync(HttpResponse res, int status, object body)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(body, JsonOptions);
        res.StatusCode = status;
        res.ContentType = "application/json; charset=utf-8";
        res.ContentLength = data.Length;
        res.Headers.CacheControl = "no-store";
        await res.Body.WriteAsync(data);
    }

    static string DecodeHeader(Microsoft.Extensions.Primitives.StringValues value)
    {
        if (value.Count != 1 || value[0] is null) return "";
        try { return Uri.UnescapeDataString(value[0]!); }
        catch { return ""; }
    }
}
