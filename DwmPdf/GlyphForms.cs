using System.Numerics;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Geometry;
using UglyToad.PdfPig.Graphics.Core;
using UglyToad.PdfPig.Graphics.Operations;
using UglyToad.PdfPig.Tokens;
using UglyToad.PdfPig.Util;

namespace DwmPdf;

internal sealed partial class GlyphProcessor
{
    private readonly HashSet<StreamToken> _activeForms = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<IndirectReference> _validatedXObjects = [];
    private int _remainingFormOperations = 1_000_000;
    private TransformationMatrix PatternDefaultMatrix { get; set; } = matrix;

    public override void ApplyXObject(NameToken name)
    {
        // PdfPig also understands PostScript XObjects, but only records their
        // presence. Surface them as unsupported instead of losing their paint.
        bool indirect = ResourceStore.TryGetXObjectReference(name, out var reference);
        if (!indirect || !_validatedXObjects.Contains(reference))
        {
            if (!ResourceStore.TryGetXObject(name, out var stream) ||
                !stream.StreamDictionary.TryGet(NameToken.Subtype, PdfScanner, out NameToken? subtype) ||
                (subtype != NameToken.Form && subtype != NameToken.Image))
                throw new NotSupportedException("Unsupported or missing PDF XObject.");

            if (indirect) _validatedXObjects.Add(reference);
        }
        base.ApplyXObject(name);
    }

    protected override void ProcessFormXObject(StreamToken form, NameToken name)
    {
        var dict = form.StreamDictionary;
        bool? visible = dict.TryGet(NameToken.Oc, out var membership) ? OptionalVisibility(membership) : true;
        if (visible == false) return;
        if (!dict.TryGet(NameToken.Bbox, PdfScanner, out ArrayToken? box) ||
            !box.TryToRectangle(PdfScanner, out var bounds))
            throw new NotSupportedException("Missing PDF form bounding box.");
        var formMatrix = ReadFormMatrix(dict);

        if (visible is null || dict.Data.ContainsKey("Ref") ||
            dict.ContainsKey(NameToken.Group) && !CanFlattenGroup(dict))
        {
            AddFormPlaceholder(formMatrix, bounds.Normalise());
            return;
        }

        int count = GetFormOperations(form).Count;
        if (count >= _remainingFormOperations || _activeForms.Count >= ParsingOptions.MaxStackDepth ||
            !_activeForms.Add(form))
            throw new NotSupportedException("Recursive or excessively large PDF form.");
        _remainingFormOperations -= count + 1;
        var previousMatrix = PatternDefaultMatrix;
        try
        {
            PatternDefaultMatrix = formMatrix.Multiply(CurrentTransformationMatrix);
            // PdfPig pushes the resources and graphics state, concatenates
            // Matrix and calls our ClipToRectangle and paint callbacks.
            base.ProcessFormXObject(form, name);
        }
        finally
        {
            PatternDefaultMatrix = previousMatrix;
            _activeForms.Remove(form);
        }
    }

    private bool CanFlattenGroup(DictionaryToken form)
    {
        // Source-over is associative inside an RGB group without knockout.
        // With unit group opacity, its source-over composition with the backdrop
        // can therefore be distributed over its paints (including nested forms).
        var state = GetCurrentState();
        return GlyphColor.SupportsPageGroup(form, PdfScanner) && state.BlendMode == BlendMode.Normal &&
            state.SoftMask is null && state.AlphaConstantNonStroking == 1 && state.AlphaConstantStroking == 1 &&
            !state.Overprint && !state.NonStrokingOverprint;
    }

    // The lenient PdfPig path removes a self-reference from the operation list.
    // Reject it exactly as we reject indirect cycles; the viewer then marks it.
    protected override bool HasFormXObjectCircularReference(StreamToken form, NameToken? name,
        IReadOnlyList<IGraphicsStateOperation> operations)
    {
        if (base.HasFormXObjectCircularReference(form, name, operations))
            throw new NotSupportedException("Recursive PDF form.");
        return false;
    }

    private TransformationMatrix ReadFormMatrix(DictionaryToken dictionary)
    {
        if (!dictionary.ContainsKey(NameToken.Matrix)) return TransformationMatrix.Identity;
        if (!dictionary.TryGet(NameToken.Matrix, PdfScanner, out ArrayToken? transform) || transform.Length != 6)
            throw new NotSupportedException("Invalid PDF form matrix.");
        var values = transform.Data.OfType<NumericToken>().Select(n => n.Data).ToArray();
        if (values.Length != 6 || !values.All(double.IsFinite))
            throw new NotSupportedException("Invalid PDF form matrix.");
        return TransformationMatrix.FromArray(values);
    }

    private void AddFormPlaceholder(TransformationMatrix formMatrix, PdfRectangle box)
    {
        PushState();
        try
        {
            ModifyCurrentTransformationMatrix(formMatrix);
            ClipToRectangle(box, FillingRule.NonZeroWinding);
            var m = CurrentTransformationMatrix;
            var toPage = new Matrix3x2((float)m.A, (float)m.B, (float)m.C, (float)m.D, (float)m.E, (float)m.F)
                * PdfToPage;
            var bounds = GlyphRasterizer.TransformBounds(new((float)box.Left, (float)box.Bottom),
                new((float)box.Right, (float)box.Top), toPage);
            _paints.Add(new GlyphPlaceholder(bounds) { Clip = CurrentClip });
        }
        finally { PopState(); }
    }
}
