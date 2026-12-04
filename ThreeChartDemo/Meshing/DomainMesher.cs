using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using ThreeChartDemo.Models;
using ThreeChartDemo.Services;

namespace ThreeChartDemo.Meshing;

/// <summary>
/// Builds the initial mesh of every mode. Without constraints it is the uniform grid of the X / Y rectangle.
/// With constraints (<see cref="ChartSettings.Constraints"/>, parsed by <see cref="DomainExpression"/>):
///  1. uniform grid of the rectangle; every vertex carries a bit set of the curves it lies on
///     (bits 0..59 = leaf curves g_k = 0, bits 60..63 = the sides of the rectangle);
///  2. for each leaf k: edges whose end values of g_k have opposite signs are cut at the root of g_k.
///     A root very close to an end vertex moves (snaps) that vertex onto the curve instead, to avoid slivers.
///     A new vertex lies on k and on every curve both end vertices lie on: (A ∩ B) ∪ {k}, so the points where
///     two curves meet appear by themselves. Afterwards no triangle crosses g_k = 0;
///  3. every triangle now has a fixed sign of each g_k, so the logical tree decides inside / outside;
///     outside triangles are dropped;
///  4. the boundary of the cut mesh is chained into closed loops (domain on the left) and split into parts
///     at corners (where two different curves meet); corners are put exactly on the intersection by a 2D
///     Newton method;
///  5. remeshing (DomainMesher.Remesh.cs): the cut mesh is thrown away, only the boundary is kept. Each part is
///     resampled evenly by arc length (spacing h) and refined where it is curved; interior points come from an
///     equilateral lattice, not too close to the boundary; then a constrained Delaunay triangulation with
///     Ruppert-style refinement of bad triangles and a final quality-preserving smoothing.
/// The result is an ordinary <see cref="TriMesh"/>; the rest of the app does not know how it was made.
/// Kinks inside one curve (abs, min, max...) are not detected yet: they get rounded.
/// </summary>
public static partial class DomainMesher
{
    /// <summary>A root closer than this fraction of the edge to an end vertex moves that vertex instead.</summary>
    private const double SnapFraction = 0.2;

    // Curve ids: 0..59 leaves of the expression, 60..63 the sides of the rectangle.
    private const int Left = 60, Right = 61, Bottom = 62, Top = 63;
    private const int NoCurve = -1;

    // The last mesh is cached: the adaptive function mode asks for the same initial mesh in every frame
    // (in a worker every worker keeps its own copy). TriMesh is mutable, so a fresh one is made each time.
    private static string? _cacheKey;
    private static MeshData? _cache;

    private sealed record MeshData(double[] X, double[] Y, int[] Triangles, BoundaryPart[] Parts);

    public static async Task<TriMesh> CreateInitialMeshAsync(ChartSettings s, TimeSlicer slicer, CancellationToken ct = default)
    {
        if (!s.HasConstraints)
            return TriMesh.CreateGrid(s.XMin, s.XMax, s.YMin, s.YMax, s.DivisionsX, s.DivisionsY);

        var data = await GetMeshDataAsync(s, slicer, ct);
        return TriMesh.FromTriangles(data.X, data.Y, data.Triangles);
    }

    /// <summary>
    /// The parts of the domain boundary (between corners), e.g. for choosing boundary conditions.
    /// Without constraints: the four sides of the rectangle.
    /// </summary>
    public static async Task<IReadOnlyList<BoundaryPart>> GetBoundaryPartsAsync(ChartSettings s, TimeSlicer slicer, CancellationToken ct = default)
    {
        if (!s.HasConstraints) return RectangleParts(s.XMin, s.XMax, s.YMin, s.YMax);
        return (await GetMeshDataAsync(s, slicer, ct)).Parts;
    }

    private static async Task<MeshData> GetMeshDataAsync(ChartSettings s, TimeSlicer slicer, CancellationToken ct)
    {
        var inv = CultureInfo.InvariantCulture;
        string key = string.Join("|", s.Constraints,
            s.XMin.ToString("R", inv), s.XMax.ToString("R", inv), s.YMin.ToString("R", inv), s.YMax.ToString("R", inv),
            s.DivisionsX.ToString(inv), s.DivisionsY.ToString(inv));

        if (_cache is null || _cacheKey != key)
        {
            var builder = new Builder(DomainExpression.Parse(s.Constraints), s, slicer, ct);
            _cache = await builder.BuildAsync();
            _cacheKey = key;
        }
        return _cache;
    }

    private static BoundaryPart[] RectangleParts(double x0, double x1, double y0, double y1) =>
    [
        Side($"y = {Fmt(y0)}", x0, y0, x1, y0),     // counter-clockwise: domain on the left
        Side($"x = {Fmt(x1)}", x1, y0, x1, y1),
        Side($"y = {Fmt(y1)}", x1, y1, x0, y1),
        Side($"x = {Fmt(x0)}", x0, y1, x0, y0),
    ];

    private static BoundaryPart Side(string label, double ax, double ay, double bx, double by)
        => new() { Label = label, X = [ax, bx], Y = [ay, by] };

    private static string CurveLabel(DomainExpression domain, int curve, double x0, double x1, double y0, double y1) => curve switch
    {
        Left => $"x = {Fmt(x0)}",
        Right => $"x = {Fmt(x1)}",
        Bottom => $"y = {Fmt(y0)}",
        Top => $"y = {Fmt(y1)}",
        NoCurve => "(undefined)",
        _ => domain.LeafLabel(curve),
    };

    private static string Fmt(double v) => v.ToString("G6", CultureInfo.InvariantCulture);

    private static ulong Bit(int curve) => 1UL << curve;

    private static long EdgeKey(int a, int b) => a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;

    /// <summary>-1 (negative), +1 (positive), 0 (zero), 2 (undefined).</summary>
    private static int Category(double v) => double.IsNaN(v) ? 2 : v < 0 ? -1 : v > 0 ? 1 : 0;

    private static double Cross(double ax, double ay, double bx, double by, double cx, double cy)
        => (bx - ax) * (cy - ay) - (cx - ax) * (by - ay);

    /// <summary>Triangles around each vertex, in compressed form: list[start[v] .. start[v+1]).</summary>
    private static (int[] Start, int[] List) VertexTriangles(ReadOnlySpan<int> tris, int nv)
    {
        var start = new int[nv + 1];
        foreach (int v in tris) start[v + 1]++;
        for (int v = 0; v < nv; v++) start[v + 1] += start[v];

        var fill = (int[])start.Clone();
        var list = new int[tris.Length];
        for (int i = 0; i < tris.Length; i++) list[fill[tris[i]]++] = i / 3;
        return (start, list);
    }

    private sealed partial class Builder
    {
        private readonly DomainExpression _domain;
        private readonly int _leafCount, _nx, _ny;
        private readonly double _x0, _x1, _y0, _y1;
        private readonly double _h;        // grid step (the smaller one)
        private readonly double _scale;    // size of the rectangle
        private readonly double _diff;     // step of the numerical derivatives
        private readonly TimeSlicer _slicer;
        private readonly CancellationToken _ct;

        // Mesh under construction
        private readonly List<double> _x = new(), _y = new();
        private readonly List<ulong> _flags = new();
        private readonly List<double>[] _g;      // _g[k][v] = g_k at vertex v (0 when v lies on curve k)
        private List<int> _tris = new();         // 3 vertex ids per triangle, counter-clockwise

        public Builder(DomainExpression domain, ChartSettings s, TimeSlicer slicer, CancellationToken ct)
        {
            _domain = domain;
            _leafCount = domain.LeafCount;
            _x0 = s.XMin; _x1 = s.XMax; _y0 = s.YMin; _y1 = s.YMax;
            _nx = s.DivisionsX; _ny = s.DivisionsY;
            _h = Math.Min((_x1 - _x0) / _nx, (_y1 - _y0) / _ny);
            _scale = Math.Max(_x1 - _x0, _y1 - _y0);
            _diff = 1e-6 * _scale;
            _slicer = slicer;
            _ct = ct;

            _g = new List<double>[_leafCount];
            for (int k = 0; k < _leafCount; k++) _g[k] = new List<double>();
        }

        public async Task<MeshData> BuildAsync()
        {
            CreateGrid();
            for (int k = 0; k < _leafCount; k++)
                await CutAsync(k);

            var (x, y, flags, tris) = await ClassifyAsync();
            if (tris.Length == 0)
                throw new InvalidOperationException("No part of the X / Y rectangle satisfies the constraints.");

            // The cut mesh only serves to find the boundary; the final mesh is built anew from it.
            var boundary = ExtractBoundary(x, y, flags, tris);
            await YieldAsync();
            return await RemeshAsync(boundary);
        }

        private ValueTask YieldAsync() => _slicer.YieldIfNeededAsync(_ct);

        // ------------------------------------------------------------------ curves

        /// <summary>The function whose zero set is the curve: a leaf g_k, or a side of the rectangle.</summary>
        private double CurveValue(int c, double x, double y) => c switch
        {
            Left => x - _x0,
            Right => x - _x1,
            Bottom => y - _y0,
            Top => y - _y1,
            _ => _domain.EvaluateLeaf(c, x, y),
        };

        private (double Gx, double Gy) Gradient(int c, double x, double y)
        {
            double gx = (CurveValue(c, x + _diff, y) - CurveValue(c, x - _diff, y)) / (2 * _diff);
            double gy = (CurveValue(c, x, y + _diff) - CurveValue(c, x, y - _diff)) / (2 * _diff);
            return (gx, gy);
        }

        /// <summary>Newton's method along the gradient: moves (x, y) onto the curve c. False if it does not converge.</summary>
        private bool Project(int c, ref double x, ref double y)
        {
            double px = x, py = y;
            for (int it = 0; it < 20; it++)
            {
                double g = CurveValue(c, px, py);
                if (!double.IsFinite(g)) return false;
                if (g == 0) break;

                var (gx, gy) = Gradient(c, px, py);
                double n2 = gx * gx + gy * gy;
                if (!(n2 > 0) || !double.IsFinite(n2)) return false;

                double sx = g * gx / n2, sy = g * gy / n2;
                px -= sx; py -= sy;
                if (Math.Abs(sx) + Math.Abs(sy) < 1e-11 * _scale) break;
                if (it == 19) return false;
            }
            x = px; y = py;
            return true;
        }

        /// <summary>2D Newton's method for the intersection of curves c1 and c2. False if it does not converge.</summary>
        private bool Intersect(int c1, int c2, ref double x, ref double y)
        {
            double px = x, py = y;
            for (int it = 0; it < 20; it++)
            {
                double f1 = CurveValue(c1, px, py), f2 = CurveValue(c2, px, py);
                if (!double.IsFinite(f1) || !double.IsFinite(f2)) return false;
                if (f1 == 0 && f2 == 0) break;

                var (a, b) = Gradient(c1, px, py);
                var (c, d) = Gradient(c2, px, py);
                double det = a * d - b * c;
                if (!double.IsFinite(det) || Math.Abs(det) < 1e-300) return false;

                double sx = (f1 * d - b * f2) / det;
                double sy = (a * f2 - c * f1) / det;
                px -= sx; py -= sy;
                if (Math.Abs(sx) + Math.Abs(sy) < 1e-11 * _scale) break;
                if (it == 19) return false;
            }
            x = px; y = py;
            return true;
        }

        /// <summary>Approximate distance of (x, y) from curve c: |g| / |∇g|.</summary>
        private double DistanceTo(int c, double x, double y)
        {
            double g = CurveValue(c, x, y);
            var (gx, gy) = Gradient(c, x, y);
            double n = Math.Sqrt(gx * gx + gy * gy);
            return double.IsFinite(g) && n > 0 ? Math.Abs(g) / n : double.PositiveInfinity;
        }

        // ------------------------------------------------------------------ 1) grid

        private int AddVertex(double x, double y, ulong flags)
        {
            _x.Add(x);
            _y.Add(y);
            _flags.Add(flags);
            foreach (var g in _g) g.Add(0);
            return _x.Count - 1;
        }

        private void CreateGrid()
        {
            for (int j = 0; j <= _ny; j++)
            {
                double y = _y0 + (_y1 - _y0) * j / _ny;
                for (int i = 0; i <= _nx; i++)
                {
                    ulong f = 0;
                    if (i == 0) f |= Bit(Left);
                    if (i == _nx) f |= Bit(Right);
                    if (j == 0) f |= Bit(Bottom);
                    if (j == _ny) f |= Bit(Top);
                    AddVertex(_x0 + (_x1 - _x0) * i / _nx, y, f);
                }
            }

            for (int j = 0; j < _ny; j++)
            {
                for (int i = 0; i < _nx; i++)
                {
                    int v00 = j * (_nx + 1) + i, v10 = v00 + 1, v01 = v00 + _nx + 1, v11 = v01 + 1;
                    _tris.Add(v00); _tris.Add(v10); _tris.Add(v01);
                    _tris.Add(v10); _tris.Add(v11); _tris.Add(v01);
                }
            }
        }

        // ------------------------------------------------------------------ 2) cutting

        private bool OnCurve(int v, int k) => (_flags[v] & Bit(k)) != 0;

        /// <summary>Sign category of g_k at vertex v; 0 when v lies on the curve.</summary>
        private int VertexCategory(int v, int k) => OnCurve(v, k) ? 0 : Category(_g[k][v]);

        /// <summary>-1 or +1; 0 for "on the curve" and "undefined" (such vertices never start a cut).</summary>
        private int StrictSign(int v, int k)
        {
            int c = VertexCategory(v, k);
            return c == 2 ? 0 : c;
        }

        private async Task CutAsync(int k)
        {
            int nv = _x.Count;
            var gk = _g[k];
            for (int v = 0; v < nv; v++)
            {
                if (OnCurve(v, k)) { gk[v] = 0; continue; }
                double val = _domain.EvaluateLeaf(k, _x[v], _y[v]);
                gk[v] = val;
                if (val == 0) _flags[v] |= Bit(k);
                if ((v & 1023) == 0) await YieldAsync();
            }

            // Roots on all edges with opposite signs (parameter measured from the lower vertex id)
            var roots = new Dictionary<long, double>(PairKey.Comparer);
            int nt = _tris.Count / 3;
            for (int t = 0; t < nt; t++)
            {
                for (int e = 0; e < 3; e++)
                {
                    int a = _tris[t * 3 + (e + 1) % 3], b = _tris[t * 3 + (e + 2) % 3];
                    if (StrictSign(a, k) * StrictSign(b, k) != -1) continue;
                    long key = EdgeKey(a, b);
                    if (!roots.ContainsKey(key))
                        roots[key] = EdgeRoot(k, Math.Min(a, b), Math.Max(a, b));
                }
                if ((t & 255) == 0) await YieldAsync();
            }
            if (roots.Count == 0) return;

            // Snapping: a root near an end vertex moves the vertex onto the curve (nearest roots first)
            var (start, list) = VertexTriangles(CollectionsMarshal.AsSpan(_tris), nv);
            var candidates = new List<(double Frac, int V, int W, double Px, double Py)>();
            foreach (var (key, tau) in roots)
            {
                int lo = (int)(key >> 32), hi = (int)(key & 0xFFFFFFFF);
                double px = _x[lo] + tau * (_x[hi] - _x[lo]);
                double py = _y[lo] + tau * (_y[hi] - _y[lo]);
                if (tau < SnapFraction) candidates.Add((tau, lo, hi, px, py));
                if (1 - tau < SnapFraction) candidates.Add((1 - tau, hi, lo, px, py));
            }
            candidates.Sort((p, q) => p.Frac.CompareTo(q.Frac));
            var earlier = new double[k];
            foreach (var c in candidates)
                TrySnap(k, c.V, c.W, c.Px, c.Py, start, list, earlier);

            // New vertices on the edges that are still cut
            var mids = new Dictionary<long, int>(PairKey.Comparer);
            int n = 0;
            foreach (var (key, tau) in roots)
            {
                int lo = (int)(key >> 32), hi = (int)(key & 0xFFFFFFFF);
                if (StrictSign(lo, k) * StrictSign(hi, k) != -1) continue;   // an end vertex was snapped

                double px = _x[lo] + tau * (_x[hi] - _x[lo]);
                double py = _y[lo] + tau * (_y[hi] - _y[lo]);
                int m = AddVertex(px, py, (_flags[lo] & _flags[hi]) | Bit(k));
                for (int j = 0; j < k; j++)
                    _g[j][m] = OnCurve(m, j) ? 0 : _domain.EvaluateLeaf(j, px, py);
                mids[key] = m;
                if ((++n & 255) == 0) await YieldAsync();
            }
            if (mids.Count == 0) return;

            // Split the triangles with cut edges
            var newTris = new List<int>(_tris.Count + mids.Count * 6);
            var tv = new int[3];
            var m3 = new int[3];
            for (int t = 0; t < nt; t++)
            {
                int cuts = 0;
                for (int c = 0; c < 3; c++) tv[c] = _tris[t * 3 + c];
                for (int e = 0; e < 3; e++)
                {
                    // m3[e]: new vertex on the edge opposite corner e, or -1
                    m3[e] = mids.TryGetValue(EdgeKey(tv[(e + 1) % 3], tv[(e + 2) % 3]), out int mid) ? mid : -1;
                    if (m3[e] >= 0) cuts++;
                }

                if (cuts == 1)
                {
                    // The vertex opposite the cut edge lies on the curve: two triangles
                    int e = m3[0] >= 0 ? 0 : m3[1] >= 0 ? 1 : 2;
                    int r = tv[e], p = tv[(e + 1) % 3], q = tv[(e + 2) % 3], m = m3[e];
                    AddTriangle(newTris, r, p, m);
                    AddTriangle(newTris, r, m, q);
                }
                else if (cuts == 2)
                {
                    // r is alone on its side: triangle (r, m1, m2) plus quadrilateral (m1, p, q, m2)
                    int e = m3[0] < 0 ? 0 : m3[1] < 0 ? 1 : 2;      // the uncut edge is opposite r
                    int r = tv[e], p = tv[(e + 1) % 3], q = tv[(e + 2) % 3];
                    int m1 = m3[(e + 2) % 3];                       // on r-p
                    int m2 = m3[(e + 1) % 3];                       // on r-q
                    AddTriangle(newTris, r, m1, m2);
                    if (Dist2(m1, q) <= Dist2(p, m2))
                    {
                        AddTriangle(newTris, m1, p, q);
                        AddTriangle(newTris, m1, q, m2);
                    }
                    else
                    {
                        AddTriangle(newTris, m1, p, m2);
                        AddTriangle(newTris, p, q, m2);
                    }
                }
                else
                {
                    // 0 cuts. (3 cuts cannot happen: three vertices cannot have pairwise opposite signs.)
                    AddTriangle(newTris, tv[0], tv[1], tv[2]);
                }
                if ((t & 1023) == 0) await YieldAsync();
            }
            _tris = newTris;
        }

        private static void AddTriangle(List<int> tris, int a, int b, int c)
        {
            tris.Add(a); tris.Add(b); tris.Add(c);
        }

        private double Dist2(int a, int b)
        {
            double dx = _x[a] - _x[b], dy = _y[a] - _y[b];
            return dx * dx + dy * dy;
        }

        /// <summary>Root of g_k on the edge lo → hi (Illinois variant of regula falsi), as a parameter in (0, 1).</summary>
        private double EdgeRoot(int k, int lo, int hi)
        {
            double ax = _x[lo], ay = _y[lo], dx = _x[hi] - ax, dy = _y[hi] - ay;
            double a = 0, b = 1, fa = _g[k][lo], fb = _g[k][hi];
            double c = 0.5, prev = double.NaN;
            int side = 0;

            for (int it = 0; it < 60; it++)
            {
                c = (a * fb - b * fa) / (fb - fa);
                if (!(c > a && c < b)) c = 0.5 * (a + b);
                if (Math.Abs(c - prev) < 1e-13 || b - a < 1e-13) break;
                prev = c;

                double fc = _domain.EvaluateLeaf(k, ax + c * dx, ay + c * dy);
                if (fc == 0) break;
                if (double.IsNaN(fc))
                {
                    // undefined inside the edge: plain bisection towards the end with the larger |g|
                    if (Math.Abs(fa) < Math.Abs(fb)) { b = c; } else { a = c; }
                    continue;
                }

                if ((fc < 0) == (fb < 0))
                {
                    b = c; fb = fc;
                    if (side == -1) fa *= 0.5;
                    side = -1;
                }
                else
                {
                    a = c; fa = fc;
                    if (side == 1) fb *= 0.5;
                    side = 1;
                }
            }
            return c;
        }

        /// <summary>Moves vertex v onto the root (px, py) of the edge v-w, if that is safe.</summary>
        private void TrySnap(int k, int v, int w, double px, double py, int[] start, int[] list, double[] earlier)
        {
            // Still the same situation? (v or w may have been snapped by an earlier candidate)
            if (StrictSign(v, k) == 0 || StrictSign(w, k) == 0) return;

            // v must stay on every curve it lies on: allowed only if w lies on them too (v slides along v-w)
            if ((_flags[v] & ~_flags[w]) != 0) return;

            // No triangle around v may flip or get squashed
            for (int i = start[v]; i < start[v + 1]; i++)
            {
                int t = list[i];
                int a = _tris[t * 3], b = _tris[t * 3 + 1], c = _tris[t * 3 + 2];
                double oldArea = Cross(_x[a], _y[a], _x[b], _y[b], _x[c], _y[c]);
                double newArea = Cross(
                    a == v ? px : _x[a], a == v ? py : _y[a],
                    b == v ? px : _x[b], b == v ? py : _y[b],
                    c == v ? px : _x[c], c == v ? py : _y[c]);
                if (newArea <= 0.1 * oldArea) return;
            }

            // The move must not cross a curve that was cut before
            for (int j = 0; j < k; j++)
            {
                if (OnCurve(v, j)) continue;
                double val = _domain.EvaluateLeaf(j, px, py);
                if (Category(val) != Category(_g[j][v])) return;
                earlier[j] = val;
            }

            _x[v] = px;
            _y[v] = py;
            _flags[v] |= Bit(k);
            _g[k][v] = 0;
            for (int j = 0; j < k; j++)
                if (!OnCurve(v, j)) _g[j][v] = earlier[j];
        }

        // ------------------------------------------------------------------ 3) inside / outside

        /// <summary>Sign category of g_j on triangle t (no triangle crosses a curve, so its vertices agree).</summary>
        private int TriangleCategory(int t, int j)
        {
            int found = 0;
            bool mixed = false;
            for (int c = 0; c < 3; c++)
            {
                int cat = VertexCategory(_tris[t * 3 + c], j);
                if (cat == 0) continue;
                if (found == 0) found = cat;
                else if (cat != found) mixed = true;
            }
            if (found != 0 && !mixed) return found;

            // All vertices on the curve, or undefined values mixed in: decide by the centroid
            int a = _tris[t * 3], b = _tris[t * 3 + 1], d = _tris[t * 3 + 2];
            double cx = (_x[a] + _x[b] + _x[d]) / 3, cy = (_y[a] + _y[b] + _y[d]) / 3;
            int centre = Category(_domain.EvaluateLeaf(j, cx, cy));
            return centre == 0 ? 1 : centre;
        }

        private async Task<(double[] X, double[] Y, ulong[] Flags, int[] Tris)> ClassifyAsync()
        {
            int nt = _tris.Count / 3;
            var map = new int[_x.Count];
            Array.Fill(map, -1);
            var tris = new List<int>(_tris.Count);
            int nv = 0;

            for (int t = 0; t < nt; t++)
            {
                int tt = t;
                if (_domain.IsInside(j => TriangleCategory(tt, j)))
                {
                    for (int c = 0; c < 3; c++)
                    {
                        int v = _tris[t * 3 + c];
                        if (map[v] < 0) map[v] = nv++;
                        tris.Add(map[v]);
                    }
                }
                if ((t & 1023) == 0) await YieldAsync();
            }

            var x = new double[nv];
            var y = new double[nv];
            var flags = new ulong[nv];
            for (int v = 0; v < map.Length; v++)
            {
                int m = map[v];
                if (m < 0) continue;
                x[m] = _x[v]; y[m] = _y[v]; flags[m] = _flags[v];
            }
            return (x, y, flags, tris.ToArray());
        }

        // ------------------------------------------------------------------ helpers for the boundary

        /// <summary>The curve a boundary edge lies on: the one both end vertices lie on (the nearest, if more).</summary>
        private int EdgeCurve(int a, int b, double[] x, double[] y, ulong[] flags)
        {
            ulong common = flags[a] & flags[b];
            if (common == 0) return NoCurve;
            if (BitOperations.PopCount(common) == 1) return BitOperations.TrailingZeroCount(common);

            double mx = 0.5 * (x[a] + x[b]), my = 0.5 * (y[a] + y[b]);
            int best = NoCurve;
            double bestDist = double.PositiveInfinity;
            for (ulong rest = common; rest != 0; rest &= rest - 1)
            {
                int c = BitOperations.TrailingZeroCount(rest);
                double d = DistanceTo(c, mx, my);
                if (d < bestDist) { bestDist = d; best = c; }
            }
            return best;
        }

        private bool InsideBox(double x, double y)
        {
            double tol = 1e-9 * _scale;
            return x >= _x0 - tol && x <= _x1 + tol && y >= _y0 - tol && y <= _y1 + tol;
        }

    }
}
