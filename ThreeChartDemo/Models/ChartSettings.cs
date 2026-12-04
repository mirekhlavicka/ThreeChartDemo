namespace ThreeChartDemo.Models;

/// <summary>What the chart shows.</summary>
public enum ChartMode
{
    /// <summary>Visualize a known function f(x, y, t).</summary>
    Function,
    /// <summary>Solve the heat equation u_t = u_xx + u_yy with u(x, y, t0) = f(x, y).</summary>
    Heat,
    /// <summary>Solve the wave equation u_tt + γ u_t = u_xx + u_yy with u(x, y, t0) = f(x, y), u_t(x, y, t0) = g(x, y).</summary>
    Wave,
}

/// <summary>User input from the UI.</summary>
public sealed class ChartSettings
{
    public ChartMode Mode { get; set; } = ChartMode.Function;

    /// <summary>true for the PDE modes (heat, wave): Formula is the time-independent initial value f(x, y).</summary>
    public bool IsPde => Mode != ChartMode.Function;

    public string Formula { get; set; } = "sin(x + t) + cos(y - t)";

    /// <summary>Wave mode only: initial velocity u_t(x, y, t0) = g(x, y).</summary>
    public string VelocityFormula { get; set; } = "0";

    /// <summary>Wave mode only: damping coefficient γ ≥ 0 in u_tt + γ u_t = Δu.</summary>
    public double Damping { get; set; } = 0;

    public double XMin { get; set; } = -6.28;
    public double XMax { get; set; } = 6.28;
    public double YMin { get; set; } = -6.28;
    public double YMax { get; set; } = 6.28;
    public double TMin { get; set; } = 0;
    public double TMax { get; set; } = 6.28;

    /// <summary>
    /// Optional domain inside the X / Y rectangle: inequalities combined with and / or, e.g.
    /// "x*x + y*y &lt; 36 and x &lt; 0 or y &gt; 0". Empty = the whole rectangle. See Meshing/DomainExpression.
    /// </summary>
    public string Constraints { get; set; } = "";

    public bool HasConstraints => !string.IsNullOrWhiteSpace(Constraints);

    /// <summary>
    /// Heat and wave mode: Dirichlet conditions on chosen parts of the boundary (the rest is Neumann).
    /// Empty = homogeneous Neumann everywhere.
    /// </summary>
    public List<DirichletCondition> Dirichlet { get; set; } = new();

    public int DivisionsX { get; set; } = 40;
    public int DivisionsY { get; set; } = 40;
    public int DivisionsT { get; set; } = 60;

    /// <summary>Animation speed: how many time steps are shown per second.</summary>
    public int StepsPerSecond { get; set; } = 20;

    // ---- adaptive meshing ----
    /// <summary>true: locally refined triangle mesh (per frame for f(x,y,t), or once on the initial values for the PDE modes).</summary>
    public bool Adaptive { get; set; } = false;
    /// <summary>Refine a triangle when |f(centre) - linear interpolation of its vertices| exceeds this * (fmax - fmin).</summary>
    public double Epsilon { get; set; } = 0.005;
    /// <summary>Maximum number of refinement passes per time step.</summary>
    public int MaxRefinements { get; set; } = 6;
    /// <summary>Safety cap on triangles per time step.</summary>
    public int MaxTriangles { get; set; } = 60000;
    /// <summary>After refinement move every interior vertex to the average of its neighbours (then re-evaluate f there).</summary>
    public bool LaplacianSmoothing { get; set; } = true;
    /// <summary>Precompute the frames of the adaptive chart in parallel in Web Workers.</summary>
    public bool UseWorkers { get; set; } = true;

    public const int MaxDivisions = 500;
    public const int MaxTimeDivisions = 5000;

    /// <summary>Returns an error message, or null when the settings are valid.</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Formula))
            return IsPde ? "Enter an initial value function f(x, y)." : "Enter a function f(x, y, t).";
        if (Mode == ChartMode.Wave)
        {
            if (string.IsNullOrWhiteSpace(VelocityFormula)) return "Enter an initial velocity function g(x, y) (e.g. 0).";
            if (!double.IsFinite(Damping) || Damping < 0) return "Damping must be 0 or greater.";
        }
        if (IsPde && Dirichlet.Any(c => string.IsNullOrWhiteSpace(c.Formula)))
            return "Enter a formula for every Dirichlet boundary condition (e.g. 0).";
        if (!double.IsFinite(XMin) || !double.IsFinite(XMax) || XMin >= XMax) return "X interval: min must be less than max.";
        if (!double.IsFinite(YMin) || !double.IsFinite(YMax) || YMin >= YMax) return "Y interval: min must be less than max.";
        if (!double.IsFinite(TMin) || !double.IsFinite(TMax) || TMin >= TMax) return "T interval: min must be less than max.";
        if (DivisionsX < 1 || DivisionsX > MaxDivisions) return $"X divisions must be between 1 and {MaxDivisions}.";
        if (DivisionsY < 1 || DivisionsY > MaxDivisions) return $"Y divisions must be between 1 and {MaxDivisions}.";
        if (DivisionsT < 1 || DivisionsT > MaxTimeDivisions) return $"T divisions must be between 1 and {MaxTimeDivisions}.";
        if (StepsPerSecond < 1 || StepsPerSecond > 120) return "Speed must be between 1 and 120 steps per second.";
        if (Adaptive)
        {
            if (!double.IsFinite(Epsilon) || Epsilon <= 0) return "Epsilon must be greater than 0.";
            if (MaxRefinements < 0 || MaxRefinements > 30) return "Max refinements must be between 0 and 30.";
            if (MaxTriangles < 100 || MaxTriangles > 1_000_000) return "Max triangles must be between 100 and 1 000 000.";
        }
        return null;
    }
}
