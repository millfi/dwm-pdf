using Windows.Foundation;

namespace DwmPdf;

internal readonly record struct TileKey(int Page, int X, int Y, double Density, double PhaseX, double PhaseY);
internal sealed record Tile(TileKey Key, Rect Area, int Width, int Height, int Priority, double Distance)
{
    public bool Preview => Key.X < 0;
    public long Bytes => (long)Width * Height * 4;
}

internal sealed class DocumentLayout
{
    public const int TilePixels = 384;
    public Rect[] Pages { get; }
    public double Width { get; }
    public double Height { get; }

    public DocumentLayout(IReadOnlyList<Size> sizes)
    {
        const double gap = 18;
        Width = sizes.Max(s => s.Width) + 2 * gap;
        Pages = new Rect[sizes.Count];
        double y = gap;
        for (int i = 0; i < sizes.Count; i++)
        {
            var s = sizes[i];
            Pages[i] = new((Width - s.Width) / 2, y, s.Width, s.Height);
            y += s.Height + gap;
        }
        Height = y;
    }

    public List<Tile> Plan(Rect view, Rect ahead, double density, bool settled, Point viewportPixels)
    {
        double margin = TilePixels / density;
        var requests = new List<Tile>();
        double top = Math.Min(view.Top, ahead.Top) - margin, bottom = Math.Max(view.Bottom, ahead.Bottom) + margin;
        double left = Math.Min(view.Left, ahead.Left) - margin, right = Math.Max(view.Right, ahead.Right) + margin;
        int low = 0, high = Pages.Length;
        while (low < high)
        {
            int mid = low + (high - low) / 2;
            if (Pages[mid].Bottom <= top) low = mid + 1;
            else high = mid;
        }
        for (int i = low; i < Pages.Length && Pages[i].Top < bottom; i++)
        {
            Rect p = Pages[i];
            if (p.Right <= left || p.Left >= right) continue;
            var previewScale = Math.Min(0.5, 384 / Math.Max(p.Width, p.Height));
            requests.Add(new(new(i, -1, -1, 0, 0, 0), new(0, 0, p.Width, p.Height),
                Pixels(p.Width * previewScale), Pixels(p.Height * previewScale), Intersects(view, p) ? 0 : 2, 0));

            // At rest, place the sample grid on physical screen pixels. During a gesture
            // the document grid is stable so that each input event can reuse existing tiles.
            double px = settled ? Fraction((p.X - view.X) * density + viewportPixels.X) : 0;
            double py = settled ? Fraction((p.Y - view.Y) * density + viewportPixels.Y) : 0;
            int pageWidth = Pixels(p.Width * density + px), pageHeight = Pixels(p.Height * density + py);
            int x0 = Index(left - p.Left, px, pageWidth), x1 = Index(right - p.Left, px, pageWidth);
            int y0 = Index(top - p.Top, py, pageHeight), y1 = Index(bottom - p.Top, py, pageHeight);
            for (int y = y0; y <= y1; y++)
            for (int x = x0; x <= x1; x++)
            {
                int u = Math.Max(0, x * TilePixels - 1), v = Math.Max(0, y * TilePixels - 1);
                int w = Math.Min(pageWidth, (x + 1) * TilePixels + 1) - u;
                int h = Math.Min(pageHeight, (y + 1) * TilePixels + 1) - v;
                Rect area = new((u - px) / density, (v - py) / density, w / density, h / density);
                Rect doc = new(p.X + area.X, p.Y + area.Y, area.Width, area.Height);
                double dx = doc.X + doc.Width / 2 - view.X - view.Width / 2;
                double dy = doc.Y + doc.Height / 2 - view.Y - view.Height / 2;
                requests.Add(new(new(i, x, y, density, px, py), area, w, h,
                    Intersects(view, doc) ? 1 : 3, dx * dx + dy * dy));
            }
        }
        return requests.OrderBy(t => t.Priority).ThenBy(t => t.Distance).ToList();

        int Index(double coordinate, double phase, int limit) =>
            (int)(Math.Clamp(coordinate * density + phase, 0, limit - 1) / TilePixels);
    }

    public static bool Intersects(Rect a, Rect b) =>
        a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;
    private static int Pixels(double n) => Math.Max(1, checked((int)Math.Ceiling(n)));
    private static double Fraction(double n) => n - Math.Floor(n);
}
