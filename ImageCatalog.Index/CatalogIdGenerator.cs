using System.Security.Cryptography;

namespace ImageCatalog.Index;

/// <summary>Creates network-order UUIDv7 identifiers bound to a permanent 24-bit catalog prefix.</summary>
public sealed class CatalogIdGenerator
{
    public const int MaximumPrefix = 0xffffff;
    public int Prefix { get; }

    /// <summary>Validates and captures one catalog's prefix.</summary>
    public CatalogIdGenerator(int prefix)
    {
        if (prefix is < 0 or > MaximumPrefix) throw new ArgumentOutOfRangeException(nameof(prefix));
        Prefix = prefix;
    }

    /// <summary>Generates an identifier while retaining version, variant, timestamp and all other random bits.</summary>
    public Guid Next() => Apply(Guid.CreateVersion7());

    /// <summary>Replaces bits 66 through 89 in the network representation.</summary>
    internal Guid Apply(Guid value)
    {
        Span<byte> bytes = stackalloc byte[16];
        value.TryWriteBytes(bytes, bigEndian: true, out _);
        bytes[8] = (byte)((bytes[8] & 0xc0) | (Prefix >> 18));
        bytes[9] = (byte)(Prefix >> 10);
        bytes[10] = (byte)(Prefix >> 2);
        bytes[11] = (byte)((bytes[11] & 0x3f) | ((Prefix & 3) << 6));
        return new(bytes, bigEndian: true);
    }

    /// <summary>Seeds a new catalog from a cryptographically random 24-bit value.</summary>
    internal static CatalogIdGenerator Random() => new(RandomNumberGenerator.GetInt32(MaximumPrefix + 1));

    /// <summary>Derives the same prefix for independent copies of any historical catalog.</summary>
    internal static int HistoricalPrefix(Guid catalogId)
    {
        // SHA-256 over this versioned ASCII domain, then the catalog UUID in network order.
        ReadOnlySpan<byte> domain = "ImageCatalog/catalog-prefix/v1\0"u8;
        Span<byte> input = stackalloc byte[domain.Length + 16];
        domain.CopyTo(input);
        catalogId.TryWriteBytes(input[domain.Length..], bigEndian: true, out _);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(input, hash);
        return (hash[0] << 16) | (hash[1] << 8) | hash[2];
    }
}
