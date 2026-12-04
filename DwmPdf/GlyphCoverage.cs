using System.Numerics;
using Microsoft.Graphics.Canvas;
using Windows.Foundation;
using Windows.Graphics.DirectX;

namespace DwmPdf;

// Outlines that exceed a D2D effect's constant buffer use the same quadratic
// crossing test in tile-local space. Only the intersecting tile pixels are stored.
internal static class GlyphCoverage
{
    private readonly record struct Edge(Vector2 A, Vector2 B, Vector2 C, int Winding)
    {
        public double CrossingX(double y)
        {
            // Monotone y(t), with both endpoints ordered by ascending y. This
            // form of the positive root also works when the quadratic is linear.
            double dy = y - A.Y;
            double halfB = B.Y - (double)A.Y;
            double quadratic = A.Y - 2d * B.Y + C.Y;
            double t = dy == 0 ? 0 : dy / (halfB + Math.Sqrt(Math.Max(0, halfB * halfB + quadratic * dy)));
            double u = 1 - t;
            return u * u * A.X + 2 * u * t * B.X + t * t * C.X;
        }
    }

    public static void Draw(CanvasDrawingSession ds, Glyph glyph, Matrix3x2 localToDestination,
        Rect bounds, CancellationToken cancel)
    {
        int width = checked((int)bounds.Width), height = checked((int)bounds.Height);
        if (width <= 0 || height <= 0) return;
        var tileOrigin = new Vector2((float)bounds.Left, (float)bounds.Top);
        var localToTile = localToDestination * Matrix3x2.CreateTranslation(-tileOrigin);
        var edges = new List<Edge>(glyph.Outline.Curves.Count);
        foreach (var curve in glyph.Outline.Curves)
        {
            cancel.ThrowIfCancellationRequested();
            var a = Vector2.Transform(curve.A, localToTile);
            var b = Vector2.Transform(curve.B, localToTile);
            var c = Vector2.Transform(curve.C, localToTile);
            // Rotation changes the locations of extrema. Split in the final scan space.
            double t = (a.Y - (double)b.Y) / (a.Y - 2d * b.Y + c.Y);
            if (t > 0 && t < 1)
            {
                var ab = Vector2.Lerp(a, b, (float)t);
                var bc = Vector2.Lerp(b, c, (float)t);
                var middle = Vector2.Lerp(ab, bc, (float)t);
                AddEdge(a, ab, middle);
                AddEdge(middle, bc, c);
            }
            else AddEdge(a, b, c);
        }
        if (edges.Count == 0) return;
        edges.Sort((a, b) => a.A.Y.CompareTo(b.A.Y));

        var active = new List<Edge>();
        var crossings = new List<(double X, int Direction)>();
        var coverage = new byte[width];
        var pixels = new byte[checked(width * height * 4)];
        int next = 0;
        for (int row = 0; row < height; row++)
        {
            cancel.ThrowIfCancellationRequested();
            Array.Clear(coverage);
            for (int sy = 0; sy < 2; sy++)
            {
                double y = row + (sy + 0.5) / 2;
                active.RemoveAll(edge => edge.C.Y <= y);
                while (next < edges.Count && edges[next].A.Y <= y)
                {
                    if (edges[next].C.Y > y) active.Add(edges[next]);
                    next++;
                }
                crossings.Clear();
                foreach (var edge in active) crossings.Add((edge.CrossingX(y), edge.Winding));
                crossings.Sort();
                int winding = 0, begin = 0;
                foreach (var (x, direction) in crossings)
                {
                    int end = (int)Math.Clamp(Math.Ceiling(2 * x - 0.5), 0, 2 * width);
                    if (glyph.EvenOdd ? (winding & 1) != 0 : winding != 0)
                        for (int sx = begin; sx < end; sx++) coverage[sx / 2]++;
                    winding += direction;
                    begin = end;
                }
            }
            for (int x = 0; x < width; x++)
            {
                int offset = (row * width + x) * 4;
                float alpha = coverage[x] * 0.25f * glyph.Ink.W;
                pixels[offset] = Byte(glyph.Ink.Z * alpha);
                pixels[offset + 1] = Byte(glyph.Ink.Y * alpha);
                pixels[offset + 2] = Byte(glyph.Ink.X * alpha);
                pixels[offset + 3] = Byte(alpha);
            }
        }
        using var bitmap = CanvasBitmap.CreateFromBytes(ds, pixels, width, height,
            DirectXPixelFormat.B8G8R8A8UIntNormalized, 96, CanvasAlphaMode.Premultiplied);
        ds.DrawImage(bitmap, tileOrigin);

        void AddEdge(Vector2 start, Vector2 control, Vector2 end)
        {
            if (start.Y < end.Y && end.Y > 0 && start.Y < height) edges.Add(new(start, control, end, 1));
            if (start.Y > end.Y && start.Y > 0 && end.Y < height) edges.Add(new(end, control, start, -1));
        }
        static byte Byte(float value) => (byte)Math.Clamp(MathF.Round(255 * value), 0, 255);
    }
}
