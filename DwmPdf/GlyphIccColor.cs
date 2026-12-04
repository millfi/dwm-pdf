using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Filters;
using UglyToad.PdfPig.Graphics.Colors;
using UglyToad.PdfPig.Graphics.Core;
using UglyToad.PdfPig.Graphics.Operations;
using UglyToad.PdfPig.Parser.Parts;
using UglyToad.PdfPig.Tokenization.Scanner;
using UglyToad.PdfPig.Tokens;

namespace DwmPdf;

internal sealed partial class GlyphProcessor
{
    // PdfPig uses an ICC space's alternate color space for GetColor. Keep the
    // original operands until the source profile has mapped them into sRGB.
    private void ApplySourceProfile(IGraphicsStateOperation op)
    {
        if (op.Operator is not ("cs" or "CS" or "sc" or "SC" or "scn" or "SCN" or "g" or "G"
            or "rg" or "RG" or "k" or "K")) return;
        bool stroke = char.IsUpper(op.Operator[0]);
        var state = GetCurrentState();
        var space = stroke ? state.ColorSpaceContext.CurrentStrokingColorSpace :
            state.ColorSpaceContext.CurrentNonStrokingColorSpace;
        // A Separation or DeviceN tint first maps to its alternate space.
        // PDF device-space substitution still applies to that result.
        if (space is SeparationColorSpaceDetails or DeviceNColorSpaceDetails)
        {
            var color = stroke ? state.CurrentStrokingColor : state.CurrentNonStrokingColor;
            if (color is CMYKColor cmyk && SourceProfile(NameToken.Create("DeviceCMYK")) is { } cmykProfile &&
                GlyphIccColor.For(PdfScanner).Convert(cmykProfile, FilterProvider, PdfScanner, state.RenderingIntent,
                    [cmyk.C, cmyk.M, cmyk.Y, cmyk.K]) is { } alternate)
            {
                if (stroke) state.CurrentStrokingColor = alternate;
                else state.CurrentNonStrokingColor = alternate;
            }
            return;
        }
        var name = op switch
        {
            SetNonStrokeColorSpace s => s.Name.Data,
            SetStrokeColorSpace s => s.Name.Data,
            SetNonStrokeColorDeviceCmyk or SetStrokeColorDeviceCmyk => "DeviceCMYK",
            SetNonStrokeColorDeviceRgb or SetStrokeColorDeviceRgb => "DeviceRGB",
            SetNonStrokeColorDeviceGray or SetStrokeColorDeviceGray => "DeviceGray",
            _ => null
        };
        if (name is null && space is not ICCBasedColorSpaceDetails)
        {
            name = space.Type switch
            {
                ColorSpace.DeviceCMYK => "DeviceCMYK",
                ColorSpace.DeviceRGB => "DeviceRGB",
                ColorSpace.DeviceGray => "DeviceGray",
                _ => null
            };
            if (name == null) return;
        }
        var cache = GlyphIccColor.For(PdfScanner);
        StreamToken? stream = null;
        if (name != null)
        {
            stream = SourceProfile(NameToken.Create(name));
            if (stream == null) return;
            if (space is ICCBasedColorSpaceDetails) cache.Bind(space, stream);
        }
        else if (!cache.Find(space, out stream)) return;

        if (!stream.StreamDictionary.TryGet(NameToken.N, PdfScanner, out NumericToken? n) ||
            n.Int is not (1 or 3 or 4)) return;
        Span<double> components = stackalloc double[4];
        components.Clear();
        switch (op)
        {
            case SetNonStrokeColor s: s.Operands.CopyTo(components); break;
            case SetStrokeColor s: s.Operands.CopyTo(components); break;
            case SetNonStrokeColorAdvanced s when s.PatternName is null: s.Operands.CopyTo(components); break;
            case SetStrokeColorAdvanced s when s.PatternName is null: s.Operands.CopyTo(components); break;
            case SetNonStrokeColorDeviceGray s: components[0] = s.Gray; break;
            case SetStrokeColorDeviceGray s: components[0] = s.Gray; break;
            case SetNonStrokeColorDeviceRgb s: components[0] = s.R; components[1] = s.G; components[2] = s.B; break;
            case SetStrokeColorDeviceRgb s: components[0] = s.R; components[1] = s.G; components[2] = s.B; break;
            case SetNonStrokeColorDeviceCmyk s: components[0] = s.C; components[1] = s.M; components[2] = s.Y; components[3] = s.K; break;
            case SetStrokeColorDeviceCmyk s: components[0] = s.C; components[1] = s.M; components[2] = s.Y; components[3] = s.K; break;
            case SetStrokeColorSpace or SetNonStrokeColorSpace:
                break;
            default: return;
        }
        if (space is ICCBasedColorSpaceDetails icc && icc.Range.Count == 2 * n.Int)
            for (int i = 0; i < n.Int; i++)
                components[i] = Math.Clamp(components[i], icc.Range[2 * i], icc.Range[2 * i + 1]);
        if (cache.Convert(stream, FilterProvider, PdfScanner, state.RenderingIntent, components[..n.Int]) is { } rgb)
        {
            if (stroke) state.CurrentStrokingColor = rgb;
            else state.CurrentNonStrokingColor = rgb;
        }
    }
    private StreamToken? SourceProfile(IToken colorSpace)
    {
        if (DirectObjectFinder.TryGet<NameToken>(colorSpace, PdfScanner, out var name))
        {
            var key = NameToken.Create(name.Data switch
            {
                "DeviceGray" or "G" => "DefaultGray",
                "DeviceRGB" or "RGB" => "DefaultRGB",
                "DeviceCMYK" or "CMYK" => "DefaultCMYK",
                _ => name.Data
            });
            if (!ResourceStore.TryGetNamedColorSpace(key, out var resource) || resource.Data is null) return null;
            colorSpace = resource.Data;
        }
        if (DirectObjectFinder.TryGet<ArrayToken>(colorSpace, PdfScanner, out var array) &&
            array.Length == 2 && array[0] is NameToken { Data: "ICCBased" } &&
            DirectObjectFinder.TryGet<StreamToken>(array[1], PdfScanner, out var profile)) return profile;
        return null;
    }

    private GlyphIccColor.ImageRow? ImageProfile(UglyToad.PdfPig.Content.IPdfImage image)
    {
        if (image.IsImageMask || image.WidthInSamples is <= 0 or > 16384 || image.ColorSpaceDetails is not { NumberOfColorComponents: 1 or 3 or 4 } space)
            return null;
        if (!image.ImageDictionary.TryGet(NameToken.ColorSpace, out var token) &&
            !image.ImageDictionary.TryGet(NameToken.Create("CS"), out token)) return null;
        var profile = SourceProfile(token);
        if (profile is null || !profile.StreamDictionary.TryGet(NameToken.N, PdfScanner, out NumericToken? n) ||
            n.Int != space.NumberOfColorComponents) return null;
        var transform = GlyphIccColor.For(PdfScanner).GetTransform(profile, FilterProvider, PdfScanner,
            GetCurrentState().RenderingIntent, n.Int);
        return transform == 0 ? null : new(transform, image.WidthInSamples, n.Int);
    }
}

internal sealed class GlyphIccColor
{
    private static readonly ConditionalWeakTable<IPdfTokenScanner, GlyphIccColor> Documents = new();
    private readonly Dictionary<ColorSpaceDetails, StreamToken> _spaces = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<(StreamToken Stream, uint Intent), nint> _transforms = [];
    private static readonly Lazy<byte[]?> DisplayProfile = new(ReadSrgb);

    internal static GlyphIccColor For(IPdfTokenScanner scanner) => Documents.GetValue(scanner, static _ => new());
    internal void Bind(ColorSpaceDetails space, StreamToken stream) => _spaces[space] = stream;
    internal bool Find(ColorSpaceDetails space, out StreamToken stream) => _spaces.TryGetValue(space, out stream!);
    internal static void Release(IPdfTokenScanner scanner)
    {
        if (!Documents.TryGetValue(scanner, out var cache)) return;
        Documents.Remove(scanner);
        foreach (var transform in cache._transforms.Values)
            if (transform != 0) DeleteColorTransform(transform);
    }

    internal RGBColor? Convert(StreamToken stream, ILookupFilterProvider filters, IPdfTokenScanner scanner,
        RenderingIntent renderingIntent, ReadOnlySpan<double> values)
    {
        var transform = GetTransform(stream, filters, scanner, renderingIntent, values.Length);
        if (transform == 0) return null; // PDF alternate space for an unusable profile.
        var input = new NativeColor();
        for (int i = 0; i < values.Length; i++)
            input.Components |= (ulong)Math.Round(Math.Clamp(values[i], 0, 1) * 65535) << (16 * i);
        int type = values.Length switch { 1 => 1, 3 => 2, _ => 7 };
        if (!TranslateColors(transform, in input, 1, type, out var output, 2)) return null;
        return new RGBColor((ushort)output.Components / 65535d,
            (ushort)(output.Components >> 16) / 65535d, (ushort)(output.Components >> 32) / 65535d);
    }

    internal nint GetTransform(StreamToken stream, ILookupFilterProvider filters, IPdfTokenScanner scanner,
        RenderingIntent renderingIntent, int components)
    {
        uint intent = renderingIntent switch
        {
            RenderingIntent.Perceptual => 0,
            RenderingIntent.Saturation => 2,
            RenderingIntent.AbsoluteColorimetric => 3,
            _ => 1
        };
        if (!_transforms.TryGetValue((stream, intent), out var transform))
        {
            if (_transforms.Count >= 256) throw new NotSupportedException("Too many ICC transforms.");
            var profile = stream.Decode(filters, scanner).Span;
            transform = CreateTransform(profile, components, intent);
            _transforms.Add((stream, intent), transform);
        }
        return transform;
    }

    internal sealed class ImageRow(nint transform, int width, int components)
    {
        private readonly NativeColor[] _input = new NativeColor[width];
        private readonly NativeColor[] _output = new NativeColor[width];

        public void Set(int x, ReadOnlySpan<double> values)
        {
            ulong packed = 0;
            for (int i = 0; i < components; i++)
                packed |= (ulong)Math.Round(Math.Clamp(values[i], 0, 1) * 65535) << (16 * i);
            _input[x].Components = packed;
        }

        public void ConvertToBgra(Span<byte> row)
        {
            int type = components switch { 1 => 1, 3 => 2, _ => 7 };
            if (!TranslateRow(transform, _input, (uint)width, type, _output, 2))
                throw new NotSupportedException("ICC image conversion failed.");
            for (int x = 0; x < width; x++)
            {
                if (row[4 * x + 3] == 0) continue;
                ulong value = _output[x].Components;
                row[4 * x] = Quantize((ushort)(value >> 32));
                row[4 * x + 1] = Quantize((ushort)(value >> 16));
                row[4 * x + 2] = Quantize((ushort)value);
            }
        }
        private static byte Quantize(ushort v) => (byte)((v + 128) / 257);
    }

    private static nint CreateTransform(ReadOnlySpan<byte> source, int components, uint intent)
    {
        if (source.Length is < 132 or > (16 << 20) || !source.Slice(36, 4).SequenceEqual("acsp"u8) ||
            BinaryPrimitives.ReadUInt32BigEndian(source) != source.Length ||
            !source.Slice(16, 4).SequenceEqual(components switch { 1 => "GRAY"u8, 3 => "RGB "u8, _ => "CMYK"u8 }) ||
            DisplayProfile.Value is not { } target) return 0;
        var sourceData = GCHandle.Alloc(source.ToArray(), GCHandleType.Pinned);
        var targetData = GCHandle.Alloc(target, GCHandleType.Pinned);
        try
        {
            var sourceProfile = new NativeProfile(2, sourceData.AddrOfPinnedObject(), (uint)source.Length);
            var targetProfile = new NativeProfile(2, targetData.AddrOfPinnedObject(), (uint)target.Length);
            var sourceHandle = OpenColorProfileW(in sourceProfile, 1, 1, 3);
            if (sourceHandle == 0) return 0;
            try
            {
                var targetHandle = OpenColorProfileW(in targetProfile, 1, 1, 3);
                if (targetHandle == 0) return 0;
                try { return CreateMultiProfileTransform([sourceHandle, targetHandle], 2, [intent], 1, 3, 0); }
                finally { CloseColorProfile(targetHandle); }
            }
            finally { CloseColorProfile(sourceHandle); }
        }
        finally
        {
            targetData.Free();
            sourceData.Free();
        }
    }

    private static byte[]? ReadSrgb()
    {
        uint bytes = 0;
        GetStandardColorSpaceProfileW(0, 0x73524742, null, ref bytes);
        if (bytes is 0 or > 65536) return null;
        var path = new StringBuilder((int)bytes / 2);
        if (!GetStandardColorSpaceProfileW(0, 0x73524742, path, ref bytes)) return null;
        try { return File.ReadAllBytes(path.ToString()); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativeProfile(uint type, nint data, uint size)
    {
        private readonly uint _type = type;
        private readonly nint _data = data;
        private readonly uint _size = size;
    }

    // icm.h COLOR is a union containing four WORD components and a pointer-alignment field.
    [StructLayout(LayoutKind.Explicit)]
    private struct NativeColor
    {
        [FieldOffset(0)] internal ulong Components;
        [FieldOffset(0)] private Alignment _alignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Alignment { private uint _reserved; private nint _pointer; }

    [DllImport("mscms.dll", EntryPoint = "TranslateColors", ExactSpelling = true)]
    private static extern bool TranslateRow(nint transform, [In] NativeColor[] input, uint count, int inputType,
        [Out] NativeColor[] output, int outputType);

    [DllImport("mscms.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern bool GetStandardColorSpaceProfileW(nint machine, uint space, StringBuilder? path, ref uint size);
    [DllImport("mscms.dll", ExactSpelling = true)] private static extern nint OpenColorProfileW(in NativeProfile profile, uint access, uint share, uint creation);
    [DllImport("mscms.dll", ExactSpelling = true)] private static extern bool CloseColorProfile(nint profile);
    [DllImport("mscms.dll", ExactSpelling = true)] private static extern nint CreateMultiProfileTransform(nint[] profiles, uint count, uint[] intents, uint nIntents, uint flags, uint cmm);
    [DllImport("mscms.dll", ExactSpelling = true)] private static extern bool DeleteColorTransform(nint transform);
    [DllImport("mscms.dll", ExactSpelling = true)] private static extern bool TranslateColors(nint transform, in NativeColor input, uint count, int inputType, out NativeColor output, int outputType);
}
