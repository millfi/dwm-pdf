using System.Numerics;
using UglyToad.PdfPig.Core;

namespace DwmPdf;

// Curves are in normalized font coordinates, shared by every occurrence of a glyph.
internal sealed class GlyphOutline
{
    // Must match Glyph.hlsl. More complex outlines go through the page fallback.
    private const int Capacity = 160;
    public Vector4[] StartControl { get; } = new Vector4[Capacity];
    public Vector4[] EndDirection { get; } = new Vector4[Capacity];
    public Vector4 BandEnds { get; }
    public Vector2 Min { get; }
    public Vector2 Max { get; }

    private readonly record struct Edge(Vector2 A, Vector2 B, Vector2 C, float Winding);

    public GlyphOutline(IReadOnlyList<PdfSubpath> paths)
    {
        var edges = new List<Edge>();
        foreach (var path in paths)
        {
            Vector2 start = default, last = default;
            foreach (var command in path.Commands)
            {
                switch (command)
                {
                    case PdfSubpath.Move m:
                        start = last = Point(m.Location);
                        break;
                    case PdfSubpath.Line line:
                        last = Point(line.To);
                        Line(Point(line.From), last);
                        break;
                    case PdfSubpath.QuadraticBezierCurve q:
                        last = Point(q.EndPoint);
                        Quadratic(Point(q.StartPoint), Point(q.ControlPoint), last);
                        break;
                    case PdfSubpath.CubicBezierCurve c:
                        last = Point(c.EndPoint);
                        var a = Point(c.StartPoint);
                        var q1 = (3 * Point(c.FirstControlPoint) - a) / 2;
                        var q2 = (3 * Point(c.SecondControlPoint) - last) / 2;
                        if (Vector2.DistanceSquared(q1, q2) > 1e-10f) throw new NotSupportedException();
                        Quadratic(a, (q1 + q2) / 2, last);
                        break;
                    case PdfSubpath.Close:
                        Line(last, start);
                        last = start;
                        break;
                    default: throw new NotSupportedException();
                }
            }
            Line(last, start);
        }
        if (edges.Count == 0) return;
        Min = new(edges.Min(e => Math.Min(e.A.X, Math.Min(e.B.X, e.C.X))), edges.Min(e => e.A.Y));
        Max = new(edges.Max(e => Math.Max(e.A.X, Math.Max(e.B.X, e.C.X))), edges.Max(e => e.C.Y));
        Span<int> ends = stackalloc int[4];
        int count = 0;
        for (int band = 0; band < ends.Length; band++)
        {
            var lo = Min.Y + (Max.Y - Min.Y) * band / 4;
            var hi = Min.Y + (Max.Y - Min.Y) * (band + 1) / 4;
            foreach (var e in edges)
            {
                if (e.A.Y > hi || e.C.Y < lo) continue;
                if (count == Capacity) throw new NotSupportedException();
                StartControl[count] = new(e.A, e.B.X, e.B.Y);
                EndDirection[count++] = new(e.C, e.Winding, 0);
            }
            ends[band] = count;
        }
        BandEnds = new(ends[0], ends[1], ends[2], ends[3]);

        void Line(Vector2 a, Vector2 b) => Add(a, (a + b) / 2, b);
        void Add(Vector2 a, Vector2 b, Vector2 c)
        {
            if (a.Y < c.Y) edges.Add(new(a, b, c, 1));
            else if (a.Y > c.Y) edges.Add(new(c, b, a, -1));
        }
        void Quadratic(Vector2 a, Vector2 b, Vector2 c)
        {
            // Split once at the vertical extremum. A horizontal ray then has at most one root.
            var t = (a.Y - b.Y) / (a.Y - 2 * b.Y + c.Y);
            if (t > 0 && t < 1)
            {
                var ab = Vector2.Lerp(a, b, t);
                var bc = Vector2.Lerp(b, c, t);
                var middle = Vector2.Lerp(ab, bc, t);
                Add(a, ab, middle);
                Add(middle, bc, c);
            }
            else Add(a, b, c);
        }
    }

    private static Vector2 Point(PdfPoint p) => new((float)p.X, (float)p.Y);
}
