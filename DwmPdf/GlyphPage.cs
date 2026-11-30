using System.Numerics;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Filters;
using UglyToad.PdfPig.Geometry;
using UglyToad.PdfPig.Graphics;
using UglyToad.PdfPig.Graphics.Operations;
using UglyToad.PdfPig.Outline.Destinations;
using UglyToad.PdfPig.Parser;
using UglyToad.PdfPig.PdfFonts;
using UglyToad.PdfPig.Tokenization.Scanner;
using UglyToad.PdfPig.Tokens;

namespace DwmPdf;

internal sealed record Glyph(GlyphOutline Outline, Vector2 Origin, Vector2 Scale, Vector4 Ink);
internal sealed record GlyphPage(List<Glyph> Glyphs)
{
    public static readonly GlyphPage Fallback = new([]);
}

// PdfPig supplies font decoding, glyph advances and text/graphics state.
// Only accept pages we can replay in full; keep unsupported painting in the OS renderer.
internal sealed class GlyphPageFactory(IPdfTokenScanner scanner, IResourceStore resources,
    ILookupFilterProvider filters, IPageContentParser parser, ParsingOptions options)
    : BasePageFactory<GlyphPage>(scanner, resources, filters, parser, options)
{
    protected override GlyphPage ProcessPage(int number, DictionaryToken page, NamedDestinations destinations,
        MediaBox media, CropBox crop, UserSpaceUnit unit, PageRotationDegrees rotation,
        TransformationMatrix initialMatrix, IReadOnlyList<IGraphicsStateOperation> operations)
    {
        if (rotation.Value != 0 || unit.PointMultiples != 1 || page.ContainsKey(NameToken.Annots) ||
            page.ContainsKey(NameToken.Group) || operations.Any(op => op.Operator is not
               ("q" or "Q" or "cm" or "BT" or "ET" or "Tf" or "Tm" or "Td" or "TD" or "T*"
                or "TL" or "Tc" or "Tw" or "Tz" or "Ts" or "Tr" or "Tj" or "TJ" or "'" or "\""
                or "rg" or "g" or "RG" or "G")))
            return GlyphPage.Fallback;
        try
        {
            return new GlyphProcessor(number, this, crop, unit, rotation, initialMatrix).Process(number, operations);
        }
        catch (NotSupportedException) { return GlyphPage.Fallback; }
    }
}

internal sealed class GlyphProcessor(int page, GlyphPageFactory factory, CropBox crop, UserSpaceUnit unit,
    PageRotationDegrees rotation, TransformationMatrix matrix)
    : BaseStreamProcessor<GlyphPage>(page, factory.ResourceStore, factory.PdfScanner, factory.PageContentParser,
        factory.FilterProvider, crop, unit, rotation, matrix, factory.ParsingOptions)
{
    private readonly Dictionary<(IFont, int), GlyphOutline> _outlines = [];
    private readonly List<Glyph> _glyphs = [];
    private readonly double _pageHeight = crop.Bounds.Height;

    public override GlyphPage Process(int pageNumber, IReadOnlyList<IGraphicsStateOperation> operations)
    {
        ProcessOperations(operations);
        return new(_glyphs);
    }

    public override void RenderGlyph(IFont font, CurrentGraphicsState state, double fontSize, double pointSize,
        int code, string unicode, long offset, in TransformationMatrix rendering, in TransformationMatrix text,
        in TransformationMatrix transform, CharacterBoundingBox bounds)
    {
        if (state.FontState.TextRenderingMode != TextRenderingMode.Fill || font.IsVertical || font is IType3Font)
            throw new NotSupportedException();
        if (!_outlines.TryGetValue((font, code), out var outline))
        {
            if (!font.TryGetNormalisedPath(code, out var paths)) throw new NotSupportedException();
            _outlines[(font, code)] = outline = new GlyphOutline(paths);
        }
        if (outline.Min == outline.Max) return;
        var toPage = rendering.Multiply(text).Multiply(transform);
        var (x, y) = toPage.Transform(0, 0);
        var (xx, xy) = toPage.Transform(1, 0);
        var (yx, yy) = toPage.Transform(0, 1);
        if (Math.Abs(xy - y) > 1e-6 || Math.Abs(yx - x) > 1e-6 || xx <= x || yy <= y)
            throw new NotSupportedException();
        var (r, g, b) = state.CurrentNonStrokingColor.ToRGBValues();
        const float dip = 96f / 72f;
        _glyphs.Add(new(outline, new((float)x * dip, (float)(_pageHeight - y) * dip),
            new((float)(xx - x) * dip, (float)(y - yy) * dip), new((float)r, (float)g, (float)b, 1)));
    }

    // BaseStreamProcessor requires these paint callbacks even for a text-only consumer.
    public override void BeginSubpath() => throw new NotSupportedException();
    public override PdfPoint? CloseSubpath() => throw new NotSupportedException();
    public override void StrokePath(bool close) => throw new NotSupportedException();
    public override void FillPath(FillingRule rule, bool close) => throw new NotSupportedException();
    public override void FillStrokePath(FillingRule rule, bool close) => throw new NotSupportedException();
    public override void MoveTo(double x, double y) => throw new NotSupportedException();
    public override void BezierCurveTo(double x, double y, double x3, double y3) => throw new NotSupportedException();
    public override void BezierCurveTo(double x1, double y1, double x2, double y2, double x3, double y3) => throw new NotSupportedException();
    public override void LineTo(double x, double y) => throw new NotSupportedException();
    public override void Rectangle(double x, double y, double width, double height) => throw new NotSupportedException();
    public override void EndPath() => throw new NotSupportedException();
    public override void ClosePath() => throw new NotSupportedException();
    public override void ModifyClippingIntersect(FillingRule rule) => throw new NotSupportedException();
    protected override void ClipToRectangle(PdfRectangle rect, FillingRule rule) => throw new NotSupportedException();
    protected override void RenderInlineImage(InlineImage image) => throw new NotSupportedException();
    protected override void RenderXObjectImage(XObjectContentRecord image) => throw new NotSupportedException();
    public override void BeginMarkedContent(NameToken name, NameToken? props, DictionaryToken? dict) => throw new NotSupportedException();
    public override void EndMarkedContent() => throw new NotSupportedException();
    public override void PaintShading(NameToken name) => throw new NotSupportedException();
}
