using System.IO;
using System.Windows;
using ImageMagick;
using ImageMagick.Drawing;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace Lemonize.Engines;

public enum ScanLook { BlackAndWhite, Color, Original }

/// <summary>How finely scanned pages are stored: High is 300 dpi, Normal 200 dpi (sharp text, about a third of
/// the weight), Light 150 dpi for e-mail attachments.</summary>
public enum ScanQuality { High, Normal, Light }

/// <summary>
/// One photo to scan. Corners are top-left, top-right, bottom-right, bottom-left in the photo's pixels after
/// rotation; null means detect them (or take the whole photo). AutoTone first fixes dark photos and color casts.
/// </summary>
public sealed record ScanPage(string File, int Rotation, Point[]? Corners, ScanLook Look, double Whitening, bool AutoTone = false);

/// <summary>
/// Turns photos of paper documents into flat A4 pages: finds the sheet, undoes the perspective,
/// evens out shadows and lighting. Also lays out ID cards (front and back) on an A4 page.
/// </summary>
public static class ScanEngine
{
    private const double Dpi = 300;
    private static readonly int A4Short = Px(210);
    private static readonly int A4Long = Px(297);

    // ID-1 cards (identity card, driving licence, health card): 85.6 × 54 mm with 3.18 mm corners, in a column
    // centered on a portrait A4. One card's front and back stand 70 mm apart; three or four sides (two documents)
    // only fit closer, 10 mm apart.
    public const int MaxCards = 4;
    private static readonly int CardWidth = Px(85.6);
    private static readonly int CardHeight = Px(54);
    private static readonly int CardRadius = Px(3.18);
    private static readonly int PairGap = Px(70);
    private static readonly int StackGap = Px(10);
    private const double CardAspect = 85.6 / 54;

    private static int Px(double mm) => (int)Math.Round(mm / 25.4 * Dpi);

    /// <summary>
    /// Finds the sheet as a bright, colorless region that fills the quadrilateral of its own corners and returns
    /// those corners; null when nothing sheet-like covers a fair part of the photo.
    /// </summary>
    public static Point[]? DetectSheet(MagickImage image)
    {
        using var small = (MagickImage)image.Clone();
        small.Resize(new MagickGeometry(500, 500));
        small.Blur(0, 1.5);
        int w = (int)small.Width, h = (int)small.Height;
        using var pixels = small.GetPixels();
        var rgb = pixels.ToByteArray(PixelMapping.RGB)!;

        // Paper is bright in every channel; cream tablecloths and wood are not bright in blue.
        var whiteness = new byte[w * h];
        var histogram = new int[256];
        for (var i = 0; i < whiteness.Length; i++)
        {
            whiteness[i] = Math.Min(rgb[i * 3], Math.Min(rgb[i * 3 + 1], rgb[i * 3 + 2]));
            histogram[whiteness[i]]++;
        }
        // A light background can merge with the sheet at Otsu's threshold, so try stricter ones too. A sheet fills
        // the quadrilateral of its own corners, a blob of wall doesn't; among the ones that do, the biggest wins,
        // since stricter thresholds start eating into the shaded parts of the paper.
        var otsu = Otsu(histogram, whiteness.Length);
        Point[]? best = null;
        var bestArea = 0;
        for (var threshold = otsu; threshold < 250; threshold += 6)
        {
            var mask = new bool[w * h];
            for (var i = 0; i < mask.Length; i++) mask[i] = whiteness[i] > threshold;

            // Opening cuts thin bridges (patterns, plastic sleeves) that would glue the sheet to the background.
            const int open = 3;
            for (var k = 0; k < open; k++) mask = Morph(mask, w, h, erode: true);
            for (var k = 0; k < open; k++) mask = Morph(mask, w, h, erode: false);

            var regions = Regions(mask, w, h).Where(r => r.Count > w * h * 0.12).ToList();
            if (regions.Count == 0) break;
            foreach (var region in regions)
            {
                // On a convex shape each diagonal direction peaks at a corner.
                int tl = region[0], tr = tl, br = tl, bl = tl;
                foreach (var p in region)
                {
                    int x = p % w, y = p / w;
                    if (x + y < tl % w + tl / w) tl = p;
                    if (x + y > br % w + br / w) br = p;
                    if (x - y > tr % w - tr / w) tr = p;
                    if (x - y < bl % w - bl / w) bl = p;
                }
                Point[] corners = [.. new[] { tl, tr, br, bl }.Select(p => new Point(p % w + 0.5, p / w + 0.5))];
                var solid = SolidArea(region, w, h);
                var fill = solid / Math.Max(1, Area(corners));
                if (fill > 0.9 && solid > bestArea && Plausible(corners))
                {
                    bestArea = solid;
                    best = corners;
                }
            }
        }
        if (best is null) return null;
        var scale = image.Width / (double)w;
        return [.. best.Select(p => new Point(p.X * scale, p.Y * scale))];
    }

    /// <summary>A photographed sheet: no corner too sharp or too flat, opposite sides of similar length.</summary>
    private static bool Plausible(Point[] corners)
    {
        for (var i = 0; i < 4; i++)
        {
            var angle = Vector.AngleBetween(corners[(i + 3) % 4] - corners[i], corners[(i + 1) % 4] - corners[i]);
            if (Math.Abs(angle) is < 55 or > 125) return false;
        }
        double top = Distance(corners[0], corners[1]), bottom = Distance(corners[3], corners[2]);
        double left = Distance(corners[0], corners[3]), right = Distance(corners[1], corners[2]);
        return Math.Min(top, bottom) / Math.Max(top, bottom) > 0.6 && Math.Min(left, right) / Math.Max(left, right) > 0.6;
    }

    /// <summary>Pixels of the region plus the holes it encloses (text, stamps), i.e. its silhouette.</summary>
    private static int SolidArea(List<int> region, int w, int h)
    {
        var inside = new bool[w * h];
        foreach (var p in region) inside[p] = true;
        var outside = new bool[w * h];
        var stack = new Stack<int>();
        for (var x = 0; x < w; x++)
        {
            Seed(x);
            Seed((h - 1) * w + x);
        }
        for (var y = 0; y < h; y++)
        {
            Seed(y * w);
            Seed(y * w + w - 1);
        }
        var reached = 0;
        while (stack.Count > 0)
        {
            var p = stack.Pop();
            reached++;
            int x = p % w, y = p / w;
            if (x > 0) Seed(p - 1);
            if (x < w - 1) Seed(p + 1);
            if (y > 0) Seed(p - w);
            if (y < h - 1) Seed(p + w);
        }
        return w * h - reached;

        void Seed(int q)
        {
            if (inside[q] || outside[q]) return;
            outside[q] = true;
            stack.Push(q);
        }
    }

    private static double Area(IReadOnlyList<Point> polygon)
    {
        var sum = 0.0;
        for (var i = 0; i < polygon.Count; i++)
        {
            var (a, b) = (polygon[i], polygon[(i + 1) % polygon.Count]);
            sum += a.X * b.Y - b.X * a.Y;
        }
        return Math.Abs(sum) / 2;
    }

    /// <summary>The whole photo minus a small border, for when no sheet is found.</summary>
    public static Point[] DefaultCorners(double width, double height)
    {
        double mx = width * 0.05, my = height * 0.05;
        return [new(mx, my), new(width - mx, my), new(width - mx, height - my), new(mx, height - my)];
    }

    /// <summary>Maps the quadrilateral onto an A4 page, portrait or landscape following the sheet's shape.</summary>
    public static MagickImage Straighten(MagickImage photo, IReadOnlyList<Point> corners, int longSide = 0)
    {
        if (longSide <= 0) longSide = A4Long;
        var shortSide = (int)Math.Round(longSide * A4Short / (double)A4Long);
        var across = (Distance(corners[0], corners[1]) + Distance(corners[3], corners[2])) / 2;
        var down = (Distance(corners[0], corners[3]) + Distance(corners[1], corners[2])) / 2;
        var (w, h) = across > down ? (longSide, shortSide) : (shortSide, longSide);
        return Warp(photo, corners, w, h);
    }

    private static MagickImage Warp(MagickImage photo, IReadOnlyList<Point> corners, int w, int h)
    {
        Point[] target = [new(0, 0), new(w, 0), new(w, h), new(0, h)];
        var args = new double[16];
        for (var i = 0; i < 4; i++)
        {
            args[i * 4] = corners[i].X;
            args[i * 4 + 1] = corners[i].Y;
            args[i * 4 + 2] = target[i].X;
            args[i * 4 + 3] = target[i].Y;
        }
        var page = (MagickImage)photo.Clone();
        page.Alpha(AlphaAction.Off);
        page.BackgroundColor = MagickColors.White;
        page.VirtualPixelMethod = VirtualPixelMethod.Background;
        page.Distort(new DistortSettings(DistortMethod.Perspective) { Viewport = new MagickGeometry(0, 0, (uint)w, (uint)h) }, args);
        page.ResetPage();
        return page;
    }

    /// <summary>
    /// Divides out the paper's own shading (estimated with a filter wider than any stroke), then blends with
    /// the original by <paramref name="whitening"/> (0–1). Black and white comes out as a grayscale page.
    /// </summary>
    public static void Clean(MagickImage page, ScanLook look, double whitening)
    {
        if (look == ScanLook.Original) return;
        int w = (int)page.Width, h = (int)page.Height;

        using var gray = (MagickImage)page.Clone();
        gray.Grayscale();
        byte[] luma;
        using (var pixels = gray.GetPixels()) luma = pixels.ToByteArray("R")!;

        // Max then median on a quarter-size copy removes text and keeps the slow light falloff across the sheet.
        // Beyond the page the filters must see more paper: the white fill Straighten leaves set would make the
        // paper look brighter near the edges and darken a frame all around the page.
        gray.VirtualPixelMethod = VirtualPixelMethod.Edge;
        gray.Resize(new Percentage(25));
        gray.Statistic(StatisticType.Maximum, 3, 3);
        gray.Statistic(StatisticType.Median, 11, 11);
        gray.Blur(0, 3);
        gray.Resize(new MagickGeometry((uint)w, (uint)h) { IgnoreAspectRatio = true });
        byte[] paper;
        using (var pixels = gray.GetPixels()) paper = pixels.ToByteArray("R")!;

        if (look == ScanLook.BlackAndWhite)
        {
            var result = new byte[w * h];
            for (var i = 0; i < result.Length; i++)
            {
                var flat = Math.Min(255.0, luma[i] * 255.0 / Math.Max((byte)1, paper[i]));
                result[i] = (byte)Math.Round((1 - whitening) * luma[i] + whitening * flat);
            }
            page.ReadPixels(result, new PixelReadSettings((uint)w, (uint)h, StorageType.Char, "I"));
            return;
        }

        byte[] rgb;
        using (var pixels = page.GetPixels()) rgb = pixels.ToByteArray(PixelMapping.RGB)!;
        for (var i = 0; i < w * h; i++)
        {
            var gain = 1 + whitening * (Math.Max(1.0, 255.0 / Math.Max((byte)1, paper[i])) - 1);
            for (var c = 0; c < 3; c++)
                rgb[i * 3 + c] = (byte)Math.Min(255.0, Math.Round(rgb[i * 3 + c] * gain));
        }
        page.ReadPixels(rgb, new PixelReadSettings((uint)w, (uint)h, StorageType.Char, PixelMapping.RGB));
    }

    /// <summary>
    /// Like Photoshop's Auto Tone: stretches each of red, green and blue on its own so its darkest and brightest
    /// values (ignoring the outer 0.1%) span the full range. Brightens dark photos and removes color casts.
    /// Transparent pixels (a card's rounded corners) are left out of the measure.
    /// </summary>
    public static void AutoTone(MagickImage image)
    {
        const double Clip = 0.001;
        int w = (int)image.Width, h = (int)image.Height;
        var alpha = image.HasAlpha;
        var mapping = alpha ? PixelMapping.RGBA : PixelMapping.RGB;
        var step = alpha ? 4 : 3;
        byte[] pixels;
        using (var p = image.GetPixels()) pixels = p.ToByteArray(mapping)!;

        var histograms = new int[3, 256];
        var counted = 0;
        for (var i = 0; i < pixels.Length; i += step)
        {
            if (alpha && pixels[i + 3] == 0) continue;
            counted++;
            for (var c = 0; c < 3; c++) histograms[c, pixels[i + c]]++;
        }
        if (counted == 0) return;

        var lookup = new byte[3, 256];
        var clip = (int)(counted * Clip);
        for (var c = 0; c < 3; c++)
        {
            int low = 0, high = 255, sum = 0;
            for (; low < 255; low++) if ((sum += histograms[c, low]) > clip) break;
            sum = 0;
            for (; high > 0; high--) if ((sum += histograms[c, high]) > clip) break;
            // A channel with (almost) a single value has nothing to stretch.
            if (high - low < 8) { low = 0; high = 255; }
            for (var v = 0; v < 256; v++)
                lookup[c, v] = (byte)Math.Clamp(Math.Round((v - low) * 255.0 / (high - low)), 0, 255);
        }
        for (var i = 0; i < pixels.Length; i += step)
            for (var c = 0; c < 3; c++) pixels[i + c] = lookup[c, pixels[i + c]];
        image.ReadPixels(pixels, new PixelReadSettings((uint)w, (uint)h, StorageType.Char, mapping));
    }

    /// <summary>Loads a page's photo in the orientation the user sees it.</summary>
    public static MagickImage LoadPhoto(string file, int rotation)
    {
        var photo = ImageEngine.Load(file);
        if (rotation % 360 != 0) photo.Rotate(rotation);
        photo.ResetPage();
        return photo;
    }

    private static (double Dpi, int Jpeg) Grade(ScanQuality quality) => quality switch
    {
        ScanQuality.High => (300, 85),
        ScanQuality.Light => (150, 70),
        _ => (200, 80),
    };

    /// <summary>The A4 long side in pixels at the quality's resolution.</summary>
    public static int LongSide(ScanQuality quality) => (int)Math.Round(297 / 25.4 * Grade(quality).Dpi);

    /// <summary>
    /// Straightens and cleans <paramref name="photo"/> (already in the user's orientation) into the JPEG of an A4
    /// page at <paramref name="quality"/>. A smaller <paramref name="longSide"/> renders a reduced copy, for estimates.
    /// </summary>
    public static byte[] RenderPage(MagickImage photo, IReadOnlyList<Point> corners, ScanLook look, double whitening, bool autoTone,
        ScanQuality quality, int longSide = 0)
    {
        using var image = Straighten(photo, corners, longSide > 0 ? longSide : LongSide(quality));
        if (autoTone) AutoTone(image);
        Clean(image, look, whitening);
        image.Format = MagickFormat.Jpeg;
        image.Quality = (uint)Grade(quality).Jpeg;
        if (look == ScanLook.BlackAndWhite) image.ColorType = ColorType.Grayscale;
        return image.ToByteArray();
    }

    /// <summary>Writes every page as a full-bleed A4 page at the chosen quality.</summary>
    public static void ToPdf(IReadOnlyList<ScanPage> pages, string output, Action<double>? progress = null, ScanQuality quality = ScanQuality.High)
    {
        using var document = new PdfDocument();
        for (var i = 0; i < pages.Count; i++)
        {
            var scan = pages[i];
            byte[] jpeg;
            using (var photo = LoadPhoto(scan.File, scan.Rotation))
            {
                var corners = scan.Corners ?? DetectSheet(photo) ?? DefaultCorners(photo.Width, photo.Height);
                jpeg = RenderPage(photo, corners, scan.Look, scan.Whitening, scan.AutoTone, quality);
            }
            using var stream = new MemoryStream(jpeg);
            using var ximage = XImage.FromStream(stream);

            var landscape = ximage.PixelWidth > ximage.PixelHeight;
            var page = document.AddPage();
            page.Width = XUnit.FromMillimeter(landscape ? 297 : 210);
            page.Height = XUnit.FromMillimeter(landscape ? 210 : 297);
            using var gfx = XGraphics.FromPdfPage(page);
            gfx.DrawImage(ximage, 0, 0, page.Width.Point, page.Height.Point);
            progress?.Invoke((i + 1.0) / pages.Count);
        }
        document.Save(output);
    }

    /// <summary>The sheet finder, kept only when what it found has a card's proportions.</summary>
    public static Point[]? DetectCard(MagickImage image)
    {
        if (DetectCardByOutline(image) is { } outlined) return outlined;
        // A light card on a dark table also stands out as a bright region, like a sheet. Not when that region is
        // the whole photo: a white table filling a phone photo is about as long as a card.
        if (DetectSheet(image) is not { } corners || !CardShaped(corners)) return null;
        return Area(corners) < image.Width * (double)image.Height * 0.85 ? corners : null;
    }

    private static bool CardShaped(IReadOnlyList<Point> corners)
    {
        var across = (Distance(corners[0], corners[1]) + Distance(corners[3], corners[2])) / 2;
        var down = (Distance(corners[0], corners[3]) + Distance(corners[1], corners[2])) / 2;
        var ratio = Math.Max(across, down) / Math.Max(1, Math.Min(across, down));
        return Math.Abs(ratio - CardAspect) < 0.25;
    }

    /// <summary>
    /// Finds the card by its edge, whatever the table's color: where color changes sharply the edge closes into a
    /// card-shaped outline, which together with what it encloses fills the quadrilateral of its own corners. Gentle
    /// light falloff and reflections on the table don't change sharply enough to count.
    /// </summary>
    private static Point[]? DetectCardByOutline(MagickImage image)
    {
        using var small = (MagickImage)image.Clone();
        small.Resize(new MagickGeometry(500, 500));
        small.Blur(0, 1);
        int w = (int)small.Width, h = (int)small.Height;
        using var pixels = small.GetPixels();
        var rgb = pixels.ToByteArray(PixelMapping.RGB)!;

        // The strongest change in any channel towards the right or downward neighbour.
        var edge = new byte[w * h];
        for (var y = 0; y < h - 1; y++)
            for (var x = 0; x < w - 1; x++)
            {
                int p = y * w + x, strongest = 0;
                for (var c = 0; c < 3; c++)
                {
                    int v = rgb[p * 3 + c], right = rgb[(p + 1) * 3 + c], below = rgb[(p + w) * 3 + c];
                    strongest = Math.Max(strongest, Math.Abs(v - right) + Math.Abs(v - below));
                }
                edge[p] = (byte)Math.Min(255, strongest);
            }

        Point[]? best = null;
        var bestArea = 0;
        var total = w * h;
        foreach (var threshold in new[] { 40, 28, 20, 14, 10, 7 })
        {
            var mask = new bool[total];
            for (var i = 0; i < total; i++) mask[i] = edge[i] > threshold;
            // Closing joins the outline where the edge fades (a white strip of the card against a white table).
            const int close = 2;
            for (var k = 0; k < close; k++) mask = Morph(mask, w, h, erode: false);
            for (var k = 0; k < close; k++) mask = Morph(mask, w, h, erode: true);

            foreach (var region in Regions(mask, w, h))
            {
                if (region.Count < 60) continue;
                int tl = region[0], tr = tl, br = tl, bl = tl;
                foreach (var p in region)
                {
                    int x = p % w, y = p / w;
                    if (x + y < tl % w + tl / w) tl = p;
                    if (x + y > br % w + br / w) br = p;
                    if (x - y > tr % w - tr / w) tr = p;
                    if (x - y < bl % w - bl / w) bl = p;
                }
                Point[] corners = [.. new[] { tl, tr, br, bl }.Select(p => new Point(p % w + 0.5, p / w + 0.5))];
                var area = Area(corners);
                if (area < total * 0.01 || area > total * 0.85) continue;
                var solid = SolidArea(region, w, h);
                if (solid / area > 0.9 && solid > bestArea && CardShaped(corners) && Plausible(corners))
                {
                    bestArea = solid;
                    best = corners;
                }
            }
            // The strictest threshold that closes the outline hugs the card best.
            if (best is not null) break;
        }
        if (best is null) return null;
        var scale = image.Width / (double)w;
        return [.. best.Select(p => new Point(p.X * scale, p.Y * scale))];
    }

    /// <summary>A card-shaped rectangle in the middle of the photo, for when no card is found.</summary>
    public static Point[] DefaultCardCorners(double width, double height)
    {
        var w = Math.Min(width * 0.6, height * 0.6 * CardAspect);
        var h = w / CardAspect;
        double x = (width - w) / 2, y = (height - h) / 2;
        return [new(x, y), new(x + w, y), new(x + w, y + h), new(x, y + h)];
    }

    /// <summary>
    /// The card at its real size (300 dpi, or <paramref name="scale"/> times that), always landscape, with
    /// transparent rounded corners. A card photographed upright is turned a quarter left.
    /// </summary>
    public static MagickImage StraightenCard(MagickImage photo, IReadOnlyList<Point> corners, double scale = 1)
    {
        var across = (Distance(corners[0], corners[1]) + Distance(corners[3], corners[2])) / 2;
        var down = (Distance(corners[0], corners[3]) + Distance(corners[1], corners[2])) / 2;
        if (down > across) corners = [corners[3], corners[0], corners[1], corners[2]];
        int w = (int)Math.Round(CardWidth * scale), h = (int)Math.Round(CardHeight * scale);
        var card = Warp(photo, corners, w, h);

        using var mask = new MagickImage(MagickColors.Transparent, (uint)w, (uint)h);
        var radius = CardRadius * scale;
        new Drawables().FillColor(MagickColors.White).RoundRectangle(0, 0, w - 1, h - 1, radius, radius).Draw(mask);
        card.Alpha(AlphaAction.Set);
        card.Composite(mask, CompositeOperator.DstIn);
        return card;
    }

    /// <summary>
    /// Up to <see cref="MaxCards"/> card sides in a column on one portrait A4 page, in their original colors, top to
    /// bottom in the order given (front and back of the first document, then of the second).
    /// </summary>
    public static void CardsToPdf(IReadOnlyList<ScanPage> sides, string output, Action<double>? progress = null)
    {
        using var page = new MagickImage(MagickColors.White, (uint)A4Short, (uint)A4Long);
        var count = Math.Min(MaxCards, sides.Count);
        var gap = count <= 2 ? PairGap : StackGap;
        var x = (A4Short - CardWidth) / 2;
        // A lone front keeps the place it has in a pair.
        var top = (A4Long - (Math.Max(2, count) * (CardHeight + gap) - gap)) / 2;
        for (var i = 0; i < count; i++)
        {
            var side = sides[i];
            using var photo = LoadPhoto(side.File, side.Rotation);
            var corners = side.Corners ?? DetectCard(photo) ?? DefaultCardCorners(photo.Width, photo.Height);
            using var card = StraightenCard(photo, corners);
            if (side.AutoTone) AutoTone(card);
            page.Composite(card, x, top + i * (CardHeight + gap), CompositeOperator.Over);
            progress?.Invoke((i + 1.0) / (count + 1));
        }
        page.Alpha(AlphaAction.Off);
        page.Format = MagickFormat.Jpeg;
        page.Quality = 90;
        using var document = new PdfDocument();
        using (var stream = new MemoryStream(page.ToByteArray()))
        using (var ximage = XImage.FromStream(stream))
        {
            var pdfPage = document.AddPage();
            pdfPage.Width = XUnit.FromMillimeter(210);
            pdfPage.Height = XUnit.FromMillimeter(297);
            using var gfx = XGraphics.FromPdfPage(pdfPage);
            gfx.DrawImage(ximage, 0, 0, pdfPage.Width.Point, pdfPage.Height.Point);
        }
        document.Save(output);
        progress?.Invoke(1);
    }

    private static double Distance(Point a, Point b) => (a - b).Length;

    private static int Otsu(int[] histogram, int total)
    {
        double sum = 0;
        for (var i = 0; i < 256; i++) sum += i * (double)histogram[i];
        double sumBelow = 0, best = -1;
        int below = 0, threshold = 127;
        for (var t = 0; t < 256; t++)
        {
            below += histogram[t];
            if (below == 0) continue;
            var above = total - below;
            if (above == 0) break;
            sumBelow += t * (double)histogram[t];
            var meanBelow = sumBelow / below;
            var meanAbove = (sum - sumBelow) / above;
            var between = (double)below * above * (meanBelow - meanAbove) * (meanBelow - meanAbove);
            if (between > best)
            {
                best = between;
                threshold = t;
            }
        }
        return threshold;
    }

    private static bool[] Morph(bool[] mask, int w, int h, bool erode)
    {
        var result = new bool[mask.Length];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var value = erode;
                for (var dy = -1; dy <= 1 && value == erode; dy++)
                    for (var dx = -1; dx <= 1; dx++)
                    {
                        int nx = x + dx, ny = y + dy;
                        // Outside the photo counts as background, so a sheet touching the edge still erodes there.
                        var inside = nx >= 0 && ny >= 0 && nx < w && ny < h && mask[ny * w + nx];
                        if (inside != erode)
                        {
                            value = !erode;
                            break;
                        }
                    }
                result[y * w + x] = value;
            }
        return result;
    }

    private static List<List<int>> Regions(bool[] mask, int w, int h)
    {
        var seen = new bool[mask.Length];
        var regions = new List<List<int>>();
        var stack = new Stack<int>();
        for (var start = 0; start < mask.Length; start++)
        {
            if (!mask[start] || seen[start]) continue;
            var region = new List<int>();
            seen[start] = true;
            stack.Push(start);
            while (stack.Count > 0)
            {
                var p = stack.Pop();
                region.Add(p);
                int x = p % w, y = p / w;
                if (x > 0) Visit(p - 1);
                if (x < w - 1) Visit(p + 1);
                if (y > 0) Visit(p - w);
                if (y < h - 1) Visit(p + w);
            }
            regions.Add(region);
        }
        return regions;

        void Visit(int q)
        {
            if (!mask[q] || seen[q]) return;
            seen[q] = true;
            stack.Push(q);
        }
    }
}
