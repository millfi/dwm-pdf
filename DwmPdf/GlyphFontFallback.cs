using System.Collections.Concurrent;
using System.Text;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts;
using UglyToad.PdfPig.Fonts.Encodings;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Fonts.TrueType;
using UglyToad.PdfPig.Fonts.TrueType.Parser;
using UglyToad.PdfPig.PdfFonts;

namespace DwmPdf;

internal static class GlyphFontFallback
{
    private static readonly ConcurrentDictionary<string, Lazy<TrueTypeFont?>> Faces = new();

    public static GlyphOutline? TryGetOutline(IFont pdfFont, int code, string unicode)
        => GetPaths(pdfFont, code, unicode) is { } paths ? new GlyphOutline(paths) : null;

    internal static IReadOnlyList<PdfSubpath>? GetPaths(IFont pdfFont, int code, string unicode)
    {
        if (pdfFont.Name is not { } nameToken) return null;
        var family = Standard14.GetMappedFontName(nameToken.Data);
        // Arial, Times New Roman and Courier New have the metrics of the
        // corresponding standard PDF faces. PdfPig still controls advances.
        string? filename = family switch
        {
            "Helvetica" => "arial.ttf",
            "Helvetica-Bold" => "arialbd.ttf",
            "Helvetica-Oblique" => "ariali.ttf",
            "Helvetica-BoldOblique" => "arialbi.ttf",
            "Times-Roman" => "times.ttf",
            "Times-Bold" => "timesbd.ttf",
            "Times-Italic" => "timesi.ttf",
            "Times-BoldItalic" => "timesbi.ttf",
            "Courier" => "cour.ttf",
            "Courier-Bold" => "courbd.ttf",
            "Courier-Oblique" => "couri.ttf",
            "Courier-BoldOblique" => "courbi.ttf",
            "Symbol" => "symbol.ttf",
            "ZapfDingbats" => "seguisym.ttf",
            _ => null,
        };
        if (filename == null || string.IsNullOrEmpty(unicode) ||
            !pdfFont.TryGetUnicode(code, out var decoded) || decoded != unicode) return null;
        var character = unicode switch { "fi" => "\uFB01", "fl" => "\uFB02", _ => unicode };
        if (!Rune.TryGetRuneAt(character, 0, out var rune) || rune.Utf16SequenceLength != character.Length ||
            Rune.IsControl(rune) || rune == Rune.ReplacementChar) return null;

        var face = Faces.GetOrAdd(filename, static file => new(() => Load(file))).Value;
        if (face == null) return null;
        int index = face.WindowsUnicodeCMap?.CharacterCodeToGlyphIndex(rune.Value) ?? 0;
        if (index == 0 && family == "Symbol" && face.WindowsSymbolCMap is { } symbols)
        {
            var name = GlyphList.AdobeGlyphList.UnicodeCodePointToName(rune.Value);
            if (name != null && SymbolEncoding.Instance.NameToCodeMap.TryGetValue(name, out int symbolCode))
                index = symbols.CharacterCodeToGlyphIndex(0xf000 + symbolCode);
        }
        if (index == 0 || !face.TryGetPath(index, static glyph => glyph, out var paths)) return null;
        double scale = 1d / face.GetUnitsPerEm();
        var toEm = TransformationMatrix.FromValues(scale, 0, 0, scale, 0, 0);
        return toEm.Transform(paths).ToArray();
    }

    private static TrueTypeFont? Load(string filename)
    {
        try
        {
            var directory = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            if (directory.Length == 0) return null;
            var data = File.ReadAllBytes(Path.Combine(directory, filename));
            return TrueTypeFontParser.Parse(new TrueTypeDataBytes(data));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }
}
