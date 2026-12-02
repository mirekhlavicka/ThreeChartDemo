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
public sealed class HeatSurface : PdeSurface
{
    private HeatSurface(TriMesh mesh, bool[] valid, float[][] frames, ChartSettings s, double dt, int substepsPerFrame)
        : base(mesh, valid, frames, s, dt, substepsPerFrame)
    {
    }

    public static async Task<HeatSurface> BuildAsync(
        FunctionEvaluator initialFunction,
        ChartSettings s,
        Action<double>? progress = null,
        CancellationToken ct = default)
    {
        var slicer = new TimeSlicer();

        // 1) Build fixed mesh on initial value f(x, y)
        var mesh = await BuildMeshAsync(initialFunction, null, s, slicer, p => progress?.Invoke(0.35 * p), ct);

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

        progress?.Invoke(1.0);
        return new HeatSurface(mesh, valid, frames, s, dt, substepsPerFrame);
    }
}
