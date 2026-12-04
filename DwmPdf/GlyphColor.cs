using System.Numerics;
using UglyToad.PdfPig.Graphics;
using UglyToad.PdfPig.Graphics.Colors;
using UglyToad.PdfPig.Graphics.Core;
using UglyToad.PdfPig.Parser.Parts;
using UglyToad.PdfPig.Tokenization.Scanner;
using UglyToad.PdfPig.Tokens;

namespace DwmPdf;

internal static class GlyphColor
{
    // Keep straight RGBA in the display list; the shader premultiplies at output.
    public static Vector4 Ink(CurrentGraphicsState state, bool stroke = false)
    {
        var alpha = Opacity(state, stroke);
        var space = stroke ? state.ColorSpaceContext.CurrentStrokingColorSpace
                           : state.ColorSpaceContext.CurrentNonStrokingColorSpace;
        if (space is SeparationColorSpaceDetails separation && separation.Name.Equals(NameToken.None) ||
            space is DeviceNColorSpaceDetails deviceN && deviceN.Names.All(n => n.Equals(NameToken.None)))
            return Vector4.Zero;
        if (space is UnsupportedColorSpaceDetails or PatternColorSpaceDetails)
            throw new NotSupportedException("Unsupported PDF paint color.");
        // PdfPig initially installs DeviceGray but leaves the color unset until
        // the first color operator. Such paths and glyphs use the space's initial black.
        var color = (stroke ? state.CurrentStrokingColor : state.CurrentNonStrokingColor)
            ?? space.GetInitializeColor();
        if (color is null or PatternColor) throw new NotSupportedException("Unsupported PDF paint color.");
        var (r, g, b) = color.ToRGBValues();
        return new(Channel(r), Channel(g), Channel(b), alpha);
    }

    public static float Opacity(CurrentGraphicsState state, bool stroke = false)
    {
        if (state.SoftMask != null || state.BlendMode != BlendMode.Normal ||
            (stroke ? state.Overprint : state.NonStrokingOverprint))
            throw new NotSupportedException("Unsupported PDF compositing state.");
        return Channel(stroke ? state.AlphaConstantStroking : state.AlphaConstantNonStroking);
    }

    private static float Channel(double value) => double.IsFinite(value)
        ? (float)Math.Clamp(value, 0, 1)
        : throw new NotSupportedException("Invalid PDF color component.");

    internal static IToken? GroupColorSpace(DictionaryToken page, IPdfTokenScanner scanner)
    {
        if (!page.TryGet(NameToken.Group, out var entry)) return null;
        if (!DirectObjectFinder.TryGet<DictionaryToken>(entry, scanner, out var group) ||
            !group.TryGet(NameToken.S, out var type) ||
            !DirectObjectFinder.TryGet<NameToken>(type, scanner, out var kind) || !kind.Equals(NameToken.Transparency) ||
            group.TryGet(NameToken.K, out var k) && (!DirectObjectFinder.TryGet<BooleanToken>(k, scanner, out var knockout) || knockout.Data))
            throw new NotSupportedException("Unsupported PDF transparency group.");
        return group.Data.GetValueOrDefault("CS");
    }

    public static bool SupportsPageGroup(DictionaryToken page, IPdfTokenScanner scanner)
    {
        try
        {
            return GroupColorSpace(page, scanner) is not { } cs ||
                   DirectObjectFinder.TryGet<NameToken>(cs, scanner, out var space) && space.Equals(NameToken.Devicergb);
        }
        catch (NotSupportedException) { return false; }
    }
}

internal sealed partial class GlyphProcessor
{
    public override void SetNamedGraphicsState(NameToken name)
    {
        var settings = ResourceStore.GetExtendedGraphicsStateDictionary(name)
            ?? throw new NotSupportedException("Missing PDF graphics state.");
        foreach (var (key, value) in settings.Data)
        {
            switch (key)
            {
                // These entries are applied by PdfPig or do not affect screen output.
                case "Type" or "LW" or "LC" or "LJ" or "Font" or "CA" or "ca" or "AIS" or "BM"
                    or "OP" or "op" or "OPM" or "RI" or "FL" or "SM" or "TK" or "SA"
                    or "HT" or "HTP" or "HTO": // printer halftoning on a continuous-tone display
                    break;
                case "SMask" when IsName(value, "None"):
                case "TR" when settings.Data.ContainsKey("TR2"):
                case "TR" or "TR2" when IsName(value, "Identity") || key == "TR2" && IsName(value, "Default"):
                case "BG2" or "UCR2" when IsName(value, "Default"):
                    break;
                case "ML" when DirectObjectFinder.TryGet<NumericToken>(value, PdfScanner, out var miter):
                    SetMiterLimit(miter.Data);
                    break;
                case "D" when DirectObjectFinder.TryGet<ArrayToken>(value, PdfScanner, out var pattern) && pattern.Length == 2
                    && DirectObjectFinder.TryGet<ArrayToken>(pattern[0], PdfScanner, out var segments)
                    && DirectObjectFinder.TryGet<NumericToken>(pattern[1], PdfScanner, out var phase)
                    && phase.Data == phase.Int:
                    SetLineDashPattern(new LineDashPattern(phase.Int,
                        segments.Data.Select(segment => DirectObjectFinder.TryGet<NumericToken>(segment, PdfScanner, out var length)
                            ? length.Data : throw new NotSupportedException("Invalid PDF dash length.")).ToArray()));
                    break;
                default:
                    throw new NotSupportedException($"Unsupported PDF graphics state /{key}.");
            }
        }
        base.SetNamedGraphicsState(name);

        bool IsName(IToken token, string expected) =>
            DirectObjectFinder.TryGet<NameToken>(token, PdfScanner, out var parsed) && parsed.Data == expected;
    }
}
