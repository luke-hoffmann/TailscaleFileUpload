using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace Taildrop.Core;

/// <summary>
/// "Share to Taildrop" from other apps. A web page can't be in the iPhone's Share menu, but an iOS Shortcut can:
/// it posts whatever was shared here as a form, one or more files per request.
///
///   POST /api/share   multipart/form-data with file fields, X-Taildrop header   -> 201 { files: [{ name, size }] }
///
/// Like the scan endpoints it needs the X-Taildrop header, which no cross-site form can send, so other web pages
/// open on the phone can't drop files into the inbox.
/// </summary>
public sealed partial class TaildropServer
{
    async Task ShareAsync(HttpContext context)
    {
        var req = context.Request;
        var ct = context.RequestAborted;
        if (!req.Headers.ContainsKey("X-Taildrop"))
            throw new UploadException(400, "Missing X-Taildrop header. In the shortcut, add the header X-Taildrop with the value 1.");
        if (!MediaTypeHeaderValue.TryParse(req.ContentType, out var type)
            || !string.Equals(type.MediaType.Value, "multipart/form-data", StringComparison.OrdinalIgnoreCase))
            throw new UploadException(415, "Send the files as a form: in the shortcut, set Request Body to Form with a File field.");
        var boundary = HeaderUtilities.RemoveQuotes(type.Boundary).Value;
        if (string.IsNullOrEmpty(boundary) || boundary.Length > 200)
            throw new UploadException(400, "That form isn't valid");

        var reader = new MultipartReader(boundary, req.Body);
        var saved = new List<object>();
        MultipartSection? section;
        try
        {
            while ((section = await reader.ReadNextSectionAsync(ct)) is not null)
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)) continue;
                var fileName = HeaderUtilities.RemoveQuotes(disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName).Value;
                // Plain text fields are skipped; a file sent without a name gets one.
                var isFile = !string.IsNullOrEmpty(fileName)
                             || (section.ContentType is { Length: > 0 } partType && !partType.StartsWith("text/plain", StringComparison.OrdinalIgnoreCase));
                if (!isFile) continue;
                if (string.IsNullOrWhiteSpace(fileName)) fileName = SharedFileName(section.ContentType);

                var (name, size) = await SaveToInboxAsync(fileName, section.Body, ct);
                saved.Add(new { name, size });
            }
        }
        catch (InvalidDataException)
        {
            throw new UploadException(400, "That form isn't valid");
        }
        catch (IOException) when (!ct.IsCancellationRequested)
        {
            throw new UploadException(400, "The upload was cut short");
        }

        if (saved.Count == 0)
            throw new UploadException(400, "Nothing was shared: the form had no files. In the shortcut, make the form field a File.");
        await JsonAsync(context.Response, 201, new { files = saved });
    }

    /// <summary>"Shared 2026-12-06 at 14.31.05.jpg" for a file that arrived without a name.</summary>
    static string SharedFileName(string? contentType)
    {
        var now = DateTime.Now;
        var extension = contentType?.Split(';')[0].Trim().ToLowerInvariant() switch
        {
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "image/heic" => ".heic",
            "image/gif" => ".gif",
            "application/pdf" => ".pdf",
            "video/quicktime" => ".mov",
            "video/mp4" => ".mp4",
            _ => ""
        };
        return string.Create(CultureInfo.InvariantCulture, $"Shared {now:yyyy-MM-dd} at {now:HH.mm.ss}{extension}");
    }
}
