// SPDX-License-Identifier: 0BSD

using System.Buffers.Binary;
using System.Diagnostics;

namespace LzmaNet.Tests;

/// <summary>
/// BCJ start offsets (--x86=start=N and so on) against native xz: an offset that is not a
/// multiple of the filter's instruction alignment is rejected, as liblzma does.
/// </summary>
[RequiresXz]
public class BcjStartOffsetTests
{
    private static (int ExitCode, byte[] Output) RunXz(string arguments, byte[] input)
    {
        using var proc = Process.Start(new ProcessStartInfo
        {
            FileName = "xz",
            Arguments = arguments + " -c",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        var feed = Task.Run(() =>
        {
            try { proc.StandardInput.BaseStream.Write(input); proc.StandardInput.Close(); }
            catch (IOException) { } // xz stopped reading: it rejected the input
        });
        var errors = proc.StandardError.ReadToEndAsync();
        using var output = new MemoryStream();
        proc.StandardOutput.BaseStream.CopyTo(output);
        feed.Wait();
        errors.Wait();
        proc.WaitForExit();
        return (proc.ExitCode, output.ToArray());
    }

    private static readonly byte[] Code = File.ReadAllBytes(typeof(object).Assembly.Location).AsSpan(0, 256 * 1024).ToArray();

    [Test]
    [Arguments("x86", 1)]
    [Arguments("powerpc", 4)]
    [Arguments("ia64", 16)]
    [Arguments("arm", 4)]
    [Arguments("armthumb", 2)]
    [Arguments("arm64", 4)]
    [Arguments("sparc", 4)]
    [Arguments("riscv", 2)]
    public async Task StartOffset_IsAcceptedOnlyWhereXzAcceptsIt(string filter, int alignment)
    {
        var (_, version) = RunXz("--robot --version", []);
        long xzVersion = long.Parse(System.Text.Encoding.ASCII.GetString(version).Split('\n')[0].Split('=')[1].Trim());
        Skip.When(xzVersion < (filter == "riscv" ? 50060000 : filter == "arm64" ? 50040000 : 0),
            $"xz {xzVersion} predates --{filter}.");

        const uint aligned = 16 * 1001;
        var (exitCode, xz) = RunXz($"-T1 --check=none --{filter}=start={aligned} --lzma2=preset=1", Code);
        await Assert.That(exitCode).IsEqualTo(0);

        // No check, so a valid start other than the encoder's decodes (to other bytes) without error.
        // The start offset is the 4 property bytes of the first filter (block header at 12).
        int headerSize = (xz[12] + 1) * 4;
        await Assert.That(BinaryPrimitives.ReadUInt32LittleEndian(xz.AsSpan(16))).IsEqualTo(aligned);
        foreach (uint start in new[] { aligned, aligned + 1, aligned + (uint)alignment / 2, aligned - 1 + (uint)alignment, uint.MaxValue })
        {
            byte[] patched = (byte[])xz.Clone();
            BinaryPrimitives.WriteUInt32LittleEndian(patched.AsSpan(16), start);
            LzmaNet.Check.Crc32.WriteLE(patched.AsSpan(12, headerSize - 4), patched.AsSpan(12 + headerSize - 4, 4));

            var (xzExit, xzOutput) = RunXz("-d", patched);
            bool xzAccepts = xzExit == 0;
            await Assert.That(xzAccepts).IsEqualTo(start % alignment == 0).Because($"xz -d, start {start}");
            foreach (int threads in new[] { 1, 2 })
            {
                if (xzAccepts)
                {
                    byte[] got = XzCompressor.Decompress(patched, threads);
                    await Assert.That(got.AsSpan().SequenceEqual(xzOutput)).IsTrue().Because($"start {start}, threads {threads}");
                }
                else
                {
                    await Assert.That(() => XzCompressor.Decompress(patched, threads))
                        .Throws<LzmaDataErrorException>().Because($"start {start}, threads {threads}");
                }
            }
            using var seekable = new XzSeekableStream(new MemoryStream(patched));
            if (xzAccepts)
                await Assert.That(seekable.ReadByte()).IsEqualTo(xzOutput[0]);
            else
                await Assert.That(() => seekable.ReadByte()).Throws<LzmaDataErrorException>();
        }
    }
}
