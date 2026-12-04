using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Geometry;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Graphics.Colors;
using UglyToad.PdfPig.Tokens;
using Windows.Foundation;
using Windows.UI;

namespace DwmPdf;

internal sealed partial class GlyphProcessor
{
    private readonly float _pageWidthDip =
        (float)((rotation.SwapsAxis ? crop.Bounds.Height : crop.Bounds.Width) * userUnit * (96d / 72));

    public override void PaintShading(NameToken name) =>
        PaintResolvedShading(ResourceStore.GetShading(name) ?? throw new NotSupportedException("Missing shading resource."));

    private void PaintResolvedShading(Shading shading)
    {
        var (coords, domain, extend) = shading switch
        {
            AxialShading a => (a.Coords, a.Domain, a.Extend),
            RadialShading r => (r.Coords, r.Domain, r.Extend),
            _ => throw new NotSupportedException($"Shading type {(int)shading.ShadingType}")
        };

        // Native gradient brushes interpolate device components linearly. A general
        // PDF function or a non-device color space needs a different evaluator.
        if (shading.ColorSpace is not (DeviceRgbColorSpaceDetails or DeviceGrayColorSpaceDetails) ||
            domain is not [0, 1] || extend.Length != 2 || shading.Functions is not { Length: > 0 } ||
            !shading.Functions.All(f => (int)f.FunctionType == 2 &&
                f.FunctionDictionary is { } dictionary && dictionary.TryGet(NameToken.N, out var n) && n is NumericToken { Data: 1 } &&
                dictionary.TryGet(NameToken.Domain, out var d) && d is ArrayToken
                    { Data: [NumericToken { Data: 0 }, NumericToken { Data: 1 }] } &&
                !dictionary.ContainsKey(NameToken.Range)))
            throw new NotSupportedException("Shading color function");

        Color Endpoint(double t)
        {
            var values = shading.Eval([t]);
            if (values.Any(v => !double.IsFinite(v) || v < 0 || v > 1)) throw new NotSupportedException("Shading color range");
            var (r, g, b) = shading.ColorSpace.GetColor(values).ToRGBValues();
            static byte Byte(double v) => (byte)Math.Round(v * 255);
            return Color.FromArgb(255, Byte(r), Byte(g), Byte(b));
        }

        Color start = Endpoint(0), end = Endpoint(1);
        bool before = extend[0], after = extend[1];
        var opacity = GlyphColor.Opacity(GetCurrentState());
        bool radial = shading is RadialShading;
        float innerRadius = 0;
        Matrix3x2 normalizedToUser;
        if (radial)
        {
            if (coords is not [var x, var y, var r0, var x1, var y1, var r1] ||
                x != x1 || y != y1 || r0 == r1 || r0 < 0 || r1 < 0)
                throw new NotSupportedException("Non-concentric radial shading");
            if (r0 > r1)
            {
                (r0, r1) = (r1, r0);
                (start, end) = (end, start);
                (before, after) = (after, before);
            }
            innerRadius = (float)(r0 / r1);
            normalizedToUser = new((float)r1, 0, 0, (float)r1, (float)x, (float)y);
        }
        else
        {
            if (coords is not [var x, var y, var x1, var y1]) throw new NotSupportedException("Axial shading coordinates");
            float dx = (float)(x1 - x), dy = (float)(y1 - y);
            normalizedToUser = new(dx, dy, -dy, dx, (float)x, (float)y);
        }

        var t = CurrentTransformationMatrix;
        var userToPdf = new Matrix3x2((float)t.A, (float)t.B, (float)t.C, (float)t.D, (float)t.E, (float)t.F);
        var localToPage = normalizedToUser * userToPdf * PdfToPage;
        if (!Matrix3x2.Invert(localToPage, out var pageToLocal)) return;
        var pageSize = new Vector2(_pageWidthDip, PdfToPage.M32);
        var bounds = GlyphRasterizer.TransformBounds(Vector2.Zero, pageSize, pageToLocal);
        if (!radial)
        {
            double left = before ? bounds.Left : Math.Max(0, bounds.Left);
            double right = after ? bounds.Right : Math.Min(1, bounds.Right);
            if (right <= left) return;
            bounds = new(left, bounds.Top, right - left, bounds.Height);
        }

        var saved = CurrentClip;
        try
        {
            if (shading.BBox is { } box) ClipToRectangle(box, FillingRule.NonZeroWinding);
            _paints.Add(new GradientPaint(localToPage, bounds, radial, innerRadius, before, after, start, end, opacity)
                { Clip = CurrentClip });
        }
        finally { CurrentClip = saved; }
    }
}

internal sealed record GradientPaint(Matrix3x2 LocalToPage, Rect Bounds, bool Radial, float InnerRadius,
    bool ExtendStart, bool ExtendEnd, Color Start, Color End, float Opacity) : CanvasPaint
{
    public override void Draw(CanvasDrawingSession ds)
    {
        var saved = ds.Transform;
        ds.Transform = LocalToPage * saved;
        try
        {
            if (!Radial)
            {
                using var linear = new CanvasLinearGradientBrush(ds, Start, End)
                    { StartPoint = Vector2.Zero, EndPoint = Vector2.UnitX, Opacity = Opacity };
                ds.FillRectangle(Bounds, linear);
                return;
            }

            CanvasGradientStop[] stops = [
                new() { Position = InnerRadius, Color = Start }, new() { Position = 1, Color = End }
            ];
            using var brush = new CanvasRadialGradientBrush(ds, stops)
                { Center = Vector2.Zero, RadiusX = 1, RadiusY = 1, Opacity = Opacity };
            if (!ExtendEnd && !ExtendStart && InnerRadius > 0)
            {
                // Stroke the annulus directly so its edges stay curved when zoomed.
                ds.DrawCircle(Vector2.Zero, (1 + InnerRadius) * .5f, brush, 1 - InnerRadius);
                return;
            }

            using var outer = ExtendEnd ? CanvasGeometry.CreateRectangle(ds, Bounds) :
                CanvasGeometry.CreateCircle(ds, Vector2.Zero, 1);
            if (!ExtendStart && InnerRadius > 0)
            {
                using var hole = CanvasGeometry.CreateCircle(ds, Vector2.Zero, InnerRadius);
                using var ring = outer.CombineWith(hole, Matrix3x2.Identity, CanvasGeometryCombine.Exclude);
                ds.FillGeometry(ring, brush);
            }
            else ds.FillGeometry(outer, brush);
        }
        finally { ds.Transform = saved; }
    }
}
