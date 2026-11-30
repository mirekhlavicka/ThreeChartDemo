using ThreeChartDemo.Meshing;

namespace ThreeChartDemo.Services;

/// <summary>
/// An <see cref="AdaptiveFrame"/> packed into byte arrays so it can travel between a Web Worker and the
/// window (postMessage). A plain class with settable properties is the safest shape for the serializer.
/// </summary>
public sealed class FrameDto
{
    public double Time { get; set; }
    public byte[] X { get; set; } = Array.Empty<byte>();
    public byte[] Y { get; set; } = Array.Empty<byte>();
    public byte[] F { get; set; } = Array.Empty<byte>();
    public byte[] Triangles { get; set; } = Array.Empty<byte>();

    public static FrameDto From(AdaptiveFrame frame) => new()
    {
        Time = frame.Time,
        X = ToBytes(frame.X),
        Y = ToBytes(frame.Y),
        F = ToBytes(frame.F),
        Triangles = ToBytes(frame.Triangles),
    };

    public AdaptiveFrame ToFrame() => new()
    {
        Time = Time,
        X = FromBytes<float>(X),
        Y = FromBytes<float>(Y),
        F = FromBytes<float>(F),
        Triangles = FromBytes<int>(Triangles),
    };

    private static byte[] ToBytes<T>(T[] source) where T : unmanaged
    {
        var bytes = new byte[source.Length * System.Runtime.CompilerServices.Unsafe.SizeOf<T>()];
        Buffer.BlockCopy(source, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static T[] FromBytes<T>(byte[] bytes) where T : unmanaged
    {
        var result = new T[bytes.Length / System.Runtime.CompilerServices.Unsafe.SizeOf<T>()];
        Buffer.BlockCopy(bytes, 0, result, 0, bytes.Length);
        return result;
    }
}
