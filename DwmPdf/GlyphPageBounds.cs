using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Tokenization.Scanner;
using UglyToad.PdfPig.Tokens;
using UglyToad.PdfPig.Util;

namespace DwmPdf;

internal static class GlyphPageBounds
{
    // CropBox is inheritable and defaults to MediaBox. PageTreeMembers exposes only
    // the inherited MediaBox, so find the nearest CropBox in the page hierarchy.
    internal static PdfRectangle? Visible(DictionaryToken page, PageTreeMembers members, IPdfTokenScanner scanner)
    {
        var media = Box(page, NameToken.MediaBox) ?? members.MediaBox?.Bounds;
        if (media is null) return null;
        var node = page;
        HashSet<DictionaryToken>? visited = null;
        while (true)
        {
            if (Box(node, NameToken.CropBox) is { } crop)
            {
                double left = Math.Max(media.Value.Left, crop.Left), right = Math.Min(media.Value.Right, crop.Right);
                double bottom = Math.Max(media.Value.Bottom, crop.Bottom), top = Math.Min(media.Value.Top, crop.Top);
                return right > left && top > bottom ? new PdfRectangle(left, bottom, right, top) : null;
            }
            if (!node.TryGetOptionalTokenDirect<DictionaryToken>(NameToken.Parent, scanner, out var parent)) return media;
            visited ??= new(ReferenceEqualityComparer.Instance);
            if (!visited.Add(node)) return null;
            node = parent;
        }

        PdfRectangle? Box(DictionaryToken dictionary, NameToken key) =>
            dictionary.TryGetOptionalTokenDirect<ArrayToken>(key, scanner, out var array) &&
            array.TryToRectangle(scanner, out var box) ? box : null;
    }
}
