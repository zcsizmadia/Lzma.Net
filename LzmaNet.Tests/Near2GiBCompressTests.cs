// SPDX-License-Identifier: 0BSD

using LzmaNet.Compatibility;

namespace LzmaNet.Tests;

/// <summary>
/// Compression at the largest array. Explicit: each test moves about 2 GiB and needs
/// several GB of memory.
/// </summary>
[NotInParallel]
public class Near2GiBCompressTests
{
    // Presets 4-9 hand the match finder a whole block, and sizing its buffer for a block
    // within about 4 KiB of the largest array overflowed int ("Destination is too short").
    [Test, Explicit]
    public async Task BinaryTree_BlockAtTheLargestArray_Compresses()
    {
        int size = Portable.ArrayMaxLength - 300;
        byte[] xz = XzCompressor.Compress(new byte[size],
            new XzCompressOptions { Preset = 6, BlockSize = Portable.ArrayMaxLength });
        await Assert.That(CountZeros(new XzDecompressStream(new MemoryStream(xz)))).IsEqualTo(size);
    }

    // .lzma encodes its whole input at once, through the same match finder.
    [Test, Explicit]
    public async Task LzmaAlone_InputOfMaxInputSize_Compresses()
    {
        int size = LzmaAloneCompressStream.MaxInputSize;
        using var output = new MemoryStream();
        using (var lzma = new LzmaAloneCompressStream(output, preset: 6, leaveOpen: true))
            lzma.Write(new byte[size]);

        output.Position = 0;
        await Assert.That(CountZeros(new LzmaAloneDecompressStream(output))).IsEqualTo(size);
    }

    // Compressed data larger than the largest array cannot be returned as one, and must
    // say so as an LzmaException rather than the output MemoryStream's IOException.
    [Test, Explicit]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Compress_OutputLargerThanTheLargestArray_ThrowsLzmaException(bool async)
    {
        byte[] noise = new byte[Portable.ArrayMaxLength - 1000];
        new Random(1).NextBytes(noise);
        var options = new XzCompressOptions { Preset = 0, Threads = 0 };
        if (async)
            await Assert.That(async () => await XzCompressor.CompressAsync(noise, options)).ThrowsExactly<LzmaException>();
        else
            await Assert.That(() => XzCompressor.Compress(noise, options)).ThrowsExactly<LzmaException>();
    }

    private static long CountZeros(Stream decoded)
    {
        using (decoded)
        {
            byte[] chunk = new byte[1 << 20];
            long total = 0;
            int n;
            while ((n = decoded.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (chunk.AsSpan(0, n).IndexOfAnyExcept((byte)0) >= 0)
                    throw new InvalidOperationException($"Non-zero byte decoded near offset {total}.");
                total += n;
            }
            return total;
        }
    }
}
