using System.Numerics;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Graphics;

namespace DwmPdf;

internal sealed partial class GlyphProcessor
{
    private List<PdfSubpath>? _textClip;

    private void RenderTextPath(IReadOnlyList<PdfSubpath> paths, GlyphOutline outline,
        Matrix3x2 localToPage, CurrentGraphicsState state)
    {
        var mode = state.FontState.TextRenderingMode;
        bool fills = mode is TextRenderingMode.Fill or TextRenderingMode.FillClip
            or TextRenderingMode.FillThenStroke or TextRenderingMode.FillThenStrokeClip;
        bool strokes = mode is TextRenderingMode.Stroke or TextRenderingMode.StrokeClip
            or TextRenderingMode.FillThenStroke or TextRenderingMode.FillThenStrokeClip;
        bool clips = mode is >= TextRenderingMode.FillClip and <= TextRenderingMode.NeitherClip;
        if (fills && outline.Min != outline.Max)
            _paints.Add(new Glyph(outline, localToPage, GlyphColor.Ink(state)) { Clip = CurrentClip });
        if (!strokes && !clips) return;

        // PDF strokes text with the current graphics pen. The text matrix
        // scales glyph outlines, while line width/dashes stay in user space.
        if (!Matrix3x2.Invert(PdfToPage, out var pageToPdf))
            throw new NotSupportedException("Invalid text page transform.");
        var m = localToPage * pageToPdf;
        var transform = TransformationMatrix.FromValues(m.M11, m.M12, m.M21, m.M22, m.M31, m.M32);
        var figures = paths.Where(p => p.Commands.Count > 1).Select(p => transform.Transform(p)).ToArray();
        if (strokes && figures.Length != 0)
        {
            var pen = StrokePaint.Create(figures, state, PdfToPage);
            if (pen is not null) _paints.Add(pen with { Clip = CurrentClip });
        }
        // Text clipping is accumulated for the text object and takes effect at ET.
        if (clips) (_textClip ??= []).AddRange(figures);
    }

    public override void EndText()
    {
        base.EndText();
        if (_textClip is null) return;
        CurrentClip = new PathClip(CurrentClip, _textClip.ToArray(), FillingRule.NonZeroWinding, PdfToPage);
        _textClip = null;
    }
}
