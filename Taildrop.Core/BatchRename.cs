namespace Taildrop.Core;

/// <summary>
/// Renames several inbox files at once the way File Explorer does: select them, press F2, type one name, and they
/// become "Trip (1).jpg", "Trip (2).png", "Trip (3).jpg" in the order they are listed, each keeping its own extension.
/// </summary>
public static class BatchRename
{
    /// <summary>
    /// The new names for <paramref name="names"/>, in the same order: "<paramref name="baseName"/> (n)" plus each one's
    /// own extension, counting up from 1. A number whose name another file already has (<paramref name="otherNames"/>,
    /// compared ignoring case, as Windows does) is skipped, so nothing is ever overwritten.
    /// </summary>
    public static IReadOnlyList<string> NumberedNames(string baseName, IReadOnlyList<string> names, IEnumerable<string> otherNames)
    {
        var taken = new HashSet<string>(otherNames, StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(names.Count);
        var number = 1;
        foreach (var name in names)
        {
            var extension = Path.GetExtension(name);
            string candidate;
            while (!taken.Add(candidate = $"{baseName} ({number}){extension}")) number++;
            result.Add(candidate);
            number++;
        }
        return result;
    }

    /// <summary>
    /// Renames the files <paramref name="names"/> (in list order) in <paramref name="folder"/> to their
    /// <see cref="NumberedNames"/>. All or nothing: if one can't be renamed (it is open in another program, say), the
    /// ones already renamed get their old names back and the error is thrown. Returns the old and new name of every
    /// file whose name changed.
    /// </summary>
    public static IReadOnlyList<(string OldName, string NewName)> RenameNumbered(string folder, IReadOnlyList<string> names, string baseName)
    {
        var renaming = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        if (renaming.Count != names.Count) throw new ArgumentException("Each file can be listed only once", nameof(names));

        var others = Directory.EnumerateFileSystemEntries(folder)
            .Select(path => Path.GetFileName(path))
            .Where(name => !renaming.Contains(name));
        var changes = names.Zip(NumberedNames(baseName, names, others), (oldName, newName) => (OldName: oldName, NewName: newName))
            .Where(change => !string.Equals(change.OldName, change.NewName, StringComparison.Ordinal))
            .ToList();
        if (changes.Count == 0) return changes;

        // In two steps, through hidden temporary names, so files can trade names ("Trip (2)" becoming "Trip (1)" while
        // "Trip (1)" becomes "Trip (2)").
        var done = new Stack<(string From, string To)>();
        void Move(string from, string to)
        {
            File.Move(from, to);
            done.Push((from, to));
        }
        try
        {
            var temporary = changes.Select(_ => Path.Combine(folder, $".taildrop-rename-{Guid.NewGuid():N}.part")).ToList();
            for (var i = 0; i < changes.Count; i++) Move(Path.Combine(folder, changes[i].OldName), temporary[i]);
            for (var i = 0; i < changes.Count; i++) Move(temporary[i], Path.Combine(folder, changes[i].NewName));
        }
        catch
        {
            while (done.Count > 0)
            {
                var (from, to) = done.Pop();
                PutBack(to, from);
            }
            throw;
        }
        return changes;
    }

    /// <summary>
    /// Undoes one move. If the old name was taken in the meantime (a file arriving from the phone), the file gets the
    /// next free "name (n)" instead, so it never stays hidden under a temporary name.
    /// </summary>
    static void PutBack(string current, string original)
    {
        var folder = Path.GetDirectoryName(original)!;
        var stem = Path.GetFileNameWithoutExtension(original);
        var extension = Path.GetExtension(original);
        for (var n = 0; n < 1000; n++)
        {
            var target = n == 0 ? original : Path.Combine(folder, $"{stem} ({n}){extension}");
            try
            {
                File.Move(current, target);
                return;
            }
            catch (IOException) when (File.Exists(current) && (File.Exists(target) || Directory.Exists(target)))
            {
                // taken: try the next number
            }
            catch
            {
                return; // best effort; the original error is the one reported
            }
        }
    }
}
