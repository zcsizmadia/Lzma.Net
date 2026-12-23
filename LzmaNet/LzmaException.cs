// SPDX-License-Identifier: 0BSD

namespace LzmaNet;

/// <summary>
/// Represents errors that occur during LZMA/XZ compression or decompression.
/// </summary>
/// <remarks>
/// Thrown as itself for valid input this implementation cannot handle: a block whose
/// dictionary is too large for the streaming window; a .lzma payload, output or
/// compression input (<see cref="LzmaAloneCompressStream.MaxInputSize"/>), or an
/// <see cref="XzCompressor.Decompress(ReadOnlySpan{byte})"/> result, that does not fit
/// in one array; or an unsupported filter
/// or filter option.
/// Raising <see cref="XzDecompressOptions.MaxOutputSize"/> does not help there.
/// Exceeding that configured limit throws <see cref="LzmaMemoryLimitException"/> instead.
/// </remarks>
public class LzmaException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="LzmaException"/> class.
    /// </summary>
    public LzmaException() { }

    /// <summary>
    /// Initializes a new instance of the <see cref="LzmaException"/> class with a specified error message.
    /// </summary>
    /// <param name="message">The message that describes the error.</param>
    public LzmaException(string message) : base(message) { }

    /// <summary>
    /// Initializes a new instance of the <see cref="LzmaException"/> class with a specified error message
    /// and a reference to the inner exception that is the cause of this exception.
    /// </summary>
    /// <param name="message">The message that describes the error.</param>
    /// <param name="innerException">The exception that is the cause of the current exception.</param>
    public LzmaException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>
/// The exception that is thrown when compressed data is corrupt or truncated.
/// </summary>
public class LzmaDataErrorException : LzmaException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="LzmaDataErrorException"/> class.
    /// </summary>
    public LzmaDataErrorException() : base("Compressed data is corrupt.") { }

    /// <summary>
    /// Initializes a new instance of the <see cref="LzmaDataErrorException"/> class with a specified error message.
    /// </summary>
    /// <param name="message">The message that describes the error.</param>
    public LzmaDataErrorException(string message) : base(message) { }
}

/// <summary>
/// The exception that is thrown when decompression would exceed the configured
/// output size limit (see <see cref="XzDecompressOptions.MaxOutputSize"/>).
/// This typically indicates a decompression bomb or a corrupt size field.
/// </summary>
/// <remarks>
/// Thrown only for that configured limit, never for a fixed one such as a size this
/// implementation cannot buffer (that is <see cref="LzmaException"/>), so a caller can
/// raise <see cref="XzDecompressOptions.MaxOutputSize"/> and retry without looping on a
/// limit that cannot move.
/// </remarks>
public class LzmaMemoryLimitException : LzmaException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="LzmaMemoryLimitException"/> class.
    /// </summary>
    public LzmaMemoryLimitException() : base("Decompressed output would exceed the configured memory limit.") { }

    /// <summary>
    /// Initializes a new instance of the <see cref="LzmaMemoryLimitException"/> class with a specified error message.
    /// </summary>
    /// <param name="message">The message that describes the error.</param>
    public LzmaMemoryLimitException(string message) : base(message) { }
}

/// <summary>
/// The exception that is thrown when the input data format is not recognized.
/// </summary>
public class LzmaFormatException : LzmaException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="LzmaFormatException"/> class.
    /// </summary>
    public LzmaFormatException() : base("Input format not recognized.") { }

    /// <summary>
    /// Initializes a new instance of the <see cref="LzmaFormatException"/> class with a specified error message.
    /// </summary>
    /// <param name="message">The message that describes the error.</param>
    public LzmaFormatException(string message) : base(message) { }
}
