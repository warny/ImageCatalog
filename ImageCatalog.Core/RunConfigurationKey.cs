using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ImageCatalog.Core;

/// <summary>Preserves the version-one checkpoint identity across catalog entry points.</summary>
public static class RunConfigurationKey
{
    /// <summary>Builds the key using the original CLI field names and JSON order.</summary>
    public static string Create(string directory, string model, Uri url, string instruction,
        int contextBatchChars, int contextWindow, string naming, string includeExtensions,
        string excludeExtensions = "", string includePattern = "*", string excludePattern = "", bool recursive = false)
    {
        var keyData = JsonSerializer.Serialize(new
        {
            Version = 1, Directory = Path.GetFullPath(directory), Model = model, Url = url.AbsoluteUri,
            Instruction = instruction, ContextBatchChars = contextBatchChars, ContextWindow = contextWindow,
            Naming = naming, IncludeExtensions = includeExtensions, ExcludeExtensions = excludeExtensions,
            IncludePattern = includePattern, ExcludePattern = excludePattern, Recursive = recursive
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(keyData)));
    }
}
