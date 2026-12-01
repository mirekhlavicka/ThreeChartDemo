using ThreeChartDemo.Meshing;
using ThreeChartDemo.Models;

namespace ThreeChartDemo.Services;

/// <summary>
/// Solves the parabolic heat equation u_t = u_xx + u_yy with homogeneous Neumann boundary conditions
/// and initial value u(x, y, t0) = f(x, y) using Explicit Euler and the cotangent Laplacian.
///
/// The mesh (uniform or adaptively refined on the initial condition f) and all sparse matrices are
/// built once up front; time evolution then runs sequentially on a single thread.
/// </summary>
public sealed class HeatSurface
{
    private readonly float[][] _frames;
    private readonly float[] _positions;
    private readonly float[] _colors;
    private readonly uint[] _indices;
    private readonly double _x0, _x1, _y0, _y1, _t0, _t1;

    private HeatSurface(
        TriMesh mesh,
        bool[] valid,
        float[][] frames,
        ChartSettings s,
        double fMin,
        double fMax,
        double dt,
        int substepsPerFrame)
    {
        _frames = frames;
        _x0 = s.XMin; _x1 = s.XMax;
        _y0 = s.YMin; _y1 = s.YMax;
        _t0 = s.TMin; _t1 = s.TMax;
        FMin = fMin;
        FMax = fMax;
        AdaptiveMesh = s.Adaptive;
        EulerDt = dt;
        SubstepsPerFrame = substepsPerFrame;

        int nv = mesh.VertexCount;
        _positions = new float[nv * 3];
        _colors = new float[nv * 3];

        // Fixed mesh: X and Z display coordinates never change during evolution
        double sx = SurfaceMeshBuilder.BoxSize / (_x1 - _x0);
        double sy = SurfaceMeshBuilder.BoxSize / (_y1 - _y0);
        for (int i = 0; i < nv; i++)
        {
            _positions[i * 3 + 0] = (float)(-SurfaceMeshBuilder.BoxSize / 2 + (mesh.X(i) - _x0) * sx);
            _positions[i * 3 + 2] = (float)(SurfaceMeshBuilder.BoxSize / 2 - (mesh.Y(i) - _y0) * sy);
        }

        // Fixed index buffer (triangles touching undefined initial points are omitted as holes)
        var indices = new uint[mesh.TriangleCount * 3];
        int m = 0;
        for (int t = 0; t < mesh.TriangleCount; t++)
        {
            int a = mesh.Vertex(t, 0), b = mesh.Vertex(t, 1), c = mesh.Vertex(t, 2);
            if (valid[a] && valid[b] && valid[c])
            {
                indices[m++] = (uint)a;
                indices[m++] = (uint)b;
                indices[m++] = (uint)c;
            }
        }
        _indices = indices.AsSpan(0, m).ToArray();

        ApplyFrame(0);
    }

    public double FMin { get; }
    public double FMax { get; }
    public bool AdaptiveMesh { get; }
    public double EulerDt { get; }
    public int SubstepsPerFrame { get; }

    public int TimeDivisions => _frames.Length - 1;
    public int VertexCount => _positions.Length / 3;
    public int TriangleCount => _indices.Length / 3;
    public double TimeAt(int k) => _t0 + (_t1 - _t0) * k / TimeDivisions;
    public double[] Bounds => new[] { _x0, _x1, _y0, _y1, FMin, FMax };

    public ReadOnlySpan<float> Positions => _positions;
    public ReadOnlySpan<float> Colors => _colors;
    public ReadOnlySpan<uint> Indices => _indices;

    public static async Task<HeatSurface> BuildAsync(
        FunctionEvaluator initialFunction,
        ChartSettings s,
        Action<double>? progress = null,
        CancellationToken ct = default)
    {
        var slicer = new TimeSlicer();

        // 1) Build fixed mesh on initial value f(x, y)
        TriMesh mesh;
        if (s.Adaptive)
        {
            mesh = await AdaptiveMesher.BuildMeshAsync(
                initialFunction.Evaluate, s, slicer, p => progress?.Invoke(0.35 * p), ct);
        }
        else
        {
            mesh = TriMesh.CreateGrid(s.XMin, s.XMax, s.YMin, s.YMax, s.DivisionsX, s.DivisionsY);
            for (int v = 0; v < mesh.VertexCount; v++)
            {
                mesh.SetF(v, initialFunction.Evaluate(mesh.X(v), mesh.Y(v)));
                if ((v & 255) == 0)
                {
                    progress?.Invoke(0.2 * v / mesh.VertexCount);
                    await slicer.YieldIfNeededAsync(ct);
                }
            }
        }

        int nv = mesh.VertexCount;
        var valid = new bool[nv];
        var u = new double[nv];
        bool anyFinite = false;

        for (int i = 0; i < nv; i++)
        {
            double fv = mesh.F(i);
            if (double.IsFinite(fv))
            {
                valid[i] = true;
                u[i] = fv;
                anyFinite = true;
            }
        }

        if (!anyFinite)
            throw new InvalidOperationException("The initial function has no finite values in the given intervals.");

        // 2) Precompute all matrices: lumped mass M, M^-1, cotangent L, Δ = M^-1 * L, and Euler G = I + dt * Δ
        var operators = CotangentLaplacian.Build(mesh, valid);
        await slicer.YieldIfNeededAsync(ct);

        int nt = s.DivisionsT;
        double frameDt = (s.TMax - s.TMin) / nt;

        // Explicit Euler CFL condition: dt < 2 / rho(-M^-1 * L); use 1.7 (< 2.0) safety margin
        const double cflSafety = 1.7;
        double rawSubsteps = operators.MaxRowAbsSum > 0
            ? Math.Ceiling(frameDt * operators.MaxRowAbsSum / cflSafety)
            : 1.0;
        int substepsPerFrame = (int)Math.Clamp(rawSubsteps, 1.0, 100_000.0);
        double dt = frameDt / substepsPerFrame;

        CsrMatrix stepMatrix = operators.BuildEulerStepMatrix(dt);
        progress?.Invoke(0.4);

        // 3) Single-threaded sequential Explicit Euler evolution u^(m+1) = G * u^(m)
        var uNext = new double[nv];
        var frames = new float[nt + 1][];
        frames[0] = Snapshot(u, valid);

        long totalSubsteps = (long)nt * substepsPerFrame;
        long doneSubsteps = 0;

        for (int k = 1; k <= nt; k++)
        {
            for (int step = 0; step < substepsPerFrame; step++)
            {
                stepMatrix.Multiply(u, uNext);
                (u, uNext) = (uNext, u);

                if ((++doneSubsteps & 31) == 0)
                {
                    progress?.Invoke(0.4 + 0.6 * doneSubsteps / totalSubsteps);
                    await slicer.YieldIfNeededAsync(ct);
                }
            }
            frames[k] = Snapshot(u, valid);
        }

        double fMin = double.PositiveInfinity, fMax = double.NegativeInfinity;
        foreach (var fr in frames)
        {
            foreach (float v in fr)
            {
                if (!float.IsFinite(v)) continue;
                if (v < fMin) fMin = v;
                if (v > fMax) fMax = v;
            }
        }

        progress?.Invoke(1.0);
        return new HeatSurface(mesh, valid, frames, s, fMin, fMax, dt, substepsPerFrame);
    }

    /// <summary>Updates vertex heights and Viridis colours in place for time index <paramref name="k"/>.</summary>
    public void ApplyFrame(int k)
    {
        float[] u = _frames[k];
        double range = FMax - FMin;

        for (int i = 0; i < u.Length; i++)
        {
            float v = u[i];
            bool ok = float.IsFinite(v);
            double tt = ok ? (range > 0 ? (v - FMin) / range : 0.5) : 0;

            _positions[i * 3 + 1] = (float)(tt * SurfaceMeshBuilder.BoxHeight);

            var (r, g, b) = SurfaceMeshBuilder.Colormap(tt);
            _colors[i * 3 + 0] = r;
            _colors[i * 3 + 1] = g;
            _colors[i * 3 + 2] = b;
        }
    }

    private static float[] Snapshot(double[] u, bool[] valid)
    {
        var snap = new float[u.Length];
        for (int i = 0; i < u.Length; i++)
            snap[i] = valid[i] ? (float)u[i] : float.NaN;
        return snap;
    }
}