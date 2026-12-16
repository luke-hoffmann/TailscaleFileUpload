using System.Diagnostics;
using OpenCvSharp;
using Taildrop.Core.Scanning;
using Xunit;
using Xunit.Abstractions;

namespace Taildrop.Core.Tests;

/// <summary>
/// Turning scanned pages so their text is upright. The pages here are drawn with OpenCV's Hershey fonts, which the
/// orientation model never saw in training (it was trained on TrueType print and handwriting fonts), including two
/// handwriting-like script fonts.
/// </summary>
public class OrientationTests
{
    readonly ITestOutputHelper _output;
    public OrientationTests(ITestOutputHelper output) => _output = output;

    static readonly string[] Words = ("the quick brown fox jumps over a lazy dog invoice total amount due payment date account balance "
        + "probability expected value rate minutes average arrival exponential memoryless answer checked P(X<2) = 0.4231 "
        + "Monday January 2026 Street Suite page notes homework chapter 7 problem 3b let x = 12 then y = 3x + 4").Split(' ');

    /// <summary>An upright page of text lines in one Hershey font, like a letter, a receipt or notes.</summary>
    internal static Mat TextPage(HersheyFonts font, int seed, int width = 1700, int height = 2200, double scale = 1.4, int lines = 22)
    {
        var random = new Random(seed);
        var page = new Mat(height, width, MatType.CV_8UC3, new Scalar(238, 240, 242));
        var lineHeight = (int)(46 * scale);
        var y = (int)(height * 0.08);
        for (var i = 0; i < lines && y < height * 0.92; i++, y += lineHeight)
        {
            var x = (int)(width * 0.08) + (random.NextDouble() < 0.25 ? (int)(60 * scale) : 0);
            var text = string.Join(' ', Enumerable.Range(0, random.Next(3, 10)).Select(_ => Words[random.Next(Words.Length)]));
            while (text.Contains(' ') && Cv2.GetTextSize(text, font, scale, 2, out _).Width > width * 0.84 - x)
                text = text[..text.LastIndexOf(' ')];
            Cv2.PutText(page, text, new Point(x, y), font, scale, new Scalar(40, 35, 30), 2, LineTypes.AntiAlias);
        }
        Cv2.GaussianBlur(page, page, new Size(3, 3), 0.8);
        return page;
    }

    static Mat Turned(Mat page, int clockwise)
    {
        var turned = page.Clone();
        if (clockwise == 90) Cv2.Rotate(page, turned, RotateFlags.Rotate90Clockwise);
        if (clockwise == 180) Cv2.Rotate(page, turned, RotateFlags.Rotate180);
        if (clockwise == 270) Cv2.Rotate(page, turned, RotateFlags.Rotate90Counterclockwise);
        return turned;
    }

    public static IEnumerable<object[]> Fonts() => new[]
    {
        HersheyFonts.HersheySimplex, HersheyFonts.HersheyDuplex, HersheyFonts.HersheyComplex, HersheyFonts.HersheyTriplex,
        HersheyFonts.HersheyComplex | HersheyFonts.Italic, HersheyFonts.HersheyScriptSimplex, HersheyFonts.HersheyScriptComplex
    }.Select(font => new object[] { font });

    [Theory]
    [MemberData(nameof(Fonts))]
    public void TextPage_TurnedAnyWay_ComesBackUpright(HersheyFonts font)
    {
        using var page = TextPage(font, seed: (int)font);
        foreach (var turnedBy in new[] { 0, 90, 180, 270 })
        {
            using var turned = Turned(page, turnedBy);
            var result = PageOrientation.Analyze(turned);
            _output.WriteLine($"{font} turned {turnedBy}: turn {result.Turn}, margin {result.Margin:F1}, {result.Patches} squares");
            Assert.Equal((360 - turnedBy) % 360, result.Turn);
        }
    }

    [Fact]
    public void FewLines_StillComeBackUpright()
    {
        // A receipt stub or a sticky note: a handful of short lines.
        using var page = TextPage(HersheyFonts.HersheySimplex, seed: 3, width: 900, height: 700, lines: 4);
        foreach (var turnedBy in new[] { 0, 90, 180, 270 })
        {
            using var turned = Turned(page, turnedBy);
            Assert.Equal((360 - turnedBy) % 360, PageOrientation.Detect(turned));
        }
    }

    [Fact]
    public void BlankPage_IsLeftAlone()
    {
        using var blank = new Mat(2200, 1700, MatType.CV_8UC3, new Scalar(240, 240, 240));
        using var noise = new Mat(blank.Size(), MatType.CV_8UC3);
        Cv2.Randn(noise, new Scalar(0, 0, 0), new Scalar(4, 4, 4));
        Cv2.Add(blank, noise, blank);
        Assert.Equal(0, PageOrientation.Detect(blank));
    }

    [Fact]
    public void PictureWithoutText_IsLeftAlone()
    {
        // Soft shapes and shading, like a photo or a drawing: nothing to read, so no reason to turn it.
        using var picture = new Mat(1500, 2000, MatType.CV_8UC3, new Scalar(200, 210, 220));
        var random = new Random(4);
        for (var i = 0; i < 40; i++)
            Cv2.Circle(picture, new Point(random.Next(2000), random.Next(1500)), random.Next(30, 250),
                new Scalar(random.Next(256), random.Next(256), random.Next(256)), -1, LineTypes.AntiAlias);
        Cv2.GaussianBlur(picture, picture, new Size(0, 0), 6);
        foreach (var turnedBy in new[] { 0, 90, 180, 270 })
        {
            using var turned = Turned(picture, turnedBy);
            var result = PageOrientation.Analyze(turned);
            _output.WriteLine($"picture turned {turnedBy}: turn {result.Turn}, margin {result.Margin:F1}, {result.Patches} squares");
            Assert.Equal(0, result.Turn);
        }
    }

    [Fact]
    public void Detect_IsQuick()
    {
        using var page = TextPage(HersheyFonts.HersheyComplex, seed: 9, width: 2550, height: 3300, scale: 2.2);
        PageOrientation.Detect(page);   // loads the model
        var clock = Stopwatch.StartNew();
        for (var i = 0; i < 5; i++) PageOrientation.Detect(page);
        var each = clock.ElapsedMilliseconds / 5.0;
        _output.WriteLine($"{each:F0} ms per 300 dpi Letter page");
        Assert.True(each < 1000, "orientation should cost a fraction of a second");
    }

    [Fact]
    public async Task Render_WithoutARotation_TurnsTheTextUpright_AndSaysBy_HowMuch()
    {
        using var page = TextPage(HersheyFonts.HersheyScriptSimplex, seed: 5);
        using var sideways = Turned(page, 90);
        var render = await ScanPipeline.RenderAsync(sideways, ScanOutline.FullFrame(), ScanFilter.Auto, null);
        Assert.Equal(270, render.Rotate);
        Assert.True(render.Height > render.Width, "back to portrait");

        // An explicit rotation is used as given.
        var asked = await ScanPipeline.RenderAsync(sideways, ScanOutline.FullFrame(), ScanFilter.Auto, 0);
        Assert.Equal(0, asked.Rotate);
        Assert.True(asked.Width > asked.Height);
    }

    /// <summary>
    /// Real pages (photos of handwritten notes, printed letters...) saved upright as JPEG/PNG in the folder named by
    /// TAILDROP_ORIENTATION_SAMPLES: each, turned every way, must come back upright. Skipped without the variable.
    /// </summary>
    [Fact]
    public void RealPages_FromSamplesFolder()
    {
        var folder = Environment.GetEnvironmentVariable("TAILDROP_ORIENTATION_SAMPLES");
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) return;
        var files = Directory.GetFiles(folder).Where(f => f.EndsWith(".jpg") || f.EndsWith(".png")).OrderBy(f => f).ToList();
        var wrong = new List<string>();
        foreach (var file in files)
        {
            using var page = Cv2.ImRead(file, ImreadModes.Color);
            foreach (var turnedBy in new[] { 0, 90, 180, 270 })
            {
                using var turned = Turned(page, turnedBy);
                var result = PageOrientation.Analyze(turned);
                var ok = result.Turn == (360 - turnedBy) % 360;
                _output.WriteLine($"{Path.GetFileName(file)} turned {turnedBy}: turn {result.Turn}, margin {result.Margin:F1}, {result.Patches} squares {(ok ? "" : "WRONG")}");
                if (!ok) wrong.Add($"{Path.GetFileName(file)}@{turnedBy}");
            }
        }
        Assert.True(files.Count > 0);
        Assert.Empty(wrong);
    }
}
