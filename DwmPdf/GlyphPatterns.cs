using System.Numerics;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Graphics.Colors;
using UglyToad.PdfPig.PdfFonts;
using Windows.Foundation;

namespace DwmPdf;

internal sealed partial class GlyphProcessor
{
    private int _remainingPatternPaints = 32_768;
    private bool _insidePattern;

    private bool PaintPatternGlyph(IFont font, int code, TransformationMatrix transform)
    {
        if (GetCurrentState().ColorSpaceContext.CurrentNonStrokingColorSpace is not PatternColorSpaceDetails ||
            !font.TryGetNormalisedPath(code, out var outlines)) return false;
        return PaintPattern(outlines.Select(transform.Transform).ToArray(), FillingRule.NonZeroWinding);
    }

    private bool PaintPattern(PdfSubpath[] figures, FillingRule rule)
    {
        if (GetCurrentState().ColorSpaceContext.CurrentNonStrokingColorSpace is not PatternColorSpaceDetails)
            return false;
        if (PdfSubpath.GetBoundingRectangle(figures) is not { } shape) return true;
        var fillClip = new PathClip(CurrentClip, figures, rule, PdfToPage);
        Rect bounds = GlyphRasterizer.TransformBounds(new((float)shape.Left, (float)shape.Bottom),
            new((float)shape.Right, (float)shape.Top), PdfToPage);
        PaintPattern(bounds, fillClip, false);
        return true;
    }

    private bool PaintStrokePattern(PdfSubpath[] figures)
    {
        var state = GetCurrentState();
        if (state.ColorSpaceContext.CurrentStrokingColorSpace is not PatternColorSpaceDetails) return false;
        if (PdfSubpath.GetBoundingRectangle(figures) is not { } shape) return true;
        var pen = StrokePaint.Create(figures, state, PdfToPage, Windows.UI.Color.FromArgb(255, 0, 0, 0));
        if (pen is null) return true;
        if (pen.Width == 0) throw new NotSupportedException("Hairline pattern stroke");
        var bounds = GlyphRasterizer.TransformBounds(new((float)shape.Left, (float)shape.Bottom),
            new((float)shape.Right, (float)shape.Top), PdfToPage);
        // Include square caps and the longest permitted miter in the grid bounds.
        double radius = .5 * pen.Width * Math.Max(Math.Sqrt(2), pen.MiterLimit);
        var t = pen.PenToPage;
        double dx = radius * (Math.Abs(t.M11) + Math.Abs(t.M21));
        double dy = radius * (Math.Abs(t.M12) + Math.Abs(t.M22));
        var expanded = new Rect(bounds.X - dx, bounds.Y - dy, bounds.Width + 2 * dx, bounds.Height + 2 * dy);
        PaintPattern(expanded, PathClip.ForStroke(CurrentClip, pen), true);
        return true;
    }

    private void PaintPattern(Rect bounds, PathClip fillClip, bool stroke)
    {
        var state = GetCurrentState();
        var color = stroke ? state.CurrentStrokingColor : state.CurrentNonStrokingColor;
        try
        {
            // The pattern matrix maps into default user space, independent of
            // any cm operators used to construct the outline being filled.
            if (_insidePattern || GlyphColor.Opacity(state, stroke) != 1 ||
                color is not PatternColor pattern || pattern.ExtGState?.Data.Count > 0)
                throw new NotSupportedException("Pattern graphics state");
            var patternToPdf = pattern.Matrix.Multiply(PatternDefaultMatrix);
            if (pattern is ShadingPatternColor shading && shading.Shading.Background is null)
            {
                var child = CreateChild(patternToPdf);
                child.CurrentClip = fillClip;
                child._insidePattern = true;
                child.PaintResolvedShading(shading.Shading);
                _paints.AddRange(child._paints);
            }
            else if (pattern is TilingPatternColor { PaintType: PatternPaintType.Coloured } tiling)
                PaintTilingPattern(tiling, patternToPdf, bounds, fillClip);
            else throw new NotSupportedException("Unsupported pattern fill");
        }
        catch (NotSupportedException)
        {
            _paints.Add(new GlyphPlaceholder(bounds) { Clip = fillClip });
        }
    }

    private void PaintTilingPattern(TilingPatternColor pattern, TransformationMatrix patternToPdf,
        Rect fillBounds, PathClip fillClip)
    {
        var cell = CreateChild(TransformationMatrix.Identity);
        cell._insidePattern = true;
        var ops = GetFormOperations(pattern.PatternStream);
        // Replay the vector cell once, then share its outlines across repetitions.
        // Resource calls can recursively re-enter a pattern; restrict this fast path
        // to self-contained cells made of filled paths.
        if (ops.Count > 16_384 || ops.Any(op => op.Operator is not
            ("q" or "Q" or "cm" or "gs" or "g" or "rg" or "k" or "cs" or "sc" or "scn"
            or "m" or "l" or "c" or "v" or "y" or "h" or "re" or "f" or "F" or "f*" or "n")))
            throw new NotSupportedException("Pattern cell operators");
        if (pattern.Resources is not null) ResourceStore.LoadResourceDictionary(pattern.Resources);
        try { cell.ProcessOperations(ops); }
        finally { if (pattern.Resources is not null) ResourceStore.UnloadResourceDictionary(); }
        if (cell._paints.Count == 0) return;

        var box = pattern.BBox;
        var toPage = new Matrix3x2((float)patternToPdf.A, (float)patternToPdf.B, (float)patternToPdf.C,
            (float)patternToPdf.D, (float)patternToPdf.E, (float)patternToPdf.F) * PdfToPage;
        if (!Matrix3x2.Invert(toPage, out var toCell) || !Matrix3x2.Invert(PdfToPage, out var unmap))
            throw new NotSupportedException("Singular pattern matrix");
        // All cell outlines are in untransformed pattern coordinates. Require
        // containment so omitting the cell BBox clip cannot add ink.
        var inkMin = new Vector2(float.PositiveInfinity);
        var inkMax = new Vector2(float.NegativeInfinity);
        foreach (var item in cell._paints)
        {
            if (item is not Glyph { Clip: null } g || g.Outline.Min.X < box.Left || g.Outline.Max.X > box.Right ||
                g.Outline.Min.Y < box.Bottom || g.Outline.Max.Y > box.Top)
                throw new NotSupportedException("Pattern cell boundary");
            inkMin = Vector2.Min(inkMin, g.Outline.Min);
            inkMax = Vector2.Max(inkMax, g.Outline.Max);
        }

        var extent = GlyphRasterizer.TransformBounds(new((float)fillBounds.Left, (float)fillBounds.Top),
            new((float)fillBounds.Right, (float)fillBounds.Bottom), toCell);
        var (xFirst, cols) = Axis(extent.Left, extent.Right, inkMin.X, inkMax.X, pattern.XStep);
        var (yFirst, rows) = Axis(extent.Top, extent.Bottom, inkMin.Y, inkMax.Y, pattern.YStep);
        if (cols == 0 || rows == 0) return;
        long cells = (long)cols * rows;
        if (cells > _remainingPatternPaints / cell._paints.Count)
            throw new NotSupportedException("Pattern repetition limit");
        _remainingPatternPaints -= (int)cells * cell._paints.Count;
        for (int row = 0; row < rows; row++)
        for (int col = 0; col < cols; col++)
        {
            var translate = Matrix3x2.CreateTranslation((float)((xFirst + col) * Math.Abs(pattern.XStep)),
                (float)((yFirst + row) * Math.Abs(pattern.YStep)));
            var placement = unmap * translate * toPage;
            foreach (Glyph glyph in cell._paints)
                _paints.Add(glyph with { LocalToPage = glyph.LocalToPage * placement, Clip = fillClip });
        }
    }

    private static (double First, int Count) Axis(double lo, double hi, double boxLo, double boxHi, double step)
    {
        step = Math.Abs(step);
        double first = Math.Ceiling((lo - boxHi) / step), last = Math.Floor((hi - boxLo) / step);
        double count = Math.Max(0, last - first + 1);
        if (!double.IsFinite(count) || count > int.MaxValue || Math.Abs(first) > (1L << 52))
            throw new NotSupportedException("Pattern step or extent");
        return (first, (int)count);
    }
}
