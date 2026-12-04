using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Filters;
using UglyToad.PdfPig.Parser.Parts;
using UglyToad.PdfPig.Tokenization.Scanner;
using UglyToad.PdfPig.Tokens;
using Windows.Foundation;

namespace DwmPdf;

// A null profile denotes the PDF DeviceGray blending space.
internal sealed record PageBlendSpace(byte[]? RgbProfile)
{
    public static PageBlendSpace? Read(DictionaryToken page, IPdfTokenScanner scanner,
        IResourceStore resources, ILookupFilterProvider filters)
    {
        var cs = GlyphColor.GroupColorSpace(page, scanner);
        if (cs == null) return null;
        if (DirectObjectFinder.TryGet<NameToken>(cs, scanner, out var name))
        {
            if (name.Equals(NameToken.Devicergb)) return null;
            if (name.Equals(NameToken.Devicegray)) return new PageBlendSpace((byte[]?)null);
            if (!resources.TryGetNamedColorSpace(name, out var named))
                throw new NotSupportedException($"PDF page group color space {name}.");
            cs = named.Data;
        }
        if (!DirectObjectFinder.TryGet<ArrayToken>(cs, scanner, out var array) || array.Length != 2 ||
            array[0] is not NameToken { Data: "ICCBased" } ||
            !DirectObjectFinder.TryGet<StreamToken>(array[1], scanner, out var stream) ||
            !stream.StreamDictionary.TryGet(NameToken.N, out NumericToken count) || count.Int != 3)
            throw new NotSupportedException("Unsupported page group color space.");

        var profile = stream.Decode(filters, scanner).Span;
        if (profile.Length is < 132 or > 4 * 1024 * 1024 || BinaryPrimitives.ReadUInt32BigEndian(profile) != profile.Length ||
            !profile.Slice(36, 4).SequenceEqual("acsp"u8) || !profile.Slice(16, 4).SequenceEqual("RGB "u8))
            throw new NotSupportedException("Invalid RGB page group profile.");
        return new(profile.ToArray());
    }
}

internal sealed partial class GlyphRasterizer
{
    private bool DrawColorGroup(PageBlendSpace group, List<PagePaint> paints, CanvasDrawingSession target,
        Matrix3x2 pageToDestination, uint width, uint height, CancellationToken cancel, int samples)
    {
        var bounds = new Rect(0, 0, width, height);
        using var composite = new CanvasRenderTarget(target, width, height, 96);
        if (group.RgbProfile is null)
        {
            using (var ds = composite.CreateDrawingSession())
            {
                ds.Clear(Colors.Transparent);
                DrawPaints(paints, ds, pageToDestination, width, height, cancel, samples);
            }
            // The DeviceRGB -> DeviceGray dot product commutes with source-over.
            using var gray = new ColorMatrixEffect { Source = composite, ColorMatrix = new Matrix5x4
            {
                M11 = .30f, M12 = .30f, M13 = .30f, M21 = .59f, M22 = .59f, M23 = .59f,
                M31 = .11f, M32 = .11f, M33 = .11f, M44 = 1
            } };
            target.DrawImage(gray, Vector2.Zero, bounds);
            return true;
        }

        try
        {
            using var display = new ColorManagementProfile(CanvasColorSpace.Srgb);
            using var profile = ColorManagementProfile.CreateCustom(group.RgbProfile);
            using var intoGroup = new ColorManagementEffect
            {
                SourceColorProfile = display, OutputColorProfile = profile,
                SourceRenderingIntent = ColorManagementRenderingIntent.RelativeColorimetric,
                OutputRenderingIntent = ColorManagementRenderingIntent.RelativeColorimetric
            };
            using (var ds = composite.CreateDrawingSession())
            {
                ds.Clear(Colors.Transparent);
                foreach (var paint in paints)
                {
                    cancel.ThrowIfCancellationRequested();
                    if (paint is Glyph glyph)
                    {
                        var extent = TransformBounds(glyph.Outline.Min, glyph.Outline.Max,
                            glyph.LocalToPage * paint.Destination(pageToDestination, samples));
                        if (extent.Right <= 0 || extent.Bottom <= 0 || extent.Left >= width || extent.Top >= height)
                            continue;
                    }
                    using var layer = new CanvasCommandList(target);
                    using (var content = layer.CreateDrawingSession())
                        DrawPaints([paint], content, pageToDestination, width, height, cancel, samples);
                    intoGroup.Source = layer;
                    ds.DrawImage(intoGroup, Vector2.Zero, bounds);
                }
            }
            using var toDisplay = new ColorManagementEffect
            {
                Source = composite, SourceColorProfile = profile, OutputColorProfile = display,
                SourceRenderingIntent = ColorManagementRenderingIntent.RelativeColorimetric,
                OutputRenderingIntent = ColorManagementRenderingIntent.RelativeColorimetric
            };
            target.DrawImage(toDisplay, Vector2.Zero, bounds);
            return true;
        }
        catch (ArgumentException) { return false; }
        catch (COMException e) when ((uint)e.HResult >> 16 == 0x8898) { return false; } // WIC profile errors
    }
}
