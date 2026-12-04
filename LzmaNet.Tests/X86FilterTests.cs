// SPDX-License-Identifier: 0BSD

using LzmaNet.Filters;

namespace LzmaNet.Tests;

/// <summary>
/// The x86 BCJ filter ported from XZ Utils 5.8.5 must match the earlier
/// algorithm (<see cref="LegacyX86Filter"/>) byte for byte, call for call:
/// .xz files written by either must decode with the other.
/// </summary>
public class X86FilterTests
{
    public enum DataKind
    {
        /// <summary>Uniform random bytes: few candidates.</summary>
        Random,

        /// <summary>Mostly E8/E9/00/FF: dense candidates, skips and protected bytes.</summary>
        Adversarial,

        /// <summary>Real machine code: System.Private.CoreLib.dll (ReadyToRun).</summary>
        CoreLib,
    }

    private static byte[] MakeData(DataKind kind, int seed)
    {
        var rng = new Random(seed);
        switch (kind)
        {
            case DataKind.Random:
            {
                byte[] data = new byte[200_000];
                rng.NextBytes(data);
                return data;
            }
            case DataKind.Adversarial:
            {
                ReadOnlySpan<byte> alphabet = [0xE8, 0xE9, 0x00, 0xFF, 0x55, 0x01, 0xFE];
                byte[] data = new byte[200_000];
                for (int i = 0; i < data.Length; i++)
                    data[i] = alphabet[rng.Next(alphabet.Length)];
                return data;
            }
            default:
            {
                byte[] file = File.ReadAllBytes(typeof(object).Assembly.Location);
                int length = Math.Min(file.Length, 4 << 20);
                return file.AsSpan(0, length).ToArray();
            }
        }
    }

    /// <summary>
    /// Feeds <paramref name="data"/> to both filters like liblzma's simple
    /// coder does: each call sees the unprocessed tail of the previous one plus
    /// a few new bytes. A chunk limit of 0 means one call over the whole buffer.
    /// Every call must return the same count and leave the same bytes.
    /// </summary>
    private static async Task<byte[]> RunBoth(byte[] data, bool encode, uint startPos, int maxChunk, int seed)
    {
        byte[] actual = data.ToArray();
        byte[] expected = data.ToArray();
        IBcjFilter filter = new X86Filter();
        IBcjFilter legacy = new LegacyX86Filter();
        var rng = new Random(seed);

        int pos = 0;
        int available = 0;
        while (true)
        {
            available = maxChunk == 0
                ? data.Length
                : Math.Min(data.Length, available + rng.Next(1, maxChunk + 1));

            uint now = startPos + (uint)pos;
            Span<byte> a = actual.AsSpan(pos, available - pos);
            Span<byte> e = expected.AsSpan(pos, available - pos);
            int n = encode ? filter.Encode(a, now) : filter.Decode(a, now);
            int nLegacy = encode ? legacy.Encode(e, now) : legacy.Decode(e, now);

            if (n != nLegacy)
                await Assert.That(n).IsEqualTo(nLegacy);
            pos += n;

            if (available == data.Length && n == 0)
                break;
        }

        await Assert.That(actual.AsSpan().SequenceEqual(expected)).IsTrue();
        return actual;
    }

    [Test]
    [MatrixDataSource]
    public async Task MatchesLegacyFilter_AndRoundTrips(
        [Matrix(DataKind.Random, DataKind.Adversarial, DataKind.CoreLib)] DataKind kind,
        [Matrix(0, 7, 64, 4096)] int maxChunk,
        [Matrix(0u, 0x1234u, 0xFFFFFF00u)] uint startPos)
    {
        byte[] original = MakeData(kind, seed: 42);

        byte[] encoded = await RunBoth(original, encode: true, startPos, maxChunk, seed: 1);
        await Assert.That(encoded.AsSpan().SequenceEqual(original)).IsFalse();

        // Decode with a different call schedule than the encoder used.
        byte[] decoded = await RunBoth(encoded, encode: false, startPos, maxChunk, seed: 2);
        await Assert.That(decoded.AsSpan().SequenceEqual(original)).IsTrue();
    }

    [Test]
    public async Task ShortBuffers_MatchLegacyFilter()
    {
        // Every length 0..40 with every candidate layout from a small alphabet.
        var rng = new Random(7);
        byte[] alphabet = [0xE8, 0xE9, 0x00, 0xFF, 0x80];
        for (int length = 0; length <= 40; length++)
        {
            for (int trial = 0; trial < 200; trial++)
            {
                byte[] data = new byte[length];
                for (int i = 0; i < length; i++)
                    data[i] = alphabet[rng.Next(alphabet.Length)];

                await RunBoth(data, encode: true, 0x100, maxChunk: 0, seed: trial);
                await RunBoth(data, encode: false, 0x100, maxChunk: 0, seed: trial);
            }
        }
    }
}
