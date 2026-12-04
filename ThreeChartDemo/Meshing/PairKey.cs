namespace ThreeChartDemo.Meshing;

/// <summary>
/// Hashing for 64-bit keys made of two 32-bit ids ((long)a &lt;&lt; 32 | b): edges, grid cells.
/// The default long hash is a ^ b, which collides massively for such keys (all edges of a grid
/// fall into few buckets and hash sets become quadratic). This comparer mixes the bits first.
/// </summary>
internal sealed class PairKey : IEqualityComparer<long>
{
    public static readonly PairKey Comparer = new();

    public bool Equals(long a, long b) => a == b;

    public int GetHashCode(long key)
    {
        ulong h = (ulong)key * 0x9E3779B97F4A7C15UL;   // Fibonacci hashing: the high bits depend on all bits
        return (int)(h >> 32);
    }
}
