using System.Diagnostics;
using ThreeChartDemo.Meshing;
using ThreeChartDemo.Models;

namespace ThreeChartDemo.Services;

/// <summary>
/// Owns the mesh buffers for one chart. The mesh (the uniform grid, or the domain of the constraints)
/// is fixed, so every animation frame only re-evaluates f(x, y, t) and rewrites the Y coordinate and
/// colour of each vertex. The index buffer is rebuilt only when the set of defined (finite) vertices changes.
/// </summary>
public sealed class SurfaceMeshBuilder
{
    public const double BoxSize = 10.0;   // X and Z extent of the display box
    public const double BoxHeight = 5.0;  // Y extent of the display box

    // Viridis-like colour map.
    private static readonly (float R, float G, float B)[] Stops =
    {
        (0.267f, 0.005f, 0.329f),
        (0.231f, 0.322f, 0.546f),
        (0.128f, 0.567f, 0.551f),
        (0.369f, 0.789f, 0.383f),
        (0.993f, 0.906f, 0.144f),
    };

    private readonly FunctionEvaluator _f;
    private readonly int _nt;
    private readonly double _x0, _x1, _y0, _y1, _t0, _t1;

    private readonly double[] _vx, _vy;   // vertex coordinates (math)
    private readonly int[] _tris;         // 3 vertex ids per triangle

    private readonly double[] _values;
    private readonly float[] _positions;
    private readonly float[] _colors;
    private readonly bool[] _valid;
    private readonly bool[] _prevValid;
    private readonly uint[] _indices;
    private int _indexCount;
    private bool _hasIndices;

    /// <summary>
    /// Value range mapped to the display height. It only ever grows, so the surface does not
    /// "breathe" during the animation (it is pre-seeded by <see cref="EstimateRange"/>).
    /// </summary>
    public double FMin { get; private set; } = double.PositiveInfinity;
    public double FMax { get; private set; } = double.NegativeInfinity;

    public SurfaceMeshBuilder(FunctionEvaluator function, ChartSettings s, TriMesh mesh)
    {
        _f = function;
        _nt = s.DivisionsT;
        _x0 = s.XMin; _x1 = s.XMax;
        _y0 = s.YMin; _y1 = s.YMax;
        _t0 = s.TMin; _t1 = s.TMax;

        int count = mesh.VertexCount;
        _vx = new double[count];
        _vy = new double[count];
        _values = new double[count];
        _positions = new float[count * 3];
        _colors = new float[count * 3];
        _valid = new bool[count];
        _prevValid = new bool[count];

        _tris = new int[mesh.TriangleCount * 3];
        for (int t = 0; t < mesh.TriangleCount; t++)
            for (int c = 0; c < 3; c++)
                _tris[t * 3 + c] = mesh.Vertex(t, c);
        _indices = new uint[_tris.Length];

        // math (x, y, f) -> three.js (X, Z = -y, Y = f). X and Z never change, fill them once.
        double sx = BoxSize / (_x1 - _x0);
        double sy = BoxSize / (_y1 - _y0);
        for (int k = 0; k < count; k++)
        {
            _vx[k] = mesh.X(k);
            _vy[k] = mesh.Y(k);
            _positions[k * 3 + 0] = (float)(-BoxSize / 2 + (_vx[k] - _x0) * sx);
            _positions[k * 3 + 2] = (float)(BoxSize / 2 - (_vy[k] - _y0) * sy);
        }
    }

    public int TimeDivisions => _nt;
    public int VertexCount => _vx.Length;
    public int TriangleCount => _indexCount / 3;
    public double TimeAt(int k) => _t0 + (_t1 - _t0) * k / _nt;

    public ReadOnlySpan<float> Positions => _positions;
    public ReadOnlySpan<float> Colors => _colors;
    public ReadOnlySpan<uint> Indices => _indices.AsSpan(0, _indexCount);

    /// <summary>x min/max, y min/max, f min/max - for the axis labels.</summary>
    public double[] Bounds => new[] { _x0, _x1, _y0, _y1, FMin, FMax };

    /// <summary>
    /// Quickly samples f in a subset of the vertices at several times to seed the display range
    /// (so the height scale is stable from the very first frame).
    /// </summary>
    public void EstimateRange()
    {
        int stride = Math.Max(1, _vx.Length / 1600);
        int samples = Math.Min(_nt, 24);

        for (int s = 0; s <= samples; s++)
        {
            double t = _t0 + (_t1 - _t0) * s / samples;
            for (int k = 0; k < _vx.Length; k += stride)
            {
                double v = _f.Evaluate(_vx[k], _vy[k], t);
                if (double.IsFinite(v)) Expand(v);
            }
        }
    }

    /// <summary>
    /// Evaluates f at time <paramref name="t"/> in all vertices and refreshes the buffers.
    /// Returns true when the index buffer changed (first call, or the holes moved).
    /// The browser has one thread, so very long evaluations yield now and then to keep the UI alive.
    /// </summary>
    public async Task<bool> UpdateAsync(double t, Action<double>? progress = null, CancellationToken ct = default)
    {
        double frameMin = double.PositiveInfinity, frameMax = double.NegativeInfinity;

        var sw = Stopwatch.StartNew();
        for (int k = 0; k < _vx.Length; k++)
        {
            double v = _f.Evaluate(_vx[k], _vy[k], t);
            _values[k] = v;
            if (double.IsFinite(v))
            {
                if (v < frameMin) frameMin = v;
                if (v > frameMax) frameMax = v;
            }

            if ((k & 255) == 0 && sw.ElapsedMilliseconds > 40)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Invoke((k + 1.0) / _vx.Length);
                await Task.Delay(1, ct);   // lets the UI repaint
                sw.Restart();
            }
        }

        if (frameMin <= frameMax) { Expand(frameMin); Expand(frameMax); }
        if (FMin > FMax)
            throw new InvalidOperationException("The function has no finite values in the given intervals.");

        double range = FMax - FMin;

        for (int k = 0; k < _values.Length; k++)
        {
            double v = _values[k];
            bool ok = double.IsFinite(v);
            _valid[k] = ok;

            double tt = ok ? (range > 0 ? (v - FMin) / range : 0.5) : 0;
            _positions[k * 3 + 1] = (float)(tt * BoxHeight);

            var (r, g, b) = Colormap(tt);
            _colors[k * 3 + 0] = r;
            _colors[k * 3 + 1] = g;
            _colors[k * 3 + 2] = b;
        }

        progress?.Invoke(1.0);

        bool changed = !_hasIndices || !_valid.AsSpan().SequenceEqual(_prevValid);
        if (changed)
        {
            RebuildIndices();
            _valid.CopyTo(_prevValid, 0);
            _hasIndices = true;
        }
        return changed;
    }

    /// <summary>Triangles touching an undefined vertex are skipped (a hole).</summary>
    private void RebuildIndices()
    {
        int n = 0;
        for (int i = 0; i < _tris.Length; i += 3)
        {
            int a = _tris[i], b = _tris[i + 1], c = _tris[i + 2];
            if (_valid[a] && _valid[b] && _valid[c])
            {
                _indices[n++] = (uint)a; _indices[n++] = (uint)b; _indices[n++] = (uint)c;
            }
        }
        _indexCount = n;
    }

    private void Expand(double v)
    {
        if (v < FMin) FMin = v;
        if (v > FMax) FMax = v;
    }

    public static (float R, float G, float B) Colormap(double t)
    {
        t = Math.Clamp(t, 0, 1) * (Stops.Length - 1);
        int i = Math.Min((int)t, Stops.Length - 2);
        float f = (float)(t - i);
        var a = Stops[i];
        var b = Stops[i + 1];
        return (a.R + (b.R - a.R) * f, a.G + (b.G - a.G) * f, a.B + (b.B - a.B) * f);
    }
}
