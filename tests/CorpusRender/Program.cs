using DwmPdf;
using Microsoft.Graphics.Canvas;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using NativePdf = Windows.Data.Pdf;

// Run from the repository root. --all checks the first page of every file, --all-pages every page.
// --file path.pdf compares all supported pages of one file and exercises cropped detail tiles.
string corpus = Path.GetFullPath("samplePdf/veraPDF-corpus");
bool allPages = args is ["--all-pages"];
bool smoke = args is ["--all"] || allPages;
bool single = args is ["--file", _];
bool passing = args is ["--compare-passing"];
if (args.Length != 0 && !single && !smoke && !passing)
    throw new ArgumentException("Usage: CorpusRender [--all | --all-pages | --compare-passing | --file path.pdf]");

var samples = new (string Path, bool? Placeholder)[]
{
    ("ISO 32000-1/veraPDF test suite 6-8-3-3-t01-fail-a.pdf", false),
    ("ISO 32000-1/veraPDF test suite 6-2-2-t01-fail-a.pdf", false),
    ("PDF_A-2b/6.2 Graphics/6.2.11 Fonts/6.2.11.4 Embedding/6.2.11.4.2 Subset embedding/veraPDF test suite 6-2-11-4-2-t01-pass-a.pdf", false),
    ("PDF_A-4/6.3 Annotations/6.3.3 Annotation appearances/veraPDF test suite 6-3-3-t02-pass-a.pdf", false),
    ("PDF_A-2b/6.2 Graphics/6.2.8 Images/6.2.8.1 General/veraPDF test suite 6-2-8-1-t03-pass-a.pdf", false),
    ("PDF_A-2b/6.2 Graphics/6.2.8 Images/6.2.8.3 JPEG2000/veraPDF test suite 6-2-8-3-t01-pass-a.pdf", false),
    ("PDF_A-4/6.2 Graphics/6.2.4 Colour spaces/6.2.4.3 Uncalibrated -Device colour spaces/veraPDF test suite 6-2-4-3-t04-fail-g.pdf", false),
    ("Isartor test files/PDFA-1b/6.2 Graphics/6.2.7 PostScript XObjects/isartor-6-2-7-t01-fail-a.pdf", true),
    ("PDF_A-4/6.4 Interactive forms/6.4.2 XFA forms/veraPDF test suite 6-4-2-t01-fail-b.pdf", true),
    ("PDF_A-4/6.3 Annotations/6.3.3 Annotation appearances/veraPDF test suite 6-3-3-t01-fail-p.pdf", true),
};
IEnumerable<(string Path, bool? Placeholder)> files = smoke || passing
    ? Directory.EnumerateFiles(corpus, passing ? "*-pass-*.pdf" : "*.pdf", SearchOption.AllDirectories).Order().Select(path => (path, (bool?)null))
    : single ? [(Path.GetFullPath(args[1]), null)] : samples.Select(s => (Path.Combine(corpus, s.Path), s.Placeholder));

using var device = new CanvasDevice(forceSoftwareRenderer: true);
if (args.Length == 0) await ExtensionOperators.Check(device);
int documents = 0, pages = 0, withPlaceholder = 0, pageNotices = 0, localMarkers = 0, compared = 0, geometryChecked = 0;
int mismatchPages = 0, readOrRenderErrors = 0;
var failedFiles = new HashSet<string>();
foreach (var (path, expectedPlaceholder) in files)
{
    documents++;
    try
    {
        var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path));
        using var app = await PdfRasterizer.OpenAsync(file, device, CancellationToken.None);
        var reference = smoke ? null : await NativePdf.PdfDocument.LoadFromFileAsync(file);
        if (reference != null && app.Layout.Pages.Length != reference.PageCount)
            throw new InvalidDataException("Page count differs from Windows.");
        bool markedDocument = false;
        int count = smoke && !allPages ? 1 : app.Layout.Pages.Length;
        for (int pageIndex = 0; pageIndex < count; pageIndex++)
        {
            var bounds = app.Layout.Pages[pageIndex];
            var area = new Rect(0, 0, bounds.Width, bounds.Height);
            using var native = reference?.GetPage((uint)pageIndex);
            if (native != null && (Math.Abs(area.Width - native.Size.Width) > 1 || Math.Abs(area.Height - native.Size.Height) > 1))
                throw new InvalidDataException($"Page {pageIndex + 1}: different page dimensions ({area.Width}×{area.Height} vs {native.Size}).");
            double scale = (smoke ? 192 : 384) / Math.Max(area.Width, area.Height);
            var preview = new Tile(new(pageIndex, -1, -1, 0, 0, 0), area,
                Math.Max(1, (int)Math.Round(area.Width * scale)), Math.Max(1, (int)Math.Round(area.Height * scale)), 0, 0);
            var rendered = app.Render(preview, CancellationToken.None);
            using var surface = rendered.Surface;
            var pixels = surface.GetPixelBytes();
            if (pixels.Length != preview.Width * preview.Height * 4)
                throw new InvalidDataException("Unexpected preview size.");
            bool placeholder = rendered.Backend.Contains("placeholder", StringComparison.OrdinalIgnoreCase);
            if (!rendered.Backend.StartsWith("Slug", StringComparison.OrdinalIgnoreCase) ||
                expectedPlaceholder.HasValue && placeholder != expectedPlaceholder)
                throw new InvalidDataException($"Unexpected page {pageIndex + 1} backend: {rendered.Backend}.");
            markedDocument |= placeholder;
            if (placeholder)
            {
                bool wholePage = rendered.Backend == "Slug (page placeholder)";
                if (smoke || passing)
                    Console.WriteLine($"{rendered.Backend} {Path.GetRelativePath(corpus, path)}#page={pageIndex + 1}");
                if (wholePage) pageNotices++;
                else localMarkers++;
                if ((wholePage || expectedPlaceholder == true) && IsWhite(pixels))
                    throw new InvalidDataException($"Page {pageIndex + 1}: a placeholder page rendered completely white.");
                if (!smoke && Path.GetFileName(path) == "veraPDF test suite 6-3-3-t01-fail-p.pdf")
                {
                    // The only painted object is the widget at /Rect [31.9371 416.754 86.9108 469.634].
                    var marker = new Rect(preview.Width * .06, preview.Height * .057,
                        preview.Width * .118, preview.Height * .114);
                    if (wholePage) throw new InvalidDataException("Expected an object-level marker.");
                    for (int i = 0; i < pixels.Length; i += 4)
                        if (pixels[i] < 245 && !marker.Contains(new Point(i / 4 % preview.Width, i / 4 / preview.Width)))
                            throw new InvalidDataException("A widget placeholder painted outside its bounds.");
                }
            }
            if (!smoke && native != null)
            {
                double previewError = 0;
                // The test PDF's unextended concentric radial shading only paints the annulus.
                // Windows fills its center, so verify the PDF geometry directly for this fixture.
                bool ring = Path.GetFileName(path) == "veraPDF test suite 6-2-4-3-t04-fail-g.pdf" &&
                    path.Contains("PDF_A-4", StringComparison.OrdinalIgnoreCase);
                if (ring && !placeholder)
                {
                    VerifyRing(preview, pixels);
                    geometryChecked++;
                }
                else if (!placeholder)
                {
                    previewError = await Compare(native, preview, pixels, expectedPlaceholder == false);
                }
                // Offset the source on both axes and use the production 2x supersampling path.
                var crop = ring
                    ? new Rect(area.Width * .1, area.Height * .3, area.Width * .65, area.Height * .45)
                    : CropAroundInk(preview, pixels, 280, 196);
                var tile = new Tile(new(pageIndex, 1, 1, 1, 0, 0), crop, 280, 196, 0, 0);
                var detail = app.Render(tile, CancellationToken.None);
                using var detailSurface = detail.Surface;
                if (detail.Backend != rendered.Backend)
                    throw new InvalidDataException("Detail and preview selected different page backends.");
                if (ring && !placeholder)
                    VerifyRing(tile, detailSurface.GetPixelBytes());
                else if (!placeholder)
                {
                    double detailError = await Compare(native, tile, detailSurface.GetPixelBytes(), requireInk: false);
                    compared++;
                    bool mismatch = previewError > .35 || detailError > .35;
                    if (!passing || mismatch)
                        Console.WriteLine($"{(mismatch ? "MISMATCH" : "MATCH")} {Path.GetRelativePath(corpus, path)}#page={pageIndex + 1} preview={Describe(previewError)} tile={Describe(detailError)}");
                    if (mismatch)
                    {
                        mismatchPages++;
                        failedFiles.Add(path);
                    }
                }
            }
            pages++;
        }
        if (markedDocument) withPlaceholder++;
    }
    catch (Exception error)
    {
        Console.Error.WriteLine($"FAIL {path}: {error}");
        readOrRenderErrors++;
        failedFiles.Add(path);
    }
    if ((smoke || passing) && documents % 100 == 0)
        Console.WriteLine($"Processed {documents} files ({withPlaceholder} with placeholders, {mismatchPages} image mismatches, {readOrRenderErrors} errors).");
}
Console.WriteLine($"Files: {documents}  Pages rendered: {pages}  Files with placeholders: {withPlaceholder}  Full-page placeholders: {pageNotices}  Pages with local markers: {localMarkers}  Windows comparisons (pages): {compared}  Image mismatches (pages): {mismatchPages}  Geometry checks (pages): {geometryChecked}  Read/render errors: {readOrRenderErrors}  Failed files: {failedFiles.Count}");
return failedFiles.Count == 0 && documents != 0 ? 0 : 1;

static string Describe(double difference) =>
    double.IsPositiveInfinity(difference) ? "ink on blank reference" : difference.ToString("P1");

static bool IsWhite(byte[] bgra)
{
    for (int i = 0; i < bgra.Length; i += 4)
        if (Math.Min(bgra[i], Math.Min(bgra[i + 1], bgra[i + 2])) < 245) return false;
    return true;
}

// Keep the comparison tile on painted content, including on documents with a single small glyph.
static Rect CropAroundInk(Tile preview, byte[] pixels, int tileWidth, int tileHeight)
{
    int best = 0, bestRow = 0, bestCol = 0;
    for (int row = 0; row < preview.Height; row += 4)
    for (int col = 0; col < preview.Width; col += 4)
    {
        int ink = 0;
        for (int y = row; y < Math.Min(preview.Height, row + 4); y++)
        for (int x = col; x < Math.Min(preview.Width, col + 4); x++)
        {
            int i = (y * preview.Width + x) * 4;
            ink += 255 - Math.Min(pixels[i], Math.Min(pixels[i + 1], pixels[i + 2]));
        }
        if (ink > best) (best, bestRow, bestCol) = (ink, row, col);
    }
    var area = preview.Area;
    // Match the density in both dimensions and align the origin with a pixel in the reference page.
    double scale = Math.Max(2 * preview.Width / area.Width, Math.Max(tileWidth / area.Width, tileHeight / area.Height));
    int fullWidth = (int)Math.Ceiling(area.Width * scale), fullHeight = (int)Math.Ceiling(area.Height * scale);
    int left = Math.Clamp((int)((bestCol + 2d) / preview.Width * fullWidth) - tileWidth / 2, 0, fullWidth - tileWidth);
    int top = Math.Clamp((int)((bestRow + 2d) / preview.Height * fullHeight) - tileHeight / 2, 0, fullHeight - tileHeight);
    return new Rect(left * area.Width / fullWidth, top * area.Height / fullHeight,
        tileWidth * area.Width / fullWidth, tileHeight * area.Height / fullHeight);
}

static void VerifyRing(Tile tile, byte[] pixels)
{
    // /MediaBox [0 0 500 500], /Coords [250 250 80 250 250 100], default /Extend.
    foreach (var (x, ink) in new[] { (250, false), (340, true), (363, false) })
    {
        const double dip = 96.0 / 72;
        int px = (int)((x * dip - tile.Area.X) * tile.Width / tile.Area.Width);
        int py = (int)((250 * dip - tile.Area.Y) * tile.Height / tile.Area.Height);
        if (px < 0 || py < 0 || px >= tile.Width || py >= tile.Height)
            throw new InvalidDataException("Radial shading probe is outside the tile.");
        int i = 4 * (py * tile.Width + px);
        bool colored = Math.Min(pixels[i], Math.Min(pixels[i + 1], pixels[i + 2])) < 220;
        if (colored != ink)
            throw new InvalidDataException($"Radial shading probe at ({x},250) expected colored={ink}.");
    }
}

static async Task<double> Compare(NativePdf.PdfPage page, Tile tile, byte[] actual, bool requireInk)
{
    using var stream = new InMemoryRandomAccessStream();
    uint fullWidth = (uint)Math.Round(page.Size.Width * tile.Width / tile.Area.Width);
    uint fullHeight = (uint)Math.Round(page.Size.Height * tile.Height / tile.Area.Height);
    await page.RenderToStreamAsync(stream, new NativePdf.PdfPageRenderOptions
    {
        DestinationWidth = fullWidth,
        DestinationHeight = fullHeight,
        BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255),
        IsIgnoringHighContrast = true,
        BitmapEncoderId = BitmapEncoder.PngEncoderId,
    });
    stream.Seek(0);
    var decoder = await BitmapDecoder.CreateAsync(stream);
    // The stream renderer may apply Windows display scaling to both output dimensions.
    var transform = new BitmapTransform
    {
        ScaledWidth = fullWidth, ScaledHeight = fullHeight,
        Bounds = new BitmapBounds
        {
            X = (uint)Math.Round(tile.Area.X * fullWidth / page.Size.Width),
            Y = (uint)Math.Round(tile.Area.Y * fullHeight / page.Size.Height),
            Width = (uint)tile.Width, Height = (uint)tile.Height,
        },
        InterpolationMode = BitmapInterpolationMode.Fant,
    };
    var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
        transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
    var reference = data.DetachPixelData();
    if (requireInk && (IsWhite(actual) || IsWhite(reference)))
        throw new InvalidDataException("Expected a nonempty reference and rendered page.");

    // Compare local ink per color channel. White margins cannot dilute the error, and
    // antialiasing/hinting that distributes the same ink within a 4x4 cell is tolerated.
    long delta = 0, ink = 0;
    for (int top = 0; top < tile.Height; top += 4)
    for (int left = 0; left < tile.Width; left += 4)
    for (int c = 0; c < 3; c++)
    {
        int actualSum = 0, referenceSum = 0;
        for (int y = top; y < Math.Min(top + 4, tile.Height); y++)
        for (int x = left; x < Math.Min(left + 4, tile.Width); x++)
        {
            int offset = 4 * (y * tile.Width + x) + c;
            // WIC resampling sometimes produces a 253-gray edge on a white reference tile.
            referenceSum += Math.Max(0, 250 - reference[offset]);
            actualSum += Math.Max(0, 250 - actual[offset]);
        }
        delta += Math.Abs(actualSum - referenceSum);
        ink += referenceSum;
    }
    if (ink == 0) return delta == 0 ? 0 : double.PositiveInfinity;
    return (double)delta / ink;
}
