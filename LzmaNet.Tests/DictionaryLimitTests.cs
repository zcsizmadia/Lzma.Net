// SPDX-License-Identifier: 0BSD

using System.Buffers.Binary;
using System.Diagnostics;

namespace LzmaNet.Tests;

/// <summary>
/// A match may not reach further back than the dictionary the header declares.
/// liblzma raises the declared size to at least 4 KiB and rounds it up to a multiple
/// of 16 (lz_decoder_init), then reports any match reaching further as corrupt data
/// (dict_is_distance_valid).
/// </summary>
public class DictionaryLimitTests
{
    /// <summary><paramref name="period"/> random letters twice: the second copy is a
    /// match at distance <paramref name="period"/>. Sixteen letters, not noise, so
    /// the encoder never stores a chunk uncompressed.</summary>
    private static byte[] Repeat(int period)
    {
        var rng = new Random(period);
        byte[] half = new byte[period];
        for (int i = 0; i < period; i++)
            half[i] = (byte)('a' + rng.Next(16));
        return [.. half, .. half];
    }

    /// <summary>Sets the LZMA2 dictionary byte of the first block header and re-seals its CRC32.</summary>
    private static byte[] DeclareXzDictionary(byte[] xz, byte dictByte)
    {
        int headerSize = (xz[12] + 1) * 4;
        var header = xz.AsSpan(12, headerSize);
        header[header[..^4].LastIndexOfAnyExcept((byte)0)] = dictByte;
        LzmaNet.Check.Crc32.WriteLE(header[..^4], header[^4..]);
        return xz;
    }

    /// <summary>.xz of <paramref name="data"/> encoded with a 1 MiB dictionary and declaring <paramref name="dictByte"/>.</summary>
    private static byte[] XzDeclaring(byte[] data, byte dictByte)
        => DeclareXzDictionary(
            XzCompressor.Compress(data, new XzCompressOptions { Preset = 1, DictionarySize = 1 << 20 }), dictByte);

    /// <summary>.lzma of <paramref name="data"/> declaring <paramref name="dictSize"/>. It is encoded with
    /// a dictionary of at least the data's length, so every distance in the data is reachable.</summary>
    private static byte[] LzmaDeclaring(byte[] data, uint dictSize)
    {
        var ms = new MemoryStream();
        using (var enc = new LzmaAloneCompressStream(ms, preset: 1, leaveOpen: true))
            enc.Write(data);
        byte[] lzma = ms.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(lzma.AsSpan(1, 4), dictSize);
        return lzma;
    }

    private static async Task<byte[]> ReadAll(Stream stream, bool async)
    {
        using var output = new MemoryStream();
        if (async)
            await stream.CopyToAsync(output);
        else
            stream.CopyTo(output);
        return output.ToArray();
    }

    /// <summary>Every .xz decode path: one-shot, streams at 1 and 4 threads (sync, async,
    /// whole-block and chunk-streamed), and the seekable stream.</summary>
    private static async Task<List<string>> DecodeEveryWay(byte[] xz, byte[] expected, bool shouldDecode)
    {
        var paths = new List<(string Name, Func<Task<byte[]>> Decode)>
        {
            ("Decompress", () => Task.FromResult(XzCompressor.Decompress(xz))),
            ("Decompress(threads: 4)", () => Task.FromResult(XzCompressor.Decompress(xz, threads: 4))),
            ("DecompressAsync", () => XzCompressor.DecompressAsync(xz)),
            ("XzSeekableStream", async () =>
            {
                using var s = new XzSeekableStream(new MemoryStream(xz));
                return await ReadAll(s, async: false);
            }),
        };
        foreach (int threads in new[] { 1, 4 })
        foreach (long threshold in new[] { 256L << 20, 1024 })
        foreach (bool async in new[] { false, true })
        {
            var options = new XzDecompressOptions { Threads = threads, StreamingThreshold = threshold };
            paths.Add(($"stream threads={threads} threshold={threshold} async={async}", async () =>
            {
                using var s = new XzDecompressStream(new MemoryStream(xz), options);
                return await ReadAll(s, async);
            }));
        }

        var wrong = new List<string>();
        foreach (var (name, decode) in paths)
        {
            try
            {
                byte[] got = await decode();
                if (!shouldDecode)
                    wrong.Add($"{name}: accepted");
                else if (!got.AsSpan().SequenceEqual(expected))
                    wrong.Add($"{name}: wrong output");
            }
            catch (LzmaDataErrorException e) when (!shouldDecode && e.Message.Contains("distance"))
            {
            }
            catch (Exception e)
            {
                wrong.Add($"{name}: {e.GetType().Name}: {e.Message}");
            }
        }
        return wrong;
    }

    private static async Task<string?> DecodeLzma(byte[] lzma, byte[] expected, bool shouldDecode)
    {
        try
        {
            using var s = new LzmaAloneDecompressStream(new MemoryStream(lzma));
            byte[] got = await ReadAll(s, async: false);
            return !shouldDecode ? "accepted" : got.AsSpan().SequenceEqual(expected) ? null : "wrong output";
        }
        catch (LzmaDataErrorException e) when (!shouldDecode && e.Message.Contains("distance"))
        {
            return null;
        }
        catch (Exception e)
        {
            return $"{e.GetType().Name}: {e.Message}";
        }
    }

    [Test]
    public async Task MatchBeyondDeclaredDictionary_IsRejectedOnEveryPath()
    {
        // The review's repro: a 64 KiB repeat, encoded with 1 MiB, declaring 4 KiB.
        byte[] data = Repeat(64 * 1024);
        await Assert.That(await DecodeEveryWay(XzDeclaring(data, 0), data, shouldDecode: false)).IsEmpty();
        await Assert.That(await DecodeLzma(LzmaDeclaring(data, 4096), data, shouldDecode: false)).IsNull();
    }

    [Test]
    [Arguments((byte)0, 4096)]  // 4 KiB
    [Arguments((byte)1, 6144)]  // 6 KiB
    [Arguments((byte)4, 16384)] // 16 KiB
    public async Task XzDistanceAtTheLimit_IsAccepted_OnePastIsRejected(byte dictByte, int limit)
    {
        byte[] atLimit = Repeat(limit);
        await Assert.That(await DecodeEveryWay(XzDeclaring(atLimit, dictByte), atLimit, shouldDecode: true)).IsEmpty();
        byte[] past = Repeat(limit + 1);
        await Assert.That(await DecodeEveryWay(XzDeclaring(past, dictByte), past, shouldDecode: false)).IsEmpty();
    }

    [Test]
    [Arguments(0u, 4096)]    // raised to 4 KiB
    [Arguments(1u, 4096)]
    [Arguments(4095u, 4096)]
    [Arguments(4096u, 4096)]
    [Arguments(4097u, 4112)] // rounded up to 16
    [Arguments(5000u, 5008)]
    [Arguments(5008u, 5008)]
    public async Task LzmaDistanceAtTheLimit_IsAccepted_OnePastIsRejected(uint dictSize, int limit)
    {
        byte[] atLimit = Repeat(limit);
        await Assert.That(await DecodeLzma(LzmaDeclaring(atLimit, dictSize), atLimit, shouldDecode: true)).IsNull();
        byte[] past = Repeat(limit + 1);
        await Assert.That(await DecodeLzma(LzmaDeclaring(past, dictSize), past, shouldDecode: false)).IsNull();
    }

    /// <summary>A <paramref name="period"/>-byte pattern repeated to <paramref name="length"/>
    /// bytes, then <paramref name="tail"/>.</summary>
    private static byte[] Periodic(int period, int length, byte[] tail)
    {
        byte[] pattern = Repeat(period);
        byte[] data = new byte[length + tail.Length];
        for (int i = 0; i < length; i++)
            data[i] = pattern[i % period];
        tail.CopyTo(data, length);
        return data;
    }

    [Test]
    public async Task MatchBeyondDeclaredDictionary_AfterWindowSlides_IsRejected()
    {
        // 3 MiB within a 4 KiB dictionary, then one match 4097 bytes back: the
        // chunk-streamed paths have slid their window by then, but still hold
        // far more than the dictionary.
        // The two parts use different letters, so no match crosses from the tail into the
        // periodic part, and that part alone must decode: only the tail can exceed the limit.
        byte[] tail = Repeat(4097);
        for (int i = 0; i < tail.Length; i++)
            tail[i] -= (byte)('a' - 'A');
        byte[] Encoded(byte[] data) => DeclareXzDictionary(XzCompressor.Compress(data,
            new XzCompressOptions { Preset = 1, DictionarySize = 1 << 20, BlockSize = 1 << 24 }), 0);

        byte[] periodic = Periodic(4096, 3 << 20, []);
        await Assert.That(await DecodeEveryWay(Encoded(periodic), periodic, shouldDecode: true)).IsEmpty();
        byte[] withTail = Periodic(4096, 3 << 20, tail);
        await Assert.That(await DecodeEveryWay(Encoded(withTail), withTail, shouldDecode: false)).IsEmpty();
    }

    [Test]
    public async Task LzmaUnlimitedDictionary_AcceptsAnyDistance()
    {
        byte[] data = Repeat(300_000);
        await Assert.That(await DecodeLzma(LzmaDeclaring(data, uint.MaxValue), data, shouldDecode: true)).IsNull();
    }

    private static (int ExitCode, byte[] Output) Xz(string arguments, byte[] input)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "xz",
            Arguments = arguments,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        // Threads of their own: with every pool thread busy in other tests, pool tasks may not
        // start for a minute, and xz waits for them.
        static Task OnItsOwnThread(Action action) => Task.Factory.StartNew(action, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var feed = OnItsOwnThread(() =>
        {
            try
            {
                proc.StandardInput.BaseStream.Write(input);
                proc.StandardInput.Close();
            }
            catch (IOException)
            {
                // xz stopped reading: it rejected the input.
            }
        });
        var errors = OnItsOwnThread(() => proc.StandardError.ReadToEnd());
        using var output = new MemoryStream();
        var read = OnItsOwnThread(() => proc.StandardOutput.BaseStream.CopyTo(output));
        if (!Task.WaitAll([feed, errors, read], 120_000) || !proc.WaitForExit(120_000))
        {
            proc.Kill();
            throw new TimeoutException($"xz {arguments} did not finish within two minutes.");
        }
        return (proc.ExitCode, output.ToArray());
    }

    [Test]
    [RequiresXz]
    public async Task NativeUnsizedBlock_MatchBeyondDeclaredDictionary_IsRejectedOnEveryPath()
    {
        // xz -T1 writes blocks without size fields, which take the other buffering paths.
        byte[] data = Repeat(64 * 1024);
        var (code, xz) = Xz("-T1 --lzma2=dict=1MiB -c", data);
        await Assert.That(code).IsEqualTo(0);
        DeclareXzDictionary(xz, 0);
        await Assert.That(Xz("-dc", xz).ExitCode).IsNotEqualTo(0);
        await Assert.That(await DecodeEveryWay(xz, data, shouldDecode: false)).IsEmpty();
    }

    [Test]
    [RequiresXz]
    [Arguments("4KiB", 4096)]
    [Arguments("6KiB", 6144)]
    public async Task NativeXz_DistanceAtTheLimit_IsAccepted(string dict, int limit)
    {
        // liblzma's encoder reaches back a full dictionary. 3 MiB, so the
        // chunk-streamed paths slide their window many times.
        byte[] data = Periodic(limit, 3 << 20, []);
        var (code, xz) = Xz($"-T1 --lzma2=dict={dict} -c", data);
        await Assert.That(code).IsEqualTo(0);
        await Assert.That(await DecodeEveryWay(xz, data, shouldDecode: true)).IsEmpty();
        (code, xz) = Xz($"--format=lzma --lzma1=dict={dict} -c", data);
        await Assert.That(code).IsEqualTo(0);
        await Assert.That(await DecodeLzma(xz, data, shouldDecode: true)).IsNull();
    }

    [Test]
    [RequiresXz]
    public async Task LzmaDistanceLimit_MatchesNativeXz()
    {
        // .lzma from xz itself (unknown size, end marker), declaring a range of
        // dictionary sizes: Lzma.Net must accept exactly what xz accepts. The xz
        // tool only recognizes .lzma files declaring 2^n or 2^n + 2^(n-1) bytes, so
        // the rounding to 16 is covered above, from liblzma's source.
        var mismatches = new List<string>();
        foreach (int period in new[] { 4095, 4096, 4097, 6144, 6145, 8192, 8193 })
        {
            byte[] data = Repeat(period);
            var (code, encoded) = Xz("--format=lzma --lzma1=dict=1MiB -c", data);
            await Assert.That(code).IsEqualTo(0);
            foreach (uint dictSize in new uint[] { 1, 2048, 3072, 4096, 6144, 8192 })
            {
                byte[] lzma = (byte[])encoded.Clone();
                BinaryPrimitives.WriteUInt32LittleEndian(lzma.AsSpan(1, 4), dictSize);
                var native = Xz("--format=lzma -dc", lzma);
                bool xzAccepts = native.ExitCode == 0 && native.Output.AsSpan().SequenceEqual(data);
                string? problem = await DecodeLzma(lzma, data, xzAccepts);
                if (problem != null)
                    mismatches.Add($"period={period} dict={dictSize} xzAccepts={xzAccepts}: {problem}");
            }
        }
        await Assert.That(mismatches).IsEmpty();
    }
}
