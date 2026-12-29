using System.IO.Compression;
using System.Text;
using Wosh.Protocol;
using Xunit;

namespace Wosh.Tests;

public class ZlibTests
{
    private const int Limit = 1 << 20;
    private const int Seed = 1951;

    [Fact]
    public void DotNet_reads_what_is_compressed_here()
    {
        foreach (var input in Inputs())
        {
            using var stream = new ZLibStream(new MemoryStream(Compressed(input)), CompressionMode.Decompress);
            var output = new MemoryStream();
            stream.CopyTo(output);
            Assert.Equal(input, output.ToArray());
        }
    }

    [Theory]
    [InlineData(CompressionLevel.NoCompression)] // stored blocks
    [InlineData(CompressionLevel.Fastest)]
    [InlineData(CompressionLevel.Optimal)]
    [InlineData(CompressionLevel.SmallestSize)] // codes of its own
    public void What_DotNet_compresses_is_read_here(CompressionLevel level)
    {
        // .NET writes nothing at all, not an empty stream, for no input.
        foreach (var input in Inputs().Where(input => input.Length > 0))
        {
            Assert.Equal(input, Decompressed(CompressedByDotNet(input, level), Limit));
        }
    }

    [Fact]
    public void More_than_the_limit_is_refused()
    {
        const int length = 100_000;
        foreach (var level in Enum.GetValues<CompressionLevel>())
        {
            var stream = CompressedByDotNet(new byte[length], level);
            Assert.NotNull(Decompressed(stream, length));
            Assert.Null(Decompressed(stream, length - 1));
        }
    }

    [Fact]
    public void Damaged_streams_are_refused_or_read_but_never_throw()
    {
        const int rounds = 20_000, mostChanges = 4;
        var random = new Random(Seed);
        var text = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 300).Select(i => $"line {i * i} ")));
        byte[][] streams = [Compressed(text), .. Enum.GetValues<CompressionLevel>().Select(level => CompressedByDotNet(text, level))];
        for (var round = 0; round < rounds; round++)
        {
            var damaged = (byte[])streams[round % streams.Length].Clone();
            for (var change = random.Next(1, mostChanges + 1); change > 0; change--)
            {
                damaged[random.Next(damaged.Length)] = (byte)random.Next(256);
            }

            var output = Decompressed(damaged.AsSpan(0, random.Next(damaged.Length + 1)), Limit);
            Assert.True(output is null || output.AsSpan().SequenceEqual(text));
        }
    }

    [Fact]
    public void A_truncated_stream_is_refused_at_every_length()
    {
        var stream = CompressedByDotNet(Encoding.UTF8.GetBytes("some text, some text"), CompressionLevel.Optimal);
        for (var length = 0; length < stream.Length; length++)
        {
            Assert.Null(Decompressed(stream.AsSpan(0, length), Limit));
        }
    }

    private static IEnumerable<byte[]> Inputs()
    {
        const int longestSmall = 300, farApart = 40_000, large = 200_000;
        var random = new Random(Seed);
        for (var length = 0; length <= longestSmall; length++)
        {
            yield return Random(length, byte.MaxValue);
            yield return Random(length, 2); // few different bytes: many matches
        }

        yield return new byte[large]; // the longest matches
        yield return Random(large, byte.MaxValue);
        yield return Random(large, 3);
        var repeated = Random(longestSmall, byte.MaxValue);
        yield return [.. repeated, .. new byte[farApart], .. repeated]; // beyond the window

        byte[] Random(int length, int highest)
        {
            var bytes = new byte[length];
            for (var i = 0; i < length; i++)
            {
                bytes[i] = (byte)random.Next(highest + 1);
            }

            return bytes;
        }
    }

    private static byte[] Compressed(byte[] input)
    {
        var output = new ReusableBuffer();
        new ZlibCompressor().Compress(input, output);
        return output.Written.ToArray();
    }

    private static byte[] CompressedByDotNet(byte[] input, CompressionLevel level)
    {
        var output = new MemoryStream();
        using (var stream = new ZLibStream(output, level))
        {
            stream.Write(input);
        }

        return output.ToArray();
    }

    private static byte[]? Decompressed(ReadOnlySpan<byte> stream, int limit)
    {
        var output = new ReusableBuffer();
        return new ZlibDecompressor().TryDecompress(stream, output, limit) ? output.Written.ToArray() : null;
    }
}
