namespace ThreeChartDemo.Meshing;

/// <summary>Compressed Sparse Row (CSR) matrix for fast sparse matrix-vector multiplication.</summary>
public sealed class CsrMatrix
{
    public int RowCount { get; }
    public int[] RowPtr { get; }
    public int[] ColIdx { get; }
    public double[] Values { get; }

    public CsrMatrix(int rowCount, int[] rowPtr, int[] colIdx, double[] values)
    {
        RowCount = rowCount;
        RowPtr = rowPtr;
        ColIdx = colIdx;
        Values = values;
    }

    /// <summary>Computes y = A * x.</summary>
    public void Multiply(ReadOnlySpan<double> x, Span<double> y)
    {
        int[] rowPtr = RowPtr;
        int[] colIdx = ColIdx;
        double[] values = Values;

        for (int i = 0; i < RowCount; i++)
        {
            double sum = 0;
            int end = rowPtr[i + 1];
            for (int k = rowPtr[i]; k < end; k++)
                sum += values[k] * x[colIdx[k]];
            y[i] = sum;
        }
    }
}

/// <summary>
/// Precomputed discrete differential operators for the heat equation u_t = Δu on a fixed 2D TriMesh
/// with natural homogeneous Neumann boundary conditions (du/dn = 0):
///  - Mass / InvMass : lumped Mixed Voronoi dual cell areas M and M^-1 (diagonal)
///  - CotangentL     : symmetric weak cotangent Laplacian L (row sums = 0)
///  - Laplacian      : discrete Laplace-Beltrami operator Δ = M^-1 * L (CSR)
/// </summary>
public sealed class CotangentLaplacian
{
    private readonly int[] _diagIdx;

    public double[] Mass { get; }
    public double[] InvMass { get; }
    public CsrMatrix CotangentL { get; }
    public CsrMatrix Laplacian { get; }

    /// <summary>Gershgorin upper bound on the spectral radius of -M^-1 * L (for Explicit Euler CFL).</summary>
    public double MaxRowAbsSum { get; }

    private CotangentLaplacian(
        double[] mass,
        double[] invMass,
        CsrMatrix cotangentL,
        CsrMatrix laplacian,
        int[] diagIdx,
        double maxRowAbsSum)
    {
        Mass = mass;
        InvMass = invMass;
        CotangentL = cotangentL;
        Laplacian = laplacian;
        _diagIdx = diagIdx;
        MaxRowAbsSum = maxRowAbsSum;
    }

    public static CotangentLaplacian Build(TriMesh mesh, ReadOnlySpan<bool> validVertices)
    {
        int nv = mesh.VertexCount;
        int nt = mesh.TriangleCount;

        var mass = new double[nv];
        var invMass = new double[nv];

        int validTriCount = 0;
        for (int t = 0; t < nt; t++)
        {
            int a = mesh.Vertex(t, 0), b = mesh.Vertex(t, 1), c = mesh.Vertex(t, 2);
            if (validVertices[a] && validVertices[b] && validVertices[c])
                validTriCount++;
        }

        // Reserve one diagonal slot per vertex + 6 directed half-edge entries per valid triangle.
        var keys = new long[nv + 6 * validTriCount];
        var vals = new double[keys.Length];
        int m = 0;

        for (int i = 0; i < nv; i++)
        {
            keys[m] = ((long)i << 32) | (uint)i;
            vals[m] = 0.0;
            m++;
        }

        for (int t = 0; t < nt; t++)
        {
            int a = mesh.Vertex(t, 0), b = mesh.Vertex(t, 1), c = mesh.Vertex(t, 2);
            if (!validVertices[a] || !validVertices[b] || !validVertices[c]) continue;

            double ax = mesh.X(a), ay = mesh.Y(a);
            double bx = mesh.X(b), by = mesh.Y(b);
            double cx = mesh.X(c), cy = mesh.Y(c);

            double area2 = Math.Abs((bx - ax) * (cy - ay) - (cx - ax) * (by - ay));
            if (area2 <= 1e-24) continue;
            double area = 0.5 * area2;

            // Squared edge lengths opposite to corners a, b, c
            double la2 = (bx - cx) * (bx - cx) + (by - cy) * (by - cy);
            double lb2 = (cx - ax) * (cx - ax) + (cy - ay) * (cy - ay);
            double lc2 = (ax - bx) * (ax - bx) + (ay - by) * (ay - by);

            // Corner dot products; cot(theta) = dot / (2 * area)
            double da = (bx - ax) * (cx - ax) + (by - ay) * (cy - ay);
            double db = (cx - bx) * (ax - bx) + (cy - by) * (ay - by);
            double dc = (ax - cx) * (bx - cx) + (ay - cy) * (by - cy);

            double cotA = da / area2;
            double cotB = db / area2;
            double cotC = dc / area2;

            // Mixed Voronoi area (Meyer et al. 2003): positive on all triangles, exact on LEPP grids
            if (da >= 0 && db >= 0 && dc >= 0)
            {
                mass[a] += 0.125 * (lb2 * cotB + lc2 * cotC);
                mass[b] += 0.125 * (lc2 * cotC + la2 * cotA);
                mass[c] += 0.125 * (la2 * cotA + lb2 * cotB);
            }
            else if (da < 0)
            {
                mass[a] += 0.5 * area; mass[b] += 0.25 * area; mass[c] += 0.25 * area;
            }
            else if (db < 0)
            {
                mass[a] += 0.25 * area; mass[b] += 0.5 * area; mass[c] += 0.25 * area;
            }
            else
            {
                mass[a] += 0.25 * area; mass[b] += 0.25 * area; mass[c] += 0.5 * area;
            }

            // Off-diagonal cotangent weights: 0.5 * cot(angle opposite to the edge)
            AddSymmetric(keys, vals, ref m, b, c, 0.5 * cotA);
            AddSymmetric(keys, vals, ref m, c, a, 0.5 * cotB);
            AddSymmetric(keys, vals, ref m, a, b, 0.5 * cotC);
        }

        // Sort by (row, col) and sum duplicate half-edges shared by adjacent triangles
        Array.Sort(keys, vals, 0, m);

        int unique = 0;
        for (int i = 0; i < m; i++)
        {
            if (unique > 0 && keys[i] == keys[unique - 1])
            {
                vals[unique - 1] += vals[i];
            }
            else
            {
                keys[unique] = keys[i];
                vals[unique] = vals[i];
                unique++;
            }
        }

        for (int i = 0; i < nv; i++)
            invMass[i] = mass[i] > 0 ? 1.0 / mass[i] : 0.0;

        var rowPtr = new int[nv + 1];
        var colIdx = new int[unique];
        var valuesL = new double[unique];
        var valuesDelta = new double[unique];
        var diagIdx = new int[nv];

        int pos = 0;
        double maxRowAbsSum = 0;

        for (int r = 0; r < nv; r++)
        {
            rowPtr[r] = pos;
            int diag = -1;
            double offSumL = 0;

            while (pos < unique && (int)(keys[pos] >> 32) == r)
            {
                int c = (int)(uint)keys[pos];
                colIdx[pos] = c;
                if (c == r)
                {
                    diag = pos;
                }
                else
                {
                    valuesL[pos] = vals[pos];
                    offSumL += vals[pos];
                }
                pos++;
            }

            // Natural homogeneous Neumann BC: row sum of L is zero everywhere (interior and boundary)
            valuesL[diag] = -offSumL;
            diagIdx[r] = diag;

            double invM = invMass[r];
            double offSumDelta = 0;
            double rowAbs = 0;

            for (int k = rowPtr[r]; k < pos; k++)
            {
                if (k == diag) continue;
                double d = invM * valuesL[k];
                valuesDelta[k] = d;
                offSumDelta += d;
                rowAbs += Math.Abs(d);
            }

            valuesDelta[diag] = -offSumDelta;
            rowAbs += Math.Abs(offSumDelta);

            if (rowAbs > maxRowAbsSum)
                maxRowAbsSum = rowAbs;
        }
        rowPtr[nv] = pos;

        var cotangentL = new CsrMatrix(nv, rowPtr, colIdx, valuesL);
        var laplacian = new CsrMatrix(nv, rowPtr, colIdx, valuesDelta);

        return new CotangentLaplacian(mass, invMass, cotangentL, laplacian, diagIdx, maxRowAbsSum);
    }

    /// <summary>
    /// Precomputes the Explicit Euler transition matrix G = I + dt * M^-1 * L (sharing the CSR pattern).
    /// </summary>
    public CsrMatrix BuildEulerStepMatrix(double dt)
    {
        int nv = Mass.Length;
        int[] rowPtr = Laplacian.RowPtr;
        double[] delta = Laplacian.Values;
        var valuesG = new double[delta.Length];

        for (int r = 0; r < nv; r++)
        {
            int diag = _diagIdx[r];
            double offSum = 0;
            for (int k = rowPtr[r]; k < rowPtr[r + 1]; k++)
            {
                if (k == diag) continue;
                double g = dt * delta[k];
                valuesG[k] = g;
                offSum += g;
            }
            valuesG[diag] = 1.0 - offSum;
        }

        return new CsrMatrix(nv, rowPtr, Laplacian.ColIdx, valuesG);
    }

    private static void AddSymmetric(long[] keys, double[] vals, ref int m, int p, int q, double w)
    {
        keys[m] = ((long)p << 32) | (uint)q; vals[m++] = w;
        keys[m] = ((long)q << 32) | (uint)p; vals[m++] = w;
    }
}