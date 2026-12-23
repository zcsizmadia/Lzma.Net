// SPDX-License-Identifier: 0BSD

using System.Security.Cryptography;

namespace LzmaNet.Tests;

/// <summary>
/// Pins compressed output, for every preset and across
/// block sizes, dictionary sizes, check types and filters. Each case is compressed
/// single- and multi-threaded, sync and async, and all four must give the pinned file:
/// reusing encoders and block buffers must not change a byte.
/// </summary>
public class CompressOutputPinTests
{
    private const int Length = 5 * 65536 + 22_320; // five 64 KiB blocks and a partial one

    /// <summary>
    /// Text-like words, repeats of earlier data, zeros and noise in 4 KiB pieces, so a
    /// block gets both LZMA chunks and chunks stored uncompressed.
    /// </summary>
    internal static byte[] Data(int length, int seed, bool noiseOnly = false)
    {
        var rng = new Random(seed);
        byte[] data = new byte[length];
        if (noiseOnly)
        {
            rng.NextBytes(data);
            return data;
        }

        string[] words = ["block", "chunk", "xz", "lzma", "dictionary", "match", "the", "of", "\n", " "];
        for (int pos = 0; pos < length;)
        {
            int n = Math.Min(4096, length - pos);
            var piece = data.AsSpan(pos, n);
            switch (rng.Next(4))
            {
                case 0:
                    for (int i = 0; i < n; i++)
                    {
                        string w = words[rng.Next(words.Length)];
                        for (int k = 0; k < w.Length && i < n; k++, i++)
                            piece[i] = (byte)w[k];
                    }
                    break;
                case 1 when pos > 0:
                    int from = rng.Next(pos);
                    for (int i = 0; i < n; i++)
                        piece[i] = data[from + i % (pos - from)];
                    break;
                case 2:
                    break; // zeros
                default:
                    rng.NextBytes(piece);
                    break;
            }
            pos += n;
        }
        return data;
    }

    private static XzCompressOptions Options(int preset, bool extreme, XzCheckType check, XzFilterType filter,
        int blockSize, int dictionarySize, int threads) => new()
    {
        Preset = preset,
        Extreme = extreme,
        CheckType = check,
        Filter = filter,
        BlockSize = blockSize == 0 ? null : blockSize,
        DictionarySize = dictionarySize == 0 ? null : dictionarySize,
        Threads = threads,
    };

    // The hashes are 5.8.4.5's output, except where the encoder changed on purpose since:
    // blocks of more than 64 KiB (LZMA2 chunks of up to 2 MiB), and preset 3 extreme (xz's settings).
    [Test]
    [Arguments(0, false, XzCheckType.Crc64, XzFilterType.None, 65536, 0, Length, false, "01339176cac6d9a4")]
    [Arguments(1, false, XzCheckType.Crc64, XzFilterType.None, 65536, 0, Length, false, "e399ddb959fe8df1")]
    [Arguments(2, false, XzCheckType.Crc64, XzFilterType.None, 65536, 0, Length, false, "921487dfe6ba6b70")]
    [Arguments(3, false, XzCheckType.Crc64, XzFilterType.None, 65536, 0, Length, false, "063a654bd9237f0e")]
    [Arguments(4, false, XzCheckType.Crc64, XzFilterType.None, 65536, 0, Length, false, "d2a04eb4843890cb")]
    [Arguments(5, false, XzCheckType.Crc64, XzFilterType.None, 65536, 0, Length, false, "55b37f0a7e43f1f4")]
    [Arguments(6, false, XzCheckType.Crc64, XzFilterType.None, 65536, 0, Length, false, "ad8602e14f5b43f0")]
    [Arguments(7, false, XzCheckType.Crc64, XzFilterType.None, 65536, 0, Length, false, "2404b9139f92a1d1")]
    [Arguments(8, false, XzCheckType.Crc64, XzFilterType.None, 65536, 0, Length, false, "8db11d1ab9438be9")]
    [Arguments(9, false, XzCheckType.Crc64, XzFilterType.None, 65536, 0, Length, false, "cd3442d3ba6790f2")]
    [Arguments(3, true, XzCheckType.Crc64, XzFilterType.None, 65536, 0, Length, false, "115e74346900a2ee")]
    [Arguments(9, true, XzCheckType.Crc64, XzFilterType.None, 65536, 0, Length, false, "eb357eec17613d06")]
    [Arguments(1, false, XzCheckType.None, XzFilterType.None, 65536, 0, Length, false, "558dc60b99830a2d")]
    [Arguments(1, false, XzCheckType.Crc32, XzFilterType.None, 65536, 0, Length, false, "31db82b5ed6ab464")]
    [Arguments(6, false, XzCheckType.Sha256, XzFilterType.None, 65536, 0, Length, false, "8e6a5a6a10d3ee81")]
    [Arguments(1, false, XzCheckType.Crc64, XzFilterType.Delta, 65536, 0, Length, false, "8140e958587f3f79")]
    [Arguments(1, false, XzCheckType.Crc64, XzFilterType.X86, 65536, 0, Length, false, "e37ddd79ede5fa92")]
    [Arguments(6, false, XzCheckType.Crc32, XzFilterType.Arm64, 65536, 0, Length, false, "eacc3332f40ab09e")]
    [Arguments(1, false, XzCheckType.Sha256, XzFilterType.RiscV, 65536, 0, Length, false, "1c14ab0f6b5b9a18")]
    [Arguments(1, false, XzCheckType.Crc64, XzFilterType.None, 4096, 0, Length, false, "5a3c596db916ec98")]
    [Arguments(1, false, XzCheckType.Crc64, XzFilterType.None, 100_000, 0, Length, false, "97f1c4f1d111aa6e")]
    [Arguments(6, false, XzCheckType.Crc64, XzFilterType.None, 300_000, 0, Length, false, "6548d8aaae78b701")]
    [Arguments(0, false, XzCheckType.Crc64, XzFilterType.None, 0, 0, 5 * (1 << 19) + 1234, false, "3803d54fd4f9aa58")]
    [Arguments(1, false, XzCheckType.Crc64, XzFilterType.None, 65536, 1 << 20, Length, false, "d502d0b6d7820ca9")]
    [Arguments(6, false, XzCheckType.Crc64, XzFilterType.None, 65536, 4096, Length, false, "9f2f1ee777fc1be1")]
    [Arguments(1, false, XzCheckType.Crc64, XzFilterType.None, 65536, 0, Length, true, "d46a4c8108b0955e")]
    [Arguments(6, false, XzCheckType.Sha256, XzFilterType.X86, 65536, 0, Length, true, "2b62faae7e5f5ce2")]
    public async Task Output_IsPinned(int preset, bool extreme, XzCheckType check,
        XzFilterType filter, int blockSize, int dictionarySize, int length, bool noiseOnly, string sha256)
    {
        byte[] data = Data(length, preset * 31 + length, noiseOnly);
        var hashes = new SortedSet<string>();
        foreach (int threads in new[] { 1, 3 })
        {
            var options = Options(preset, extreme, check, filter, blockSize, dictionarySize, threads);
            hashes.Add(Hash(XzCompressor.Compress(data, options)));

            // Async, in pieces that do not line up with blocks.
            var sink = new MemoryStream();
            var xz = new XzCompressStream(sink, options, leaveOpen: true);
            await using (xz)
            {
                for (int pos = 0; pos < length; pos += 70_000)
                    await xz.WriteAsync(data.AsMemory(pos, Math.Min(70_000, length - pos)));
            }
            hashes.Add(Hash(sink.ToArray()));
        }

        await Assert.That(string.Join(",", hashes)).IsEqualTo(sha256);
    }

    [Test]
    [Arguments(4096)]
    [Arguments(8193)]
    [Arguments(65537)]
    [Arguments(300_000)]
    public async Task IncompressibleBlocks_FitTheirOutputBuffers(int blockSize)
    {
        // Noise stores every chunk uncompressed, the most a block can take, and a 4 KiB
        // dictionary gives the smallest chunks, so the most chunk headers. Block buffers
        // grow up to the computed bound, and writing past it throws.
        byte[] data = Data(3 * blockSize + 1, blockSize, noiseOnly: true);
        foreach (int threads in new[] { 1, 2 })
        {
            byte[] xz = XzCompressor.Compress(data, new XzCompressOptions
            {
                Preset = 6, Threads = threads, BlockSize = blockSize, DictionarySize = 4096,
                CheckType = XzCheckType.Sha256, Filter = XzFilterType.X86,
            });
            await Assert.That(XzCompressor.Decompress(xz).AsSpan().SequenceEqual(data)).IsTrue();
        }
    }

    private static string Hash(byte[] data)
    {
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant()[..16];
    }
}
