namespace ThreeChartDemo.Models;

/// <summary>
/// Dirichlet boundary condition u = Formula(x, y, t) on one part of the boundary (heat and wave mode).
/// The part is identified by a point on or near it: the part nearest to (X, Y) is meant. This survives
/// remeshing (other divisions) and can be written by hand in examples. All other parts keep the
/// homogeneous Neumann condition.
/// A plain class with settable properties, like the rest of the settings (they travel to web workers).
/// </summary>
public sealed class DirichletCondition
{
    public double X { get; set; }
    public double Y { get; set; }
    public string Formula { get; set; } = "0";

    public DirichletCondition() { }

    public DirichletCondition(double x, double y, string formula)
    {
        X = x;
        Y = y;
        Formula = formula;
    }
}
