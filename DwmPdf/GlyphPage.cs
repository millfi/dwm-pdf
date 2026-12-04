using System.Numerics;
using Microsoft.Graphics.Canvas;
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
using Windows.Foundation;
using Windows.UI;

namespace DwmPdf;

internal abstract record PagePaint
{
    public PathClip? Clip { get; init; }
    internal AnnotationPlacement? Annotation { get; set; }
    internal Matrix3x2 Destination(Matrix3x2 pageToDestination, int samples) =>
        Annotation?.ToDestination(pageToDestination, samples) ?? pageToDestination;
    public UglyToad.PdfPig.Graphics.Core.BlendMode Blend { get; init; }
}
internal abstract record CanvasPaint : PagePaint
{
    public abstract void Draw(CanvasDrawingSession ds);
}
internal sealed record Glyph(GlyphOutline Outline, Matrix3x2 LocalToPage, Vector4 Ink, bool EvenOdd = false) : PagePaint
{
    public bool IsFilledRectangle { get; init; }
}

internal sealed record GlyphPlaceholder(Rect Bounds) : CanvasPaint
{
    public override void Draw(CanvasDrawingSession ds)
    {
        if (Bounds.Width <= 0 || Bounds.Height <= 0) return;
        var edge = Color.FromArgb(255, 148, 103, 54);
        ds.FillRectangle(Bounds, Color.FromArgb(255, 248, 238, 217));
        float width = (float)Math.Min(1.5, Math.Min(Bounds.Width, Bounds.Height) / 12);
        ds.DrawRectangle(Bounds, edge, width);
        ds.DrawLine((float)Bounds.Left, (float)Bounds.Top, (float)Bounds.Right, (float)Bounds.Bottom, edge, width);
        ds.DrawLine((float)Bounds.Left, (float)Bounds.Bottom, (float)Bounds.Right, (float)Bounds.Top, edge, width);
    }
}

internal sealed record GlyphPage(List<PagePaint> Paints, string? UnsupportedReason = null)
{
    internal PageBlendSpace? BlendSpace { get; init; }
}

internal sealed class GlyphPageFactory(IPdfTokenScanner scanner, IResourceStore resources,
    ILookupFilterProvider filters, IPageContentParser parser, ParsingOptions options)
    : BasePageFactory<GlyphPage>(scanner, resources, filters, parser is PageContentParser
        ? new PageContentParser(GlyphOperationFactory.Instance, new StackDepthGuard(options.MaxStackDepth), options.UseLenientParsing)
        : parser, options), IPageFactory<GlyphPage>
{
    GlyphPage IPageFactory<GlyphPage>.Create(int number, DictionaryToken page, PageTreeMembers members, NamedDestinations destinations)
    {
        if (GlyphPageBounds.Visible(page, members, PdfScanner) is not { } box) return new([], "Invalid page bounds");
        // BasePageFactory uses a leaf CropBox to compute the page-space CTM.
        var crop = new ArrayToken([new NumericToken(box.Left), new NumericToken(box.Bottom),
            new NumericToken(box.Right), new NumericToken(box.Top)]);
        return base.Create(number, page.With(NameToken.CropBox, crop), members, destinations);
    }

    protected override GlyphPage ProcessPage(int number, DictionaryToken page, NamedDestinations destinations,
        MediaBox media, CropBox crop, UserSpaceUnit unit, PageRotationDegrees rotation,
        TransformationMatrix initialMatrix, IReadOnlyList<IGraphicsStateOperation> operations)
    {
        try
        {
            var blendSpace = PageBlendSpace.Read(page, PdfScanner, ResourceStore, FilterProvider);
            double userUnit = page.TryGet<NumericToken>(NameToken.UserUnit, PdfScanner, out var unitToken)
                ? unitToken.Data : 1;
            if (!double.IsFinite(userUnit) || userUnit <= 0) return new([], "Invalid UserUnit");
            GlyphProcessor CreateProcessor(TransformationMatrix transform) => new(number, this, crop, unit, rotation, transform, userUnit);
            var result = CreateProcessor(initialMatrix).Process(number, operations);
            GlyphAnnotations.Append(page, PdfScanner, ResourceStore, number, initialMatrix, CreateProcessor, result);
            return result with { BlendSpace = blendSpace };
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            return new([], ex.Message);
        }
    }
}

internal sealed partial class GlyphProcessor(int page, GlyphPageFactory factory, CropBox crop, UserSpaceUnit unit,
    PageRotationDegrees rotation, TransformationMatrix matrix, double userUnit = 1)
    : BaseStreamProcessor<GlyphPage>(page, factory.ResourceStore, factory.PdfScanner, factory.PageContentParser,
        factory.FilterProvider, crop, unit, rotation, matrix, factory.ParsingOptions)
{
    private readonly Dictionary<(IFont, int), GlyphOutline?> _outlines = [];
    private readonly List<PagePaint> _paints = [];
    private readonly CropBox _cropBox = crop;
    private readonly GlyphPageFactory _factory = factory;
    private readonly double _userUnit = userUnit;
    private GlyphProcessor CreateChild(TransformationMatrix transform) =>
        new(PageNumber, _factory, _cropBox, UserSpaceUnit, Rotation, transform, _userUnit);
    internal Matrix3x2 PdfToPage { get; } = new((float)(96d / 72 * userUnit), 0, 0,
        (float)(-96d / 72 * userUnit), 0,
        (float)((rotation.SwapsAxis ? crop.Bounds.Width : crop.Bounds.Height) * userUnit * (96d / 72)));

    public override GlyphPage Process(int pageNumber, IReadOnlyList<IGraphicsStateOperation> operations)
    {
        ProcessOperations(operations);
        return new(_paints);
    }

    protected override void ProcessOperations(IReadOnlyList<IGraphicsStateOperation> operations)
    {
        int compatibilityDepth = 0;
        foreach (var op in operations)
        {
            if (op.Operator == "BX") { compatibilityDepth++; continue; }
            if (op.Operator == "EX") { compatibilityDepth = Math.Max(0, compatibilityDepth - 1); continue; }
            if (compatibilityDepth != 0 && op is UnknownPdfOperation and not InvalidPdfOperation) continue;
            if (op.Operator is not ("q" or "Q" or "cm" or "BT" or "ET" or "Tf" or "Tm" or "Td" or "TD" or "T*"
                or "TL" or "Tc" or "Tw" or "Tz" or "Ts" or "Tr" or "Tj" or "TJ" or "'" or "\"" or "gs"
                or "g" or "G" or "rg" or "RG" or "k" or "K" or "cs" or "CS" or "sc" or "SC" or "scn" or "SCN"
                or "m" or "l" or "c" or "v" or "y" or "h" or "re" or "w" or "J" or "j" or "M" or "d"
                or "f" or "F" or "f*" or "S" or "s" or "B" or "b" or "B*" or "b*" or "W" or "W*" or "n"
                or "Do" or "BI" or "ID" or "EI" or "BMC" or "BDC" or "EMC" or "MP" or "DP" or "sh"
                or "i" or "ri"))
                throw new NotSupportedException($"PDF operator {op.Operator}");
            // Hidden marked content can change graphics/text state. Execute it
            // so later visible content sees the correct text position and CTM.
            int firstPaint = _paints.Count;
            RunWithBlend(op);
            ApplySourceProfile(op);
            if (_markedVisibility.TryPeek(out bool visible) && !visible && _paints.Count > firstPaint)
                _paints.RemoveRange(firstPaint, _paints.Count - firstPaint);
        }
    }

    public override void RenderGlyph(IFont font, CurrentGraphicsState state, double fontSize, double pointSize,
        int code, string unicode, long offset, in TransformationMatrix rendering, in TransformationMatrix text,
        in TransformationMatrix transform, CharacterBoundingBox bounds)
    {
        var mode = state.FontState.TextRenderingMode;
        var toPdf = rendering.Multiply(text).Multiply(transform);
        if (font is IType3Font type3 && TryPaintType3(type3, code, toPdf)) return;
        if (mode == TextRenderingMode.Neither && font is not IType3Font) return;
        if (mode == TextRenderingMode.Fill && PaintPatternGlyph(font, code, toPdf)) return;
        var localToPage = new Matrix3x2((float)toPdf.A, (float)toPdf.B, (float)toPdf.C, (float)toPdf.D,
            (float)toPdf.E, (float)toPdf.F) * PdfToPage;

        if (!_outlines.TryGetValue((font, code), out var outline))
        {
            outline = font is not IType3Font && font.TryGetNormalisedPath(code, out var paths)
                ? new GlyphOutline(paths) : font is IType3Font ? null : GlyphFontFallback.TryGetOutline(font, code, unicode);
            _outlines[(font, code)] = outline;
        }
        if (outline is not null && mode != TextRenderingMode.Fill)
        {
            var paths = font.TryGetNormalisedPath(code, out var embeddedPaths)
                ? embeddedPaths : GlyphFontFallback.GetPaths(font, code, unicode);
            if (paths is not null)
            {
                RenderTextPath(paths, outline, localToPage, state);
                return;
            }
        }
        if (outline is null || mode != TextRenderingMode.Fill)
        {
            if (mode >= TextRenderingMode.FillClip) throw new NotSupportedException("Missing text clipping outline");
            // Missing font programs can supply an advance and a zero-height metric box.
            // Give missing glyphs a conventional ascent/descent in normalized text space.
            var metrics = bounds.GlyphBounds;
            var min = new Vector2((float)metrics.Left, (float)metrics.Bottom);
            var max = new Vector2((float)metrics.Right, (float)metrics.Top);
            if (!(max.Y > min.Y)) (min.Y, max.Y) = (-0.2f, 0.8f);
            if (!(max.X > min.X)) (min.X, max.X) = (0, (float)(bounds.Width > 0 ? bounds.Width : 0.6));
            var box = GlyphRasterizer.TransformBounds(min, max, localToPage);
            _paints.Add(new GlyphPlaceholder(box) { Clip = CurrentClip });
        }
        else if (outline.Min != outline.Max)
        {
            _paints.Add(new Glyph(outline, localToPage, GlyphColor.Ink(state)) { Clip = CurrentClip });
        }
    }

}
