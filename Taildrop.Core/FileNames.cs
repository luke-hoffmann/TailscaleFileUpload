using System.Text.RegularExpressions;

namespace Taildrop.Core;

/// <summary>
/// Safe inbox file names, the same for files from the phone and names typed on the PC: no path characters or "..", no
/// Windows device names, no trailing dots or spaces (Windows drops them, so two names could collide), not the
/// prefix of an upload still in flight, and at most <see cref="MaxLength"/> characters with the extension kept.
/// <see cref="Clean"/> of a cleaned name gives the same name back, and so does it for <see cref="Numbered"/>'s.
/// </summary>
public static class FileNames
{
    public const int MaxLength = 180;
    /// <summary>Hidden temporary files of uploads in flight start with this.</summary>
    public const string PartPrefix = ".taildrop-";

    const int MaxExtensionLength = 16;
    static readonly char[] Invalid = "<>:\"/\\|?*".ToCharArray();
    static readonly Regex DotRun = new(@"\.\.+", RegexOptions.Compiled);
    static readonly HashSet<string> DeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>A safe version of <paramref name="name"/>, or "" when nothing usable is left.</summary>
    public static string Clean(string name)
    {
        var cleaned = new string(name.Select(c => c < ' ' || Array.IndexOf(Invalid, c) >= 0 ? '_' : c).ToArray());
        cleaned = DotRun.Replace(cleaned, "_").Trim();   // no "..", even inside a name
        if (cleaned.StartsWith(PartPrefix, StringComparison.Ordinal) || DeviceNames.Contains(cleaned.Split('.')[0].TrimEnd(' ')))
            cleaned = "_" + cleaned;
        return Fit(cleaned, "").TrimEnd('.', ' ');
    }

    /// <summary>"Trip (2).jpg" for "Trip.jpg" and 2: still clean, still within <see cref="MaxLength"/>.</summary>
    public static string Numbered(string cleanName, int number)
    {
        var (stem, extension) = Split(cleanName);
        return Fit(stem, $" ({number}){extension}");
    }

    /// <summary>Cuts the part before the extension (or the whole name, for a long or missing one) so it fits.</summary>
    static string Fit(string name, string ending)
    {
        var (stem, extension) = ending.Length > 0 ? (name, ending) : Split(name);
        var room = MaxLength - extension.Length;
        if (stem.Length <= room) return stem + extension;
        return stem[..room].TrimEnd('.', ' ') + extension;
    }

    /// <summary>Name and extension; a dot file (".env") or an over-long "extension" counts as all name.</summary>
    static (string Stem, string Extension) Split(string name)
    {
        var extension = Path.GetExtension(name);
        return extension.Length == 0 || extension.Length == name.Length || extension.Length > MaxExtensionLength
            ? (name, "")
            : (name[..^extension.Length], extension);
    }
}
