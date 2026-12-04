using DwmPdf;
using Microsoft.Graphics.Canvas;
using Windows.Foundation;
using Windows.Storage;

internal static class ExtensionOperators
{
    internal static async Task Check(CanvasDevice device)
    {
        var path = Path.GetFullPath("tests/CorpusRender/extension-operators.pdf");
        using var app = await PdfRasterizer.OpenAsync(await StorageFile.GetFileFromPathAsync(path),
            device, CancellationToken.None);
        if (app.Layout.Pages.Length != 2) throw new InvalidDataException("Expected two extension test pages.");
        for (int page = 0; page < 2; page++)
        {
            var tile = new Tile(new(page, -1, -1, 0, 0, 0), new Rect(0, 0, 96, 96), 96, 96, 0, 0);
            var result = app.Render(tile, CancellationToken.None);
            using var surface = result.Surface;
            var pixels = surface.GetPixelBytes();
            int center = 4 * (48 * 96 + 48);
            if (page == 0)
            {
                // The extension is the very first operator, outside any BX/EX pair.
                if (result.Backend != "Slug (page placeholder)" || pixels[center] == 255 &&
                    pixels[center + 1] == 255 && pixels[center + 2] == 255)
                    throw new InvalidDataException("Expected a visible page marker for an unknown operator.");
            }
            else
            {
                // BX/EX skips only unrecognized operations; the green square still paints.
                if (result.Backend != "Slug" || pixels[center] != 0 || pixels[center + 1] != 255 ||
                    pixels[center + 2] != 0 || pixels[0] != 255 || pixels[1] != 255 || pixels[2] != 255)
                    throw new InvalidDataException("Compatibility section lost supported painting.");
            }
        }
        Console.WriteLine("Extension operator and BX/EX compatibility checks passed.");
    }
}
