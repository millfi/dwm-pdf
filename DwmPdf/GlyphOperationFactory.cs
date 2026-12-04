using UglyToad.PdfPig.Graphics;
using UglyToad.PdfPig.Graphics.Operations;
using UglyToad.PdfPig.Tokens;

namespace DwmPdf;

internal sealed class GlyphOperationFactory : IGraphicsStateOperationFactory
{
    public static readonly GlyphOperationFactory Instance = new();

    public IGraphicsStateOperation Create(OperatorToken op, IReadOnlyList<IToken> operands)
    {
        // PageContentParser discards a null operation. Retain it so the page
        // interpreter can honor BX/EX or show a placeholder for unsupported paint.
        try
        {
            return ReflectionGraphicsStateOperationFactory.Instance.Create(op, operands)
                ?? new UnknownPdfOperation(op.Data);
        }
        catch (Exception error) when (error is not (OutOfMemoryException or OperationCanceledException))
        {
            return new InvalidPdfOperation(op.Data);
        }
    }
}

internal record UnknownPdfOperation(string Operator) : IGraphicsStateOperation
{
    public void Run(IOperationContext context) => throw new NotSupportedException($"PDF operator {Operator}");
    public void Write(Stream stream) => throw new NotSupportedException();
}

internal sealed record InvalidPdfOperation(string Name) : UnknownPdfOperation(Name);
