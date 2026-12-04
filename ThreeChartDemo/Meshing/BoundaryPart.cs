namespace ThreeChartDemo.Meshing;

/// <summary>
/// One part of the domain boundary: a piece of one curve between two corners, or a whole closed loop
/// without corners. The polyline runs with the domain on its left; it consists of exactly the boundary
/// edges of the initial mesh, so every boundary edge of the mesh (also after adaptive refinement, which
/// only bisects them) lies on exactly one part.
/// </summary>
public sealed class BoundaryPart
{
    /// <summary>The curve, e.g. "x*x + y*y = 36" or "x = -6.28".</summary>
    public required string Label { get; init; }

    /// <summary>Polyline vertices; a closed loop repeats its first point at the end.</summary>
    public required double[] X { get; init; }
    public required double[] Y { get; init; }

    public bool Closed => X.Length > 2 && X[0] == X[^1] && Y[0] == Y[^1];

    public double Length
    {
        get
        {
            double sum = 0;
            for (int i = 1; i < X.Length; i++) sum += Math.Sqrt(Sq(X[i] - X[i - 1]) + Sq(Y[i] - Y[i - 1]));
            return sum;
        }
    }

    /// <summary>The point at half of the arc length (a point that surely lies on this part).</summary>
    public (double X, double Y) Midpoint()
    {
        double half = 0.5 * Length, walked = 0;
        for (int i = 1; i < X.Length; i++)
        {
            double len = Math.Sqrt(Sq(X[i] - X[i - 1]) + Sq(Y[i] - Y[i - 1]));
            if (walked + len >= half && len > 0)
            {
                double t = (half - walked) / len;
                return (X[i - 1] + t * (X[i] - X[i - 1]), Y[i - 1] + t * (Y[i] - Y[i - 1]));
            }
            walked += len;
        }
        return (X[0], Y[0]);
    }

    public double DistanceTo(double px, double py)
    {
        double best = double.PositiveInfinity;
        for (int i = 1; i < X.Length; i++)
        {
            double ax = X[i - 1], ay = Y[i - 1], dx = X[i] - ax, dy = Y[i] - ay;
            double len2 = dx * dx + dy * dy;
            double t = len2 > 0 ? Math.Clamp(((px - ax) * dx + (py - ay) * dy) / len2, 0, 1) : 0;
            best = Math.Min(best, Sq(ax + t * dx - px) + Sq(ay + t * dy - py));
        }
        return Math.Sqrt(best);
    }

    /// <summary>Index of the part nearest to (x, y), or -1 if none is closer than <paramref name="maxDistance"/>.</summary>
    public static int Nearest(IReadOnlyList<BoundaryPart> parts, double x, double y, double maxDistance)
    {
        int best = -1;
        double bestDistance = maxDistance;
        for (int i = 0; i < parts.Count; i++)
        {
            double d = parts[i].DistanceTo(x, y);
            if (d <= bestDistance) { bestDistance = d; best = i; }
        }
        return best;
    }

    private static double Sq(double v) => v * v;
}
