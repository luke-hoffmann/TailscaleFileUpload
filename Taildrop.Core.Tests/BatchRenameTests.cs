using Xunit;

namespace Taildrop.Core.Tests;

public sealed class BatchRenameTests : IDisposable
{
    readonly string _folder = Directory.CreateTempSubdirectory("taildrop-rename-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    void Create(string name, string content) => File.WriteAllText(Path.Combine(_folder, name), content);
    string Content(string name) => File.ReadAllText(Path.Combine(_folder, name));
    IEnumerable<string> Listing() => Directory.EnumerateFileSystemEntries(_folder).Select(p => Path.GetFileName(p)).Order(StringComparer.Ordinal);

    [Fact]
    public void NumbersInListOrder_KeepsEachExtension_SkipsNamesOtherFilesHave()
    {
        var names = BatchRename.NumberedNames("Trip", new[] { "a.jpg", "b.png", "c.jpg", "notes" }, new[] { "Trip (2).png", "trip (4).JPG" });
        // (2) is taken for .png only; (4) is taken for .jpg, compared ignoring case as Windows does.
        Assert.Equal(new[] { "Trip (1).jpg", "Trip (3).png", "Trip (5).jpg", "Trip (6)" }, names);
    }

    [Fact]
    public void RenamesTheSelectedFiles_LeavesTheRestAlone()
    {
        Create("Trip (1).png", "already first");
        Create("IMG_0042.JPG", "photo");
        Create("Lease.pdf", "lease");
        Create("Trip (2).pdf", "not selected");
        Directory.CreateDirectory(Path.Combine(_folder, ".scans"));

        var changes = BatchRename.RenameNumbered(_folder, new[] { "Trip (1).png", "IMG_0042.JPG", "Lease.pdf" }, "Trip");

        Assert.Equal(new[] { ("IMG_0042.JPG", "Trip (2).JPG"), ("Lease.pdf", "Trip (3).pdf") }, changes);
        Assert.Equal(new[] { ".scans", "Trip (1).png", "Trip (2).JPG", "Trip (2).pdf", "Trip (3).pdf" }, Listing());
        Assert.Equal("already first", Content("Trip (1).png"));
        Assert.Equal("photo", Content("Trip (2).JPG"));
        Assert.Equal("lease", Content("Trip (3).pdf"));
        Assert.Equal("not selected", Content("Trip (2).pdf"));
    }

    [Fact]
    public void FilesCanTradeNames()
    {
        Create("Trip (2).jpg", "second");
        Create("Trip (1).jpg", "first");

        var changes = BatchRename.RenameNumbered(_folder, new[] { "Trip (2).jpg", "Trip (1).jpg" }, "Trip");

        Assert.Equal(new[] { ("Trip (2).jpg", "Trip (1).jpg"), ("Trip (1).jpg", "Trip (2).jpg") }, changes);
        Assert.Equal(new[] { "Trip (1).jpg", "Trip (2).jpg" }, Listing());
        Assert.Equal("second", Content("Trip (1).jpg"));
        Assert.Equal("first", Content("Trip (2).jpg"));
    }

    [Fact]
    public void AllOrNothing_WhenOneFileCannotBeRenamed()
    {
        Create("a.jpg", "a");
        Create("b.jpg", "b");

        Assert.Throws<FileNotFoundException>(() => BatchRename.RenameNumbered(_folder, new[] { "a.jpg", "b.jpg", "gone.jpg" }, "Trip"));

        Assert.Equal(new[] { "a.jpg", "b.jpg" }, Listing()); // no temporary files left behind either
        Assert.Equal("a", Content("a.jpg"));
        Assert.Equal("b", Content("b.jpg"));
    }

    [Fact]
    public void NothingToDo_WhenTheNamesAlreadyFit()
    {
        Create("Trip (1).jpg", "x");
        Assert.Empty(BatchRename.RenameNumbered(_folder, new[] { "Trip (1).jpg" }, "Trip"));
        Assert.Equal(new[] { "Trip (1).jpg" }, Listing());
    }
}
