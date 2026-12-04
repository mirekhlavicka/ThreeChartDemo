using ThreeChartDemo.Meshing;
using ThreeChartDemo.Models;

namespace ThreeChartDemo.Services;

/// <summary>
/// Common part of the PDE surfaces (heat, wave): a fixed mesh (uniform, or adaptively refined on the
/// initial values) with all time frames precomputed. Playback only rewrites heights and colours.
/// </summary>
public abstract class PdeSurface
{
    private readonly float[][] _frames;
    private readonly float[] _positions;
    private readonly float[] _colors;
    private readonly uint[] _indices;
    private readonly double _x0, _x1, _y0, _y1, _t0, _t1;

    protected PdeSurface(
        TriMesh mesh,
        bool[] valid,
        float[][] frames,
        ChartSettings s,
        double dt,
        int substepsPerFrame,
        DirichletBoundary? dirichlet)
    {
        _frames = frames;
        DirichletEdges = dirichlet?.Edges ?? [];
        DirichletParts = dirichlet?.Parts ?? 0;
        UnmatchedDirichlet = dirichlet?.UnmatchedConditions ?? 0;
        DirichletTimeDependent = dirichlet?.TimeDependent ?? false;
        _x0 = s.XMin; _x1 = s.XMax;
        _y0 = s.YMin; _y1 = s.YMax;
        _t0 = s.TMin; _t1 = s.TMax;
        AdaptiveMesh = s.Adaptive;
        TimeStep = dt;
        SubstepsPerFrame = substepsPerFrame;

        // Display range over ALL frames (the wave equation has no maximum principle: u may leave the range of f)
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
        FMin = fMin;
        FMax = fMax;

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
    /// <summary>Internal time step of the integrator (CFL-limited).</summary>
    public double TimeStep { get; }
    public int SubstepsPerFrame { get; }

    /// <summary>Boundary edges with a Dirichlet condition, as vertex id pairs (drawn highlighted).</summary>
    public uint[] DirichletEdges { get; }
    /// <summary>Number of boundary parts with a Dirichlet condition (the rest is homogeneous Neumann).</summary>
    public int DirichletParts { get; }
    /// <summary>Dirichlet conditions that matched no boundary part and were ignored.</summary>
    public int UnmatchedDirichlet { get; }
    public bool DirichletTimeDependent { get; }

    public int TimeDivisions => _frames.Length - 1;
    public int VertexCount => _positions.Length / 3;
    public int TriangleCount => _indices.Length / 3;
    public double TimeAt(int k) => _t0 + (_t1 - _t0) * k / TimeDivisions;
    public double[] Bounds => new[] { _x0, _x1, _y0, _y1, FMin, FMax };

    public ReadOnlySpan<float> Positions => _positions;
    public ReadOnlySpan<float> Colors => _colors;
    public ReadOnlySpan<uint> Indices => _indices;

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

    /// <summary>
    /// Builds the fixed mesh: uniform grid, or adaptively refined on f (and on g when given).
    /// f is stored in the vertices (TriMesh.F). Reports progress in 0..1.
    /// </summary>
    protected static async Task<TriMesh> BuildMeshAsync(
        FunctionEvaluator f,
        FunctionEvaluator? g,
        ChartSettings s,
        TimeSlicer slicer,
        Action<double>? progress,
        CancellationToken ct)
    {
        if (s.Adaptive)
        {
            return await AdaptiveMesher.BuildMeshAsync(
                f.Evaluate, g is null ? null : g.Evaluate, s, slicer, progress, ct);
        }

        var mesh = await DomainMesher.CreateInitialMeshAsync(s, slicer, ct);
        for (int v = 0; v < mesh.VertexCount; v++)
        {
            mesh.SetF(v, f.Evaluate(mesh.X(v), mesh.Y(v)));
            if ((v & 255) == 0)
            {
                progress?.Invoke((double)v / mesh.VertexCount);
                await slicer.YieldIfNeededAsync(ct);
            }
        }
        return mesh;
    }

    protected static float[] Snapshot(double[] u, bool[] valid)
    {
        var snap = new float[u.Length];
        for (int i = 0; i < u.Length; i++)
            snap[i] = valid[i] ? (float)u[i] : float.NaN;
        return snap;
    }
}
