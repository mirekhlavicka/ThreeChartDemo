using System.Numerics;

namespace ThreeChartDemo.Meshing;

/// <summary>
/// Incremental constrained Delaunay triangulation (Bowyer–Watson), used by <see cref="DomainMesher"/>.
///
/// Starts with one big "super triangle" (vertices 0, 1, 2) around the region. <see cref="Insert"/> adds a point:
/// the cavity = the triangles whose circumcircle contains the point (grown from the triangle containing it,
/// never across a constrained segment) is replaced by a fan around the point.
/// Segments are marked with <see cref="MarkSegment"/> once they exist as edges; every new triangle inherits
/// the inside / outside label of the cavity triangle it is built on, so labels set by <see cref="FloodFill"/>
/// stay valid during refinement.
///
/// Conventions as in <see cref="TriMesh"/>: triangles counter-clockwise, edge i is opposite corner i,
/// neighbour -1 = none. Geometric tests use floating point with an error bound and fall back to exact
/// arithmetic (<see cref="BigInteger"/>) when the result is too close to zero to trust.
/// </summary>
internal sealed class Delaunay
{
    public const int SuperVertices = 3;

    private readonly List<double> _x = new(), _y = new();
    private readonly List<int> _vertexTri = new();   // some live triangle with that vertex

    private int[] _v = new int[3 * 1024];
    private int[] _n = new int[3 * 1024];
    private bool[] _alive = new bool[1024];
    private bool[] _inside = new bool[1024];
    private int[] _stampOf = new int[1024];
    private int _stamp;
    private int _triCount;                            // triangle ids in use (alive or free)
    private readonly Stack<int> _free = new();

    private readonly HashSet<long> _segments = new(PairKey.Comparer);
    private int _last;
    private int _turn;

    // Scratch lists of Insert
    private readonly List<int> _cavity = new();
    private readonly List<(int A, int B, int Outer, int OuterEdge, bool Inside)> _rim = new();
    private readonly Dictionary<int, int> _byFirst = new();
    private readonly List<int> _created = new();

    public Delaunay(double x0, double x1, double y0, double y1)
    {
        double cx = 0.5 * (x0 + x1), cy = 0.5 * (y0 + y1);
        double m = Math.Max(x1 - x0, y1 - y0);
        AddVertex(cx - 30 * m, cy - 20 * m);
        AddVertex(cx + 30 * m, cy - 20 * m);
        AddVertex(cx, cy + 30 * m);
        _last = NewTriangle(0, 1, 2, false);
        for (int i = 0; i < 3; i++) _vertexTri[i] = _last;
    }

    public int VertexCount => _x.Count;
    public double X(int v) => _x[v];
    public double Y(int v) => _y[v];

    /// <summary>Triangle ids are 0 .. TriangleSlots-1; check <see cref="IsAlive"/>.</summary>
    public int TriangleSlots => _triCount;
    public bool IsAlive(int t) => _alive[t];
    public bool IsInside(int t) => _inside[t];
    public void SetInside(int t, bool inside) => _inside[t] = inside;
    public int Vertex(int t, int corner) => _v[t * 3 + corner];
    public int Neighbor(int t, int edge) => _n[t * 3 + edge];
    public int LastTriangle => _last;

    public bool IsSegment(int a, int b) => _segments.Contains(Key(a, b));

    private static long Key(int a, int b) => a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;

    // ------------------------------------------------------------------ storage

    private int AddVertex(double x, double y)
    {
        _x.Add(x);
        _y.Add(y);
        _vertexTri.Add(-1);
        return _x.Count - 1;
    }

    private int NewTriangle(int a, int b, int c, bool inside)
    {
        int t;
        if (_free.Count > 0)
        {
            t = _free.Pop();
        }
        else
        {
            if (_triCount == _alive.Length)
            {
                int size = _alive.Length * 2;
                Array.Resize(ref _v, size * 3);
                Array.Resize(ref _n, size * 3);
                Array.Resize(ref _alive, size);
                Array.Resize(ref _inside, size);
                Array.Resize(ref _stampOf, size);
            }
            t = _triCount++;
        }
        _v[t * 3] = a; _v[t * 3 + 1] = b; _v[t * 3 + 2] = c;
        _n[t * 3] = _n[t * 3 + 1] = _n[t * 3 + 2] = -1;
        _alive[t] = true;
        _inside[t] = inside;
        _stampOf[t] = 0;
        return t;
    }

    // ------------------------------------------------------------------ insertion

    /// <summary>
    /// Inserts point (px, py). Returns its vertex id, or -1 when it was not inserted (outside the super
    /// triangle, an existing vertex, or on a constrained segment).
    /// </summary>
    public int Insert(double px, double py, int hint = -1)
    {
        int start = Locate(px, py, hint);
        if (start < 0) return -1;
        for (int c = 0; c < 3; c++)
        {
            int w = _v[start * 3 + c];
            if (_x[w] == px && _y[w] == py) return -1;
        }

        // 1) cavity: grow over neighbours whose circumcircle contains p, never across a segment
        _stamp++;
        _cavity.Clear();
        _cavity.Add(start);
        _stampOf[start] = _stamp;
        for (int i = 0; i < _cavity.Count; i++)
        {
            int t = _cavity[i];
            for (int e = 0; e < 3; e++)
            {
                int nb = _n[t * 3 + e];
                if (nb < 0 || _stampOf[nb] == _stamp) continue;
                int a = _v[t * 3 + (e + 1) % 3], b = _v[t * 3 + (e + 2) % 3];
                if (_segments.Contains(Key(a, b))) continue;
                if (InCircle(nb, px, py) > 0)
                {
                    _stampOf[nb] = _stamp;
                    _cavity.Add(nb);
                }
            }
        }

        // 2) rim of the cavity; every rim edge must see p on its left, otherwise grow over it (rounding safety)
        bool grown;
        do
        {
            grown = false;
            _rim.Clear();
            foreach (int t in _cavity)
            {
                for (int e = 0; e < 3; e++)
                {
                    int nb = _n[t * 3 + e];
                    if (nb >= 0 && _stampOf[nb] == _stamp) continue;
                    int a = _v[t * 3 + (e + 1) % 3], b = _v[t * 3 + (e + 2) % 3];

                    if (Orient(_x[a], _y[a], _x[b], _y[b], px, py) <= 0)
                    {
                        if (nb < 0 || _segments.Contains(Key(a, b))) return -1;   // p on a segment / outside
                        _stampOf[nb] = _stamp;
                        _cavity.Add(nb);
                        grown = true;
                        break;
                    }

                    int outerEdge = -1;
                    if (nb >= 0)
                        for (int k = 0; k < 3; k++)
                            if (_n[nb * 3 + k] == t) { outerEdge = k; break; }
                    _rim.Add((a, b, nb, outerEdge, _inside[t]));
                }
                if (grown) break;
            }
        } while (grown);

        // 3) replace the cavity by a fan around p
        int p = AddVertex(px, py);
        foreach (int t in _cavity)
        {
            _alive[t] = false;
            _free.Push(t);
        }

        _byFirst.Clear();
        _created.Clear();
        foreach (var (a, b, outer, outerEdge, inside) in _rim)
        {
            int t = NewTriangle(p, a, b, inside);       // edge 0 = (a, b), edge 1 = (b, p), edge 2 = (p, a)
            _n[t * 3] = outer;
            if (outer >= 0) _n[outer * 3 + outerEdge] = t;
            _byFirst[a] = t;
            _created.Add(t);
            _vertexTri[a] = t;
            _vertexTri[b] = t;
        }
        foreach (int t in _created)
        {
            int b = _v[t * 3 + 2];
            int next = _byFirst[b];                     // (p, b, c): its edge 2 is (p, b)
            _n[t * 3 + 1] = next;
            _n[next * 3 + 2] = t;
        }
        _vertexTri[p] = _created[0];
        _last = _created[0];
        return p;
    }

    /// <summary>Triangle containing (px, py) (inside or on its border), by walking; -1 if outside everything.</summary>
    public int Locate(double px, double py, int hint = -1)
    {
        int t = hint >= 0 && hint < _triCount && _alive[hint] ? hint : _last;
        if (!_alive[t])
        {
            t = -1;
            for (int i = 0; i < _triCount; i++) if (_alive[i]) { t = i; break; }
            if (t < 0) return -1;
        }

        for (int step = 0; step < 1_000_000; step++)
        {
            int first = _turn++ % 3;
            bool moved = false;
            for (int k = 0; k < 3; k++)
            {
                int e = (first + k) % 3;
                int a = _v[t * 3 + (e + 1) % 3], b = _v[t * 3 + (e + 2) % 3];
                if (Orient(_x[a], _y[a], _x[b], _y[b], px, py) < 0)
                {
                    int nb = _n[t * 3 + e];
                    if (nb < 0) return -1;
                    t = nb;
                    moved = true;
                    break;
                }
            }
            if (!moved) return t;
        }
        return -1;
    }

    // ------------------------------------------------------------------ segments and labels

    /// <summary>A live triangle with edge a-b (either direction), or -1.</summary>
    private int TriangleWithEdge(int a, int b)
    {
        int start = _vertexTri[a];
        if (start < 0 || !_alive[start]) return -1;

        // turn around a in one direction, then (if the fan is open) in the other
        for (int dir = 1; dir <= 2; dir++)
        {
            int t = start;
            for (int guard = 0; guard < 10_000 && t >= 0; guard++)
            {
                int i = _v[t * 3] == a ? 0 : _v[t * 3 + 1] == a ? 1 : 2;
                if (_v[t * 3 + (i + 1) % 3] == b || _v[t * 3 + (i + 2) % 3] == b) return t;
                t = _n[t * 3 + (i + dir) % 3];
                if (t == start) return -1;
            }
        }
        return -1;
    }

    /// <summary>The live triangle in which the edge goes a → b counter-clockwise (the one on its left), or -1.</summary>
    public int TriangleLeftOf(int a, int b)
    {
        int t = TriangleWithEdge(a, b);
        if (t < 0) return -1;
        for (int i = 0; i < 3; i++)
        {
            if (_v[t * 3 + i] != a) continue;
            if (_v[t * 3 + (i + 1) % 3] == b) return t;
            return _n[t * 3 + (i + 1) % 3];             // across edge (b, a)
        }
        return -1;
    }

    /// <summary>Marks edge a-b as a constrained segment. False if the edge does not exist (yet).</summary>
    public bool MarkSegment(int a, int b)
    {
        if (TriangleWithEdge(a, b) < 0) return false;
        _segments.Add(Key(a, b));
        return true;
    }

    public void UnmarkSegment(int a, int b) => _segments.Remove(Key(a, b));

    /// <summary>
    /// Inside = every triangle reachable without crossing a segment from the left side of a directed segment
    /// (the domain lies on the left of its boundary). All other triangles are outside.
    /// </summary>
    public void FloodFill(IEnumerable<(int A, int B)> directedSegments)
    {
        for (int t = 0; t < _triCount; t++) _inside[t] = false;
        var queue = new Queue<int>();
        foreach (var (a, b) in directedSegments)
        {
            int t = TriangleLeftOf(a, b);
            if (t >= 0 && !_inside[t]) { _inside[t] = true; queue.Enqueue(t); }
        }
        while (queue.Count > 0)
        {
            int t = queue.Dequeue();
            for (int e = 0; e < 3; e++)
            {
                int nb = _n[t * 3 + e];
                if (nb < 0 || _inside[nb]) continue;
                if (_segments.Contains(Key(_v[t * 3 + (e + 1) % 3], _v[t * 3 + (e + 2) % 3]))) continue;
                _inside[nb] = true;
                queue.Enqueue(nb);
            }
        }
    }

    // ------------------------------------------------------------------ predicates

    private double InCircle(int t, double px, double py)
    {
        int a = _v[t * 3], b = _v[t * 3 + 1], c = _v[t * 3 + 2];
        return InCircle(_x[a], _y[a], _x[b], _y[b], _x[c], _y[c], px, py);
    }

    private const double Eps = 1.1102230246251565e-16;               // 2^-53
    private const double OrientBound = (3.0 + 16.0 * Eps) * Eps;
    private const double InCircleBound = (10.0 + 96.0 * Eps) * Eps;

    /// <summary>&gt; 0 if a, b, c are counter-clockwise, &lt; 0 if clockwise, 0 if collinear (sign is exact).</summary>
    public static double Orient(double ax, double ay, double bx, double by, double cx, double cy)
    {
        double detLeft = (ax - cx) * (by - cy);
        double detRight = (ay - cy) * (bx - cx);
        double det = detLeft - detRight;
        if (Math.Abs(det) > OrientBound * (Math.Abs(detLeft) + Math.Abs(detRight))) return det;
        return ExactOrient(ax, ay, bx, by, cx, cy);
    }

    /// <summary>&gt; 0 if d lies inside the circle through counter-clockwise a, b, c (sign is exact).</summary>
    public static double InCircle(double ax, double ay, double bx, double by, double cx, double cy, double dx, double dy)
    {
        double adx = ax - dx, ady = ay - dy, bdx = bx - dx, bdy = by - dy, cdx = cx - dx, cdy = cy - dy;
        double bdxcdy = bdx * cdy, cdxbdy = cdx * bdy, alift = adx * adx + ady * ady;
        double cdxady = cdx * ady, adxcdy = adx * cdy, blift = bdx * bdx + bdy * bdy;
        double adxbdy = adx * bdy, bdxady = bdx * ady, clift = cdx * cdx + cdy * cdy;

        double det = alift * (bdxcdy - cdxbdy) + blift * (cdxady - adxcdy) + clift * (adxbdy - bdxady);
        double permanent = (Math.Abs(bdxcdy) + Math.Abs(cdxbdy)) * alift
                         + (Math.Abs(cdxady) + Math.Abs(adxcdy)) * blift
                         + (Math.Abs(adxbdy) + Math.Abs(bdxady)) * clift;
        if (Math.Abs(det) > InCircleBound * permanent) return det;
        return ExactInCircle(ax, ay, bx, by, cx, cy, dx, dy);
    }

    private static double ExactOrient(double ax, double ay, double bx, double by, double cx, double cy)
    {
        var v = ToIntegers(ax, ay, bx, by, cx, cy);
        BigInteger det = (v[0] - v[4]) * (v[3] - v[5]) - (v[1] - v[5]) * (v[2] - v[4]);
        return det.Sign;
    }

    private static double ExactInCircle(double ax, double ay, double bx, double by, double cx, double cy, double dx, double dy)
    {
        var v = ToIntegers(ax, ay, bx, by, cx, cy, dx, dy);
        BigInteger adx = v[0] - v[6], ady = v[1] - v[7];
        BigInteger bdx = v[2] - v[6], bdy = v[3] - v[7];
        BigInteger cdx = v[4] - v[6], cdy = v[5] - v[7];
        BigInteger det = (adx * adx + ady * ady) * (bdx * cdy - cdx * bdy)
                       + (bdx * bdx + bdy * bdy) * (cdx * ady - adx * cdy)
                       + (cdx * cdx + cdy * cdy) * (adx * bdy - bdx * ady);
        return det.Sign;
    }

    /// <summary>Doubles as exact integers sharing one power-of-two scale (every double is m · 2^e).</summary>
    private static BigInteger[] ToIntegers(params double[] values)
    {
        var mant = new long[values.Length];
        var exp = new int[values.Length];
        int minExp = int.MaxValue;
        for (int i = 0; i < values.Length; i++)
        {
            long bits = BitConverter.DoubleToInt64Bits(values[i]);
            int e = (int)((bits >> 52) & 0x7FF);
            long m = bits & 0xFFFFFFFFFFFFFL;
            if (e == 0) e = 1; else m |= 1L << 52;
            mant[i] = bits < 0 ? -m : m;
            exp[i] = e - 1075;
            if (m != 0 && exp[i] < minExp) minExp = exp[i];
        }
        var result = new BigInteger[values.Length];
        for (int i = 0; i < values.Length; i++)
            result[i] = mant[i] == 0 ? BigInteger.Zero : new BigInteger(mant[i]) << (exp[i] - minExp);
        return result;
    }
}
