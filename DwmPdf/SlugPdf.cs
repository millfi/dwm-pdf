using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.UI;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Outline.Destinations;
using UglyToad.PdfPig.Tokenization.Scanner;
using UglyToad.PdfPig.Tokens;
using UglyToad.PdfPig.Util;
using Windows.Foundation;
using Windows.Storage;
using PigDocument = UglyToad.PdfPig.PdfDocument;

namespace DwmPdf.SlugPdf;

internal sealed class PdfDocument : IDisposable
{
    private readonly Stream _source;
    private readonly PigDocument _document;
    private readonly PageGeometry?[] _geometry;
    private readonly GlyphRasterizer _raster;
    private readonly bool _requiresFormLayout;

    private PdfDocument(Stream source, PigDocument document)
    {
        _source = source;
        _document = document;
        _geometry = new PageGeometry?[document.NumberOfPages];
        _requiresFormLayout = RequiresFormLayout(document);
        document.AddPageFactory(new PageGeometryFactory(document.Structure.TokenScanner));
        _raster = new GlyphRasterizer(document);
    }

    public static async Task<PdfDocument> LoadFromFileAsync(StorageFile file, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var source = await file.OpenStreamForReadAsync();
        PigDocument? document = null;
        try
        {
            cancel.ThrowIfCancellationRequested();
            document = PigDocument.Open(source, new()
            {
                UseLenientParsing = true,
                SkipMissingFonts = false,
                FilterProvider = PdfImageFilters.Instance
            });
            cancel.ThrowIfCancellationRequested();
            return new PdfDocument(source, document);
        }
        catch
        {
            document?.Dispose();
            source.Dispose();
            throw;
        }
    }

    public uint PageCount => (uint)_geometry.Length;

    private static bool RequiresFormLayout(PigDocument document)
    {
        var catalog = document.Structure.Catalog.CatalogDictionary;
        var scanner = document.Structure.TokenScanner;
        if (catalog.TryGetOptionalTokenDirect<BooleanToken>(NameToken.Create("NeedsRendering"), scanner, out var needsRendering) &&
            needsRendering.Data) return true;
        // Hybrid forms can supply ordinary PDF widget appearances. An XFA packet
        // with no AcroForm fields requires a form layout engine to display its data.
        return catalog.TryGetOptionalTokenDirect<DictionaryToken>(NameToken.AcroForm, scanner, out var form) &&
            form.ContainsKey(NameToken.Xfa) &&
            (!form.TryGetOptionalTokenDirect<ArrayToken>(NameToken.Fields, scanner, out var fields) || fields.Length == 0);
    }

    public PdfPage GetPage(uint index)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, PageCount);
        if (_geometry[index] is not { } geometry)
        {
            try { geometry = _document.GetPage<PageGeometry>((int)index + 1); }
            catch (Exception ex) when (ex is PdfDocumentFormatException or ArgumentException or InvalidOperationException)
            {
                geometry = PageGeometry.Placeholder;
            }
            _geometry[index] = geometry;
        }
        return new PdfPage(_raster, (int)index, geometry, _requiresFormLayout);
    }

    public void Dispose()
    {
        _raster.Dispose();
        _document.Dispose();
        _source.Dispose();
    }
}

internal sealed record PageGeometry(Size Size, bool Valid)
{
    // A damaged page dictionary can still occupy a visible, selectable page in the viewer.
    internal static readonly PageGeometry Placeholder = new(new Size(816, 1056), false);
}

// Layout visits every page at open, including the 10,000-page corpus fixture.
// This factory reads only the page tree; glyphs, images and content streams stay lazy.
internal sealed class PageGeometryFactory(IPdfTokenScanner scanner) : IPageFactory<PageGeometry>
{
    public PageGeometry Create(int number, DictionaryToken page, PageTreeMembers members, NamedDestinations destinations)
    {
        if (GlyphPageBounds.Visible(page, members, scanner) is not { } crop) return PageGeometry.Placeholder;
        double unit = page.TryGetOptionalTokenDirect<NumericToken>(NameToken.UserUnit, scanner, out var userUnit)
            ? userUnit.Double : 1;
        double width = crop.Width * unit * (96d / 72);
        double height = crop.Height * unit * (96d / 72);
        if (width <= 0 || height <= 0 || !float.IsFinite((float)width) || !float.IsFinite((float)height))
            return PageGeometry.Placeholder;
        int rotation = page.TryGetOptionalTokenDirect<NumericToken>(NameToken.Rotate, scanner, out var rotate)
            ? rotate.Int : members.Rotation;
        return rotation % 90 != 0 ? PageGeometry.Placeholder :
            new PageGeometry(rotation % 180 == 0 ? new Size(width, height) : new Size(height, width), true);
    }
}

internal sealed class PdfPage(GlyphRasterizer raster, int index, PageGeometry geometry, bool requiresFormLayout) : IDisposable
{
    internal GlyphRasterizer Raster => raster;
    internal int Index => index;
    internal bool CanDraw => geometry.Valid && !requiresFormLayout;
    internal string PlaceholderText => requiresFormLayout ? "未対応の PDF フォーム" : "未対応の PDF ページ";
    public Size Size => geometry.Size;
    public void Dispose() { }
}

internal sealed class PdfRenderer : IDisposable
{
    // Win2D obtains the device from the drawing session. Shader resources belong to the document.
    public PdfRenderer(CanvasDevice device) { }

    public string RenderPageToDeviceContext(PdfPage page, CanvasDrawingSession ds, Rect source,
        uint width, uint height, CancellationToken cancel, int samples = 1)
    {
        cancel.ThrowIfCancellationRequested();
        if (page.CanDraw && page.Raster.TryDrawPage(page.Index, ds, source, width, height, cancel, samples))
            return page.Raster.HasPlaceholders(page.Index) ? "Slug (object placeholder)" : "Slug";

        using var clip = ds.CreateLayer(1, new Rect(0, 0, width, height));
        var saved = ds.Transform;
        ds.Transform = Matrix3x2.CreateTranslation(-(float)source.X, -(float)source.Y) *
            Matrix3x2.CreateScale((float)(width / source.Width), (float)(height / source.Height)) * saved;
        try
        {
            var bounds = new Rect(0, 0, page.Size.Width, page.Size.Height);
            new GlyphPlaceholder(bounds).Draw(ds);
            ds.DrawText(page.PlaceholderText, new Vector2(8, 8), Colors.Black);
        }
        finally { ds.Transform = saved; }
        return "Slug (page placeholder)";
    }

    public void Dispose() { }
}
