using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI;
using UglyToad.PdfPig.Graphics.Colors;
using UglyToad.PdfPig.Graphics.Core;
using UglyToad.PdfPig.Graphics.Operations;
using UglyToad.PdfPig.Tokens;
using Windows.Foundation;

namespace DwmPdf;

internal static class PdfBlend
{
    // Separable blend functions operate independently on the three RGB channels.
    public static BlendEffectMode? ToEffect(BlendMode mode) => mode switch
    {
        BlendMode.Multiply => BlendEffectMode.Multiply,
        BlendMode.Screen => BlendEffectMode.Screen,
        BlendMode.Darken => BlendEffectMode.Darken,
        BlendMode.Lighten => BlendEffectMode.Lighten,
        BlendMode.ColorDodge => BlendEffectMode.ColorDodge,
        BlendMode.ColorBurn => BlendEffectMode.ColorBurn,
        BlendMode.Overlay => BlendEffectMode.Overlay,
        BlendMode.HardLight => BlendEffectMode.HardLight,
        BlendMode.SoftLight => BlendEffectMode.SoftLight,
        BlendMode.Difference => BlendEffectMode.Difference,
        BlendMode.Exclusion => BlendEffectMode.Exclusion,
        _ => null
    };
}

internal sealed partial class GlyphProcessor
{
    private void RunWithBlend(IGraphicsStateOperation op)
    {
        // An ordinary solid fill or stroke is one transparency object. Text,
        // combined fill/stroke, patterns and nested groups need their own
        // grouping rules and continue through the regular graphics-state checks.
        bool fill = op.Operator is "f" or "F" or "f*";
        if ((!fill && op.Operator is not ("S" or "s")) || _insidePattern)
        {
            op.Run(this);
            return;
        }

        var state = GetCurrentState();
        var mode = state.BlendMode;
        var space = fill ? state.ColorSpaceContext.CurrentNonStrokingColorSpace :
            state.ColorSpaceContext.CurrentStrokingColorSpace;
        if (PdfBlend.ToEffect(mode) is null || space is PatternColorSpaceDetails ||
            _activeForms.Any(form => form.StreamDictionary.ContainsKey(NameToken.Group)))
        {
            op.Run(this);
            return;
        }

        int start = _paints.Count;
        state.BlendMode = BlendMode.Normal;
        try { op.Run(this); }
        finally { state.BlendMode = mode; }
        if (_paints.Count == start) return;
        if (_paints.Count != start + 1) throw new NotSupportedException("Compound PDF blend object.");
        _paints[start] = _paints[start] with { Blend = mode };
    }
}

internal sealed partial class GlyphRasterizer
{
    private bool DrawBlendPage(List<PagePaint> paints, CanvasDrawingSession target, Matrix3x2 pageToDestination,
        uint width, uint height, CancellationToken cancel, int samples)
    {
        // The PDF page group starts transparent and is composited onto the
        // viewer's white paper after its own stack has been blended (11.4.7).
        using var first = new CanvasRenderTarget(target, width, height, 96);
        using var second = new CanvasRenderTarget(target, width, height, 96);
        var backdrop = first;
        var result = second;
        using (var clear = backdrop.CreateDrawingSession()) clear.Clear(Colors.Transparent);
        var bounds = new Rect(0, 0, width, height);
        for (int i = 0; i < paints.Count;)
        {
            cancel.ThrowIfCancellationRequested();
            var paint = paints[i];
            if (paint.Blend == BlendMode.Normal)
            {
                int end = i + 1;
                while (end < paints.Count && paints[end].Blend == BlendMode.Normal) end++;
                using var drawing = backdrop.CreateDrawingSession();
                DrawPaints(paints.GetRange(i, end - i), drawing, pageToDestination, width, height, cancel, samples);
                i = end;
                continue;
            }
            using var source = new CanvasCommandList(target);
            using (var drawing = source.CreateDrawingSession())
                DrawPaints([paint], drawing, pageToDestination, width, height, cancel, samples);
            using var blend = new BlendEffect
            {
                Background = backdrop, Foreground = source,
                Mode = PdfBlend.ToEffect(paint.Blend) ?? throw new NotSupportedException("Unsupported PDF blend mode.")
            };
            using (var drawing = result.CreateDrawingSession())
            {
                drawing.Clear(Colors.Transparent);
                drawing.DrawImage(blend, Vector2.Zero, bounds);
            }
            (backdrop, result) = (result, backdrop);
            i++;
        }
        target.DrawImage(backdrop, Vector2.Zero, bounds);
        return true;
    }
}
