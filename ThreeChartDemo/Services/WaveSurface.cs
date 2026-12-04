using ThreeChartDemo.Meshing;
using ThreeChartDemo.Models;

namespace ThreeChartDemo.Services;

/// <summary>
/// Solves the hyperbolic wave equation u_tt + γ u_t = u_xx + u_yy with homogeneous Neumann boundary
/// conditions (Dirichlet u = g_D(x, y, t) on chosen boundary parts), initial value u(x, y, t0) = f(x, y) and initial velocity u_t(x, y, t0) = g(x, y).
///
/// Space: the same lumped mass M and cotangent Laplacian Δ = M^-1 L as the heat equation, so the
/// semi-discrete system is u'' + γ u' = Δ u. Time: leapfrog (Störmer–Verlet) in velocity form,
///     v^(n+1/2) = ((1 - γdt/2) v^(n-1/2) + dt Δ u^n) / (1 + γdt/2)
///     u^(n+1)   = u^n + dt v^(n+1/2)
/// Explicit Euler would be unconditionally unstable here (eigenvalues ±iω). Leapfrog is second order,
/// symplectic (energy does not drift for γ = 0) and stable for dt ≤ 2 / sqrt(λmax(-Δ)), i.e. dt ~ h.
///
/// The mesh (uniform, or adaptively refined on both f and g) and all matrices are built once; the time
/// evolution runs sequentially on a single thread and every frame is stored.
/// </summary>
public sealed class WaveSurface : PdeSurface
{
    private readonly double[] _energy;

    private WaveSurface(
        TriMesh mesh, bool[] valid, float[][] frames, ChartSettings s, double dt, int substepsPerFrame, double[] energy,
        DirichletBoundary? dirichlet)
        : base(mesh, valid, frames, s, dt, substepsPerFrame, dirichlet)
    {
        _energy = energy;
        Damping = s.Damping;

        double e0 = energy[0];
        double drift = 0;
        if (e0 > 0)
        {
            foreach (double e in energy)
                drift = Math.Max(drift, Math.Abs(e - e0) / e0);
        }
        MaxRelativeEnergyDrift = drift;
    }

    public double Damping { get; }

    /// <summary>Discrete energy E = ½ vᵀMv + ½ uᵀKu (K = −L) at time index <paramref name="k"/>.</summary>
    public double Energy(int k) => _energy[k];

    /// <summary>max_k |E_k − E_0| / E_0: should stay small for γ = 0 (a quality check of the time step).</summary>
    public double MaxRelativeEnergyDrift { get; }

    public static async Task<WaveSurface> BuildAsync(
        FunctionEvaluator initialValue,
        FunctionEvaluator initialVelocity,
        ChartSettings s,
        Action<double>? progress = null,
        CancellationToken ct = default)
    {
        var slicer = new TimeSlicer();

        // 1) Fixed mesh, refined (when adaptive) where f OR g is not resolved
        var mesh = await BuildMeshAsync(initialValue, initialVelocity, s, slicer, p => progress?.Invoke(0.35 * p), ct);

        int nv = mesh.VertexCount;
        var valid = new bool[nv];
        var u = new double[nv];
        var g = new double[nv];
        bool anyFinite = false;

        for (int i = 0; i < nv; i++)
        {
            double fv = mesh.F(i);
            double gv = initialVelocity.Evaluate(mesh.X(i), mesh.Y(i));
            if (double.IsFinite(fv) && double.IsFinite(gv))
            {
                valid[i] = true;
                u[i] = fv;
                g[i] = gv;
                anyFinite = true;
            }
            if ((i & 255) == 0) await slicer.YieldIfNeededAsync(ct);
        }

        if (!anyFinite)
            throw new InvalidOperationException("The initial functions f and g have no common finite values in the given intervals.");

        // 2) Lumped mass M and Δ = M^-1 L (natural homogeneous Neumann BC: row sums of L are 0)
        var operators = CotangentLaplacian.Build(mesh, valid);
        double[] mass = operators.Mass;
        CsrMatrix laplacian = operators.Laplacian;

        // A vertex with no valid triangle around it has no mass and no Laplacian row: it would just move
        // with constant velocity g. It is not drawn anyway, so treat it as a hole (also for the range).
        for (int i = 0; i < nv; i++)
        {
            if (valid[i] && mass[i] <= 0)
            {
                valid[i] = false;
                u[i] = 0;
                g[i] = 0;
            }
        }
        await slicer.YieldIfNeededAsync(ct);

        int nt = s.DivisionsT;
        double frameDt = (s.TMax - s.TMin) / nt;

        // Leapfrog CFL: dt ≤ 2 / sqrt(λmax), λmax ≤ Gershgorin bound; 0.9 safety factor
        const double cflSafety = 0.9;
        double lambdaMax = operators.MaxRowAbsSum;
        double rawSubsteps = lambdaMax > 0
            ? Math.Ceiling(frameDt * Math.Sqrt(lambdaMax) / (2.0 * cflSafety))
            : 1.0;
        int substepsPerFrame = (int)Math.Clamp(rawSubsteps, 1.0, 100_000.0);
        double dt = frameDt / substepsPerFrame;

        double gamma = s.Damping;
        double c1 = 1.0 - 0.5 * gamma * dt;
        double c2 = 1.0 / (1.0 + 0.5 * gamma * dt);

        // Dirichlet vertices: the leapfrog step computes them like any other vertex, then u is overwritten by
        // g_D at the new time (interpolated linearly between the frame times, where g_D is evaluated) and the
        // half-step velocity by the matching difference quotient, so the neighbours see a consistent v.
        var dirichlet = await DirichletBoundary.CreateAsync(mesh, s, valid, slicer, ct);
        double[]? gFrom = null, gTo = null;
        if (dirichlet is not null)
        {
            gFrom = dirichlet.ValuesAt(s.TMin);
            gTo = dirichlet.TimeDependent ? dirichlet.ValuesAt(s.TMin + frameDt) : gFrom;
            dirichlet.Assign(u, gFrom, gFrom, 0);
            int[] nodes = dirichlet.Nodes;
            for (int j = 0; j < nodes.Length; j++)
                g[nodes[j]] = (gTo[j] - gFrom[j]) / frameDt;     // u_t on the boundary is given by g_D, not by g
        }

        progress?.Invoke(0.4);

        // 3) Start: v^(-1/2) = g - dt/2 * (Δf - γ g)  (Taylor), so that the first step is second order
        var a = new double[nv];        // acceleration Δu
        var v = new double[nv];        // velocity at half steps
        var vn = new double[nv];       // velocity at full steps (energy only)
        laplacian.Multiply(u, a);
        for (int i = 0; i < nv; i++)
            v[i] = valid[i] ? g[i] - 0.5 * dt * (a[i] - gamma * g[i]) : 0.0;
        if (dirichlet is not null)
        {
            int[] nodes = dirichlet.Nodes;
            for (int j = 0; j < nodes.Length; j++)
                v[nodes[j]] = g[nodes[j]];
        }

        var frames = new float[nt + 1][];
        var energy = new double[nt + 1];
        frames[0] = Snapshot(u, valid);
        energy[0] = ComputeEnergy(u, g, mass, a);

        long totalSubsteps = (long)nt * substepsPerFrame;
        long doneSubsteps = 0;

        for (int k = 1; k <= nt; k++)
        {
            if (dirichlet is not null && k > 1 && dirichlet.TimeDependent)
            {
                gFrom = gTo;
                gTo = dirichlet.ValuesAt(s.TMin + (s.TMax - s.TMin) * k / nt);
            }
            for (int step = 0; step < substepsPerFrame; step++)
            {
                laplacian.Multiply(u, a);
                for (int i = 0; i < nv; i++)
                {
                    double vi = (c1 * v[i] + dt * a[i]) * c2;
                    v[i] = vi;
                    u[i] += dt * vi;
                }
                if (dirichlet is not null)
                {
                    int[] nodes = dirichlet.Nodes;
                    double w = (step + 1.0) / substepsPerFrame;
                    for (int j = 0; j < nodes.Length; j++)
                    {
                        int i = nodes[j];
                        double old = u[i] - dt * v[i];
                        u[i] = gFrom![j] + w * (gTo![j] - gFrom[j]);
                        v[i] = (u[i] - old) / dt;
                    }
                }

                if ((++doneSubsteps & 31) == 0)
                {
                    progress?.Invoke(0.4 + 0.6 * doneSubsteps / totalSubsteps);
                    await slicer.YieldIfNeededAsync(ct);
                }
            }

            frames[k] = Snapshot(u, valid);

            // Velocity at the full step: v^n = (v^(n-1/2) + dt/2 Δu^n) / (1 + γdt/2)
            laplacian.Multiply(u, a);
            for (int i = 0; i < nv; i++)
                vn[i] = (v[i] + 0.5 * dt * a[i]) * c2;
            if (dirichlet is not null)
                foreach (int i in dirichlet.Nodes) vn[i] = v[i];
            energy[k] = ComputeEnergy(u, vn, mass, a);
        }

        progress?.Invoke(1.0);
        return new WaveSurface(mesh, valid, frames, s, dt, substepsPerFrame, energy, dirichlet);
    }

    /// <summary>E = ½ Σ M_i v_i² + ½ uᵀKu, where uᵀKu = −uᵀL u = −Σ M_i u_i (Δu)_i.</summary>
    private static double ComputeEnergy(double[] u, double[] v, double[] mass, double[] laplacianOfU)
    {
        double kinetic = 0, potential = 0;
        for (int i = 0; i < u.Length; i++)
        {
            kinetic += mass[i] * v[i] * v[i];
            potential -= mass[i] * u[i] * laplacianOfU[i];
        }
        return 0.5 * (kinetic + potential);
    }
}
