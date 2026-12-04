using System.Numerics;
using Microsoft.Graphics.Canvas;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Graphics;
using UglyToad.PdfPig.Graphics.Colors;
using UglyToad.PdfPig.Tokens;
using UglyToad.PdfPig.XObjects;
using Windows.Foundation;
using Windows.Graphics.DirectX;

namespace DwmPdf;

internal sealed partial class GlyphProcessor
{
    // Every retained page has a bounded decoded image working set.
    private const long PageImageBudget = 128L << 20;
    private long _imageBytes;

    protected override void RenderInlineImage(InlineImage image) =>
        AddImage(() => image, GetCurrentState().CurrentTransformationMatrix);

    protected override void RenderXObjectImage(XObjectContentRecord image) =>
        AddImage(() => XObjectFactory.ReadImage(image, PdfScanner, FilterProvider, ResourceStore),
            image.AppliedTransformation);

    private void AddImage(Func<IPdfImage> read, TransformationMatrix matrix)
    {
        // The first image scanline is the top of the PDF unit square, at y=1.
        Vector2 Map(double x, double y)
        {
            var (px, py) = matrix.Transform(x, y);
            return Vector2.Transform(new((float)px, (float)py), PdfToPage);
        }
        var origin = Map(0, 1);
        var xAxis = Map(1, 1) - origin;
        var yAxis = Map(0, 0) - origin;
        var placement = new Matrix3x2(xAxis.X, xAxis.Y, yAxis.X, yAxis.Y, origin.X, origin.Y);
        if (!Matrix3x2.Invert(placement, out _)) return;
        try
        {
            var image = read();
            if (image.ImageDictionary.TryGet(NameToken.Oc, out var membership))
            {
                var visible = OptionalVisibility(membership);
                if (visible == false) return;
                if (visible is null) throw new NotSupportedException("Unresolved optional image content.");
            }
            var state = GetCurrentState();
            float opacity = GlyphColor.Opacity(state);
            if (opacity == 0) return;
            var pixels = PdfImagePixels.Decode(image, state, PageImageBudget - _imageBytes, ImageProfile(image));
            _imageBytes += pixels.Length;
            var paint = new GlyphImage(placement, image.WidthInSamples, image.HeightInSamples,
                pixels, opacity, image.Interpolate) { Clip = CurrentClip };
            _paints.Add(paint);
        }
        catch (Exception e) when (e is not OutOfMemoryException and not OperationCanceledException)
        {
            // Preserve the display list order when only this image cannot be decoded.
            System.Diagnostics.Debug.WriteLine(e);
            var bounds = GlyphRasterizer.TransformBounds(Vector2.Zero, Vector2.One, placement);
            _paints.Add(new GlyphPlaceholder(bounds) { Clip = CurrentClip });
        }
    }
}

internal sealed record GlyphImage(Matrix3x2 Placement, int Width, int Height,
    byte[] Pixels, float Opacity, bool Interpolate) : CanvasPaint, IDisposable
{
    private CanvasBitmap? _bitmap;

    public override void Draw(CanvasDrawingSession ds)
    {
        var transform = ds.Transform;
        ds.Transform = Placement * transform;
        try
        {
            _bitmap ??= CanvasBitmap.CreateFromBytes(ds, Pixels, Width, Height,
                DirectXPixelFormat.B8G8R8A8UIntNormalized, 96, CanvasAlphaMode.Premultiplied);
            ds.DrawImage(_bitmap, new Rect(0, 0, 1, 1), _bitmap.Bounds, Opacity,
                Interpolate ? CanvasImageInterpolation.Linear : CanvasImageInterpolation.NearestNeighbor);
        }
        finally { ds.Transform = transform; }
    }

    public void Dispose() => _bitmap?.Dispose();
}

internal static class PdfImagePixels
{
    // The budget is checked before asking a filter to decompress the sample stream.
    public static byte[] Decode(IPdfImage image, CurrentGraphicsState state, long budget, GlyphIccColor.ImageRow? profile = null)
    {
        int width = image.WidthInSamples, height = image.HeightInSamples;
        if (width is <= 0 or > 16384 || height is <= 0 or > 16384 ||
            (long)width * height * 4 > Math.Min(budget, 64L << 20))
            throw new NotSupportedException("Image exceeds the page bitmap budget.");
        int bits = image.BitsPerComponent;
        if (bits is not (1 or 2 or 4 or 8 or 16) || image.IsImageMask && bits != 1)
            throw new NotSupportedException("Unsupported image sample format.");

        var dictionary = image.ImageDictionary;
        if (dictionary.TryGet(NameToken.Create("SMaskInData"), out NumericToken embeddedMask) && embeddedMask.Int != 0)
            throw new NotSupportedException("Image requires embedded alpha.");
        var color = image.ColorSpaceDetails;
        bool inferJpx = color == null && !image.IsImageMask && !dictionary.ContainsKey(NameToken.ColorSpace)
            && dictionary.TryGet(NameToken.Filter, out NameToken filter) && filter.Equals(NameToken.JpxDecode);
        int components = image.IsImageMask ? 1 : color?.NumberOfColorComponents ?? (inferJpx ? 4 : 0);
        if (components is < 1 or > 32) throw new NotSupportedException("Unsupported image color space.");
        long packedSize = ((long)width * components * bits + 7) / 8 * height;
        if (packedSize > budget) throw new NotSupportedException("Image sample data exceeds the page budget.");
        if (!image.TryGetBytesAsMemory(out var samples)) throw new NotSupportedException("Unsupported image filter.");
        if (inferJpx)
        {
            // ISO 32000-1, 7.4.9 selects a device space by channel count when no
            // supported colour specification was found in the JPEG2000 stream.
            int channels = 0;
            foreach (int count in new[] { 1, 3, 4 })
            {
                if (((long)width * bits * count + 7) / 8 * height != samples.Length) continue;
                if (channels != 0) throw new NotSupportedException("Ambiguous JPEG2000 channel count.");
                channels = count;
            }
            color = channels switch
            {
                1 => DeviceGrayColorSpaceDetails.Instance,
                3 => DeviceRgbColorSpaceDetails.Instance,
                4 => DeviceCmykColorSpaceDetails.Instance,
                _ => throw new NotSupportedException("Unsupported JPEG2000 channel count.")
            };
            components = channels;
        }
        int[]? colorKey = null;
        if (dictionary.TryGet(NameToken.Mask, out ArrayToken ranges))
        {
            colorKey = ranges.Data.OfType<NumericToken>().Select(n => n.Int).ToArray();
            if (colorKey.Length != 2 * components) throw new InvalidDataException("Invalid image Mask array.");
        }
        else if (dictionary.ContainsKey(NameToken.Mask) && image.MaskImage == null)
            throw new NotSupportedException("Unresolved image mask.");

        var pixels = ConvertSamples(image, state, samples.Span, color, components, colorKey, profile);

        if (image.MaskImage is { } mask)
        {
            if (mask.MaskImage != null || mask.ImageDictionary.ContainsKey(NameToken.Oc))
                throw new NotSupportedException("Nested or optional image masks.");
            byte[]? matte = null;
            if (mask.ImageDictionary.TryGet(NameToken.Matte, out ArrayToken matteArray))
            {
                var values = matteArray.Data.OfType<NumericToken>().Select(n => n.Double).ToArray();
                if (profile != null || values.Length != components || image.ColorSpaceDetails?.Type is not (ColorSpace.DeviceGray or ColorSpace.DeviceRGB))
                    throw new NotSupportedException("Unsupported mask matte color space.");
                image.ColorSpaceDetails.GetRgb(values, out var r, out var g, out var b);
                matte = [Channel(b), Channel(g), Channel(r)];
            }
            var alpha = Decode(mask, state, budget - pixels.Length);
            int maskChannel = mask.IsImageMask ? 3 : 0;
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int dest = (y * width + x) * 4;
                double mx = (x + 0.5) * mask.WidthInSamples / width;
                double my = (y + 0.5) * mask.HeightInSamples / height;
                byte a = mask.Interpolate ? InterpolateMask(mx - 0.5, my - 0.5) : At((int)mx, (int)my);
                // Undo preblending directly into premultiplied output when a matte is present.
                for (int c = 0; c < 3; c++)
                    pixels[dest + c] = matte == null ? (byte)((pixels[dest + c] * a + 127) / 255) :
                        (byte)Math.Clamp(pixels[dest + c] - (matte[c] * (255 - a) + 127) / 255, 0, a);
                pixels[dest + 3] = (byte)((pixels[dest + 3] * a + 127) / 255);
            }
            byte At(int x, int y) => alpha[(Math.Clamp(y, 0, mask.HeightInSamples - 1) * mask.WidthInSamples +
                Math.Clamp(x, 0, mask.WidthInSamples - 1)) * 4 + maskChannel];
            byte InterpolateMask(double x, double y)
            {
                int ix = (int)Math.Floor(x), iy = (int)Math.Floor(y);
                double dx = x - ix, dy = y - iy;
                double top = At(ix, iy) * (1 - dx) + At(ix + 1, iy) * dx;
                double bottom = At(ix, iy + 1) * (1 - dx) + At(ix + 1, iy + 1) * dx;
                return (byte)Math.Round(top * (1 - dy) + bottom * dy);
            }
        }
        return pixels;
    }

    private static byte[] ConvertSamples(IPdfImage image, CurrentGraphicsState state,
        ReadOnlySpan<byte> samples, ColorSpaceDetails? color, int components, int[]? colorKey, GlyphIccColor.ImageRow? profile)
    {
        int width = image.WidthInSamples, height = image.HeightInSamples, bits = image.BitsPerComponent;
        int stride = checked((width * components * bits + 7) / 8);
        if ((long)stride * height > samples.Length) throw new InvalidDataException("Incomplete image data.");
        int sampleMax = (1 << bits) - 1;
        var decode = image.Decode;
        if (decode.Count != 0 && decode.Count != components * 2) throw new InvalidDataException("Invalid image Decode array.");
        if (color?.Type == ColorSpace.Lab && decode.Count == 0)
            throw new NotSupportedException("Lab image requires explicit Decode ranges.");
        double defaultMax = color?.Type == ColorSpace.Indexed && !image.IsImageMask ? sampleMax : 1;
        var ink = image.IsImageMask ? GlyphColor.Ink(state) : default;
        var pixels = new byte[checked(width * height * 4)];
        Span<double> values = stackalloc double[components];
        for (int y = 0; y < height; y++)
        {
            var row = samples.Slice(y * stride, stride);
            int bit = 0;
            for (int x = 0; x < width; x++)
            {
                bool masked = colorKey != null;
                for (int c = 0; c < components; c++, bit += bits)
                {
                    int i = bit >> 3;
                    int s = bits == 16 ? row[i] * 256 + row[i + 1] :
                        (row[i] >> (8 - (bit & 7) - bits)) & sampleMax;
                    if (colorKey != null && (s < colorKey[c * 2] || s > colorKey[c * 2 + 1])) masked = false;
                    double lo = decode.Count == 0 ? 0 : decode[c * 2];
                    double hi = decode.Count == 0 ? defaultMax : decode[c * 2 + 1];
                    values[c] = lo + s / (double)sampleMax * (hi - lo);
                }
                if (masked || image.IsImageMask && (values[0] >= 0.5 || ink.W == 0)) continue;
                int offset = (y * width + x) * 4;
                pixels[offset + 3] = 255;
                if (profile != null)
                {
                    profile.Set(x, values);
                    continue;
                }
                double r, g, b;
                if (image.IsImageMask) (r, g, b) = (ink.X, ink.Y, ink.Z);
                else color!.GetRgb(values, out r, out g, out b);
                pixels[offset] = Channel(b);
                pixels[offset + 1] = Channel(g);
                pixels[offset + 2] = Channel(r);
            }
            profile?.ConvertToBgra(pixels.AsSpan(y * width * 4, width * 4));
        }
        return pixels;
    }

    private static byte Channel(double value) => (byte)Math.Clamp(Math.Round(value * 255), 0, 255);
}
