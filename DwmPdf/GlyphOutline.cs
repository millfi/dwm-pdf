using System.Numerics;
using UglyToad.PdfPig.Core;

namespace DwmPdf;

// Curves are in normalized font coordinates, shared by every occurrence of a glyph.
internal sealed class GlyphOutline
{
    // Must match Glyph.hlsl. The same winding test runs on the CPU for larger outlines.
    private const int Capacity = 160;
    public Vector4[] StartControl { get; } = [];
    public Vector4[] EndDirection { get; } = [];
    public IReadOnlyList<(Vector2 A, Vector2 B, Vector2 C)> Curves { get; } = [];
    public bool RequiresCpu => Curves.Count != 0;
    public Vector4 BandEnds { get; }
    public Vector2 Min { get; }
    public Vector2 Max { get; }

    private readonly record struct Edge(Vector2 A, Vector2 B, Vector2 C, float Winding);

    public GlyphOutline(IReadOnlyList<PdfSubpath> paths)
    {
        var edges = new List<Edge>();
        var curves = new List<(Vector2 A, Vector2 B, Vector2 C)>();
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
                        var b = Point(c.FirstControlPoint);
                        var d = Point(c.SecondControlPoint);
                        float span = Vector2.Distance(a, b) + Vector2.Distance(b, d) + Vector2.Distance(d, last);
                        Cubic(a, b, d, last, span * 0.001f, 0);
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
        var bandEdges = new List<Edge>(Capacity);
        int count = 0;
        for (int band = 0; band < ends.Length; band++)
        {
            var lo = Min.Y + (Max.Y - Min.Y) * band / 4;
            var hi = Min.Y + (Max.Y - Min.Y) * (band + 1) / 4;
            foreach (var e in edges)
            {
                if (e.A.Y > hi || e.C.Y < lo) continue;
                if (count == Capacity)
                {
                    Curves = curves;
                    return;
                }
                bandEdges.Add(e);
                count++;
            }
            ends[band] = count;
        }
        BandEnds = new(ends[0], ends[1], ends[2], ends[3]);
        StartControl = new Vector4[Capacity];
        EndDirection = new Vector4[Capacity];
        for (int i = 0; i < count; i++)
        {
            var e = bandEdges[i];
            StartControl[i] = new(e.A, e.B.X, e.B.Y);
            EndDirection[i] = new(e.C, e.Winding, 0);
        }

        void Line(Vector2 a, Vector2 b)
        {
            if (a != b) Quadratic(a, (a + b) / 2, b);
        }
        void Cubic(Vector2 a, Vector2 b, Vector2 c, Vector2 d, float tolerance, int depth)
        {
            // Compare the quadratic controls obtained by matching each endpoint tangent.
            // de Casteljau subdivision reduces this difference eightfold at each level.
            var first = a + 1.5f * (b - a);
            var second = d + 1.5f * (c - d);
            if (Vector2.DistanceSquared(first, second) <= tolerance * tolerance || depth == 8)
            {
                Quadratic(a, (first + second) / 2, d);
                return;
            }
            var ab = (a + b) / 2;
            var bc = (b + c) / 2;
            var cd = (c + d) / 2;
            var abc = (ab + bc) / 2;
            var bcd = (bc + cd) / 2;
            var middle = (abc + bcd) / 2;
            Cubic(a, ab, abc, middle, tolerance, depth + 1);
            Cubic(middle, bcd, cd, d, tolerance, depth + 1);
        }
        void Add(Vector2 a, Vector2 b, Vector2 c)
        {
            if (a.Y < c.Y) edges.Add(new(a, b, c, 1));
            else if (a.Y > c.Y) edges.Add(new(c, b, a, -1));
        }
        void Quadratic(Vector2 a, Vector2 b, Vector2 c)
        {
            curves.Add((a, b, c));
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
