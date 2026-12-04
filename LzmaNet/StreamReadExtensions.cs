// SPDX-License-Identifier: 0BSD

using LzmaNet.Compatibility;

namespace LzmaNet;

/// <summary>
/// Stream reading helpers shared by the format readers.
/// </summary>
internal static class StreamReadExtensions
{
    /// <summary>
    /// Fills <paramref name="buffer"/> completely, treating a short read as
    /// truncated input.
    /// </summary>
    /// <remarks>
    /// The framework's own <c>Stream.ReadExactly</c> does the same job but reports
    /// truncation as <see cref="EndOfStreamException"/>; every caller here needs
    /// it surfaced as <see cref="LzmaDataErrorException"/> so a truncated
    /// container is indistinguishable from any other corrupt input.
    /// </remarks>
    /// <param name="stream">The stream to read from.</param>
    /// <param name="buffer">The buffer to fill.</param>
    /// <param name="truncatedMessage">Message for the truncation exception.</param>
    /// <exception cref="LzmaDataErrorException">The stream ended early.</exception>
    public static void ReadExact(this Stream stream, Span<byte> buffer, string truncatedMessage)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = stream.Read(buffer[offset..]);
            if (read == 0)
                throw new LzmaDataErrorException(truncatedMessage);
            offset += read;
        }
    }

    /// <inheritdoc cref="ReadExact(Stream, Span{byte}, string)"/>
    public static async ValueTask ReadExactAsync(this Stream stream, Memory<byte> buffer,
        string truncatedMessage, CancellationToken cancellationToken)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer[offset..], cancellationToken).ConfigureAwait(false);
            if (read == 0)
                throw new LzmaDataErrorException(truncatedMessage);
            offset += read;
        }
    }

    /// <summary>
    /// Copies the rest of <paramref name="stream"/> into <paramref name="destination"/>,
    /// throwing <see cref="LzmaException"/> rather than growing it past Array.MaxLength,
    /// where a <see cref="MemoryStream"/> fails with "Stream was too long": an
    /// <see cref="IOException"/> that reads as a storage failure.
    /// </summary>
    public static void CopyToMemory(this Stream stream, MemoryStream destination, string tooLargeMessage)
    {
        byte[] chunk = new byte[81920];
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            EnsureFits(destination, read, tooLargeMessage);
            destination.Write(chunk, 0, read);
        }
    }

    /// <inheritdoc cref="CopyToMemory(Stream, MemoryStream, string)"/>
    public static async ValueTask CopyToMemoryAsync(this Stream stream, MemoryStream destination,
        string tooLargeMessage, CancellationToken cancellationToken)
    {
        byte[] chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
        {
            EnsureFits(destination, read, tooLargeMessage);
            destination.Write(chunk, 0, read);
        }
    }

    private static void EnsureFits(MemoryStream destination, int count, string tooLargeMessage)
    {
        if (destination.Length + count > Portable.ArrayMaxLength)
            throw new LzmaException(tooLargeMessage);
    }
}
