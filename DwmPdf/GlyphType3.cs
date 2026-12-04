using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Graphics.Operations;
using UglyToad.PdfPig.Graphics.Operations.TextState;
using UglyToad.PdfPig.PdfFonts;
using UglyToad.PdfPig.Tokens;

namespace DwmPdf;

internal sealed partial class GlyphProcessor
{
    private int _charProcOperationsLeft = 1_000_000;

    private bool TryPaintType3(IType3Font font, int code, TransformationMatrix textToPdf)
    {
        IReadOnlyList<IGraphicsStateOperation> operations;
        try
        {
            if (!font.TryGetCharProc(code, out var stream)) return false;
            operations = GetFormOperations(stream);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            System.Diagnostics.Debug.WriteLine(ex);
            return false;
        }
        if (operations.Count == 0 || operations.Count > _charProcOperationsLeft) return false;
        _charProcOperationsLeft -= operations.Count;
        bool stencil = operations[0] is Type3SetGlyphWidthAndBoundingBox;
        if (!stencil && operations[0] is not Type3SetGlyphWidth) return false;

        // Use a private graphics stack and path. A CharProc can appear inside
        // a text object while its caller still has an unfinished path.
        var previousStack = CloneAllStates();
        var previousFont = ActiveExtendedGraphicsStateFont;
        var previousInlineImage = InlineImageBuilder;
        var previousPath = _path.ToArray();
        var previousFigure = _figure;
        var previousPosition = CurrentPosition;
        var previousClip = CurrentClip;
        var previousPendingClip = _pendingClip;
        int clipDepth = _savedClips.Count;
        int paintStart = _paints.Count;
        long imageStart = _imageBytes;
        bool completed = false, resourcesLoaded = false;
        _path.Clear();
        _figure = null;
        _pendingClip = null;
        try
        {
            if (font.Type3Resources is { } resources)
            {
                ResourceStore.LoadResourceDictionary(resources);
                resourcesLoaded = true;
            }
            GetCurrentState().CurrentTransformationMatrix = font.GetFontMatrix().Multiply(textToPdf);
            if (operations[0] is Type3SetGlyphWidthAndBoundingBox bounds)
            {
                ClipToRectangle(new PdfRectangle(bounds.LowerLeftX, bounds.LowerLeftY,
                    bounds.UpperRightX, bounds.UpperRightY), FillingRule.NonZeroWinding);
                // Uncolored glyphs use the text fill color for all marks.
                var state = GetCurrentState();
                state.CurrentStrokingColor = state.CurrentNonStrokingColor;
            }
            for (int i = 1; i < operations.Count; i++)
            {
                var op = operations[i];
                if (op.Operator == "Q" && _savedClips.Count == clipDepth) return false;
                switch (op.Operator)
                {
                    case "q" or "Q" or "cm" or "m" or "l" or "c" or "v" or "y" or "h" or "re"
                        or "w" or "J" or "j" or "M" or "d" or "f" or "F" or "f*" or "S" or "s"
                        or "B" or "b" or "B*" or "b*" or "W" or "W*" or "n" or "i":
                        break;
                    case "g" or "G" or "rg" or "RG" or "k" or "K" or "cs" or "CS" or "sc" or "SC"
                        or "scn" or "SCN" or "gs" or "BI" or "ID" or "EI" when !stencil:
                        break;
                    case "Do" when op is InvokeNamedXObject image &&
                        ResourceStore.TryGetXObject(image.Name, out var xobject) &&
                        xobject.StreamDictionary.TryGet(NameToken.Subtype, out NameToken subtype) && subtype == NameToken.Image &&
                        (!stencil || xobject.StreamDictionary.TryGet(NameToken.ImageMask, out BooleanToken mask) && mask.Data):
                        break;
                    default:
                        // Nested text or forms can call this same glyph recursively.
                        // Defer such glyphs to the per-glyph placeholder.
                        return false;
                }
                op.Run(this);
                ApplySourceProfile(op);
            }
            completed = true;
            return true;
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            System.Diagnostics.Debug.WriteLine(ex);
            return false;
        }
        finally
        {
            if (resourcesLoaded) ResourceStore.UnloadResourceDictionary();
            GraphicsStack = previousStack;
            ActiveExtendedGraphicsStateFont = previousFont;
            InlineImageBuilder = previousInlineImage;
            while (_savedClips.Count > clipDepth) _savedClips.Pop();
            _path.Clear();
            _path.AddRange(previousPath);
            _figure = previousFigure;
            CurrentPosition = previousPosition;
            CurrentClip = previousClip;
            _pendingClip = previousPendingClip;
            if (!completed)
            {
                _paints.RemoveRange(paintStart, _paints.Count - paintStart);
                _imageBytes = imageStart;
            }
        }
    }
}
