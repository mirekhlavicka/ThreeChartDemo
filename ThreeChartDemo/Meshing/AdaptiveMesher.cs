using ThreeChartDemo.Models;
using ThreeChartDemo.Services;

namespace ThreeChartDemo.Meshing;

/// <summary>Builds one adaptively refined mesh of f(x, y) for a fixed time.</summary>
public static class AdaptiveMesher
{
    /// <summary>Number of Laplacian smoothing passes (used when ChartSettings.LaplacianSmoothing is on).</summary>
    private const int SmoothingPasses = 3;

    public static async Task<AdaptiveFrame> BuildFrameAsync(
        Func<double, double, double> f,
        ChartSettings s,
        double time,
        TimeSlicer slicer,
        Action<double>? progress = null,
        CancellationToken ct = default)
    {
        var mesh = await BuildMeshAsync(f, s, slicer, progress, ct);
        return mesh.ToFrame(time);
    }

    /// <summary>Builds and returns the refined TriMesh (retaining double-precision geometry for PDE assembly).</summary>
    public static Task<TriMesh> BuildMeshAsync(
        Func<double, double, double> f,
        ChartSettings s,
        TimeSlicer slicer,
        Action<double>? progress = null,
        CancellationToken ct = default)
        => BuildMeshAsync(f, null, s, slicer, progress, ct);

    /// <summary>
    /// Builds the refined TriMesh for f and, optionally, a second function <paramref name="g"/>
    /// (e.g. the initial velocity of the wave equation). A triangle is refined when f OR g is not
    /// resolved there, each tested against epsilon times its own range on the base grid.
    /// The mesh stores only f in its vertices (TriMesh.F); g must be evaluated by the caller.
    /// </summary>
    public static async Task<TriMesh> BuildMeshAsync(
        Func<double, double, double> f,
        Func<double, double, double>? g,
        ChartSettings s,
        TimeSlicer slicer,
        Action<double>? progress = null,
        CancellationToken ct = default)
    {
        // 1) initial mesh: uniform grid (each cell cut into two triangles), or the domain of the constraints
        var mesh = await DomainMesher.CreateInitialMeshAsync(s, slicer, ct);

        // 2) f (and g) in vertices, and their ranges on the base grid, before any refinement
        var gValues = g is null ? null : new VertexValues(g);
        double fMin = double.PositiveInfinity, fMax = double.NegativeInfinity;
        double gMin = double.PositiveInfinity, gMax = double.NegativeInfinity;
        for (int v = 0; v < mesh.VertexCount; v++)
        {
            double fv = f(mesh.X(v), mesh.Y(v));
            mesh.SetF(v, fv);

            if (double.IsFinite(fv))
            {
                if (fv < fMin) fMin = fv;
                if (fv > fMax) fMax = fv;
            }

            if (gValues is not null)
            {
                double gv = gValues.Get(mesh, v);
                if (double.IsFinite(gv))
                {
                    if (gv < gMin) gMin = gv;
                    if (gv > gMax) gMax = gv;
                }
            }
            if ((v & 255) == 0) await slicer.YieldIfNeededAsync(ct);
        }

        double threshold = Threshold(fMin, fMax, s.Epsilon);
        double gThreshold = Threshold(gMin, gMax, s.Epsilon);

        progress?.Invoke(0.1);

        // 3) refinement passes
        //    Pass 0 tests every triangle. Later passes test only the triangles created by the previous
        //    pass: all other triangles have the same vertices as before, so the same error as before.
        int[] candidates = Enumerable.Range(0, mesh.TriangleCount).ToArray();
        var refineList = new List<int>();

        for (int pass = 0; pass < s.MaxRefinements; pass++)
        {
            // 3a) find triangles where f(centre) differs from the linear approximation
            refineList.Clear();
            for (int i = 0; i < candidates.Length; i++)
            {
                int t = candidates[i];
                if (mesh.IsFlagged(t)) continue;                 // already in the list

                if (NeedsRefinement(mesh, t, f, threshold)
                    || (gValues is not null && NeedsRefinement(mesh, t, gValues, gThreshold)))
                {
                    mesh.SetFlag(t, true);
                    refineList.Add(t);
                }
                if ((i & 255) == 0) await slicer.YieldIfNeededAsync(ct);
            }
            if (refineList.Count == 0) break;

            // 3b) refine. A triangle of the list may already have been divided as a side effect of
            //     propagation (then its flag is cleared) - such triangles are skipped.
            bool capped = false;
            for (int k = 0; k < refineList.Count; k++)
            {
                int t = refineList[k];
                if (!mesh.IsFlagged(t)) continue;

                if (mesh.TriangleCount >= s.MaxTriangles) { capped = true; break; }

                mesh.SetFlag(t, false);
                mesh.Refine(t, f);

                if ((k & 63) == 0) await slicer.YieldIfNeededAsync(ct);
            }

            candidates = mesh.TakeTouched();     // the triangles to test in the next pass

            progress?.Invoke(0.1 + 0.8 * (pass + 1.0) / s.MaxRefinements);
            if (capped) break;
        }

        // 4) optional Laplacian smoothing: several passes, then evaluate f once at the final positions
        if (s.LaplacianSmoothing)
        {
            var movedSet = new HashSet<int>();
            for (int pass = 0; pass < SmoothingPasses; pass++)
            {
                foreach (int v in mesh.LaplacianSmooth())
                    movedSet.Add(v);                      // a vertex may move in several passes
            }

            int n = 0;
            foreach (int v in movedSet)
            {
                mesh.SetF(v, f(mesh.X(v), mesh.Y(v)));
                if ((++n & 255) == 0) await slicer.YieldIfNeededAsync(ct);
            }
        }

        progress?.Invoke(1.0);
        return mesh;
    }

    /// <summary>
    /// The centre is the average of the vertices, so the linear approximation at the centre is simply
    /// the average of the three vertex values. The triangle needs refinement when the difference
    /// exceeds <paramref name="threshold"/> (epsilon * range of f on the base grid).
    /// Undefined (NaN / infinite) values: refine where defined and undefined points meet,
    /// to resolve the boundary of the domain of f.
    /// </summary>
    private static bool NeedsRefinement(TriMesh mesh, int t, Func<double, double, double> f, double threshold)
    {
        int a = mesh.Vertex(t, 0), b = mesh.Vertex(t, 1), c = mesh.Vertex(t, 2);
        double cx = (mesh.X(a) + mesh.X(b) + mesh.X(c)) / 3.0;
        double cy = (mesh.Y(a) + mesh.Y(b) + mesh.Y(c)) / 3.0;
        return NeedsRefinement(mesh.F(a), mesh.F(b), mesh.F(c), f(cx, cy), threshold);
    }

    /// <summary>The same test for the second function g, whose vertex values are cached in <paramref name="g"/>.</summary>
    private static bool NeedsRefinement(TriMesh mesh, int t, VertexValues g, double threshold)
    {
        int a = mesh.Vertex(t, 0), b = mesh.Vertex(t, 1), c = mesh.Vertex(t, 2);
        double cx = (mesh.X(a) + mesh.X(b) + mesh.X(c)) / 3.0;
        double cy = (mesh.Y(a) + mesh.Y(b) + mesh.Y(c)) / 3.0;
        return NeedsRefinement(g.Get(mesh, a), g.Get(mesh, b), g.Get(mesh, c), g.Function(cx, cy), threshold);
    }

    private static bool NeedsRefinement(double fa, double fb, double fc, double fCenter, double threshold)
    {
        int finite = (double.IsFinite(fa) ? 1 : 0) + (double.IsFinite(fb) ? 1 : 0)
                   + (double.IsFinite(fc) ? 1 : 0) + (double.IsFinite(fCenter) ? 1 : 0);

        if (finite == 0) return false;          // completely outside the domain of f
        if (finite < 4) return true;            // border of the domain of f

        double linear = (fa + fb + fc) / 3.0;
        return Math.Abs(fCenter - linear) > threshold;
    }

    /// <summary>
    /// Epsilon is relative to the range of the function. For a constant function (range 0) there is nothing
    /// to resolve, so fall back to epsilon itself as an absolute value instead of a threshold of 0.
    /// </summary>
    private static double Threshold(double min, double max, double epsilon)
    {
        double range = min <= max ? max - min : 0;
        return range > 0 ? epsilon * range : epsilon;
    }

    /// <summary>
    /// Lazily evaluated and cached values of a second function in the mesh vertices. Refinement only adds
    /// vertices and never moves them, so a cached value stays valid during the refinement passes.
    /// </summary>
    private sealed class VertexValues
    {
        private double[] _values = new double[1024];
        private bool[] _known = new bool[1024];

        public VertexValues(Func<double, double, double> function) => Function = function;

        public Func<double, double, double> Function { get; }

        public double Get(TriMesh mesh, int v)
        {
            if (v >= _values.Length)
            {
                int size = Math.Max(v + 1, _values.Length * 2);
                Array.Resize(ref _values, size);
                Array.Resize(ref _known, size);
            }
            if (!_known[v])
            {
                _values[v] = Function(mesh.X(v), mesh.Y(v));
                _known[v] = true;
            }
            return _values[v];
        }
    }
}