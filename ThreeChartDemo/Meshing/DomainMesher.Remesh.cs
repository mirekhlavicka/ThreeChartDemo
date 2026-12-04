namespace ThreeChartDemo.Meshing;

/// <summary>
/// Remeshing of the constrained domain: only the boundary of the cut mesh is kept.
///  1. boundary loops are split into parts at corners; each part is resampled evenly by arc length
///     (spacing ≈ h) and its points are projected onto the part's curve;
///  2. curvature refinement: a segment is halved (midpoint projected onto the curve) while the curve is
///     farther than <see cref="SagittaTolerance"/>·h from the chord;
///  3. every segment must be "Gabriel" (no other boundary point in the circle with the segment as diameter),
///     otherwise it is halved too. Then it is guaranteed to be an edge of the Delaunay triangulation;
///  4. interior points: equilateral lattice with spacing h, inside the domain and not closer than
///     <see cref="InteriorClearance"/>·h to the boundary;
///  5. Delaunay triangulation of all points, segments marked, inside / outside by flood fill;
///  6. Ruppert-style refinement: a triangle with an angle below <see cref="MinAngleDegrees"/> gets its
///     circumcentre inserted, unless that point would encroach a segment, which is then halved instead;
///  7. smoothing of interior vertices, a move is kept only if it improves the worst angle around the vertex.
/// </summary>
public static partial class DomainMesher
{
    /// <summary>Interior lattice points closer than this · h to the boundary are dropped.</summary>
    private const double InteriorClearance = 0.7;

    /// <summary>A boundary segment is halved while the curve is farther than this · h from its chord.</summary>
    private const double SagittaTolerance = 0.02;

    /// <summary>Triangles with a smaller angle are refined (Ruppert).</summary>
    private const double MinAngleDegrees = 25;

    /// <summary>Triangles and segments shorter than h / this are not refined any more (sharp corners).</summary>
    private const double MinSizeDivisor = 16;

    private const int FinalSmoothingPasses = 3;

    /// <summary>The boundary as closed polygons: points and segments A → B with the domain on the left.</summary>
    private sealed class Boundary
    {
        public readonly List<double> X = new(), Y = new();
        public readonly List<(int A, int B, int Curve, int Part)> Segments = new();
        public readonly List<string> PartLabels = new();

        public int AddPoint(double x, double y)
        {
            X.Add(x);
            Y.Add(y);
            return X.Count - 1;
        }
    }

    /// <summary>Spatial hash: ids registered in all cells of a box.</summary>
    private sealed class Buckets(double cell, double originX, double originY)
    {
        private readonly Dictionary<long, List<int>> _map = new(PairKey.Comparer);

        private int I(double x) => (int)Math.Floor((x - originX) / cell);
        private int J(double y) => (int)Math.Floor((y - originY) / cell);

        public void Add(int id, double xMin, double yMin, double xMax, double yMax)
        {
            for (int i = I(xMin); i <= I(xMax); i++)
                for (int j = J(yMin); j <= J(yMax); j++)
                {
                    long key = ((long)i << 32) | (uint)j;
                    if (!_map.TryGetValue(key, out var list)) _map[key] = list = new List<int>(4);
                    list.Add(id);
                }
        }

        /// <summary>Ids registered in cells touching the box (may contain duplicates).</summary>
        public void Query(double xMin, double yMin, double xMax, double yMax, List<int> result)
        {
            result.Clear();
            for (int i = I(xMin); i <= I(xMax); i++)
                for (int j = J(yMin); j <= J(yMax); j++)
                    if (_map.TryGetValue(((long)i << 32) | (uint)j, out var list))
                        result.AddRange(list);
        }
    }

    /// <summary>Segments with liveness and a spatial index of their diametral circles.</summary>
    private sealed class SegmentSet(Func<int, double> x, Func<int, double> y, double cell, double originX, double originY)
    {
        public readonly List<int> A = new(), B = new(), Curve = new(), Part = new();
        public readonly List<bool> Alive = new();
        private readonly Buckets _index = new(cell, originX, originY);

        public int Count => A.Count;

        public int Add(int a, int b, int curve, int part)
        {
            A.Add(a); B.Add(b); Curve.Add(curve); Part.Add(part); Alive.Add(true);
            int id = A.Count - 1;
            var (cx, cy, r) = Diametral(id);
            _index.Add(id, cx - r, cy - r, cx + r, cy + r);
            return id;
        }

        public (double Cx, double Cy, double R) Diametral(int s)
        {
            double ax = x(A[s]), ay = y(A[s]), bx = x(B[s]), by = y(B[s]);
            return (0.5 * (ax + bx), 0.5 * (ay + by), 0.5 * Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay)));
        }

        public double Length(int s) => 2 * Diametral(s).R;

        /// <summary>Is the point strictly inside the circle with segment s as its diameter?</summary>
        public bool Encroaches(int s, double px, double py)
        {
            double ax = x(A[s]) - px, ay = y(A[s]) - py, bx = x(B[s]) - px, by = y(B[s]) - py;
            double len2 = (x(B[s]) - x(A[s])) * (x(B[s]) - x(A[s])) + (y(B[s]) - y(A[s])) * (y(B[s]) - y(A[s]));
            return ax * bx + ay * by < -1e-9 * len2;
        }

        /// <summary>Live segments whose diametral circle contains the point.</summary>
        public void Encroached(double px, double py, List<int> scratch, List<int> result)
        {
            result.Clear();
            _index.Query(px, py, px, py, scratch);
            foreach (int s in scratch)
                if (Alive[s] && !result.Contains(s) && Encroaches(s, px, py)) result.Add(s);
        }

        /// <summary>Live segments registered near the box (candidates for distance tests).</summary>
        public void Near(double xMin, double yMin, double xMax, double yMax, List<int> result)
        {
            _index.Query(xMin, yMin, xMax, yMax, result);
        }
    }

    private static double DistanceToSegment(double px, double py, double ax, double ay, double bx, double by)
    {
        double dx = bx - ax, dy = by - ay;
        double len2 = dx * dx + dy * dy;
        double t = len2 > 0 ? Math.Clamp(((px - ax) * dx + (py - ay) * dy) / len2, 0, 1) : 0;
        double qx = ax + t * dx - px, qy = ay + t * dy - py;
        return Math.Sqrt(qx * qx + qy * qy);
    }

    /// <summary>Smallest angle of a triangle, in degrees.</summary>
    private static double MinAngle(double ax, double ay, double bx, double by, double cx, double cy)
    {
        double a2 = (bx - cx) * (bx - cx) + (by - cy) * (by - cy);
        double b2 = (ax - cx) * (ax - cx) + (ay - cy) * (ay - cy);
        double c2 = (ax - bx) * (ax - bx) + (ay - by) * (ay - by);
        // the smallest angle is opposite the shortest side
        double s2, p2, q2;
        if (a2 <= b2 && a2 <= c2) { s2 = a2; p2 = b2; q2 = c2; }
        else if (b2 <= c2) { s2 = b2; p2 = a2; q2 = c2; }
        else { s2 = c2; p2 = a2; q2 = b2; }
        double denominator = 2 * Math.Sqrt(p2 * q2);
        if (!(denominator > 0)) return 0;
        return Math.Acos(Math.Clamp((p2 + q2 - s2) / denominator, -1, 1)) * (180 / Math.PI);
    }

    private sealed partial class Builder
    {
        // ------------------------------------------------------------------ boundary of the cut mesh

        private static long DirectedKey(int a, int b) => ((long)a << 32) | (uint)b;

        /// <summary>
        /// Chains the boundary edges of the cut mesh into loops, places the corners exactly, and resamples every
        /// part (between two corners, or a whole loop without corners) evenly with spacing ≈ h.
        /// </summary>
        private Boundary ExtractBoundary(double[] x, double[] y, ulong[] flags, int[] tris)
        {
            int nt = tris.Length / 3;
            var directed = new HashSet<long>(nt * 3, PairKey.Comparer);
            for (int t = 0; t < nt; t++)
                for (int e = 0; e < 3; e++)
                    directed.Add(DirectedKey(tris[t * 3 + e], tris[t * 3 + (e + 1) % 3]));

            // Boundary edges a → b (the triangle, i.e. the domain, is on their left)
            var outgoing = new Dictionary<int, List<int>>();
            var incoming = new Dictionary<int, List<int>>();
            var curveOf = new Dictionary<long, int>(PairKey.Comparer);
            foreach (long key in directed)
            {
                int a = (int)(key >> 32), b = (int)(key & 0xFFFFFFFF);
                if (directed.Contains(DirectedKey(b, a))) continue;
                (outgoing.TryGetValue(a, out var o) ? o : outgoing[a] = new List<int>(2)).Add(b);
                (incoming.TryGetValue(b, out var i) ? i : incoming[b] = new List<int>(2)).Add(a);
                curveOf[key] = EdgeCurve(a, b, x, y, flags);
            }

            // Corners: where the curve changes, or where several loops touch (then the vertex just stays)
            var corners = new HashSet<int>();
            foreach (var (v, outs) in outgoing)
            {
                var ins = incoming[v];
                if (outs.Count != 1 || ins.Count != 1) { corners.Add(v); continue; }

                int cIn = curveOf[DirectedKey(ins[0], v)], cOut = curveOf[DirectedKey(v, outs[0])];
                if (cIn == cOut) continue;
                corners.Add(v);

                if (cIn != NoCurve && cOut != NoCurve)
                {
                    double px = x[v], py = y[v];
                    if (Intersect(cIn, cOut, ref px, ref py)
                        && Math.Abs(px - x[v]) + Math.Abs(py - y[v]) <= _h
                        && InsideBox(px, py))
                    {
                        x[v] = px; y[v] = py;
                    }
                }
            }

            var boundary = new Boundary();
            var cornerIds = new Dictionary<int, int>();
            int CornerId(int v) => cornerIds.TryGetValue(v, out int id) ? id : cornerIds[v] = boundary.AddPoint(x[v], y[v]);

            var used = new HashSet<long>(PairKey.Comparer);
            var loop = new List<int>();
            var loopCurves = new List<int>();
            foreach (var (start, outs) in outgoing)
            {
                foreach (int first in outs)
                {
                    if (used.Contains(DirectedKey(start, first))) continue;

                    // Walk one closed loop: vertices loop[i], edge loop[i] → loop[i+1] lies on loopCurves[i]
                    loop.Clear();
                    loopCurves.Clear();
                    int cur = start, next = first;
                    for (int guard = 0; guard < 10_000_000; guard++)
                    {
                        used.Add(DirectedKey(cur, next));
                        loop.Add(cur);
                        loopCurves.Add(curveOf[DirectedKey(cur, next)]);
                        if (next == start) break;
                        cur = next;
                        next = -1;
                        foreach (int candidate in outgoing[cur])
                            if (!used.Contains(DirectedKey(cur, candidate))) { next = candidate; break; }
                        if (next < 0) break;          // should not happen: boundary edges form closed loops
                    }

                    AddLoop(boundary, loop, loopCurves, corners, x, y, CornerId);
                }
            }
            return boundary;
        }

        private void AddLoop(Boundary boundary, List<int> loop, List<int> curves, HashSet<int> corners,
                             double[] x, double[] y, Func<int, int> cornerId)
        {
            int n = loop.Count;
            int firstCorner = -1;
            for (int i = 0; i < n; i++) if (corners.Contains(loop[i])) { firstCorner = i; break; }

            var px = new List<double>();
            var py = new List<double>();

            if (firstCorner < 0)
            {
                // A closed smooth loop on one curve: resample it as a whole
                for (int i = 0; i <= n; i++) { px.Add(x[loop[i % n]]); py.Add(y[loop[i % n]]); }
                var ids = new List<int>();
                foreach (var (sx, sy) in Resample(px, py, curves[0], closed: true))
                    ids.Add(boundary.AddPoint(sx, sy));
                int loopPart = boundary.PartLabels.Count;
                boundary.PartLabels.Add(CurveLabel(_domain, curves[0], _x0, _x1, _y0, _y1));
                for (int i = 0; i < ids.Count; i++)
                    boundary.Segments.Add((ids[i], ids[(i + 1) % ids.Count], curves[0], loopPart));
                return;
            }

            // Parts between consecutive corners
            int k = firstCorner;
            do
            {
                px.Clear(); py.Clear();
                int curve = curves[k];
                int part = boundary.PartLabels.Count;
                boundary.PartLabels.Add(CurveLabel(_domain, curve, _x0, _x1, _y0, _y1));
                int from = loop[k];
                px.Add(x[from]); py.Add(y[from]);
                int j = (k + 1) % n;
                while (!corners.Contains(loop[j]))
                {
                    px.Add(x[loop[j]]); py.Add(y[loop[j]]);
                    j = (j + 1) % n;
                }
                int to = loop[j];
                px.Add(x[to]); py.Add(y[to]);

                int prev = cornerId(from);
                foreach (var (sx, sy) in Resample(px, py, curve, closed: false))
                {
                    int id = boundary.AddPoint(sx, sy);
                    boundary.Segments.Add((prev, id, curve, part));
                    prev = id;
                }
                boundary.Segments.Add((prev, cornerId(to), curve, part));
                k = j;
            } while (k != firstCorner);
        }

        /// <summary>
        /// Points spaced evenly by arc length along the polyline (≈ h apart), projected onto the curve.
        /// Open part: the inner points only (the corners at both ends are kept as they are).
        /// Closed loop (first point repeated at the end): all points, starting with the first.
        /// </summary>
        private List<(double X, double Y)> Resample(List<double> px, List<double> py, int curve, bool closed)
        {
            int m = px.Count;
            var cumulative = new double[m];
            for (int i = 1; i < m; i++)
                cumulative[i] = cumulative[i - 1] + Math.Sqrt((px[i] - px[i - 1]) * (px[i] - px[i - 1]) + (py[i] - py[i - 1]) * (py[i] - py[i - 1]));
            double length = cumulative[m - 1];

            int count = (int)Math.Round(length / _h);
            count = closed ? Math.Max(3, count) : Math.Max(1, count);

            var result = new List<(double, double)>();
            int seg = 0;
            for (int i = closed ? 0 : 1; i < count; i++)
            {
                double s = length * i / count;
                while (seg < m - 2 && cumulative[seg + 1] < s) seg++;
                double span = cumulative[seg + 1] - cumulative[seg];
                double t = span > 0 ? (s - cumulative[seg]) / span : 0;
                double qx = px[seg] + t * (px[seg + 1] - px[seg]);
                double qy = py[seg] + t * (py[seg + 1] - py[seg]);

                if (curve != NoCurve)
                {
                    double rx = qx, ry = qy;
                    if (Project(curve, ref rx, ref ry) && Math.Abs(rx - qx) + Math.Abs(ry - qy) <= 0.5 * _h && InsideBox(rx, ry))
                    {
                        qx = rx; qy = ry;
                    }
                }
                result.Add((qx, qy));
            }
            return result;
        }

        /// <summary>Midpoint of the segment a-b moved onto the curve (or the plain midpoint if that fails).</summary>
        private (double X, double Y) SplitPoint(double ax, double ay, double bx, double by, int curve)
        {
            double mx = 0.5 * (ax + bx), my = 0.5 * (ay + by);
            if (curve == NoCurve) return (mx, my);
            double rx = mx, ry = my;
            double len = Math.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
            if (Project(curve, ref rx, ref ry) && Math.Sqrt((rx - mx) * (rx - mx) + (ry - my) * (ry - my)) <= 0.5 * len && InsideBox(rx, ry))
                return (rx, ry);
            return (mx, my);
        }

        // ------------------------------------------------------------------ remeshing

        private async Task<MeshData> RemeshAsync(Boundary boundary)
        {
            double minSize = _h / MinSizeDivisor;
            var scratch = new List<int>();
            var hits = new List<int>();

            // 1) curvature refinement and 2) Gabriel segments, on the boundary alone
            var bx = boundary.X;
            var by = boundary.Y;
            var bSegments = new SegmentSet(i => bx[i], i => by[i], _h, _x0, _y0);
            foreach (var (a, b, c, part) in boundary.Segments) bSegments.Add(a, b, c, part);

            var queue = new Queue<int>(Enumerable.Range(0, bSegments.Count));
            while (queue.Count > 0)
            {
                int s = queue.Dequeue();
                int curve = bSegments.Curve[s];
                double len = bSegments.Length(s);
                if (curve == NoCurve || len < 2 * minSize) continue;

                int a = bSegments.A[s], b = bSegments.B[s];
                double mx = 0.5 * (bx[a] + bx[b]), my = 0.5 * (by[a] + by[b]);
                var (px, py) = SplitPoint(bx[a], by[a], bx[b], by[b], curve);
                double sagitta = Math.Sqrt((px - mx) * (px - mx) + (py - my) * (py - my));
                if (sagitta <= SagittaTolerance * _h) continue;

                int p = boundary.AddPoint(px, py);
                bSegments.Alive[s] = false;
                queue.Enqueue(bSegments.Add(a, p, curve, bSegments.Part[s]));
                queue.Enqueue(bSegments.Add(p, b, curve, bSegments.Part[s]));
            }
            await YieldAsync();

            var points = new Buckets(_h, _x0, _y0);
            for (int i = 0; i < bx.Count; i++) points.Add(i, bx[i], by[i], bx[i], by[i]);

            int maxSplits = 20 * bSegments.Count + 1000;
            for (int s = 0; s < bSegments.Count && maxSplits > 0; s++)
            {
                if (!bSegments.Alive[s] || bSegments.Length(s) < 2 * minSize) continue;
                var (cx, cy, r) = bSegments.Diametral(s);
                points.Query(cx - r, cy - r, cx + r, cy + r, scratch);

                int a = bSegments.A[s], b = bSegments.B[s];
                bool encroached = false;
                foreach (int q in scratch)
                    if (q != a && q != b && bSegments.Encroaches(s, bx[q], by[q])) { encroached = true; break; }
                if (!encroached) continue;

                var (px, py) = SplitPoint(bx[a], by[a], bx[b], by[b], bSegments.Curve[s]);
                int p = boundary.AddPoint(px, py);
                points.Add(p, px, py, px, py);
                bSegments.Alive[s] = false;
                bSegments.Add(a, p, bSegments.Curve[s], bSegments.Part[s]);         // appended: checked later in this loop
                bSegments.Add(p, b, bSegments.Curve[s], bSegments.Part[s]);
                maxSplits--;

                // the new point may encroach segments checked before: check them again
                bSegments.Encroached(px, py, scratch, hits);
                foreach (int other in hits)
                {
                    if (other >= s) continue;
                    var (oa, ob, oc) = (bSegments.A[other], bSegments.B[other], bSegments.Curve[other]);
                    bSegments.Alive[other] = false;
                    bSegments.Add(oa, ob, oc, bSegments.Part[other]);                 // re-queue by appending a copy
                }
            }
            await YieldAsync();

            // 3) interior points: equilateral lattice, inside, not too close to the boundary
            var lattice = new List<(double X, double Y)>();
            double clearance = InteriorClearance * _h;
            double rowStep = _h * Math.Sqrt(3) / 2;
            for (int j = 0; ; j++)
            {
                double ly = _y0 + j * rowStep;
                if (ly > _y1) break;
                for (double lx = _x0 + (j % 2 == 1 ? 0.5 * _h : 0); lx <= _x1; lx += _h)
                {
                    bSegments.Near(lx - clearance, ly - clearance, lx + clearance, ly + clearance, scratch);
                    bool reject = false;
                    foreach (int s in scratch)
                    {
                        if (!bSegments.Alive[s]) continue;
                        int a = bSegments.A[s], b = bSegments.B[s];
                        if (DistanceToSegment(lx, ly, bx[a], by[a], bx[b], by[b]) < clearance
                            || bSegments.Encroaches(s, lx, ly)) { reject = true; break; }
                    }
                    if (reject || !IsInsideDomain(lx, ly)) continue;
                    lattice.Add((lx, ly));
                }
                await YieldAsync();
            }

            // 4) Delaunay triangulation: boundary points first, then the lattice
            var dt = new Delaunay(_x0, _x1, _y0, _y1);
            var dtId = new int[bx.Count];
            for (int i = 0; i < bx.Count; i++)
            {
                dtId[i] = dt.Insert(bx[i], by[i]);
                if ((i & 255) == 0) await YieldAsync();
            }
            for (int i = 0; i < lattice.Count; i++)
            {
                dt.Insert(lattice[i].X, lattice[i].Y);
                if ((i & 255) == 0) await YieldAsync();
            }

            var segments = new SegmentSet(dt.X, dt.Y, _h, _x0, _y0);
            for (int s = 0; s < bSegments.Count; s++)
            {
                if (!bSegments.Alive[s]) continue;
                int a = dtId[bSegments.A[s]], b = dtId[bSegments.B[s]];
                if (a < 0 || b < 0 || a == b) continue;          // duplicate point (should not happen)
                segments.Add(a, b, bSegments.Curve[s], bSegments.Part[s]);
            }

            // Mark the segments; one that is missing (rare: the Gabriel pass hit its limits) is split until it exists
            var vertexIndex = new Buckets(_h, _x0, _y0);
            for (int v = Delaunay.SuperVertices; v < dt.VertexCount; v++) vertexIndex.Add(v, dt.X(v), dt.Y(v), dt.X(v), dt.Y(v));

            var pending = new Queue<int>(Enumerable.Range(0, segments.Count));
            int budget = 10 * segments.Count + 1000;
            while (pending.Count > 0 && budget-- > 0)
            {
                int s = pending.Dequeue();
                if (!segments.Alive[s]) continue;
                if (dt.MarkSegment(segments.A[s], segments.B[s])) continue;
                foreach (int half in SplitSegment(dt, segments, vertexIndex, s, minSize: 0, labels: false))
                    pending.Enqueue(half);
            }

            dt.FloodFill(LiveSegments(segments));
            await YieldAsync();

            // 5) Ruppert-style refinement of bad triangles inside the domain
            await RefineAsync(dt, segments, vertexIndex, minSize);

            // 6) output: live inside triangles, then quality-preserving smoothing
            return await CollectAndSmoothAsync(dt, segments, boundary.PartLabels);
        }

        private bool IsInsideDomain(double x, double y)
            => _domain.IsInside(k =>
            {
                int c = Category(_domain.EvaluateLeaf(k, x, y));
                return c == 0 ? 1 : c;
            });

        private static IEnumerable<(int A, int B)> LiveSegments(SegmentSet segments)
        {
            for (int s = 0; s < segments.Count; s++)
                if (segments.Alive[s]) yield return (segments.A[s], segments.B[s]);
        }

        /// <summary>
        /// Halves segment s in the triangulation (midpoint projected onto its curve). Returns the ids of the new
        /// halves (empty if it was not split). With <paramref name="labels"/> the inside / outside labels around
        /// the new point are repaired (the projected point can lie off the old chord). Halves encroached by an
        /// existing vertex are split again.
        /// </summary>
        private List<int> SplitSegment(Delaunay dt, SegmentSet segments, Buckets vertexIndex, int s, double minSize, bool labels)
        {
            var result = new List<int>();
            var work = new Stack<int>();
            work.Push(s);
            var scratch = new List<int>();

            while (work.Count > 0 && result.Count < 1000)
            {
                int seg = work.Pop();
                if (!segments.Alive[seg]) continue;
                int a = segments.A[seg], b = segments.B[seg], curve = segments.Curve[seg];
                if (segments.Length(seg) < 2 * minSize) { result.Add(seg); continue; }

                var (px, py) = SplitPoint(dt.X(a), dt.Y(a), dt.X(b), dt.Y(b), curve);
                dt.UnmarkSegment(a, b);
                int p = dt.Insert(px, py, dt.TriangleLeftOf(a, b));
                if (p < 0)
                {
                    dt.MarkSegment(a, b);
                    result.Add(seg);
                    continue;
                }
                vertexIndex.Add(p, px, py, px, py);
                segments.Alive[seg] = false;
                int part = segments.Part[seg];
                int s1 = segments.Add(a, p, curve, part), s2 = segments.Add(p, b, curve, part);
                bool ok1 = dt.MarkSegment(a, p), ok2 = dt.MarkSegment(p, b);
                if (labels) RepairLabels(dt, a, p, b);

                foreach (var (half, ok) in new[] { (s1, ok1), (s2, ok2) })
                {
                    if (!ok) { work.Push(half); continue; }
                    var (cx, cy, r) = segments.Diametral(half);
                    vertexIndex.Query(cx - r, cy - r, cx + r, cy + r, scratch);
                    bool encroached = false;
                    foreach (int q in scratch)
                        if (q != segments.A[half] && q != segments.B[half] && segments.Encroaches(half, dt.X(q), dt.Y(q)))
                        { encroached = true; break; }
                    if (encroached) work.Push(half);
                    else result.Add(half);
                }
            }
            return result;
        }

        /// <summary>Left of a → p → b is inside, right of it is outside: flood both labels from there.</summary>
        private static void RepairLabels(Delaunay dt, int a, int p, int b)
        {
            Relabel(dt, dt.TriangleLeftOf(a, p), true);
            Relabel(dt, dt.TriangleLeftOf(p, b), true);
            Relabel(dt, dt.TriangleLeftOf(p, a), false);
            Relabel(dt, dt.TriangleLeftOf(b, p), false);
        }

        private static void Relabel(Delaunay dt, int seed, bool inside)
        {
            if (seed < 0 || dt.IsInside(seed) == inside) return;
            dt.SetInside(seed, inside);
            var queue = new Queue<int>();
            queue.Enqueue(seed);
            while (queue.Count > 0)
            {
                int t = queue.Dequeue();
                for (int e = 0; e < 3; e++)
                {
                    int nb = dt.Neighbor(t, e);
                    if (nb < 0 || dt.IsInside(nb) == inside) continue;
                    if (dt.IsSegment(dt.Vertex(t, (e + 1) % 3), dt.Vertex(t, (e + 2) % 3))) continue;
                    dt.SetInside(nb, inside);
                    queue.Enqueue(nb);
                }
            }
        }

        private async Task RefineAsync(Delaunay dt, SegmentSet segments, Buckets vertexIndex, double minSize)
        {
            double cosLimit = Math.Cos(MinAngleDegrees * Math.PI / 180);
            int maxVertices = 4 * dt.VertexCount + 1000;
            var bad = new List<(int T, int A, int B, int C)>();
            var scratch = new List<int>();
            var hits = new List<int>();

            for (int sweep = 0; sweep < 30 && dt.VertexCount < maxVertices; sweep++)
            {
                bad.Clear();
                for (int t = 0; t < dt.TriangleSlots; t++)
                {
                    if (!dt.IsAlive(t) || !dt.IsInside(t)) continue;
                    int a = dt.Vertex(t, 0), b = dt.Vertex(t, 1), c = dt.Vertex(t, 2);
                    if (IsBad(dt, a, b, c, cosLimit, minSize)) bad.Add((t, a, b, c));
                }
                if (bad.Count == 0) break;

                int inserted = 0;
                foreach (var (t, a, b, c) in bad)
                {
                    if (!dt.IsAlive(t) || dt.Vertex(t, 0) != a || dt.Vertex(t, 1) != b || dt.Vertex(t, 2) != c) continue;
                    if (dt.VertexCount >= maxVertices) break;

                    var (ccx, ccy) = Circumcenter(dt.X(a), dt.Y(a), dt.X(b), dt.Y(b), dt.X(c), dt.Y(c));
                    if (!double.IsFinite(ccx) || !double.IsFinite(ccy)) continue;

                    // A circumcentre that encroaches a segment is not inserted; the segment is halved instead
                    segments.Encroached(ccx, ccy, scratch, hits);
                    if (hits.Count > 0)
                    {
                        foreach (int s in hits.ToArray())
                            if (segments.Alive[s] && segments.Length(s) >= 2 * minSize)
                            {
                                SplitSegment(dt, segments, vertexIndex, s, minSize, labels: true);
                                inserted++;
                            }
                        continue;
                    }

                    int at = dt.Locate(ccx, ccy, t);
                    if (at < 0 || !dt.IsInside(at)) continue;
                    int v = dt.Insert(ccx, ccy, at);
                    if (v < 0) continue;
                    vertexIndex.Add(v, ccx, ccy, ccx, ccy);
                    inserted++;
                    if ((inserted & 63) == 0) await YieldAsync();
                }
                await YieldAsync();
                if (inserted == 0) break;
            }
        }

        private static bool IsBad(Delaunay dt, int a, int b, int c, double cosLimit, double minSize)
        {
            double ax = dt.X(a), ay = dt.Y(a), bx = dt.X(b), by = dt.Y(b), cx = dt.X(c), cy = dt.Y(c);
            double a2 = (bx - cx) * (bx - cx) + (by - cy) * (by - cy);
            double b2 = (ax - cx) * (ax - cx) + (ay - cy) * (ay - cy);
            double c2 = (ax - bx) * (ax - bx) + (ay - by) * (ay - by);
            double s2 = Math.Min(a2, Math.Min(b2, c2));
            if (s2 < minSize * minSize) return false;            // too small already (sharp corner): leave it
            double p2, q2;
            if (s2 == a2) { p2 = b2; q2 = c2; } else if (s2 == b2) { p2 = a2; q2 = c2; } else { p2 = a2; q2 = b2; }
            double cos = (p2 + q2 - s2) / (2 * Math.Sqrt(p2 * q2));
            return cos > cosLimit;
        }

        private static (double X, double Y) Circumcenter(double ax, double ay, double bx, double by, double cx, double cy)
        {
            double bxr = bx - ax, byr = by - ay, cxr = cx - ax, cyr = cy - ay;
            double d = 2 * (bxr * cyr - byr * cxr);
            double b2 = bxr * bxr + byr * byr, c2 = cxr * cxr + cyr * cyr;
            return (ax + (cyr * b2 - byr * c2) / d, ay + (bxr * c2 - cxr * b2) / d);
        }

        private async Task<MeshData> CollectAndSmoothAsync(Delaunay dt, SegmentSet segments, List<string> partLabels)
        {
            var map = new int[dt.VertexCount];
            Array.Fill(map, -1);
            var tris = new List<int>();
            int nv = 0;
            for (int t = 0; t < dt.TriangleSlots; t++)
            {
                if (!dt.IsAlive(t) || !dt.IsInside(t)) continue;
                for (int c = 0; c < 3; c++)
                {
                    int v = dt.Vertex(t, c);
                    if (map[v] < 0) map[v] = nv++;
                    tris.Add(map[v]);
                }
            }
            if (tris.Count == 0)
                throw new InvalidOperationException("No part of the X / Y rectangle satisfies the constraints.");

            var x = new double[nv];
            var y = new double[nv];
            for (int v = 0; v < map.Length; v++)
                if (map[v] >= 0) { x[map[v]] = dt.X(v); y[map[v]] = dt.Y(v); }

            var fixedVertex = new bool[nv];
            for (int s = 0; s < segments.Count; s++)
            {
                if (!segments.Alive[s]) continue;
                if (map[segments.A[s]] >= 0) fixedVertex[map[segments.A[s]]] = true;
                if (map[segments.B[s]] >= 0) fixedVertex[map[segments.B[s]]] = true;
            }

            var triArray = tris.ToArray();
            var (start, list) = VertexTriangles(triArray, nv);
            var neighbours = new HashSet<int>();

            for (int pass = 0; pass < FinalSmoothingPasses; pass++)
            {
                for (int v = 0; v < nv; v++)
                {
                    if (fixedVertex[v] || start[v] == start[v + 1]) continue;

                    neighbours.Clear();
                    for (int i = start[v]; i < start[v + 1]; i++)
                        for (int c = 0; c < 3; c++)
                        {
                            int w = triArray[list[i] * 3 + c];
                            if (w != v) neighbours.Add(w);
                        }
                    double nx = 0, ny = 0;
                    foreach (int w in neighbours) { nx += x[w]; ny += y[w]; }
                    nx /= neighbours.Count; ny /= neighbours.Count;

                    double before = WorstAngle(v, x[v], y[v], x, y, triArray, start, list);
                    double after = WorstAngle(v, nx, ny, x, y, triArray, start, list);
                    if (after > before) { x[v] = nx; y[v] = ny; }
                    if ((v & 1023) == 0) await YieldAsync();
                }
            }
            return new MeshData(x, y, triArray, BuildParts(x, y, map, segments, partLabels));
        }

        /// <summary>
        /// Every boundary part as the chain of its final boundary edges (domain on the left), so each boundary
        /// edge of the mesh lies exactly on one part. Boundary vertices are not moved by the smoothing.
        /// </summary>
        private BoundaryPart[] BuildParts(double[] x, double[] y, int[] map, SegmentSet segments, List<string> labels)
        {
            var next = new Dictionary<int, int>[labels.Count];
            var isTarget = new HashSet<int>[labels.Count];
            for (int p = 0; p < labels.Count; p++) { next[p] = new(); isTarget[p] = new(); }

            for (int s = 0; s < segments.Count; s++)
            {
                if (!segments.Alive[s]) continue;
                int a = map[segments.A[s]], b = map[segments.B[s]];
                if (a < 0 || b < 0) continue;
                int p = segments.Part[s];
                next[p][a] = b;
                isTarget[p].Add(b);
            }

            var parts = new List<BoundaryPart>();
            for (int p = 0; p < labels.Count; p++)
            {
                if (next[p].Count == 0) continue;
                int start = -1;
                foreach (int v in next[p].Keys) if (!isTarget[p].Contains(v)) { start = v; break; }
                if (start < 0) start = next[p].Keys.First();      // closed loop

                var px = new List<double> { x[start] };
                var py = new List<double> { y[start] };
                int cur = start;
                for (int guard = 0; guard <= next[p].Count && next[p].TryGetValue(cur, out int w); guard++)
                {
                    px.Add(x[w]); py.Add(y[w]);
                    cur = w;
                    if (cur == start) break;
                }
                parts.Add(new BoundaryPart { Label = labels[p], X = px.ToArray(), Y = py.ToArray() });
            }
            return parts.ToArray();
        }

        /// <summary>Smallest angle of the triangles around v with v at (px, py); -1 if one of them would flip.</summary>
        private static double WorstAngle(int v, double px, double py, double[] x, double[] y, int[] tris, int[] start, int[] list)
        {
            double worst = 180;
            for (int i = start[v]; i < start[v + 1]; i++)
            {
                int t = list[i];
                int a = tris[t * 3], b = tris[t * 3 + 1], c = tris[t * 3 + 2];
                double ax = a == v ? px : x[a], ay = a == v ? py : y[a];
                double bx = b == v ? px : x[b], by = b == v ? py : y[b];
                double cx = c == v ? px : x[c], cy = c == v ? py : y[c];
                if (Cross(ax, ay, bx, by, cx, cy) <= 0) return -1;
                worst = Math.Min(worst, MinAngle(ax, ay, bx, by, cx, cy));
            }
            return worst;
        }
    }
}
