// SPDX-License-Identifier: 0BSD

using System.Runtime.InteropServices;

namespace LzmaNet.Tests;

/// <summary>
/// Minimal P/Invoke binding to the system liblzma's MicroLZMA encoder and decoder,
/// used as the reference implementation in interop tests. The xz command-line tool
/// cannot produce or read MicroLZMA, so these tests need the library itself.
/// </summary>
/// <remarks>
/// Loaded from <c>LZMANET_LIBLZMA</c> (a full path) when set, otherwise from the
/// usual library names: Linux and Alpine CI images have <c>liblzma.so.5</c>; on
/// Windows point the variable at, for example, MSYS2's <c>liblzma-5.dll</c>.
/// </remarks>
internal static class LibLzma
{
    private const int LZMA_STREAM_END = 1;
    private const int LZMA_FINISH = 3;
    private const uint LZMA_PRESET_EXTREME = 1u << 31;

    [StructLayout(LayoutKind.Sequential)]
    private struct LzmaStream
    {
        public IntPtr NextIn;
        public nuint AvailIn;
        public ulong TotalIn;
        public IntPtr NextOut;
        public nuint AvailOut;
        public ulong TotalOut;
        public IntPtr Allocator;
        public IntPtr Internal;
        public IntPtr ReservedPtr1, ReservedPtr2, ReservedPtr3, ReservedPtr4;
        public ulong SeekPos, ReservedInt2;
        public nuint ReservedInt3, ReservedInt4;
        public int ReservedEnum1, ReservedEnum2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LzmaOptionsLzma
    {
        public uint DictSize;
        public IntPtr PresetDict;
        public uint PresetDictSize;
        public uint Lc, Lp, Pb;
        public int Mode;
        public uint NiceLen;
        public int Mf;
        public uint Depth;
        public uint ExtFlags, ExtSizeLow, ExtSizeHigh;
        public uint ReservedInt4, ReservedInt5, ReservedInt6, ReservedInt7, ReservedInt8;
        public int ReservedEnum1, ReservedEnum2, ReservedEnum3, ReservedEnum4;
        public IntPtr ReservedPtr1, ReservedPtr2;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte LzmaPresetFn(ref LzmaOptionsLzma options, uint preset);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int MicroLzmaEncoderFn(ref LzmaStream strm, ref LzmaOptionsLzma options);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int MicroLzmaDecoderFn(ref LzmaStream strm, ulong compSize, ulong uncompSize,
                                            byte uncompSizeIsExact, uint dictSize);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int CodeFn(ref LzmaStream strm, int action);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void EndFn(ref LzmaStream strm);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr VersionStringFn();

    private sealed class Api
    {
        public required LzmaPresetFn Preset;
        public required MicroLzmaEncoderFn Encoder;
        public required MicroLzmaDecoderFn Decoder;
        public required CodeFn Code;
        public required EndFn End;
        public required VersionStringFn VersionString;
    }

    private static readonly Api? s_api = Load();

    /// <summary>True when a liblzma with the MicroLZMA functions could be loaded.</summary>
    public static bool IsAvailable => s_api is not null;

    /// <summary>The loaded liblzma's version, for test diagnostics.</summary>
    public static string Version => Marshal.PtrToStringAnsi(Required.VersionString()) ?? "?";

    private static Api Required => s_api ?? throw new InvalidOperationException("liblzma is not available.");

    private static Api? Load()
    {
        string? env = Environment.GetEnvironmentVariable("LZMANET_LIBLZMA");
        string[] candidates = !string.IsNullOrEmpty(env)
            ? [env]
            : ["liblzma.so.5", "liblzma.5.dylib", "liblzma-5.dll", "liblzma.dll"];

        foreach (string name in candidates)
        {
            if (!NativeLibrary.TryLoad(name, out IntPtr handle))
                continue;
            // lzma_microlzma_* first shipped in the 5.4 stable series.
            if (!NativeLibrary.TryGetExport(handle, "lzma_microlzma_encoder", out _))
                continue;

            T Get<T>(string export) where T : Delegate
                => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(handle, export));

            return new Api
            {
                Preset = Get<LzmaPresetFn>("lzma_lzma_preset"),
                Encoder = Get<MicroLzmaEncoderFn>("lzma_microlzma_encoder"),
                Decoder = Get<MicroLzmaDecoderFn>("lzma_microlzma_decoder"),
                Code = Get<CodeFn>("lzma_code"),
                End = Get<EndFn>("lzma_end"),
                VersionString = Get<VersionStringFn>("lzma_version_string"),
            };
        }
        return null;
    }

    /// <summary>
    /// Encodes as much of <paramref name="input"/> as fits in <paramref name="outputSize"/>
    /// bytes with <c>lzma_microlzma_encoder</c>.
    /// </summary>
    /// <returns>The frame, or <see langword="null"/> if liblzma reported an error.</returns>
    public static byte[]? Encode(byte[] input, int outputSize, int preset, bool extreme,
                                 int lc, int lp, int pb, int dictSize, out int consumed)
    {
        Api api = Required;
        consumed = 0;

        var options = new LzmaOptionsLzma();
        if (api.Preset(ref options, (uint)preset | (extreme ? LZMA_PRESET_EXTREME : 0)) != 0)
            throw new ArgumentException($"liblzma rejected preset {preset}.");
        options.Lc = (uint)lc;
        options.Lp = (uint)lp;
        options.Pb = (uint)pb;
        options.DictSize = (uint)dictSize;

        var output = new byte[outputSize];
        var strm = new LzmaStream();
        if (api.Encoder(ref strm, ref options) != 0)
        {
            api.End(ref strm);
            return null;
        }

        GCHandle inHandle = GCHandle.Alloc(input, GCHandleType.Pinned);
        GCHandle outHandle = GCHandle.Alloc(output, GCHandleType.Pinned);
        try
        {
            strm.NextIn = inHandle.AddrOfPinnedObject();
            strm.AvailIn = (nuint)input.Length;
            strm.NextOut = outHandle.AddrOfPinnedObject();
            strm.AvailOut = (nuint)output.Length;
            int ret = api.Code(ref strm, LZMA_FINISH);
            if (ret != LZMA_STREAM_END)
                return null;
            consumed = (int)strm.TotalIn;
            return output.AsSpan(0, (int)strm.TotalOut).ToArray();
        }
        finally
        {
            inHandle.Free();
            outHandle.Free();
            api.End(ref strm);
        }
    }

    /// <summary>
    /// Decodes a MicroLZMA frame with <c>lzma_microlzma_decoder</c>.
    /// </summary>
    /// <returns>The decoded bytes, or <see langword="null"/> if liblzma reported an error.</returns>
    public static byte[]? Decode(byte[] frame, int uncompressedSize, bool exactSize, int dictSize)
    {
        Api api = Required;

        var output = new byte[uncompressedSize];
        var strm = new LzmaStream();
        if (api.Decoder(ref strm, (ulong)frame.Length, (ulong)uncompressedSize,
                exactSize ? (byte)1 : (byte)0, (uint)dictSize) != 0)
        {
            api.End(ref strm);
            return null;
        }

        // Pinning an empty array gives a null pointer, which liblzma rejects even
        // with nothing to read or write; use a 1-byte array instead.
        byte[] inBuf = frame.Length > 0 ? frame : new byte[1];
        byte[] outBuf = output.Length > 0 ? output : new byte[1];
        GCHandle inHandle = GCHandle.Alloc(inBuf, GCHandleType.Pinned);
        GCHandle outHandle = GCHandle.Alloc(outBuf, GCHandleType.Pinned);
        try
        {
            strm.NextIn = inHandle.AddrOfPinnedObject();
            strm.AvailIn = (nuint)frame.Length;
            strm.NextOut = outHandle.AddrOfPinnedObject();
            strm.AvailOut = (nuint)output.Length;
            int ret = api.Code(ref strm, LZMA_FINISH);
            return ret == LZMA_STREAM_END ? output : null;
        }
        finally
        {
            inHandle.Free();
            outHandle.Free();
            api.End(ref strm);
        }
    }
}

/// <summary>
/// Skips a test when liblzma (with MicroLZMA support) cannot be loaded.
/// </summary>
public class RequiresLibLzmaAttribute : SkipAttribute
{
    public RequiresLibLzmaAttribute()
        : base("liblzma with MicroLZMA support is not available (set LZMANET_LIBLZMA to its path)") { }

    public override Task<bool> ShouldSkip(TestRegisteredContext context)
        => Task.FromResult(!LibLzma.IsAvailable);
}
