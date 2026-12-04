using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Graphics;
using UglyToad.PdfPig.Graphics.Core;
using Windows.UI;

namespace DwmPdf;

// Points are frozen in PDF page space when a path construction operator runs.
// A later cm may change the pen without moving a previously constructed segment.
internal sealed partial class GlyphProcessor
{
    private readonly List<PdfSubpath> _path = [];
    private PdfSubpath? _figure;
    private FillingRule? _pendingClip;
    private readonly Stack<PathClip?> _savedClips = [];
    private PathClip? CurrentClip { get; set; }

    public override void PushState()
    {
        base.PushState();
        _savedClips.Push(CurrentClip);
    }

    public override void PopState()
    {
        base.PopState();
        if (_savedClips.TryPop(out var clip)) CurrentClip = clip;
    }

    public override void BeginSubpath()
    {
        _figure = new PdfSubpath();
        _path.Add(_figure);
    }

    public override void MoveTo(double x, double y)
    {
        BeginSubpath();
        CurrentPosition = TransformPoint(x, y);
        _figure!.MoveTo(CurrentPosition.X, CurrentPosition.Y);
    }

    public override void LineTo(double x, double y)
    {
        var end = TransformPoint(x, y);
        ContinuingFigure().LineTo(end.X, end.Y);
        CurrentPosition = end;
    }

    public override void BezierCurveTo(double x2, double y2, double x3, double y3) =>
        AppendCubic(CurrentPosition, TransformPoint(x2, y2), TransformPoint(x3, y3));

    public override void BezierCurveTo(double x1, double y1, double x2, double y2, double x3, double y3) =>
        AppendCubic(TransformPoint(x1, y1), TransformPoint(x2, y2), TransformPoint(x3, y3));

    private void AppendCubic(PdfPoint first, PdfPoint second, PdfPoint end)
    {
        ContinuingFigure().BezierCurveTo(first.X, first.Y, second.X, second.Y, end.X, end.Y);
        CurrentPosition = end;
    }

    private PdfPoint TransformPoint(double x, double y) => CurrentTransformationMatrix.Transform(new PdfPoint(x, y));

    private PdfSubpath ContinuingFigure()
    {
        // An l/c after h starts at the start point of the just-closed figure.
        if (_figure is null)
        {
            if (_path.Count == 0) throw new NotSupportedException("Path has no current point.");
            BeginSubpath();
            _figure!.MoveTo(CurrentPosition.X, CurrentPosition.Y);
        }
        return _figure;
    }

    public override PdfPoint? CloseSubpath()
    {
        if (_figure?.Commands.FirstOrDefault() is not PdfSubpath.Move move) return null;
        _figure.CloseSubpath();
        _figure = null;
        CurrentPosition = move.Location;
        return CurrentPosition;
    }

    public override void Rectangle(double x, double y, double width, double height)
    {
        MoveTo(x, y);
        LineTo(x + width, y);
        LineTo(x + width, y + height);
        LineTo(x, y + height);
        CloseSubpath();
    }

    public override void StrokePath(bool close) => PaintPath(null, true, close);
    public override void FillPath(FillingRule rule, bool close) => PaintPath(rule, false, close);
    public override void FillStrokePath(FillingRule rule, bool close) => PaintPath(rule, true, close);
    public override void EndPath() => PaintPath(null, false, false);
    public override void ClosePath() => EndPath();
    public override void ModifyClippingIntersect(FillingRule rule) => _pendingClip = rule;

    private void PaintPath(FillingRule? fill, bool stroke, bool close)
    {
        if (close) CloseSubpath();
        var figures = _path.Where(path => path.Commands.Count > 1).ToArray();
        var state = GetCurrentState();
        if (fill.HasValue && figures.Length != 0 && !PaintPattern(figures, fill.Value))
        {
            var outline = new GlyphOutline(figures);
            if (outline.Min != outline.Max)
            {
                var rgba = GlyphColor.Ink(state);
                _paints.Add(new Glyph(outline, PdfToPage, rgba, fill.Value == FillingRule.EvenOdd)
                    { Clip = CurrentClip, IsFilledRectangle = IsFilledRectangle(figures) });
            }
        }
        if (stroke && figures.Length != 0 && !PaintStrokePattern(figures))
        {
            var pen = StrokePaint.Create(figures, state, PdfToPage);
            if (pen is not null) _paints.Add(pen with { Clip = CurrentClip });
        }
        // W/W* becomes effective after the current path's painting operation.
        if (_pendingClip is { } rule)
            CurrentClip = new PathClip(CurrentClip, figures, rule, PdfToPage);
        _pendingClip = null;
        _path.Clear();
        _figure = null;
    }

    private static bool IsFilledRectangle(PdfSubpath[] figures)
    {
        if (figures.Length != 1) return false;
        var commands = figures[0].Commands;
        if (commands.Count < 4 || commands.Count > 6 || commands[0] is not PdfSubpath.Move move ||
            commands[1] is not PdfSubpath.Line a || commands[2] is not PdfSubpath.Line b ||
            commands[3] is not PdfSubpath.Line c) return false;
        // A fill implicitly closes the last edge. An explicit line back to the
        // starting point followed by h describes the same rectangle.
        for (int i = 4; i < commands.Count; i++)
            if (commands[i] is not PdfSubpath.Close && !(commands[i] is PdfSubpath.Line l && l.To == move.Location))
                return false;
        return (move.Location.X == a.To.X && a.To.Y == b.To.Y && b.To.X == c.To.X && c.To.Y == move.Location.Y) ||
               (move.Location.Y == a.To.Y && a.To.X == b.To.X && b.To.Y == c.To.Y && c.To.X == move.Location.X);
    }

    protected override void ClipToRectangle(PdfRectangle rect, FillingRule rule)
    {
        // The form BBox is in form coordinates and may be rotated or sheared.
        var shape = new PdfSubpath();
        var corners = new[] { rect.BottomLeft, rect.BottomRight, rect.TopRight, rect.TopLeft };
        for (int i = 0; i < corners.Length; i++)
        {
            var point = CurrentTransformationMatrix.Transform(corners[i]);
            if (i == 0) shape.MoveTo(point.X, point.Y);
            else shape.LineTo(point.X, point.Y);
        }
        shape.CloseSubpath();
        CurrentClip = new PathClip(CurrentClip, [shape], rule, PdfToPage);
    }
}

internal sealed class PathClip
{
    private readonly PathClip? _parent;
    private readonly Func<CanvasDrawingSession, Matrix3x2, CanvasGeometry> _geometry;

    private PathClip(PathClip? parent, Func<CanvasDrawingSession, Matrix3x2, CanvasGeometry> geometry) =>
        (_parent, _geometry) = (parent, geometry);

    public PathClip(PathClip? parent, PdfSubpath[] figures, FillingRule rule, Matrix3x2 pdfToPage)
        : this(parent, (ds, toDestination) => PagePathGeometry.Create(ds, figures, pdfToPage * toDestination, rule)) { }

    internal static PathClip ForStroke(PathClip? parent, StrokePaint pen) => new(parent, pen.StrokeGeometry);

    public IDisposable Open(CanvasDrawingSession ds, Matrix3x2 pageToDestination)
    {
        var combined = _geometry(ds, pageToDestination);
        try
        {
            for (PathClip? clip = _parent; clip is not null; clip = clip._parent)
            {
                using var next = clip._geometry(ds, pageToDestination);
                var intersection = combined.CombineWith(next, Matrix3x2.Identity, CanvasGeometryCombine.Intersect);
                combined.Dispose();
                combined = intersection;
            }
            return ds.CreateLayer(1, combined);
        }
        finally { combined.Dispose(); }
    }
}

internal sealed record StrokePaint(PdfSubpath[] Figures, Color Ink, Matrix3x2 ToPenSpace,
    Matrix3x2 PenToPage, float Width, CanvasCapStyle Cap, CanvasLineJoin Join, float MiterLimit,
    float[] Dashes, float DashPhase, bool AdjustStroke) : CanvasPaint
{
    public static StrokePaint? Create(PdfSubpath[] figures, CurrentGraphicsState state, Matrix3x2 pdfToPage,
        Color? inkOverride = null)
    {
        var transform = state.CurrentTransformationMatrix;
        var penToPdf = new Matrix3x2((float)transform.A, (float)transform.B, (float)transform.C, (float)transform.D, 0, 0);
        if (!Matrix3x2.Invert(penToPdf, out var toPenSpace)) return null;
        var color = inkOverride ?? StrokeColor(state);
        var cap = state.CapStyle switch
        {
            LineCapStyle.Butt => CanvasCapStyle.Flat,
            LineCapStyle.Round => CanvasCapStyle.Round,
            LineCapStyle.ProjectingSquare => CanvasCapStyle.Square,
            _ => throw new NotSupportedException("Unsupported line cap.")
        };
        var join = state.JoinStyle switch
        {
            LineJoinStyle.Miter => CanvasLineJoin.MiterOrBevel,
            LineJoinStyle.Round => CanvasLineJoin.Round,
            LineJoinStyle.Bevel => CanvasLineJoin.Bevel,
            _ => throw new NotSupportedException("Unsupported line join.")
        };
        float width = (float)Math.Abs(state.LineWidth);
        // D2D measures custom dashes and phase in multiples of the pen width.
        // PDF repeats an odd-length pattern twice before starting a new dash cycle.
        var dash = state.LineDashPattern;
        var dashes = dash.Array?.Select(n => (float)n / (width > 0 ? width : 1)).ToArray() ?? [];
        if (dashes.Any(n => !float.IsFinite(n) || n < 0) || (dashes.Length != 0 && dashes.All(n => n == 0)))
            throw new NotSupportedException("Invalid dash pattern.");
        if ((dashes.Length & 1) != 0) dashes = [.. dashes, .. dashes];
        return new(figures, color, toPenSpace, penToPdf * pdfToPage, width, cap, join,
            (float)Math.Max(1, state.MiterLimit), dashes, dash.Phase / (width > 0 ? width : 1), state.StrokeAdjustment);
    }

    private static Color StrokeColor(CurrentGraphicsState state)
    {
        var ink = GlyphColor.Ink(state, stroke: true);
        static byte Channel(float component) => (byte)Math.Clamp(MathF.Round(component * 255), 0, 255);
        return Color.FromArgb(Channel(ink.W), Channel(ink.X), Channel(ink.Y), Channel(ink.Z));
    }

    private CanvasStrokeStyle CreateStyle()
    {
        var style = new CanvasStrokeStyle
        {
            StartCap = Cap, EndCap = Cap, DashCap = Cap, LineJoin = Join, MiterLimit = MiterLimit,
            TransformBehavior = Width == 0 ? CanvasStrokeTransformBehavior.Hairline : CanvasStrokeTransformBehavior.Normal
        };
        if (Dashes.Length != 0)
        {
            style.CustomDashStyle = Dashes;
            style.DashOffset = DashPhase;
        }
        return style;
    }

    internal CanvasGeometry StrokeGeometry(CanvasDrawingSession ds, Matrix3x2 pageToDestination)
    {
        var toDestination = PenToPage * pageToDestination;
        using var geom = CreatePenGeometry(ds, ref toDestination);
        using var style = CreateStyle();
        float maxScale = MathF.Sqrt(toDestination.M11 * toDestination.M11 + toDestination.M12 * toDestination.M12 +
            toDestination.M21 * toDestination.M21 + toDestination.M22 * toDestination.M22);
        using var widened = geom.Stroke(Width, style, Matrix3x2.Identity, 0.2f / Math.Max(1, maxScale));
        return widened.Transform(toDestination);
    }

    public override void Draw(CanvasDrawingSession ds)
    {
        var saved = ds.Transform;
        var toDestination = PenToPage * saved;
        using var geom = CreatePenGeometry(ds, ref toDestination);
        using var style = CreateStyle();
        ds.Transform = toDestination;
        try { ds.DrawGeometry(geom, Ink, Width > 0 ? Width : 1, style); }
        finally { ds.Transform = saved; }
    }

    private CanvasGeometry CreatePenGeometry(CanvasDrawingSession ds, ref Matrix3x2 penToDevice)
    {
        var pdfToDevice = ToPenSpace * penToDevice;
        if (AdjustStroke && IsRectilinear(pdfToDevice))
        {
            // Snap both sides of a rectilinear stroke to the device grid. The
            // center of an odd-pixel stroke lies halfway between grid lines.
            var thickness = new Vector2(
                Width * new Vector2(penToDevice.M11, penToDevice.M21).Length(),
                Width * new Vector2(penToDevice.M12, penToDevice.M22).Length());
            var snapped = Vector2.Max(Vector2.One, Vector2.Round(thickness));
            var adjusted = penToDevice;
            if (Width > 0 && thickness.X > 0 && thickness.Y > 0)
                adjusted *= Matrix3x2.CreateScale(snapped / thickness, penToDevice.Translation);
            if (Matrix3x2.Invert(adjusted, out var deviceToPen))
            {
                penToDevice = adjusted;
                var half = snapped * .5f;
                return PagePathGeometry.Create(ds, Figures, pdfToDevice, FillingRule.NonZeroWinding,
                    p => Vector2.Transform(Vector2.Round(p - half) + half, deviceToPen));
            }
        }
        return PagePathGeometry.Create(ds, Figures, ToPenSpace, FillingRule.NonZeroWinding);
    }

    private bool IsRectilinear(Matrix3x2 transform)
    {
        foreach (var figure in Figures)
        {
            var start = default(PdfPoint);
            var last = default(PdfPoint);
            foreach (var command in figure.Commands)
            {
                switch (command)
                {
                    case PdfSubpath.Move move: start = last = move.Location; break;
                    case PdfSubpath.Line line when Aligned(last, line.To): last = line.To; break;
                    case PdfSubpath.Close when Aligned(last, start): last = start; break;
                    default: return false;
                }
            }
        }
        return true;

        bool Aligned(PdfPoint a, PdfPoint b)
        {
            var v = Vector2.TransformNormal(new Vector2((float)(a.X - b.X), (float)(a.Y - b.Y)), transform);
            return Math.Min(Math.Abs(v.X), Math.Abs(v.Y)) <= 0.001f;
        }
    }
}

internal static class PagePathGeometry
{
    internal static CanvasGeometry Create(CanvasDrawingSession ds, PdfSubpath[] figures, Matrix3x2 transform,
        FillingRule rule, Func<Vector2, Vector2>? adjust = null)
    {
        using var path = new CanvasPathBuilder(ds);
        path.SetFilledRegionDetermination(rule == FillingRule.EvenOdd ?
            CanvasFilledRegionDetermination.Alternate : CanvasFilledRegionDetermination.Winding);
        foreach (var figure in figures)
        {
            var loop = CanvasFigureLoop.Open;
            foreach (var command in figure.Commands)
            {
                switch (command)
                {
                    case PdfSubpath.Move move: path.BeginFigure(Point(move.Location)); break;
                    case PdfSubpath.Line line: path.AddLine(Point(line.To)); break;
                    case PdfSubpath.CubicBezierCurve cubic:
                        path.AddCubicBezier(Point(cubic.FirstControlPoint), Point(cubic.SecondControlPoint), Point(cubic.EndPoint));
                        break;
                    case PdfSubpath.QuadraticBezierCurve quad:
                        path.AddQuadraticBezier(Point(quad.ControlPoint), Point(quad.EndPoint));
                        break;
                    case PdfSubpath.Close: loop = CanvasFigureLoop.Closed; break;
                }
            }
            path.EndFigure(loop);
        }
        return CanvasGeometry.CreatePath(path);

        Vector2 Point(PdfPoint p)
        {
            var point = Vector2.Transform(new Vector2((float)p.X, (float)p.Y), transform);
            return adjust is null ? point : adjust(point);
        }
    }
}
