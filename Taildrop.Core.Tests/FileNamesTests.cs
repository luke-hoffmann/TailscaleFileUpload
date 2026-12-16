using Xunit;

namespace Taildrop.Core.Tests;

public class FileNamesTests
{
    [Theory]
    [InlineData("IMG_0042.JPG", "IMG_0042.JPG")]
    [InlineData("../../evil.txt", "____evil.txt")]
    [InlineData("a:b|c?.pdf", "a_b_c_.pdf")]
    [InlineData("  notes.txt. ", "notes.txt")]
    [InlineData("CON.txt", "_CON.txt")]
    [InlineData("lpt1", "_lpt1")]
    [InlineData(".taildrop-x.part", "_.taildrop-x.part")]
    [InlineData("...", "_")]
    [InlineData(" . ", "")]
    [InlineData("", "")]
    public void Clean_MakesSafeNames(string name, string expected) => Assert.Equal(expected, FileNames.Clean(name));

    [Fact]
    public void LongNames_AreCut_BeforeTheExtension()
    {
        var cleaned = FileNames.Clean(new string('a', 300) + ".heic");
        Assert.Equal(FileNames.MaxLength, cleaned.Length);
        Assert.EndsWith("a.heic", cleaned);
    }

    [Theory]
    [InlineData("Trip.jpg", 2, "Trip (2).jpg")]
    [InlineData(".env", 1, ".env (1)")]
    [InlineData("archive.tar.gz", 3, "archive.tar (3).gz")]
    public void Numbered_PutsTheNumberBeforeTheExtension(string name, int number, string expected) =>
        Assert.Equal(expected, FileNames.Numbered(name, number));

    [Theory]
    [InlineData("photo.jpg")]
    [InlineData(".env")]
    [InlineData("CON.txt")]
    [InlineData("a b .  c.pdf")]
    [InlineData("x.averyveryverylongextension")]
    public void CleanNames_StayClean_EvenNumbered(string name)
    {
        foreach (var raw in new[] { name, new string('n', 200) + name })
        {
            var clean = FileNames.Clean(raw);
            Assert.Equal(clean, FileNames.Clean(clean));
            for (var i = 1; i < 12000; i *= 7)
            {
                var numbered = FileNames.Numbered(clean, i);
                Assert.Equal(numbered, FileNames.Clean(numbered));
                Assert.True(numbered.Length <= FileNames.MaxLength);
            }
        }
    }
}
