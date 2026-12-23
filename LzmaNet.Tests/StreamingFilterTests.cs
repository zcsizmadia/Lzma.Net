// SPDX-License-Identifier: 0BSD

using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;

using LzmaNet.Check;
using LzmaNet.Filters;
using LzmaNet.Xz;

namespace LzmaNet.Tests;

/// <summary>
/// Blocks with BCJ/Delta filters through the chunk-at-a-time decoder: the filters run
/// on each chunk and carry their unfiltered tail into the next, as liblzma's do.
/// </summary>
[RequiresXz]
public class StreamingFilterTests
{
    /// <summary>
    /// Real machine code: the runtime's native libraries (coreclr, clrjit, clrgc), concatenated
    /// in name order and repeated. Managed assemblies have far fewer direct CALL instructions.
    /// </summary>
    internal static byte[] RealCode(int length)
    {
        byte[] data = new byte[length];
        string dir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        string[] files = Directory.GetFiles(dir).Where(f => Path.GetFileName(f).Contains("clr")).ToArray();
        if (files.Length == 0)
            files = Directory.GetFiles(dir, "*.dll");
        if (files.Length == 0)
            throw new InvalidOperationException($"No machine code to test with: {dir} has no runtime libraries.");
        Array.Sort(files, StringComparer.Ordinal);
        int pos = 0;
        for (int i = 0; pos < length; i = (i + 1) % files.Length)
        {
            byte[] file = File.ReadAllBytes(files[i]);
            int n = Math.Min(file.Length, length - pos);
            file.AsSpan(0, n).CopyTo(data.AsSpan(pos));
            pos += n;
        }
        return data;
    }

    private static readonly byte[] Code = RealCode(3 << 20);

    /// <summary>Skips a test whose filters the installed xz predates: ARM64 came in 5.4, RISC-V in 5.6.</summary>
    private static void SkipUnlessXzKnows(string filters)
    {
        string robot = System.Text.Encoding.ASCII.GetString(StreamingDecoderTests.Xz("--robot --version", []));
        long version = long.Parse(robot.Split('\n')[0].Split('=')[1].Trim()); // XZ_VERSION=50080032
        long needed = filters.Contains("riscv") ? 50060000 : filters.Contains("arm64") ? 50040000 : 0;
        Skip.When(version < needed, $"xz {version} cannot handle {filters}.");
    }

    [Test]
    [Arguments("-T1 --x86 --lzma2=preset=1")]
    [Arguments("-T1 --arm --lzma2=preset=1")]
    [Arguments("-T1 --armthumb --lzma2=preset=1 --check=crc32")]
    [Arguments("-T1 --arm64 --lzma2=preset=1 --check=sha256")]
    [Arguments("-T1 --powerpc --lzma2=preset=1")]
    [Arguments("-T1 --ia64 --lzma2=preset=1")]
    [Arguments("-T1 --sparc --lzma2=preset=1")]
    [Arguments("-T1 --riscv --lzma2=preset=1")]
    [Arguments("-T1 --delta=dist=1 --lzma2=preset=1")]
    [Arguments("-T1 --delta=dist=2 --lzma2=preset=1")]
    [Arguments("-T1 --delta=dist=7 --lzma2=dict=64KiB")]
    [Arguments("-T1 --delta=dist=256 --lzma2=preset=1")]
    [Arguments("-T1 --x86 --delta=dist=4 --lzma2=preset=1")]
    [Arguments("-T1 --delta=dist=2 --x86 --arm64 --lzma2=preset=1")] // three filters, the most a block holds
    [Arguments("-T1 --x86=start=12345 --lzma2=preset=1")]
    [Arguments("-T1 --x86=start=4294967000 --lzma2=preset=1")] // positions wrap past 4 GiB
    [Arguments("-T1 --arm64=start=4294963200 --lzma2=preset=1")]
    [Arguments("-T2 --block-size=700KiB --x86 --lzma2=preset=1")] // sized blocks
    public async Task NativeFilteredOutput_DecodesInEveryMode(string xzArguments)
    {
        SkipUnlessXzKnows(xzArguments);
        byte[] xz = StreamingDecoderTests.Xz(xzArguments, Code);
        foreach (long threshold in new[] { 256L << 20, 64 * 1024 })
        foreach (int threads in new[] { 1, 4 })
        foreach (bool mix in new[] { false, true })
        {
            byte[] got = await StreamingDecoderTests.Decode(xz, threads, mix, threshold);
            await Assert.That(got.AsSpan().SequenceEqual(Code))
                .IsTrue().Because($"threshold={threshold} threads={threads} mix={mix}");
        }
    }

    /// <summary>The uncompressed end offset of each LZMA2 chunk of the first block.</summary>
    private static List<long> Lzma2ChunkEnds(byte[] xz)
    {
        var ends = new List<long>();
        int p = 12 + (xz[12] + 1) * 4;
        long total = 0;
        while (xz[p] != 0)
        {
            int control = xz[p];
            if (control is 1 or 2)
            {
                int size = ((xz[p + 1] << 8) | xz[p + 2]) + 1;
                total += size;
                p += 3 + size;
            }
            else
            {
                total += (((control & 0x1F) << 16) | (xz[p + 1] << 8) | xz[p + 2]) + 1;
                p += 5 + (control >= 0xC0 ? 1 : 0) + ((xz[p + 3] << 8) | xz[p + 4]) + 1;
            }
            ends.Add(total);
        }
        return ends;
    }

    [Test]
    public async Task X86_ChunkBoundaryInsideAnInstruction_Decodes()
    {
        Skip.Unless(System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture
            is System.Runtime.InteropServices.Architecture.X64 or System.Runtime.InteropServices.Architecture.X86,
            "The runtime's native code is not x86 here.");
        byte[] data = RealCode(24 << 20);
        byte[] xz = StreamingDecoderTests.Xz("-T1 --x86 --lzma2=preset=1", data);

        // What LZMA2 decodes is x86-encoded: count chunks that end with a CALL/JMP opcode
        // whose 4-byte operand is in the next chunk, so the filter must carry it over.
        byte[] encoded = (byte[])data.Clone();
        new X86Filter().Encode(encoded, 0);
        var ends = Lzma2ChunkEnds(xz);
        int split = ends.Count(end => end >= 4 && end + 4 <= encoded.Length
            && encoded.AsSpan((int)end - 4, 4).IndexOfAny((byte)0xE8, (byte)0xE9) >= 0);
        await Assert.That(split).IsGreaterThan(0);

        foreach (int threads in new[] { 1, 4 })
        {
            byte[] got = await StreamingDecoderTests.Decode(xz, threads, mixSyncAsync: threads == 4, threshold: 64 * 1024);
            await Assert.That(got.AsSpan().SequenceEqual(data)).IsTrue().Because($"threads={threads}");
        }
    }

    /// <summary>
    /// One unsized block whose LZMA2 data is stored chunks of 1 to 300 bytes, so chunk
    /// boundaries fall at every offset of every instruction. <paramref name="lzmaOutput"/>
    /// is what LZMA2 decodes, before the filters; the check is over <paramref name="decoded"/>.
    /// </summary>
    private static byte[] StoredChunksXz(byte[] lzmaOutput, byte[] decoded, (ulong Id, byte[] Props)[] filters)
    {
        var block = new MemoryStream();
        var header = new List<byte> { 0, (byte)filters.Length };
        foreach (var (id, props) in filters)
        {
            header.Add((byte)id);
            header.Add((byte)props.Length);
            header.AddRange(props);
        }
        header.AddRange(new byte[] { 0x21, 1, 16 });
        while (header.Count % 4 != 0)
            header.Add(0);
        header[0] = (byte)(header.Count / 4);
        block.Write(header.ToArray());
        block.Write(Le32(Crc32.Compute(header.ToArray())));

        var rng = new Random(lzmaOutput.Length);
        for (int pos = 0; pos < lzmaOutput.Length;)
        {
            int n = Math.Min(lzmaOutput.Length - pos, 1 + rng.Next(300));
            block.WriteByte(pos == 0 ? (byte)1 : (byte)2);
            block.WriteByte((byte)((n - 1) >> 8));
            block.WriteByte((byte)(n - 1));
            block.Write(lzmaOutput, pos, n);
            pos += n;
        }
        block.WriteByte(0);
        long compressed = block.Length - header.Count - 4;
        while (block.Length % 4 != 0)
            block.WriteByte(0);
        block.Write(Le32(Crc32.Compute(decoded)));

        var xz = new MemoryStream();
        byte[] streamHeader = new byte[XzConstants.StreamHeaderSize];
        XzHeader.WriteStreamHeader(streamHeader, XzConstants.CheckCrc32);
        xz.Write(streamHeader);
        block.Position = 0;
        block.CopyTo(xz);
        long indexSize = XzIndex.WriteIndex(xz, [(header.Count + 4 + compressed + 4, decoded.Length)]);
        byte[] footer = new byte[XzConstants.StreamFooterSize];
        XzHeader.WriteStreamFooter(footer, XzConstants.CheckCrc32, indexSize);
        xz.Write(footer);
        return xz.ToArray();
    }

    [Test]
    [Arguments(1)]
    [Arguments(4)]
    public async Task Lzma2BeforeTheLastFilter_IsCorruptData(int threads)
    {
        byte[] data = new byte[1000];
        byte[] xz = StoredChunksXz(data, data, [(0x21, [16])]);
        foreach (long threshold in new[] { 100L, 1L << 28 }) // streamed, buffered whole
        {
            var options = new XzDecompressOptions { Threads = threads, StreamingThreshold = threshold };
            await Assert.That(() => XzCompressor.Decompress(xz, options)).ThrowsExactly<LzmaDataErrorException>();
        }
        await Assert.That(() =>
        {
            using var seekable = new XzSeekableStream(new MemoryStream(xz));
            seekable.ReadByte();
        }).ThrowsExactly<LzmaDataErrorException>();
    }

    [Test]
    [Arguments(1, 1L << 28)] // decoded whole, from the stream
    [Arguments(4, 1L << 28)] // decoded whole, after buffering the compressed block
    [Arguments(1, 100L)]     // streamed
    [Arguments(4, 100L)]
    public async Task MisalignedStartOffset_IsRejectedBeforeTheBlocksDataIsRead(int threads, long threshold)
    {
        byte[] data = new byte[1 << 20];
        byte[] xz = StoredChunksXz(data, data, [(0x05, Le32(21))]); // PowerPC: a multiple of 4
        foreach (bool async in new[] { false, true })
        {
            var source = new MemoryStream(xz);
            using var dec = new XzDecompressStream(source,
                new XzDecompressOptions { Threads = threads, StreamingThreshold = threshold });
            if (async)
                await Assert.That(async () => await dec.ReadAsync(new byte[1])).ThrowsExactly<LzmaException>();
            else
                await Assert.That(() => dec.Read(new byte[1], 0, 1)).ThrowsExactly<LzmaException>();
            await Assert.That(source.Position).IsLessThan(100); // stream header and block header
        }
    }

    private static byte[] Le32(uint value)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        return bytes;
    }

    /// <summary>Parses "x86 delta=4 arm64=FFFFF000": filters in header order, BCJ start offsets in hex.</summary>
    private static (ulong Id, byte[] Props)[] ParseChain(string chain) => chain.Split(' ').Select(f =>
    {
        string[] parts = f.Split('=');
        ulong id = parts[0] switch
        {
            "x86" => XzConstants.FilterIdX86,
            "powerpc" => XzConstants.FilterIdPowerPc,
            "ia64" => XzConstants.FilterIdIa64,
            "arm" => XzConstants.FilterIdArm,
            "armthumb" => XzConstants.FilterIdArmThumb,
            "sparc" => XzConstants.FilterIdSparc,
            "arm64" => XzConstants.FilterIdArm64,
            "riscv" => XzConstants.FilterIdRiscV,
            "delta" => XzConstants.FilterIdDelta,
            _ => throw new ArgumentException(f),
        };
        byte[] props = new byte[parts.Length == 1 ? 0 : id == XzConstants.FilterIdDelta ? 1 : 4];
        if (id == XzConstants.FilterIdDelta)
            props[0] = (byte)(int.Parse(parts[1]) - 1);
        else if (props.Length == 4)
            BinaryPrimitives.WriteUInt32LittleEndian(props, uint.Parse(parts[1], System.Globalization.NumberStyles.HexNumber));
        return (id, props);
    }).ToArray();

    [Test]
    [Arguments("x86")]
    [Arguments("x86=FFFFFF00")] // positions wrap past 4 GiB
    [Arguments("powerpc")]
    [Arguments("ia64")]
    [Arguments("arm")]
    [Arguments("armthumb")]
    [Arguments("sparc")]
    [Arguments("arm64=FFFFF000")]
    [Arguments("riscv")]
    [Arguments("delta=1")]
    [Arguments("delta=256")]
    [Arguments("x86 delta=4")]
    [Arguments("ia64 riscv x86")]
    public async Task TinyChunks_DecodeLikeLiblzma(string chain)
    {
        SkipUnlessXzKnows(chain);
        var filters = ParseChain(chain);
        byte[] lzmaOutput = RealCode(128 * 1024);
        // The reference: each filter over the whole block in one call, as the whole-block decoder does.
        byte[] decoded = (byte[])lzmaOutput.Clone();
        for (int f = filters.Length - 1; f >= 0; f--)
            FilterFactory.Create(filters[f].Id, filters[f].Props)
                .Decode(decoded, FilterFactory.GetStartPosition(filters[f].Id, filters[f].Props));
        byte[] xz = StoredChunksXz(lzmaOutput, decoded, filters);

        await Assert.That(StreamingDecoderTests.Xz("-d", xz).AsSpan().SequenceEqual(decoded)).IsTrue();
        foreach (long threshold in new[] { 256L << 20, 1024 })
        foreach (int threads in new[] { 1, 4 })
        {
            byte[] got = await StreamingDecoderTests.Decode(xz, threads, mixSyncAsync: threads == 4, threshold);
            await Assert.That(got.AsSpan().SequenceEqual(decoded)).IsTrue().Because($"threshold={threshold} threads={threads}");
        }
    }

    [Test]
    [Arguments(1, "--x86")]
    [Arguments(4, "--delta=dist=3 --x86")]
    public async Task FilteredBlocks_EveryTruncationThrows(int threads, string filters)
    {
        byte[] xz = StreamingDecoderTests.Xz($"-T1 {filters} --lzma2=dict=16KiB --block-size=60KiB", RealCode(100_000));
        var silent = new List<int>();
        for (int len = 0; len < xz.Length; len += 7)
        {
            try
            {
                await StreamingDecoderTests.Decode(xz[..len], threads, mixSyncAsync: threads > 1, threshold: 32 * 1024);
                silent.Add(len);
            }
            catch (LzmaException)
            {
            }
        }
        await Assert.That(silent).IsEmpty();
    }

    [Test]
    [Arguments(1, "-T1 --x86")]                  // unsized blocks
    [Arguments(4, "-T2 --arm --delta=dist=2")] // sized blocks
    public async Task FilteredBlocks_EveryBitFlipIsDetectedOrHarmless(int threads, string filters)
    {
        byte[] data = RealCode(20_000);
        byte[] xz = StreamingDecoderTests.Xz($"{filters} --lzma2=dict=4KiB --block-size=8KiB --check=crc32", data);
        var bad = new List<string>();
        for (int i = 0; i < xz.Length; i++)
        {
            byte[] m = (byte[])xz.Clone();
            m[i] ^= (byte)(1 << (i % 8));
            try
            {
                if (!(await StreamingDecoderTests.Decode(m, threads, mixSyncAsync: false, threshold: 4 * 1024)).AsSpan().SequenceEqual(data))
                    bad.Add($"{i}: wrong output");
            }
            catch (LzmaException)
            {
            }
            catch (Exception e)
            {
                bad.Add($"{i}: {e.GetType().Name}");
            }
        }
        await Assert.That(bad).IsEmpty();
    }

    [Test, NotInParallel] // measures the whole process's allocations
    [Arguments(1, "-T1")]          // unsized block
    [Arguments(2, "-T1")]
    [Arguments(1, "-T2 --block-size=8MiB")] // sized block
    [Arguments(2, "-T2 --block-size=8MiB")]
    public async Task FilteredBlockAboveThreshold_IsStreamedNotBufferedWhole(int threads, string blocks)
    {
        // Noise is stored: about 8 MiB of LZMA2 data in one block.
        byte[] data = new byte[8 << 20];
        new Random(9).NextBytes(data);
        byte[] xz = StreamingDecoderTests.Xz($"{blocks} --delta=dist=2 --lzma2=preset=0", data);
        var source = new MemoryStream(xz);
        var options = new XzDecompressOptions { Threads = threads, StreamingThreshold = 1 << 20 };
        using var dec = new XzDecompressStream(source, options);

        byte[] first = new byte[1];
        // Every thread's: with threads: 2 a block may be buffered or decoded by a worker.
        long before = GC.GetTotalAllocatedBytes(precise: true);
        await Assert.That(dec.Read(first, 0, 1)).IsEqualTo(1);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        // The first byte comes out after a chunk past the threshold, not after the whole block.
        await Assert.That(source.Position).IsLessThan(3L << 20);
        await Assert.That(allocated).IsLessThan(16L << 20);

        using var rest = new MemoryStream();
        rest.Write(first);
        dec.CopyTo(rest);
        await Assert.That(rest.ToArray().AsSpan().SequenceEqual(data)).IsTrue();
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task UnsizedFilteredBlockPastMaxOutputSize_IsNotBufferedPastTheLimit(int threads)
    {
        byte[] data = new byte[8 << 20];
        new Random(5).NextBytes(data);
        byte[] xz = StreamingDecoderTests.Xz("-T1 --x86 --lzma2=preset=0", data);
        var source = new MemoryStream(xz);
        var options = new XzDecompressOptions { Threads = threads, MaxOutputSize = 256 * 1024 };

        await Assert.That(() =>
        {
            using var dec = new XzDecompressStream(source, options, leaveOpen: true);
            dec.CopyTo(Stream.Null);
        }).Throws<LzmaMemoryLimitException>();
        await Assert.That(source.Position).IsLessThan(1L << 20);
    }

    /// <summary>
    /// Pipes <paramref name="size"/> bytes of repeated machine code through
    /// `xz -T1 <paramref name="filters"/>` (one unsized block) and decodes xz's stdout
    /// as it streams. Returns the SHA-256 of what was fed and of what was decoded.
    /// </summary>
    private static async Task<(string Fed, string Decoded, long Total)> DecodeNativeFilteredSingleBlock(
        long size, string filters, int threads)
    {
        byte[] pattern = RealCode(1 << 20);
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "xz",
            Arguments = $"-T1 {filters} --lzma2=preset=1,dict=8MiB -c",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        using var fedHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var feed = Task.Run(async () =>
        {
            for (long left = size; left > 0; left -= pattern.Length)
            {
                int n = (int)Math.Min(pattern.Length, left);
                fedHash.AppendData(pattern, 0, n);
                await proc.StandardInput.BaseStream.WriteAsync(pattern.AsMemory(0, n));
                pattern[left.GetHashCode() & 0xFFFFF]++; // vary the repeats a little
            }
            proc.StandardInput.Close();
        });
        long total = 0;
        using var decodedHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            using var dec = new XzDecompressStream(proc.StandardOutput.BaseStream, threads);
            byte[] buf = new byte[1 << 20];
            int n;
            while ((n = dec.Read(buf, 0, buf.Length)) > 0)
            {
                decodedHash.AppendData(buf, 0, n);
                total += n;
            }
            await feed;
            await proc.WaitForExitAsync();
            if (proc.ExitCode != 0)
                throw new InvalidOperationException($"xz exited with {proc.ExitCode}.");
        }
        finally
        {
            // Only reached with xz running after a failure; it may still exit on its own meanwhile.
            try { proc.Kill(); } catch (InvalidOperationException) { }
            try { await feed; } catch (IOException) { }
        }
        return (Convert.ToBase64String(fedHash.GetHashAndReset()), Convert.ToBase64String(decodedHash.GetHashAndReset()), total);
    }

    // Explicit: each pipes gigabytes through xz.
    [Test, Explicit]
    [Arguments(2_200_000_000L, "--x86", 1)]
    [Arguments(2_200_000_000L, "--delta=dist=4 --x86", 4)]
    public async Task NativeFilteredSingleBlockOver2GiB_Decodes(long size, string filters, int threads)
    {
        var (fed, decoded, total) = await DecodeNativeFilteredSingleBlock(size, filters, threads);
        await Assert.That(total).IsEqualTo(size);
        await Assert.That(decoded).IsEqualTo(fed);
    }
}
