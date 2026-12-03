using System.Buffers.Binary;

namespace ImageCatalog.Formats;

/// <summary>Reads EXIF display orientation without decoding the image pixels.</summary>
public static class PhotoOrientation
{
    /// <summary>Reads orientation from a JPEG or PNG metadata stream and restores its starting position.</summary>
    public static int Read(Stream input, string extension)
    {
        long initial = input.Position;
        try
        {
            var tags = extension.ToLowerInvariant() switch
            {
                ".jpg" or ".jpeg" => JpegExifReader.Read(input),
                ".png" => ReadPng(input),
                _ => []
            };
            var orientation = tags.FirstOrDefault(tag => tag.Directory == "IFD0" && tag.TagId == 0x0112);
            return orientation?.Value is ushort value and >= 1 and <= 8 ? value : 1;
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            // Invalid metadata alone does not prevent the codec from displaying the image.
            return 1;
        }
        finally { input.Position = initial; }
    }

    /// <summary>Reads the PNG eXIf chunk by skipping pixel chunks and decoding only the bounded TIFF payload.</summary>
    internal static IReadOnlyList<JpegExifTag> ReadPng(Stream input)
    {
        Span<byte> header = stackalloc byte[8];
        input.ReadExactly(header);
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (!header.SequenceEqual(signature)) return [];

        while (input.Length - input.Position >= 12)
        {
            input.ReadExactly(header);
            uint length = BinaryPrimitives.ReadUInt32BigEndian(header);
            long remaining = input.Length - input.Position - sizeof(uint);
            if (length > remaining || header[4..].SequenceEqual("IEND"u8)) return [];
            if (header[4..].SequenceEqual("eXIf"u8))
            {
                if (length > 1024 * 1024) return [];
                var tiff = new byte[length];
                input.ReadExactly(tiff);
                List<JpegExifTag> tags = [];
                JpegExifReader.ParseExif(tiff, tags);
                return tags;
            }

            // Advance over the chunk payload and its four-byte CRC. The image codec validates the PNG.
            input.Seek((long)length + sizeof(uint), SeekOrigin.Current);
        }
        return [];
    }
}
