using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Windows.Foundation;
using PigDocument = UglyToad.PdfPig.PdfDocument;

namespace DwmPdf;

// All calls on one document are serialized by the PDF renderer.
internal sealed partial class GlyphRasterizer : IDisposable
{
    private readonly PigDocument _pig;
    private readonly Dictionary<int, GlyphPage> _pages = [];
    private readonly Queue<int> _pageOrder = [];
    private readonly Dictionary<GlyphOutline, PixelShaderEffect> _effects = [];
    private static readonly Lazy<byte[]> Shader = new(() =>
    {
        using var source = typeof(GlyphRasterizer).Assembly.GetManifestResourceStream("DwmPdf.Glyph.cso")
            ?? throw new InvalidOperationException("Missing glyph shader.");
        using var buffer = new MemoryStream();
        source.CopyTo(buffer);
        return buffer.ToArray();
    });

    internal GlyphRasterizer(PigDocument pig)
    {
        _pig = pig;
        GlyphOptionalContent.Register(pig);
        _pig.AddPageFactory<GlyphPage, GlyphPageFactory>();
    }

    public bool HasPlaceholders(int pageIndex)
    {
        var page = GetGlyphPage(pageIndex);
        return page.UnsupportedReason is not null || page.Paints.Any(p => p is GlyphPlaceholder);
    }

    internal GlyphPage GetGlyphPage(int number)
    {
        if (_pages.TryGetValue(number, out var page)) return page;
        if (_pages.Count >= 4)
        {
            int oldest = _pageOrder.Dequeue();
            ReleasePage(_pages[oldest]);
            _pages.Remove(oldest);
        }
        try { page = _pig.GetPage<GlyphPage>(number + 1); }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            page = new([], ex.Message);
        }
        _pageOrder.Enqueue(number);
        return _pages[number] = page;
    }

    internal bool TryDrawPage(int pageIndex, CanvasDrawingSession ds, Rect source, uint destinationWidth,
        uint destinationHeight, CancellationToken cancel = default, int samples = 1)
    {
        var page = GetGlyphPage(pageIndex);
        if (page.UnsupportedReason is not null) return false;
        var pageToDestination = Matrix3x2.CreateTranslation(-(float)source.X, -(float)source.Y) *
            Matrix3x2.CreateScale((float)(destinationWidth / source.Width), (float)(destinationHeight / source.Height));
        using var tileClip = ds.CreateLayer(1, new Rect(0, 0, destinationWidth, destinationHeight));
        if (page.Paints.Any(p => p.Blend != UglyToad.PdfPig.Graphics.Core.BlendMode.Normal))
            return page.BlendSpace is null &&
                DrawBlendPage(page.Paints, ds, pageToDestination, destinationWidth, destinationHeight, cancel, samples);
        if (page.BlendSpace is { } group)
            return DrawColorGroup(group, page.Paints, ds, pageToDestination, destinationWidth, destinationHeight, cancel, samples);
        DrawPaints(page.Paints, ds, pageToDestination, destinationWidth, destinationHeight, cancel, samples);
        return true;
    }

    private void DrawPaints(IReadOnlyList<PagePaint> paints, CanvasDrawingSession ds, Matrix3x2 pageToDestination,
        uint destinationWidth, uint destinationHeight, CancellationToken cancel, int samples)
    {
        var saved = ds.Transform;
        PathClip? activeClip = null;
        Matrix3x2 clipTransform = default;
        IDisposable? clipLayer = null;
        try
        {
            foreach (var paint in paints)
            {
                cancel.ThrowIfCancellationRequested();
                var destination = paint.Destination(pageToDestination, samples);
                if (activeClip != paint.Clip || activeClip is not null && destination != clipTransform)
                {
                    ds.Transform = saved;
                    clipLayer?.Dispose();
                    clipLayer = null;
                    activeClip = paint.Clip;
                    clipTransform = destination;
                    clipLayer = activeClip?.Open(ds, destination);
                }
                if (paint is Glyph glyph)
                {
                    ds.Transform = saved;
                    DrawOutline(ds, glyph, glyph.LocalToPage * destination,
                        destinationWidth, destinationHeight, cancel);
                }
                else if (paint is CanvasPaint other)
                {
                    ds.Transform = destination * saved;
                    other.Draw(ds);
                }
            }
        }
        finally
        {
            ds.Transform = saved;
            clipLayer?.Dispose();
        }
    }

    internal static Rect TransformBounds(Vector2 min, Vector2 max, Matrix3x2 transform)
    {
        var a = Vector2.Transform(min, transform);
        var b = Vector2.Transform(new(min.X, max.Y), transform);
        var c = Vector2.Transform(max, transform);
        var d = Vector2.Transform(new(max.X, min.Y), transform);
        var lo = Vector2.Min(Vector2.Min(a, b), Vector2.Min(c, d));
        var hi = Vector2.Max(Vector2.Max(a, b), Vector2.Max(c, d));
        return new(lo.X, lo.Y, hi.X - lo.X, hi.Y - lo.Y);
    }

    private void DrawOutline(CanvasDrawingSession ds, Glyph glyph, Matrix3x2 toDestination, uint width, uint height,
        CancellationToken cancel)
    {
        var outline = glyph.Outline;
        var extent = TransformBounds(outline.Min, outline.Max, toDestination);
        if (glyph.IsFilledRectangle && ((toDestination.M12 == 0 && toDestination.M21 == 0) ||
            (toDestination.M11 == 0 && toDestination.M22 == 0)))
        {
            // ISO 32000-1 §10.6.4 includes a pixel whose square intersects
            // the filled region. A sub-sample table rule can otherwise fall
            // between all four winding tests. Snap only its thin axis outwards
            // to the intersected 2×2 sample cells.
            var left = extent.Left;
            var top = extent.Top;
            var right = extent.Right;
            var bottom = extent.Bottom;
            if (extent.Width is > 0 and < 0.5 && extent.Height >= 1)
            {
                left = Math.Floor(left * 2) / 2;
                right = Math.Ceiling(right * 2) / 2;
            }
            if (extent.Height is > 0 and < 0.5 && extent.Width >= 1)
            {
                top = Math.Floor(top * 2) / 2;
                bottom = Math.Ceiling(bottom * 2) / 2;
            }
            if (left != extent.Left || right != extent.Right || top != extent.Top || bottom != extent.Bottom)
            {
                toDestination *= Matrix3x2.CreateTranslation(-(float)extent.Left, -(float)extent.Top) *
                    Matrix3x2.CreateScale((float)((right - left) / extent.Width), (float)((bottom - top) / extent.Height)) *
                    Matrix3x2.CreateTranslation((float)left, (float)top);
                extent = new Rect(left, top, right - left, bottom - top);
            }
        }
        double l = Math.Max(0, Math.Floor(extent.Left)), r = Math.Min(width, Math.Ceiling(extent.Right));
        double t = Math.Max(0, Math.Floor(extent.Top)), b = Math.Min(height, Math.Ceiling(extent.Bottom));
        if (r <= l || b <= t || !Matrix3x2.Invert(toDestination, out var inverse)) return;
        var bounds = new Rect(l, t, r - l, b - t);
        if (outline.RequiresCpu)
        {
            GlyphCoverage.Draw(ds, glyph, toDestination, bounds, cancel);
            return;
        }
        if (!_effects.TryGetValue(outline, out var effect))
        {
            _effects[outline] = effect = new(Shader.Value);
            effect.Properties["startControl"] = outline.StartControl;
            effect.Properties["endDirection"] = outline.EndDirection;
            effect.Properties["bandEnds"] = outline.BandEnds;
            effect.Properties["bandMap"] = new Vector2(outline.Min.Y, 4 / (outline.Max.Y - outline.Min.Y));
        }
        effect.Properties["inverseX"] = new Vector2(inverse.M11, inverse.M21);
        effect.Properties["inverseY"] = new Vector2(inverse.M12, inverse.M22);
        effect.Properties["offset"] = inverse.Translation;
        effect.Properties["evenOdd"] = glyph.EvenOdd ? 1f : 0f;
        effect.Properties["ink"] = glyph.Ink;
        ds.DrawImage(effect, new Vector2((float)l, (float)t), bounds);
    }

    private void ReleasePage(GlyphPage page)
    {
        foreach (var paint in page.Paints)
        {
            if (paint is IDisposable disposable) disposable.Dispose();
            if (paint is Glyph g && _effects.Remove(g.Outline, out var effect)) effect.Dispose();
        }
    }

    public void Dispose()
    {
        foreach (var page in _pages.Values) ReleasePage(page);
        _pages.Clear();
        _pageOrder.Clear();
        GlyphIccColor.Release(_pig.Structure.TokenScanner);
    }
}
