using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ImageCatalog.Formats;

/// <summary>
/// Reads TIFF/EXIF metadata from the APP1 segments of a JPEG image without third-party dependencies.
/// </summary>
/// <remarks>
/// <para>
/// The reader processes JPEG markers up to the Start of Scan (SOS) or End of Image (EOI) marker.
/// For APP1 segments beginning with the six-byte <c>Exif\0\0</c> identifier, it interprets
/// the embedded classic TIFF structure and enumerates its Image File Directories (IFDs).
/// </para>
/// <para>
/// Both TIFF byte orders (<c>II</c>, little-endian, and <c>MM</c>, big-endian) are supported.
/// IFD0, linked EXIF, GPS and interoperability directories, and next-IFD chains are followed.
/// This class does not decode JPEG pixels, interpret proprietary MakerNotes, or parse XMP/IPTC.
/// It does not modify the source data.
/// </para>
/// <para>
/// The returned tag values use the CLR types documented by <see cref="JpegExifTag.Value"/>.
/// Tag identifiers must be interpreted together with their directory name, because identifiers
/// may be reused across directories.
/// </para>
/// <para>
/// This reader is stateless and may be called concurrently on separate input streams.
/// Malformed JPEG/EXIF structures are rejected where detected; unknown TIFF field types are ignored.
/// </para>
/// </remarks>
public static class JpegExifReader
{
    /// <summary>
    /// Maximum possible APP1 payload length, excluding the JPEG segment's two-byte length field.
    /// </summary>
    private const int MaxApp1Payload = 65533;

    /// <summary>
    /// Defensive maximum number of entries accepted in a single Image File Directory.
    /// </summary>
    private const int MaxIfdEntries = 4096;

    /// <summary>
    /// Defensive maximum recursion depth when traversing linked EXIF directories.
    /// </summary>
    private const int MaxIfdDepth = 16;

    /// <summary>
    /// Opens a JPEG file and reads its TIFF/EXIF metadata.
    /// </summary>
    /// <param name="path">Path to the JPEG file to inspect.</param>
    /// <returns>
    /// A read-only interface to the collected EXIF tags, in traversal order.
    /// The collection is empty if no EXIF-bearing APP1 segment is encountered before SOS/EOI.
    /// </returns>
    /// <exception cref="ArgumentException"><paramref name="path"/> is null, empty, or whitespace.</exception>
    /// <exception cref="FileNotFoundException">The specified file does not exist.</exception>
    /// <exception cref="UnauthorizedAccessException">Access to the file is denied.</exception>
    /// <exception cref="IOException">The file cannot be read.</exception>
    /// <exception cref="InvalidDataException">The JPEG or encountered EXIF structure is invalid.</exception>
    /// <remarks>
    /// This overload owns and disposes the file stream. It delegates parsing to <see cref="Read(Stream)"/>.
    /// </remarks>
    public static IReadOnlyList<JpegExifTag> Read(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var stream = File.OpenRead(path);
        return Read(stream);
    }

    /// <summary>
    /// Reads TIFF/EXIF metadata from a JPEG stream beginning at its current position.
    /// </summary>
    /// <param name="stream">
    /// Readable stream whose next two bytes must be the JPEG Start of Image marker (<c>FF D8</c>).
    /// Seeking is not required.
    /// </param>
    /// <returns>
    /// EXIF tags extracted from supported directories in all recognized EXIF APP1 segments.
    /// An empty collection means that no such tags were found.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="stream"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="stream"/> is not readable.</exception>
    /// <exception cref="InvalidDataException">A JPEG marker, segment, or recognized EXIF block is invalid.</exception>
    /// <exception cref="EndOfStreamException">A JPEG segment ends before its declared length.</exception>
    /// <exception cref="IOException">An underlying stream read fails.</exception>
    /// <remarks>
    /// <para>
    /// The caller retains ownership of <paramref name="stream"/>. This method advances its position,
    /// does not restore it, and does not dispose it.
    /// </para>
    /// <para>
    /// JPEG scan data is intentionally not parsed. Reading stops when SOS (<c>FF DA</c>) or
    /// EOI (<c>FF D9</c>) is reached, or when the stream ends between segments.
    /// </para>
    /// </remarks>
    public static IReadOnlyList<JpegExifTag> Read(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead) throw new ArgumentException("Stream must be readable.", nameof(stream));

        // Every JPEG starts with FF D8 (SOI). Parsing is relative to the stream's current position.
        if (stream.ReadByte() != 0xFF || stream.ReadByte() != 0xD8)
            throw new InvalidDataException("Not a JPEG (missing SOI marker).");

        var result = new List<JpegExifTag>();
        while (true)
        {
            // JPEG marker prefixes are FF bytes; repeated FF fill bytes are permitted.
            int markerPrefix;
            do
            {
                markerPrefix = stream.ReadByte();
                if (markerPrefix < 0) return result;
            } while (markerPrefix != 0xFF);

            int marker;
            do
            {
                marker = stream.ReadByte();
                if (marker < 0) throw new InvalidDataException("Truncated JPEG marker.");
            } while (marker == 0xFF);

            // Stuffed FF 00 sequences belong to entropy-coded scan data, not the marker area.
            if (marker == 0x00) throw new InvalidDataException("Unexpected stuffed byte before SOS.");
            if (marker == 0xD9 || marker == 0xDA) return result; // EOI or SOS
            if (marker == 0xD8 || marker == 0x01 || marker is >= 0xD0 and <= 0xD7)
                continue; // standalone markers have no length field

            // A JPEG segment length includes its own two length bytes, in big-endian order.
            int high = stream.ReadByte();
            int low = stream.ReadByte();
            if (high < 0 || low < 0) throw new InvalidDataException("Truncated JPEG segment length.");
            int segmentLength = (high << 8) | low;
            if (segmentLength < 2) throw new InvalidDataException("Invalid JPEG segment length.");
            int payloadLength = segmentLength - 2;

            if (marker == 0xE1) // APP1: EXIF and other metadata formats can reside here.
            {
                if (payloadLength > MaxApp1Payload)
                    throw new InvalidDataException("Invalid APP1 length.");
                byte[] payload = new byte[payloadLength];
                stream.ReadExactly(payload);

                // Only the Exif\0\0 APP1 convention is handled; XMP APP1 data is skipped.
                if (payload.AsSpan().StartsWith("Exif\0\0"u8))
                    ParseExif(payload.AsSpan(6), result);
            }
            else
            {
                SkipExactly(stream, payloadLength);
            }
        }
    }

    /// <summary>
    /// Consumes an exact number of bytes from a stream without requiring seek support.
    /// </summary>
    /// <param name="stream">Readable stream to consume.</param>
    /// <param name="count">Number of bytes to consume; must be non-negative.</param>
    /// <exception cref="EndOfStreamException">Fewer than <paramref name="count"/> bytes remain.</exception>
    /// <remarks>
    /// A fixed-size stack buffer avoids allocating memory proportional to non-EXIF JPEG segments.
    /// This helper is internal to the parser and receives validated segment lengths.
    /// </remarks>
    private static void SkipExactly(Stream stream, int count)
    {
        Span<byte> buffer = stackalloc byte[4096];
        while (count > 0)
        {
            int read = stream.Read(buffer[..Math.Min(count, buffer.Length)]);
            if (read == 0) throw new EndOfStreamException("Truncated JPEG segment.");
            count -= read;
        }
    }

    /// <summary>
    /// Validates the classic TIFF header embedded in an EXIF payload and starts IFD traversal.
    /// </summary>
    /// <param name="tiff">TIFF data beginning immediately after the EXIF identifier.</param>
    /// <param name="tags">Destination collection for decoded metadata fields.</param>
    /// <exception cref="InvalidDataException">
    /// The header is incomplete, its byte order is unknown, or its TIFF identifier is not 42.
    /// </exception>
    /// <remarks>
    /// All directory offsets are relative to the first byte of <paramref name="tiff"/>,
    /// not to the beginning of the JPEG file or APP1 segment.
    /// </remarks>
    private static void ParseExif(ReadOnlySpan<byte> tiff, List<JpegExifTag> tags)
    {
        if (tiff.Length < 8) throw new InvalidDataException("Truncated TIFF header.");
        bool littleEndian = tiff[0] == (byte)'I' && tiff[1] == (byte)'I';
        if (!littleEndian && !(tiff[0] == (byte)'M' && tiff[1] == (byte)'M'))
            throw new InvalidDataException("Unknown TIFF byte order.");
        if (U16(tiff, 2, littleEndian) != 42)
            throw new InvalidDataException("Invalid classic TIFF signature.");

        // Each EXIF APP1 payload gets an independent visited-offset set.
        var visited = new HashSet<uint>();
        uint ifd0 = U32(tiff, 4, littleEndian);
        ParseIfd(tiff, ifd0, "IFD0", littleEndian, tags, visited, 0);
    }

    /// <summary>
    /// Reads a TIFF Image File Directory and recursively processes supported linked directories.
    /// </summary>
    /// <param name="tiff">Complete TIFF payload to which offsets refer.</param>
    /// <param name="offset">Byte offset of the directory relative to <paramref name="tiff"/>.</param>
    /// <param name="directory">Logical directory name attached to emitted tags.</param>
    /// <param name="littleEndian">Whether multi-byte integers use little-endian byte order.</param>
    /// <param name="result">Destination collection for parsed tags.</param>
    /// <param name="visited">Offsets already visited in this TIFF payload, used to prevent loops.</param>
    /// <param name="depth">Current recursion depth, starting at zero for IFD0.</param>
    /// <exception cref="InvalidDataException">
    /// The directory is out of range, too deeply nested, contains too many entries,
    /// or references a field outside the TIFF payload.
    /// </exception>
    /// <remarks>
    /// A directory begins with a two-byte entry count, followed by 12-byte entries and
    /// a four-byte next-directory offset. An entry stores a tag ID, a TIFF field type,
    /// an element count, and either an inline value (up to four bytes) or an offset to it.
    /// Entries with unrecognized field types are skipped.
    /// </remarks>
    private static void ParseIfd(
        ReadOnlySpan<byte> tiff, uint offset, string directory, bool littleEndian,
        List<JpegExifTag> result, HashSet<uint> visited, int depth)
    {
        if (offset == 0) return;
        if (depth >= MaxIfdDepth) throw new InvalidDataException("EXIF IFD nesting is too deep.");
        if (!visited.Add(offset)) return; // already visited: cycle or shared directory

        int pos = CheckedRange(tiff, offset, 2);
        ushort count = U16(tiff, pos, littleEndian);
        if (count > MaxIfdEntries) throw new InvalidDataException("Too many EXIF entries.");

        // Each entry is 12 bytes; allow four additional bytes for the next-IFD pointer.
        long tableEnd = (long)offset + 2 + (long)count * 12 + 4;
        if (tableEnd > tiff.Length) throw new InvalidDataException("Truncated EXIF IFD.");

        for (int i = 0; i < count; i++)
        {
            int entry = pos + 2 + i * 12;
            ushort id = U16(tiff, entry, littleEndian);
            ushort type = U16(tiff, entry + 2, littleEndian);
            uint itemCount = U32(tiff, entry + 4, littleEndian);
            int itemSize = GetTypeSize(type);
            if (itemSize == 0) continue; // unrecognized TIFF type

            long byteCount = (long)itemSize * itemCount;
            if (byteCount > int.MaxValue) throw new InvalidDataException("EXIF field is too large.");

            // Values occupying no more than four bytes are stored in the entry itself.
            // Larger values are addressed by a TIFF-relative offset in its last four bytes.
            int valueOffset = byteCount <= 4
                ? entry + 8
                : CheckedRange(tiff, U32(tiff, entry + 8, littleEndian), (int)byteCount);
            ReadOnlySpan<byte> valueBytes = tiff.Slice(valueOffset, (int)byteCount);

            object value = DecodeValue(valueBytes, type, itemCount, littleEndian);
            result.Add(new JpegExifTag(directory, id, type, itemCount, value));

            // These LONG-valued tags point to specialized subdirectories.
            if (type == 4 && itemCount == 1)
            {
                string? nestedDirectory = (directory, id) switch
                {
                    ("IFD0", 0x8769) => "Exif",   // ExifIFDPointer
                    ("IFD0", 0x8825) => "GPS",    // GPSInfoIFDPointer
                    ("Exif", 0xA005) => "Interop", // InteroperabilityIFDPointer
                    _ => null
                };
                if (nestedDirectory is not null)
                    ParseIfd(tiff, (uint)value, nestedDirectory, littleEndian,
                        result, visited, depth + 1);
            }
        }

        // The final four bytes of an IFD link to its next sibling, if any.
        uint nextIfd = U32(tiff, pos + 2 + count * 12, littleEndian);
        if (nextIfd != 0)
        {
            string nextName = directory == "IFD0" ? "IFD1" : directory + ".Next";
            ParseIfd(tiff, nextIfd, nextName, littleEndian, result, visited, depth + 1);
        }
    }

    /// <summary>
    /// Converts the byte representation of a supported TIFF field into a managed value.
    /// </summary>
    /// <param name="bytes">Field data, already extracted from its TIFF-relative location.</param>
    /// <param name="type">TIFF field type identifier (1 through 12, excluding unsupported types).</param>
    /// <param name="count">Number of items declared by the IFD entry.</param>
    /// <param name="le">Whether multi-byte values are encoded in little-endian order.</param>
    /// <returns>
    /// <para><c>ASCII</c> (2): <see cref="string"/> without trailing NUL characters.</para>
    /// <para><c>UNDEFINED</c> (7): <see cref="byte"/> array.</para>
    /// <para><c>BYTE</c> (1): <see cref="byte"/> when singular, otherwise a byte array.</para>
    /// <para><c>SBYTE</c> (6): <see cref="sbyte"/> when singular, otherwise an object array.</para>
    /// <para><c>SHORT</c> (3), <c>LONG</c> (4), <c>SSHORT</c> (8),
    /// <c>SLONG</c> (9): the corresponding signed or unsigned integer.</para>
    /// <para><c>RATIONAL</c> (5), <c>SRATIONAL</c> (10): <see cref="ExifRational"/>.</para>
    /// <para><c>FLOAT</c> (11), <c>DOUBLE</c> (12): <see cref="float"/> or <see cref="double"/>.</para>
    /// <para>Except for ASCII, BYTE and UNDEFINED, multi-item fields return an <see cref="object"/> array.</para>
    /// </returns>
    /// <exception cref="InvalidDataException">The provided type is not supported.</exception>
    /// <remarks>
    /// Rational values preserve numerator and denominator, including a zero denominator.
    /// Unknown or proprietary value encodings are not interpreted beyond their standard TIFF type.
    /// </remarks>
    private static object DecodeValue(ReadOnlySpan<byte> bytes, ushort type, uint count, bool le)
    {
        if (type == 2) // ASCII, optionally NUL terminated
            return Encoding.ASCII.GetString(bytes).TrimEnd('\0');
        if (type is 1 or 6 or 7) // BYTE, SBYTE, UNDEFINED
        {
            if (type == 7) return bytes.ToArray();
            if (type == 6) return DecodeArray(bytes, count, 1, (b, _) => unchecked((sbyte)b[0]));
            return count == 1 ? bytes[0] : bytes.ToArray();
        }

        int size = GetTypeSize(type);
        object ReadOne(ReadOnlySpan<byte> b) => type switch
        {
            3 => U16(b, 0, le),
            4 => U32(b, 0, le),
            5 => new ExifRational(U32(b, 0, le), U32(b, 4, le)),
            8 => unchecked((short)U16(b, 0, le)),
            9 => unchecked((int)U32(b, 0, le)),
            10 => new ExifRational(unchecked((int)U32(b, 0, le)), unchecked((int)U32(b, 4, le))),
            11 => BitConverter.Int32BitsToSingle(unchecked((int)U32(b, 0, le))),
            12 => BitConverter.Int64BitsToDouble(unchecked((long)U64(b, 0, le))),
            _ => throw new InvalidDataException("Unsupported TIFF type.")
        };

        if (count == 1) return ReadOne(bytes);
        var values = new object[checked((int)count)];
        for (int i = 0; i < values.Length; i++)
            values[i] = ReadOne(bytes.Slice(i * size, size));
        return values;
    }

    /// <summary>
    /// Decodes a TIFF field into one value or an array of values using an element decoder.
    /// </summary>
    /// <param name="bytes">Raw bytes containing consecutive elements.</param>
    /// <param name="count">Number of elements to decode.</param>
    /// <param name="size">Size of each element in bytes.</param>
    /// <param name="decoder">Callback receiving each element's bytes and its zero-based index.</param>
    /// <returns>A single decoded value if <paramref name="count"/> is one; otherwise an object array.</returns>
    /// <remarks>This helper is currently used for signed one-byte TIFF fields.</remarks>
    private static object DecodeArray(ReadOnlySpan<byte> bytes, uint count, int size,
        Func<byte[], int, object> decoder)
    {
        if (count == 1) return decoder(bytes.ToArray(), 0);
        var values = new object[checked((int)count)];
        for (int i = 0; i < values.Length; i++)
            values[i] = decoder(bytes.Slice(i * size, size).ToArray(), i);
        return values;
    }

    /// <summary>
    /// Returns the number of bytes occupied by one item of a classic TIFF field type.
    /// </summary>
    /// <param name="type">Numeric TIFF field type identifier.</param>
    /// <returns>The standard item width, or zero for an unrecognized type.</returns>
    private static int GetTypeSize(ushort type) => type switch
    {
        1 or 2 or 6 or 7 => 1,
        3 or 8 => 2,
        4 or 9 or 11 => 4,
        5 or 10 or 12 => 8,
        _ => 0
    };

    /// <summary>
    /// Validates a TIFF-relative byte range and converts its starting offset to an array index.
    /// </summary>
    /// <param name="data">The complete TIFF byte region.</param>
    /// <param name="offset">Unsigned offset relative to the start of that region.</param>
    /// <param name="size">Number of bytes required at the offset.</param>
    /// <returns>The checked start offset as a signed 32-bit integer.</returns>
    /// <exception cref="InvalidDataException">The requested range extends beyond the TIFF region.</exception>
    /// <remarks>
    /// The bounds check uses unsigned 64-bit arithmetic to avoid wraparound when adding
    /// an untrusted offset and size.
    /// </remarks>
    private static int CheckedRange(ReadOnlySpan<byte> data, uint offset, int size)
    {
        if (size < 0 || (ulong)offset + (ulong)size > (ulong)data.Length)
            throw new InvalidDataException("EXIF offset is outside the TIFF block.");
        return checked((int)offset);
    }

    /// <summary>Reads a 16-bit unsigned integer in the specified TIFF byte order.</summary>
    /// <param name="data">Source bytes.</param>
    /// <param name="offset">Start position within <paramref name="data"/>.</param>
    /// <param name="le"><see langword="true"/> for little-endian, otherwise big-endian.</param>
    /// <returns>The decoded unsigned integer.</returns>
    private static ushort U16(ReadOnlySpan<byte> data, int offset, bool le)
    {
        var slice = data.Slice(offset, 2);
        return le ? BinaryPrimitives.ReadUInt16LittleEndian(slice)
                  : BinaryPrimitives.ReadUInt16BigEndian(slice);
    }

    /// <summary>Reads a 32-bit unsigned integer in the specified TIFF byte order.</summary>
    /// <param name="data">Source bytes.</param>
    /// <param name="offset">Start position within <paramref name="data"/>.</param>
    /// <param name="le"><see langword="true"/> for little-endian, otherwise big-endian.</param>
    /// <returns>The decoded unsigned integer.</returns>
    private static uint U32(ReadOnlySpan<byte> data, int offset, bool le)
    {
        var slice = data.Slice(offset, 4);
        return le ? BinaryPrimitives.ReadUInt32LittleEndian(slice)
                  : BinaryPrimitives.ReadUInt32BigEndian(slice);
    }

    /// <summary>Reads a 64-bit unsigned integer in the specified TIFF byte order.</summary>
    /// <param name="data">Source bytes.</param>
    /// <param name="offset">Start position within <paramref name="data"/>.</param>
    /// <param name="le"><see langword="true"/> for little-endian, otherwise big-endian.</param>
    /// <returns>The decoded unsigned integer.</returns>
    private static ulong U64(ReadOnlySpan<byte> data, int offset, bool le)
    {
        var slice = data.Slice(offset, 8);
        return le ? BinaryPrimitives.ReadUInt64LittleEndian(slice)
                  : BinaryPrimitives.ReadUInt64BigEndian(slice);
    }
}

/// <summary>
/// Represents one decoded TIFF/EXIF field belonging to a named image file directory.
/// </summary>
/// <param name="Directory">
/// Directory containing the field, such as <c>IFD0</c>, <c>Exif</c>, <c>GPS</c>,
/// <c>Interop</c> or <c>IFD1</c>. Further linked directories may use a <c>.Next</c> suffix.
/// </param>
/// <param name="TagId">
/// Numeric field identifier within the directory. The same identifier may have different
/// meanings in different directories.
/// </param>
/// <param name="FieldType">Original classic TIFF field type identifier.</param>
/// <param name="Count">Number of elements declared in the TIFF directory entry.</param>
/// <param name="Value">
/// Decoded managed value. Depending on <paramref name="FieldType"/>, this may be a
/// <see cref="string"/>, numeric scalar, <see cref="ExifRational"/>, <see cref="byte"/> array,
/// or <see cref="object"/> array. For <c>UNDEFINED</c> fields the original field bytes are retained.
/// </param>
/// <remarks>
/// No human-readable tag-name lookup or value normalization is performed. Consumers should
/// use <paramref name="Directory"/> and <paramref name="TagId"/> together to identify a field.
/// </remarks>
public sealed record JpegExifTag(
    string Directory,
    ushort TagId,
    ushort FieldType,
    uint Count,
    object Value)
{
    public T GetValue(string name, T defaultValue = default)
    {

    }
};

/// <summary>
/// Represents a TIFF <c>RATIONAL</c> or <c>SRATIONAL</c> number as an exact fraction.
/// </summary>
/// <param name="Numerator">Signed numerator, widened to a 64-bit integer.</param>
/// <param name="Denominator">Signed denominator, widened to a 64-bit integer; may be zero.</param>
/// <remarks>
/// Keeping both components avoids precision loss during EXIF parsing. The original field
/// type determines whether the encoded 32-bit components were signed or unsigned.
/// </remarks>
public readonly record struct ExifRational(long Numerator, long Denominator)
{
    /// <summary>
    /// Gets the floating-point quotient, or <see langword="null"/> if the denominator is zero.
    /// </summary>
    public double? AsDouble => Denominator == 0 ? null : (double)Numerator / Denominator;

    /// <summary>Formats the fraction as its numerator and denominator separated by a slash.</summary>
    /// <returns>A string in the form <c>numerator/denominator</c>.</returns>
    public override string ToString() => $"{Numerator}/{Denominator}";
}
