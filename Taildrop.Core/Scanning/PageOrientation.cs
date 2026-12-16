using OpenCvSharp;
using OpenCvSharp.Dnn;

namespace Taildrop.Core.Scanning;

/// <summary>
/// Which way up a scanned page is: the quarter turn (0, 90, 180 or 270 degrees clockwise) that makes most of its
/// text upright. Works on print and handwriting.
///
/// The page's ink is scaled so characters are about 12 px tall, and up to 64 squares of 64 x 64 px with some ink in
/// them are taken from across the page. A small neural network (page_orientation.onnx, trained by
/// tools/ScanBench/orientation/train.py on pages rendered in many print and handwriting fonts) scores how upright
/// each square looks in each of its four turns; the page takes the turn with the most evidence overall. It only
/// turns a page when that evidence is clear, so a photo, a drawing or a nearly blank page is left as it is.
///
/// About 0.1 s a page. Mirrors tools/ScanBench/orientation/prep.py exactly; keep them in step.
/// </summary>
public static class PageOrientation
{
    const int PatchSize = 64;
    const double TargetCharSize = 12;
    const int MaxPatches = 64;
    const int MinPatches = 4;
    const int AnalysisLongSide = 1600;

    // How clearly the winning turn must lead the next one before a page is turned, in summed log-probability: at
    // least MinMargin overall and MinMarginPerSquare on average. Text, even a few handwritten lines, gives over 1
    // per square; a picture without text about 0.5, blank paper less.
    internal const double MinMargin = 8.0;
    internal const double MinMarginPerSquare = 0.75;

    static readonly object NetLock = new();
    static Net? _net;
    static bool _loadFailed;

    /// <summary>The clockwise turn that makes the page's text upright; 0 when unsure or there is no text.</summary>
    public static int Detect(Mat page) => Analyze(page).Turn;

    /// <summary>The decision with its evidence: summed log-probabilities per clockwise turn (0, 90, 180, 270).</summary>
    internal static OrientationResult Analyze(Mat page)
    {
        using var patches = Patches(page, out var count);
        if (patches is null) return OrientationResult.Unsure(count);
        var scores = Score(patches, count);
        if (scores is null) return OrientationResult.Unsure(count);

        var best = 0;
        for (var t = 1; t < 4; t++) if (scores[t] > scores[best]) best = t;
        var runnerUp = scores.Where((_, t) => t != best).Max();
        var margin = scores[best] - runnerUp;
        var turn = margin >= MinMargin && margin >= MinMarginPerSquare * count ? best * 90 : 0;
        return new OrientationResult(turn, scores, margin, count);
    }

    /// <summary>The page's ink, 0 (paper) to 1 (ink), relative to the local paper; faint marks such as show-through drop out.</summary>
    internal static Mat Ink(Mat page)
    {
        using var gray = page.Channels() == 1 ? page.Clone() : page.CvtColor(ColorConversionCodes.BGR2GRAY);
        var scale = (double)AnalysisLongSide / Math.Max(gray.Width, gray.Height);
        using var small = scale < 1
            ? gray.Resize(new Size(Math.Max(1, (int)Math.Round(gray.Width * scale)), Math.Max(1, (int)Math.Round(gray.Height * scale))), 0, 0, InterpolationFlags.Area)
            : gray.Clone();

        var k = Math.Max(15, Math.Max(small.Width, small.Height) / 40) | 1;
        using var kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(k, k));
        using var closed = small.MorphologyEx(MorphTypes.Close, kernel);
        using var paper = closed.Blur(new Size(k, k));

        using var paperF = new Mat(); paper.ConvertTo(paperF, MatType.CV_32F);
        using var grayF = new Mat(); small.ConvertTo(grayF, MatType.CV_32F);
        using var darker = new Mat(); Cv2.Subtract(paperF, grayF, darker);
        // Cv2.Max/Min with a plain number are slow (about 50 ms each here); Threshold does the same exactly in ~1 ms.
        // -max(paper, 1) is Trunc(-paper, -1), and dividing by it with scale -1 gives darker / max(paper, 1).
        using var negPaperSafe = new Mat(); paperF.ConvertTo(negPaperSafe, MatType.CV_32F, -1);
        Cv2.Threshold(negPaperSafe, negPaperSafe, -1, 0, ThresholdTypes.Trunc);
        using var relative = new Mat(); Cv2.Divide(darker, negPaperSafe, relative, -1);
        var ink = new Mat();
        relative.ConvertTo(ink, MatType.CV_32F, 1 / 0.4, -0.12 / 0.4);
        Cv2.Threshold(ink, ink, 0, 0, ThresholdTypes.Tozero);
        Cv2.Threshold(ink, ink, 1, 0, ThresholdTypes.Trunc);
        return ink;
    }

    /// <summary>Typical character size in px: the median size of the ink's blobs, or null with too few to tell.</summary>
    internal static double? CharSize(Mat ink)
    {
        using var binary = new Mat();
        Cv2.Threshold(ink, binary, 0.5, 255, ThresholdTypes.Binary);
        using var mask = new Mat(); binary.ConvertTo(mask, MatType.CV_8U);
        using var labels = new Mat(); using var stats = new Mat(); using var centroids = new Mat();
        var n = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids, PixelConnectivity.Connectivity8);
        var limit = Math.Max(ink.Width, ink.Height) / 8.0;
        var sizes = new List<int>();
        for (var i = 1; i < n; i++)
        {
            var big = Math.Max(stats.At<int>(i, (int)ConnectedComponentsTypes.Width), stats.At<int>(i, (int)ConnectedComponentsTypes.Height));
            var area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
            if (area >= 8 && big >= 4 && big <= limit) sizes.Add(big);
        }
        if (sizes.Count < 5) return null;
        sizes.Sort();
        var mid = sizes.Count / 2;
        return sizes.Count % 2 == 1 ? sizes[mid] : (sizes[mid - 1] + sizes[mid]) / 2.0;
    }

    /// <summary>Squares of ink, spread over the page, as a [count, 1, 64, 64] float blob; null with too little text.</summary>
    internal static Mat? Patches(Mat page, out int count)
    {
        count = 0;
        using var ink = Ink(page);
        if (CharSize(ink) is not { } charSize) return null;

        var f = Math.Min(2.0, Math.Max(0.2, TargetCharSize / charSize));
        var size = new Size(Math.Max(PatchSize, (int)Math.Round(ink.Width * f)), Math.Max(PatchSize, (int)Math.Round(ink.Height * f)));
        using var scaled = ink.Resize(size, 0, 0, f < 1 ? InterpolationFlags.Area : InterpolationFlags.Linear);

        using var integral = new Mat();
        Cv2.Integral(scaled, integral, MatType.CV_64F);
        const int step = PatchSize / 2;
        var candidates = new List<(int Y, int X)>();
        for (var y = 0; y + PatchSize <= scaled.Height; y += step)
        {
            for (var x = 0; x + PatchSize <= scaled.Width; x += step)
            {
                var sum = integral.At<double>(y + PatchSize, x + PatchSize) - integral.At<double>(y, x + PatchSize)
                        - integral.At<double>(y + PatchSize, x) + integral.At<double>(y, x);
                var mean = sum / (PatchSize * PatchSize);
                if (mean >= 0.03 && mean <= 0.25) candidates.Add((y, x));
            }
        }
        if (candidates.Count < MinPatches) return null;
        if (candidates.Count > MaxPatches)   // spread over the page: every k-th in reading order
            candidates = Enumerable.Range(0, MaxPatches).Select(i => candidates[(int)((long)i * candidates.Count / MaxPatches)]).ToList();

        count = candidates.Count;
        var blob = new Mat(new[] { count * 4, 1, PatchSize, PatchSize }, MatType.CV_32F);
        for (var i = 0; i < count; i++)
        {
            using var patch = new Mat(scaled, new Rect(candidates[i].X, candidates[i].Y, PatchSize, PatchSize));
            // Each square in its four turns: j quarter turns counter-clockwise.
            using var turned = patch.Clone();
            for (var j = 0; j < 4; j++)
            {
                if (j > 0) Cv2.Rotate(turned, turned, RotateFlags.Rotate90Counterclockwise);
                using var slot = Mat.FromPixelData(PatchSize, PatchSize, MatType.CV_32F, blob.Ptr(i * 4 + j));
                turned.CopyTo(slot);
            }
        }
        return blob;
    }

    /// <summary>Summed log-probabilities per clockwise turn (index 0..3 = 0, 90, 180, 270 degrees), or null without a model.</summary>
    static double[]? Score(Mat blob, int count)
    {
        float[] raw;
        lock (NetLock)
        {
            if (Model() is not { } net) return null;
            net.SetInput(blob);
            using var output = net.Forward();
            output.GetArray(out raw);
        }

        // raw[i * 4 + j]: how upright square i looks after j quarter turns counter-clockwise. Softmax over j, summed
        // over the squares. Turning j quarter turns counter-clockwise is the same as (4 - j) % 4 clockwise.
        var sums = new double[4];
        for (var i = 0; i < count; i++)
        {
            var max = double.MinValue;
            for (var j = 0; j < 4; j++) max = Math.Max(max, raw[i * 4 + j]);
            var log = 0.0;
            for (var j = 0; j < 4; j++) log += Math.Exp(raw[i * 4 + j] - max);
            var logSum = max + Math.Log(log);
            for (var j = 0; j < 4; j++) sums[(4 - j) % 4] += raw[i * 4 + j] - logSum;
        }
        return sums;
    }

    static Net? Model()
    {
        if (_net is not null || _loadFailed) return _net;
        try
        {
            using var stream = typeof(PageOrientation).Assembly.GetManifestResourceStream("Taildrop.Core.Scanning.page_orientation.onnx");
            if (stream is null) { _loadFailed = true; return null; }
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            _net = CvDnn.ReadNetFromOnnx(buffer.ToArray());
            if (_net is null || _net.Empty()) { _net?.Dispose(); _net = null; _loadFailed = true; }
        }
        catch (Exception)
        {
            // No orientation model on this machine (or OpenCV without dnn): pages simply aren't turned.
            _loadFailed = true;
        }
        return _net;
    }
}

/// <summary>An orientation decision: the clockwise turn applied, the evidence per turn, and how many squares voted.</summary>
internal sealed record OrientationResult(int Turn, double[] Scores, double Margin, int Patches)
{
    public static OrientationResult Unsure(int patches) => new(0, new double[4], 0, patches);
}
