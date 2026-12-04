using System.Numerics;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Graphics.Operations;
using UglyToad.PdfPig.Graphics.Operations.ClippingPaths;
using UglyToad.PdfPig.Graphics.Operations.General;
using UglyToad.PdfPig.Graphics.Operations.PathConstruction;
using UglyToad.PdfPig.Graphics.Operations.PathPainting;
using UglyToad.PdfPig.Parser.Parts;
using UglyToad.PdfPig.Tokenization.Scanner;
using UglyToad.PdfPig.Tokens;
using Windows.Foundation;

namespace DwmPdf;

internal sealed partial class GlyphProcessor
{
    internal IReadOnlyList<IGraphicsStateOperation> ReadAppearance(StreamToken stream) => GetFormOperations(stream);
}

// ISO 32000-1, 12.5.3. The upper-left corner follows the page even when
// the appearance keeps its screen size or its unrotated orientation.
internal sealed record AnnotationPlacement(Vector2 Anchor, float CounterRotation, bool FixedSize)
{
    internal Matrix3x2 ToDestination(Matrix3x2 pageToDestination, int samples)
    {
        var anchor = Vector2.Transform(Anchor, pageToDestination);
        var scale = FixedSize ? new Vector2(samples) : new Vector2(pageToDestination.M11, pageToDestination.M22);
        return Matrix3x2.CreateTranslation(-Anchor) * Matrix3x2.CreateRotation(CounterRotation) *
            Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(anchor);
    }
}

internal static class GlyphAnnotations
{
    internal static void Append(DictionaryToken page, IPdfTokenScanner scanner, IResourceStore resources,
        int pageNumber, TransformationMatrix initialMatrix, Func<TransformationMatrix, GlyphProcessor> processor,
        GlyphPage result)
    {
        if (!TryGet(page, NameToken.Annots, scanner, out ArrayToken annotations)) return;
        GlyphProcessor? pageProcessor = null;
        foreach (var token in annotations.Data)
        {
            if (!DirectObjectFinder.TryGet(token, scanner, out DictionaryToken? annotation)) continue;
            int flags = TryGet(annotation, NameToken.F, scanner, out NumericToken f) ? f.Int : 0;
            TryGet(annotation, NameToken.Subtype, scanner, out NameToken subtype);
            // Text notes have fixed size and orientation regardless of the F entry.
            if (subtype?.Data == "Text") flags |= 8 | 16;
            // Hidden and NoView suppress every subtype. Invisible only suppresses
            // nonstandard subtypes for which the viewer has no annotation handler.
            if ((flags & (2 | 32)) != 0 || (flags & 1) != 0 && !StandardSubtype(subtype?.Data) ||
                !TryBox(annotation, NameToken.Rect, scanner, out var rect)) continue;
            if (subtype?.Data == "Popup" &&
                (!TryGet(annotation, NameToken.Create("Open"), scanner, out BooleanToken open) || !open.Data)) continue;

            int first = result.Paints.Count;
            bool painted = false;
            try
            {
                bool canPaint = !annotation.ContainsKey(NameToken.Oc)
                    && (!TryGet(annotation, NameToken.Create("CA"), scanner, out NumericToken opacity) || opacity.Data == 1)
                    && (!TryGet(annotation, NameToken.Create("BM"), scanner, out NameToken blend) || blend.Data == "Normal");
                var appearance = NormalAppearance(annotation, scanner);
                painted = appearance is null
                    ? TryPaintDefault(subtype?.Data, annotation, rect, scanner, canPaint, pageNumber,
                        () => processor(initialMatrix), result)
                    : canPaint && TryPaintAppearance(appearance, rect, scanner, resources, pageNumber,
                        initialMatrix, processor, result);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
            {
                // Discard this appearance's private display list if decoding failed.
                System.Diagnostics.Debug.WriteLine(ex);
            }

            if (!painted)
            {
                var bounds = Bounds(rect, ToPage);
                result.Paints.Add(new GlyphPlaceholder(new Rect(bounds.Left, bounds.Bottom, bounds.Width, bounds.Height)));
            }
            if ((flags & (8 | 16)) != 0 && first < result.Paints.Count)
            {
                var origin = ToPage(rect.TopLeft);
                var right = ToPage(rect.TopRight);
                float angle = (flags & 16) == 0 ? 0 : -(float)Math.Atan2(right.Y - origin.Y, right.X - origin.X);
                var placement = new AnnotationPlacement(new((float)origin.X, (float)origin.Y), angle, (flags & 8) != 0);
                for (int i = first; i < result.Paints.Count; i++) result.Paints[i].Annotation = placement;
            }
        }
        PdfPoint ToPage(PdfPoint point)
        {
            pageProcessor ??= processor(initialMatrix);
            var (x, y) = initialMatrix.Transform(point.X, point.Y);
            var dip = Vector2.Transform(new((float)x, (float)y), pageProcessor.PdfToPage);
            return new PdfPoint(dip.X, dip.Y);
        }
    }

    private static bool StandardSubtype(string? name) => name is
        "Text" or "Link" or "FreeText" or "Line" or "Square" or "Circle" or "Polygon" or "PolyLine"
        or "Highlight" or "Underline" or "Squiggly" or "StrikeOut" or "Caret" or "Stamp" or "Ink"
        or "Popup" or "FileAttachment" or "Sound" or "Movie" or "Widget" or "Screen" or "PrinterMark"
        or "TrapNet" or "Watermark" or "3D" or "Redact" or "RichMedia" or "Projection";

    private static StreamToken? NormalAppearance(DictionaryToken annotation, IPdfTokenScanner scanner)
    {
        if (!TryGet(annotation, NameToken.Ap, scanner, out DictionaryToken appearances)) return null;
        if (TryGet(appearances, NameToken.N, scanner, out StreamToken normal)) return normal;
        if (TryGet(appearances, NameToken.N, scanner, out DictionaryToken states) &&
            TryGet(annotation, NameToken.As, scanner, out NameToken state) &&
            TryGet(states, state, scanner, out StreamToken selected)) return selected;
        return null;
    }

    private static bool TryPaintAppearance(StreamToken appearance, PdfRectangle rect, IPdfTokenScanner scanner,
        IResourceStore resources, int pageNumber, TransformationMatrix initialMatrix,
        Func<TransformationMatrix, GlyphProcessor> createProcessor, GlyphPage result)
    {
        var dictionary = appearance.StreamDictionary;
        if (dictionary.ContainsKey(NameToken.Group) || dictionary.ContainsKey(NameToken.Oc) ||
            !TryBox(dictionary, NameToken.Bbox, scanner, out var box)) return false;
        var formMatrix = TransformationMatrix.Identity;
        if (dictionary.ContainsKey(NameToken.Matrix))
        {
            if (!TryNumbers(dictionary, NameToken.Matrix, scanner, 6, out var values)) return false;
            formMatrix = TransformationMatrix.FromArray(values);
        }
        // ISO 32000-1, 12.5.5. Map the axis-aligned bounds of the transformed
        // appearance box onto Rect, then apply the page's crop and rotation.
        var transformedBox = Bounds(box, formMatrix.Transform);
        if (transformedBox.Width <= 0 || transformedBox.Height <= 0) return false;
        double sx = rect.Width / transformedBox.Width, sy = rect.Height / transformedBox.Height;
        var fit = TransformationMatrix.FromValues(sx, 0, 0, sy,
            rect.Left - transformedBox.Left * sx, rect.Bottom - transformedBox.Bottom * sy);
        var appearanceProcessor = createProcessor(formMatrix.Multiply(fit).Multiply(initialMatrix));
        var content = appearanceProcessor.ReadAppearance(appearance);
        var operations = ClippedAppearance(box);
        operations.AddRange(content);

        var ownResources = TryGet(dictionary, NameToken.Resources, scanner, out DictionaryToken resourceDictionary);
        if (ownResources) resources.LoadResourceDictionary(resourceDictionary);
        try
        {
            var rendered = appearanceProcessor.Process(pageNumber, operations);
            if (rendered.UnsupportedReason is not null) return false;
            result.Paints.AddRange(rendered.Paints);
            return true;
        }
        finally
        {
            if (ownResources) resources.UnloadResourceDictionary();
        }
    }

    private static bool TryPaintDefault(string? subtype, DictionaryToken annotation, PdfRectangle rect, IPdfTokenScanner scanner,
        bool canPaint, int pageNumber, Func<GlyphProcessor> createProcessor, GlyphPage result)
    {
        if (subtype == "Text" && canPaint)
        {
            if (TryGet(annotation, NameToken.Create("Name"), scanner, out NameToken icon) && icon.Data != "Note")
                return false;
            var color = Color(annotation, NameToken.C, scanner, new Vector3(1, .85f, .2f));
            if (color is not { } c) return false;
            double side = Math.Min(18, Math.Min(rect.Width, rect.Height));
            double x = rect.Left, y = rect.Top - side;
            // Text annotation viewers supply the default Note icon at the top-left.
            // The icon is a sheet with a folded corner and two lines of text.
            BeginNewSubpath Move(double u, double v) => new(x + side * u, y + side * v);
            AppendStraightLineSegment Line(double u, double v) => new(x + side * u, y + side * v);
            var note = createProcessor().Process(pageNumber, [
                new SetNonStrokeColorDeviceRgb(c.X, c.Y, c.Z), new SetStrokeColorDeviceRgb(.15, .15, .15),
                new SetLineWidth(side / 20), Move(.05, .05), Line(.95, .05), Line(.95, .7), Line(.7, .95),
                Line(.05, .95), CloseSubpath.Value, FillPathNonZeroWindingAndStroke.Value,
                Move(.7, .95), Line(.7, .7), Line(.95, .7),
                Move(.2, .52), Line(.8, .52), Move(.2, .32), Line(.65, .32), StrokePath.Value]);
            result.Paints.AddRange(note.Paints);
            return true;
        }
        if (canPaint && subtype is "Underline" or "StrikeOut" or "Squiggly")
            return PaintTextMarkup(subtype, annotation, rect, scanner, pageNumber, createProcessor, result);
        if (subtype is not ("Link" or "Square" or "Circle" or "Line" or "PolyLine" or "Polygon" or "Ink"))
            return false;
        if (!TrySolidWidth(annotation, scanner, out double width)) return false;
        var stroke = Color(annotation, NameToken.C, scanner, Vector3.Zero);
        var fill = subtype is "Square" or "Circle" or "Polygon" ? Color(annotation, NameToken.Ic, scanner, null) : null;
        bool hasStroke = width > 0 && stroke.HasValue;
        if (!hasStroke && fill is null) return true;
        if (!canPaint || annotation.ContainsKey(NameToken.Rd) || annotation.ContainsKey(NameToken.Le) ||
            annotation.ContainsKey(NameToken.Create("BE")) || annotation.ContainsKey(NameToken.Create("LL")) ||
            annotation.ContainsKey(NameToken.Create("Cap"))) return false;
        var ops = ClippedAppearance(rect);
        if (hasStroke && stroke is { } s)
        {
            ops.Add(new SetStrokeColorDeviceRgb(s.X, s.Y, s.Z));
            ops.Add(new SetLineWidth(width));
        }
        if (fill is { } f) ops.Add(new SetNonStrokeColorDeviceRgb(f.X, f.Y, f.Z));
        if (subtype is "Link" or "Square" or "Circle")
        {
            double inset = hasStroke ? Math.Min(width, Math.Min(rect.Width, rect.Height)) / 2 : 0;
            double x = rect.Left + inset, y = rect.Bottom + inset;
            double w = rect.Width - 2 * inset, h = rect.Height - 2 * inset;
            if (subtype == "Circle")
            {
                double a = w / 2, b = h / 2, cx = x + a, cy = y + b;
                const double k = 0.5522847498307936;
                ops.Add(new BeginNewSubpath(cx + a, cy));
                ops.Add(new AppendDualControlPointBezierCurve(cx + a, cy + k * b, cx + k * a, cy + b, cx, cy + b));
                ops.Add(new AppendDualControlPointBezierCurve(cx - k * a, cy + b, cx - a, cy + k * b, cx - a, cy));
                ops.Add(new AppendDualControlPointBezierCurve(cx - a, cy - k * b, cx - k * a, cy - b, cx, cy - b));
                ops.Add(new AppendDualControlPointBezierCurve(cx + k * a, cy - b, cx + a, cy - k * b, cx + a, cy));
                ops.Add(CloseSubpath.Value);
            }
            else ops.Add(new AppendRectangle(x, y, w, h));
        }
        else if (subtype == "Ink")
        {
            if (!TryGet(annotation, NameToken.Inklist, scanner, out ArrayToken lines)) return false;
            foreach (var entry in lines.Data)
            {
                if (!DirectObjectFinder.TryGet(entry, scanner, out ArrayToken? line) || !AddLine(line)) return false;
            }
        }
        else
        {
            if (!TryGet(annotation, subtype == "Line" ? NameToken.L : NameToken.Vertices, scanner, out ArrayToken points) ||
                !AddLine(points)) return false;
            if (subtype == "Polygon") ops.Add(CloseSubpath.Value);
        }
        ops.Add(fill is null ? StrokePath.Value : hasStroke ? FillPathNonZeroWindingAndStroke.Value : FillPathNonZeroWinding.Value);
        result.Paints.AddRange(createProcessor().Process(pageNumber, ops).Paints);
        return true;

        bool AddLine(ArrayToken points)
        {
            if (points.Length < 4 || points.Length % 2 != 0) return false;
            for (int i = 0; i < points.Length; i += 2)
            {
                if (points[i] is not NumericToken x || points[i + 1] is not NumericToken y) return false;
                ops.Add(i == 0 ? new BeginNewSubpath(x.Data, y.Data) : new AppendStraightLineSegment(x.Data, y.Data));
            }
            return true;
        }
    }

    private static List<IGraphicsStateOperation> ClippedAppearance(PdfRectangle rect) =>
        [new AppendRectangle(rect.Left, rect.Bottom, rect.Width, rect.Height),
         ModifyClippingByNonZeroWindingIntersect.Value, EndPath.Value];

    private static bool PaintTextMarkup(string subtype, DictionaryToken annotation, PdfRectangle rect, IPdfTokenScanner scanner,
        int pageNumber, Func<GlyphProcessor> createProcessor, GlyphPage result)
    {
        if (!TryGet(annotation, NameToken.Quadpoints, scanner, out ArrayToken quads) || quads.Length % 8 != 0)
            return false;
        var color = Color(annotation, NameToken.C, scanner, Vector3.Zero);
        if (color is not { } c) return true;
        var ops = ClippedAppearance(rect);
        ops.Add(new SetStrokeColorDeviceRgb(c.X, c.Y, c.Z));
        for (int i = 0; i < quads.Length; i += 8)
        {
            Vector2 a = Point(i), b = Point(i + 2), d = Point(i + 4), e = Point(i + 6);
            // Accept both counterclockwise PDF vertices and the common Z ordering.
            var x = b - a;
            if (x.LengthSquared() == 0) continue;
            if (Vector2.Dot(e - d, x) < 0) (d, e) = (e, d);
            var across = ((d - a) + (e - b)) / 2;
            if (x.X * across.Y - x.Y * across.X > 0) (a, b, d, e) = (d, e, a, b);
            Vector2 start = d, end = e;
            if (subtype == "StrikeOut") (start, end) = ((a + d) / 2, (b + e) / 2);
            var em = (a + b - d - e) / 2;
            var width = Math.Max(.1, em.Length() / 16);
            ops.Add(new SetLineWidth(width));
            ops.Add(new BeginNewSubpath(start.X, start.Y));
            if (subtype == "Squiggly")
            {
                double steps = Math.Ceiling(Vector2.Distance(start, end) / (width * 2));
                if (steps > 16384) return false;
                for (int n = 1; n < steps; n++)
                {
                    var point = Vector2.Lerp(start, end, (float)(n / steps)) + (n % 2 == 1 ? em / 8 : Vector2.Zero);
                    ops.Add(new AppendStraightLineSegment(point.X, point.Y));
                }
            }
            ops.Add(new AppendStraightLineSegment(end.X, end.Y));
            ops.Add(StrokePath.Value);
        }
        result.Paints.AddRange(createProcessor().Process(pageNumber, ops).Paints);
        return true;

        Vector2 Point(int index) => quads[index] is NumericToken x && quads[index + 1] is NumericToken y
            ? new Vector2((float)x.Data, (float)y.Data) : throw new NotSupportedException("Invalid annotation quadrilateral");
    }

    private static Vector3? Color(DictionaryToken annotation, NameToken key, IPdfTokenScanner scanner, Vector3? defaultColor)
    {
        if (!TryGet(annotation, key, scanner, out ArrayToken value)) return defaultColor;
        if (value.Length == 0) return null;
        if (value.Length is not (1 or 3 or 4)) throw new NotSupportedException("Annotation color space");
        var components = value.Data.Select(c => DirectObjectFinder.TryGet(c, scanner, out NumericToken? n)
            ? (float)n.Data : throw new NotSupportedException("Annotation color component")).ToArray();
        return components switch
        {
            [var g] => new Vector3(g),
            [var r, var g, var b] => new Vector3(r, g, b),
            [var c, var m, var y, var k] => (Vector3.One - new Vector3(c, m, y)) * (1 - k),
            _ => throw new NotSupportedException("Annotation color space")
        };
    }

    private static bool TrySolidWidth(DictionaryToken annotation, IPdfTokenScanner scanner, out double width)
    {
        width = 1;
        if (TryGet(annotation, NameToken.Bs, scanner, out DictionaryToken style))
        {
            if (TryGet(style, NameToken.W, scanner, out NumericToken w)) width = w.Data;
            return width <= 0 || !TryGet(style, NameToken.S, scanner, out NameToken s) || s.Data == "S";
        }
        if (!TryGet(annotation, NameToken.Border, scanner, out ArrayToken border)) return true;
        if (border.Length < 3 || !DirectObjectFinder.TryGet(border[2], scanner, out NumericToken? lineWidth)) return false;
        width = lineWidth.Data;
        return width <= 0 || border.Length == 3 && border[0] is NumericToken { Data: 0 } && border[1] is NumericToken { Data: 0 };
    }

    private static bool TryBox(DictionaryToken dictionary, NameToken key, IPdfTokenScanner scanner, out PdfRectangle box)
    {
        box = default;
        if (!TryNumbers(dictionary, key, scanner, 4, out var n)) return false;
        box = new PdfRectangle(Math.Min(n[0], n[2]), Math.Min(n[1], n[3]), Math.Max(n[0], n[2]), Math.Max(n[1], n[3]));
        return box.Width > 0 && box.Height > 0;
    }

    private static PdfRectangle Bounds(PdfRectangle box, Func<PdfPoint, PdfPoint> transform)
    {
        var corners = new[] { transform(box.BottomLeft), transform(box.BottomRight), transform(box.TopLeft), transform(box.TopRight) };
        return new(corners.Min(p => p.X), corners.Min(p => p.Y), corners.Max(p => p.X), corners.Max(p => p.Y));
    }

    private static bool TryNumbers(DictionaryToken dictionary, NameToken key, IPdfTokenScanner scanner, int count,
        out double[] values)
    {
        values = [];
        if (!TryGet(dictionary, key, scanner, out ArrayToken array) || array.Length != count) return false;
        values = new double[count];
        for (int i = 0; i < count; i++)
        {
            if (!DirectObjectFinder.TryGet(array[i], scanner, out NumericToken? n) || !double.IsFinite(n.Data)) return false;
            values[i] = n.Data;
        }
        return true;
    }

    private static bool TryGet<T>(DictionaryToken dictionary, NameToken key, IPdfTokenScanner scanner, out T value)
        where T : class, IToken
    {
        value = null!;
        return dictionary.TryGet(key, out var token) && DirectObjectFinder.TryGet(token, scanner, out value!);
    }
}
