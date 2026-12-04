using UglyToad.PdfPig.Filters;
using UglyToad.PdfPig.Filters.Dct.JpegLibrary;
using UglyToad.PdfPig.Filters.Jbig2.PdfboxJbig2;
using UglyToad.PdfPig.Filters.Jpx.OpenJpeg;
using UglyToad.PdfPig.Tokens;

namespace DwmPdf;

// Keep PdfPig's normal filter chains, abbreviations and decode parameters.
// Only its three unimplemented image codecs need different instances.
internal sealed class PdfImageFilters : IFilterProvider
{
    internal static readonly PdfImageFilters Instance = new();
    private readonly JpegLibraryDctDecodeFilter _dct = new();
    private readonly PdfboxJbig2DecodeFilter _jbig2 = new();
    private readonly OpenJpegJpxDecodeFilter _jpx = new();

    private PdfImageFilters() { }

    public IReadOnlyList<IFilter> GetFilters(DictionaryToken dictionary) =>
        WithImageDecoders(DefaultFilterProvider.Instance.GetFilters(dictionary));

    public IReadOnlyList<IFilter> GetNamedFilters(IReadOnlyList<NameToken> names) =>
        WithImageDecoders(DefaultFilterProvider.Instance.GetNamedFilters(names));

    public IReadOnlyList<IFilter> GetAllFilters() =>
        WithImageDecoders(DefaultFilterProvider.Instance.GetAllFilters());

    private IReadOnlyList<IFilter> WithImageDecoders(IReadOnlyList<IFilter> filters)
    {
        IFilter[]? result = null;
        for (int i = 0; i < filters.Count; i++)
        {
            IFilter? decoder = filters[i] switch
            {
                DctDecodeFilter => _dct,
                Jbig2DecodeFilter => _jbig2,
                JpxDecodeFilter => _jpx,
                _ => null
            };
            if (decoder == null) continue;
            result ??= filters.ToArray();
            result[i] = decoder;
        }
        return result ?? filters;
    }
}
