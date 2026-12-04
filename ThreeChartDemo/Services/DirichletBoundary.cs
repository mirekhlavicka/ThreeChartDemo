using System.Text.RegularExpressions;
using ThreeChartDemo.Meshing;
using ThreeChartDemo.Models;

namespace ThreeChartDemo.Services;

/// <summary>
/// The Dirichlet vertices of a PDE mesh and their prescribed values u = g_D(x, y, t).
///
/// Each <see cref="DirichletCondition"/> picks the boundary part nearest to its point. Each boundary edge of
/// the final mesh is assigned to the part it lies on (the parts are made of the boundary edges of the initial
/// mesh, and refinement only bisects them), and the end vertices of edges on a Dirichlet part become
/// Dirichlet vertices. A corner between a Dirichlet and a Neumann part is therefore a Dirichlet vertex.
///
/// The solvers evaluate g_D at the frame times only and interpolate linearly in time between them inside
/// the substeps (thousands of substeps per frame would cost too many formula evaluations otherwise).
/// </summary>
public sealed partial class DirichletBoundary
{
    private readonly FunctionEvaluator[] _formulas;
    private readonly bool[] _timeDependent;
    private readonly int[] _formulaOfNode;
    private readonly double[] _x, _y;
    private readonly double[] _constant;     // values of the time-independent formulas (NaN for the others)

    private DirichletBoundary(int[] nodes, int[] formulaOfNode, FunctionEvaluator[] formulas, bool[] timeDependent,
                              TriMesh mesh, uint[] edges, int parts, int unmatched)
    {
        Nodes = nodes;
        _formulaOfNode = formulaOfNode;
        _formulas = formulas;
        _timeDependent = timeDependent;
        Edges = edges;
        Parts = parts;
        UnmatchedConditions = unmatched;

        _x = nodes.Select(mesh.X).ToArray();
        _y = nodes.Select(mesh.Y).ToArray();
        _constant = new double[nodes.Length];
        for (int i = 0; i < nodes.Length; i++)
            _constant[i] = timeDependent[formulaOfNode[i]] ? double.NaN : Finite(formulas[formulaOfNode[i]].Evaluate(_x[i], _y[i], 0));
    }

    /// <summary>Mesh vertex ids with a prescribed value.</summary>
    public int[] Nodes { get; }

    /// <summary>Boundary edges on Dirichlet parts, as vertex id pairs (for drawing).</summary>
    public uint[] Edges { get; }

    /// <summary>Number of boundary parts with a Dirichlet condition.</summary>
    public int Parts { get; }

    /// <summary>Conditions whose point is not near any boundary part (e.g. after the rectangle changed); ignored.</summary>
    public int UnmatchedConditions { get; }

    public bool TimeDependent => _timeDependent.Any(b => b);

    public static async Task<DirichletBoundary?> CreateAsync(
        TriMesh mesh, ChartSettings s, bool[] valid, TimeSlicer slicer, CancellationToken ct)
    {
        if (s.Dirichlet.Count == 0) return null;

        var parts = await DomainMesher.GetBoundaryPartsAsync(s, slicer, ct);
        double scale = Math.Max(s.XMax - s.XMin, s.YMax - s.YMin);

        // conditions -> parts
        var formulaOfPart = Enumerable.Repeat(-1, parts.Count).ToArray();
        var formulas = new List<FunctionEvaluator>();
        var timeDependent = new List<bool>();
        int unmatched = 0;
        foreach (var condition in s.Dirichlet)
        {
            int p = BoundaryPart.Nearest(parts, condition.X, condition.Y, 0.05 * scale);
            if (p < 0) { unmatched++; continue; }

            FunctionEvaluator f;
            try
            {
                f = new FunctionEvaluator(condition.Formula, allowTime: true);
            }
            catch (FormatException ex)
            {
                throw new FormatException($"Boundary condition on {parts[p].Label}: {ex.Message}", ex);
            }
            formulaOfPart[p] = formulas.Count;
            formulas.Add(f);
            timeDependent.Add(UsesTime(condition.Formula));
        }

        // boundary edges of the mesh -> parts -> Dirichlet vertices
        var formulaOfVertex = new Dictionary<int, int>();
        var edges = new List<uint>();
        double tolerance = 1e-6 * scale;
        int n = 0;
        for (int t = 0; t < mesh.TriangleCount; t++)
        {
            for (int e = 0; e < 3; e++)
            {
                if (mesh.Neighbor(t, e) >= 0) continue;
                int p = mesh.Vertex(t, (e + 1) % 3), q = mesh.Vertex(t, (e + 2) % 3);
                if (!valid[p] || !valid[q]) continue;

                int part = BoundaryPart.Nearest(parts, 0.5 * (mesh.X(p) + mesh.X(q)), 0.5 * (mesh.Y(p) + mesh.Y(q)), tolerance);
                if (part < 0 || formulaOfPart[part] < 0) continue;

                formulaOfVertex.TryAdd(p, formulaOfPart[part]);
                formulaOfVertex.TryAdd(q, formulaOfPart[part]);
                edges.Add((uint)p);
                edges.Add((uint)q);
                if ((++n & 63) == 0) await slicer.YieldIfNeededAsync(ct);
            }
        }

        var nodes = formulaOfVertex.Keys.ToArray();
        var formulaOfNode = nodes.Select(v => formulaOfVertex[v]).ToArray();
        return new DirichletBoundary(nodes, formulaOfNode, formulas.ToArray(), timeDependent.ToArray(),
                                     mesh, edges.ToArray(), formulaOfPart.Count(f => f >= 0), unmatched);
    }

    /// <summary>g_D at time t in every node (same order as <see cref="Nodes"/>). Undefined values become 0.</summary>
    public double[] ValuesAt(double t)
    {
        var values = new double[Nodes.Length];
        for (int i = 0; i < values.Length; i++)
            values[i] = double.IsNaN(_constant[i]) ? Finite(_formulas[_formulaOfNode[i]].Evaluate(_x[i], _y[i], t)) : _constant[i];
        return values;
    }

    /// <summary>u[node] = (1 - w)·from + w·to: linear interpolation in time between two frames.</summary>
    public void Assign(double[] u, double[] from, double[] to, double w)
    {
        for (int i = 0; i < Nodes.Length; i++)
            u[Nodes[i]] = from[i] + w * (to[i] - from[i]);
    }

    private static double Finite(double v) => double.IsFinite(v) ? v : 0;

    private static bool UsesTime(string formula) => TimeVariable().IsMatch(formula);

    [GeneratedRegex(@"(?<![A-Za-z0-9_])t(?![A-Za-z0-9_])")]
    private static partial Regex TimeVariable();
}
