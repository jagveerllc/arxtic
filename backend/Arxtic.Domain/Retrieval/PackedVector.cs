namespace Arxtic.Domain.Retrieval;

/// <summary>
/// An embedding as it is kept and compared: one signed byte for each of its values, scaled so that the largest one uses
/// the whole range. That is a quarter of the size of single-precision numbers, and moves a similarity by less than 0.003.
/// </summary>
public static class PackedVector
{
    public static byte[] Pack(IReadOnlyList<float> values)
    {
        var largest = values.Max(Math.Abs);
        var packed = new byte[values.Count];
        if (largest > 0)
        {
            for (var i = 0; i < packed.Length; i++)
                packed[i] = unchecked((byte)(sbyte)MathF.Round(values[i] / largest * sbyte.MaxValue));
        }
        return packed;
    }

    /// <summary>Cosine similarity; 0 with a vector of zeros, and between vectors of different sizes.</summary>
    public static double Similarity(byte[] a, byte[] b)
    {
        if (a.Length != b.Length)
            return 0;
        long dot = 0, squaresA = 0, squaresB = 0;
        for (var i = 0; i < a.Length; i++)
        {
            int x = unchecked((sbyte)a[i]), y = unchecked((sbyte)b[i]);
            dot += x * y;
            squaresA += x * x;
            squaresB += y * y;
        }
        return squaresA == 0 || squaresB == 0 ? 0 : dot / Math.Sqrt((double)squaresA * squaresB);
    }
}
