using System.Security.Cryptography;
using System.Text;

namespace ImageCatalog.Core;

/// <summary>Provides the stateless validations and dependency hashes shared by the pipeline stages.</summary>
internal static class PipelineChecks
{
    /// <summary>Validates cached results without mutating records while a checkpoint may serialize them.</summary>
    public static bool IsUsable(PhotoText? text) =>
        text is { Keywords.Length: > 0 } && text.Validate(out _, requireKeywords: false) &&
        text.Keywords.All(keyword => !string.IsNullOrWhiteSpace(keyword));

    /// <summary>Rejects an unreferenced model response that violates the business constraints.</summary>
    public static void RequireValid(PhotoText text)
    {
        if (!text.Validate(out var problem)) throw new InvalidDataException(problem);
    }

    /// <summary>Verifies that the source still has the observed size and modification date.</summary>
    public static void VerifySource(string path, SourceStamp stamp)
    {
        if (SourceStamp.Read(path) != stamp) throw new IOException($"Image modifiée : {path}");
    }

    /// <summary>Hashes a UTF-8 checkpoint dependency.</summary>
    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>Tests the identity of an existing sidecar, treating a missing file as a cache miss.</summary>
    public static async Task<bool> MatchesSidecarAsync(string path, string expected, CancellationToken token)
    {
        try
        {
            // Hash the sidecar stream without retaining a second in-memory copy.
            await using var input = File.OpenRead(path);
            return Convert.ToHexString(await SHA256.HashDataAsync(input, token)) == expected;
        }
        catch (FileNotFoundException) { return false; }
    }
}
