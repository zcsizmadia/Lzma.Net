// SPDX-License-Identifier: 0BSD

using LzmaNet.Lzma;

namespace LzmaNet;

/// <summary>
/// Encoder settings for <see cref="MicroLzmaEncoder"/> and <see cref="MicroLzma.Encode"/>.
/// </summary>
/// <remarks>
/// The defaults match EROFS: lc/lp/pb 3/0/2 and an 8 MB dictionary (EROFS's
/// <c>Z_EROFS_LZMA_MAX_DICT_SIZE</c>). The dictionary size is not stored in a
/// MicroLZMA frame: record it alongside the frame, as EROFS does, and pass it to
/// <see cref="MicroLzma.Decode"/>.
/// </remarks>
public sealed class MicroLzmaOptions
{
    /// <summary>
    /// Compression preset (0-9), the same scale as xz and liblzma: it selects the
    /// match finder and parser. Default is 6. Unlike in <see cref="XzCompressOptions"/>,
    /// the preset does not choose the dictionary size; <see cref="DictionarySize"/> does.
    /// </summary>
    public int Preset { get; set; } = 6;

    /// <summary>
    /// When <c>true</c>, uses more CPU time to find better matches, like
    /// <c>xz -e</c> / liblzma's <c>LZMA_PRESET_EXTREME</c>. erofs-utils' level 109
    /// is <see cref="Preset"/> 9 with this set. Default is <c>false</c>.
    /// </summary>
    public bool Extreme { get; set; }

    /// <summary>Number of literal context bits (0-4). Default is 3.</summary>
    public int Lc { get; set; } = 3;

    /// <summary>Number of literal position bits (0-4). <see cref="Lc"/> + <see cref="Lp"/>
    /// must be at most 4. Default is 0.</summary>
    public int Lp { get; set; }

    /// <summary>Number of position bits (0-4). Default is 2.</summary>
    public int Pb { get; set; } = 2;

    /// <summary>
    /// Dictionary size in bytes, 4 KB to 512 MB. Default is 8 MB. Matches never
    /// reach further back than this, so a decoder given the same size accepts the
    /// frame. EROFS limits it to 8 MB.
    /// </summary>
    /// <remarks>
    /// Each encode call resets the match finder, whose tables grow with the
    /// dictionary, as liblzma's do. For small frames such as 4 KB EROFS pclusters,
    /// a dictionary not much larger than the input you pass keeps that cheap.
    /// </remarks>
    public int DictionarySize { get; set; } = 1 << 23;

    /// <summary>
    /// Checks that every setting is in range.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">A setting is out of range.</exception>
    public void Validate()
    {
        if (Preset < 0 || Preset > 9)
            throw new ArgumentOutOfRangeException(nameof(Preset), "Preset must be 0-9.");
        if (Lc < 0 || Lc > 4)
            throw new ArgumentOutOfRangeException(nameof(Lc), "Lc must be 0-4.");
        if (Lp < 0 || Lp > 4)
            throw new ArgumentOutOfRangeException(nameof(Lp), "Lp must be 0-4.");
        if (Lc + Lp > 4)
            throw new ArgumentOutOfRangeException(nameof(Lp), "Lc + Lp must be at most 4.");
        if (Pb < 0 || Pb > 4)
            throw new ArgumentOutOfRangeException(nameof(Pb), "Pb must be 0-4.");
        if (DictionarySize < 4096)
            throw new ArgumentOutOfRangeException(nameof(DictionarySize), "Dictionary size must be at least 4 KB.");
        if (DictionarySize > XzCompressOptions.MaxDictionarySize)
            throw new ArgumentOutOfRangeException(nameof(DictionarySize),
                $"Dictionary size must be at most {XzCompressOptions.MaxDictionarySize} bytes (512 MB).");
    }

    /// <summary>The encoder properties these options select.</summary>
    internal LzmaEncoderProperties ToEncoderProperties()
    {
        var props = LzmaEncoderProperties.FromPreset(Preset, Extreme);
        props.Lc = Lc;
        props.Lp = Lp;
        props.Pb = Pb;
        props.DictionarySize = DictionarySize;
        return props;
    }
}
