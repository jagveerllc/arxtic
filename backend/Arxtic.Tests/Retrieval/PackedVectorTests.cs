using Arxtic.Domain.Retrieval;
using FluentAssertions;
using Xunit;

namespace Arxtic.Tests.Retrieval;

public class PackedVectorTests
{
    [Fact]
    public void Packing_KeepsWhatIsSimilarSimilar()
    {
        var random = new Random(7);
        for (var i = 0; i < 50; i++)
        {
            var a = Enumerable.Range(0, 768).Select(_ => (float)(random.NextDouble() - 0.5)).ToArray();
            var b = a.Select(x => x + (float)(random.NextDouble() - 0.5) * i / 25).ToArray();

            PackedVector.Similarity(PackedVector.Pack(a), PackedVector.Pack(b)).Should().BeApproximately(Exact(a, b), 0.003);
        }
    }

    [Fact]
    public void NothingIsSimilar_ToZeros_OrToAnotherSize()
    {
        PackedVector.Similarity(PackedVector.Pack([0, 0]), PackedVector.Pack([1, 0])).Should().Be(0);
        PackedVector.Similarity(PackedVector.Pack([1, 0, 0]), PackedVector.Pack([1, 0])).Should().Be(0);
        PackedVector.Similarity(PackedVector.Pack([1, -1]), PackedVector.Pack([-3, 3])).Should().BeApproximately(-1, 1e-9);
    }

    private static double Exact(float[] a, float[] b) =>
        a.Zip(b, (x, y) => (double)x * y).Sum() / Math.Sqrt(a.Sum(x => (double)x * x) * b.Sum(x => (double)x * x));
}
