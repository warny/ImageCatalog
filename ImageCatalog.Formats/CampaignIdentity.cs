using ImageCatalog.Core;
using System.Security.Cryptography;
using System.Text.Json;

namespace ImageCatalog.Formats;

/// <summary>Holds the digests that decide whether checkpoints and published analyses can be reused.</summary>
internal sealed record CampaignIdentity(string Configuration, string Checkpoint, string SummaryKey, string RevisionKey)
{
    /// <summary>Computes the digests of the effective settings.</summary>
    /// <remarks>The anonymous property names belong to the persisted digests and must not change.</remarks>
    public static CampaignIdentity Create(IReferenceModel model, string tag, Uri endpoint, int window, string naming,
        RunSettings settings, string[] files, ConsolidationOptions consolidation, bool collective)
    {
        var reducer = consolidation.Model ?? model;
        // Preserve the serialized null PromptKey of existing default-prompt campaigns.
        string reductionKey = consolidation.Model == null ? "" :
            Digest(new { consolidation.Tag, reducer.Think, reducer.GenerationLimit, PromptKey = (string?)null });
        string summaryKey = reductionKey + (collective ? reducer.SummaryPromptKey : null);
        string revisionKey = reductionKey + reducer.RevisionPromptKey;
        string configuration = ConfigurationKey(model, tag, endpoint, window, settings);
        string key = Digest(new { configuration, files, naming, settings.ContextBatchChars });
        if (consolidation.Enabled && (summaryKey != reductionKey || revisionKey != reductionKey))
            key = Digest(new { key, summaryKey, revisionKey });
        if (reductionKey.Length != 0 || !consolidation.Enabled || consolidation.Only)
            key = Digest(new { key, reductionKey, consolidation.Enabled, consolidation.Only });
        return new(configuration, key, summaryKey, revisionKey);
    }

    /// <summary>Identifies the settings of the visual observations. Default options keep the historical digest.</summary>
    internal static string ConfigurationKey(IReferenceModel model, string tag, Uri endpoint, int window, RunSettings settings)
    {
        string configuration = Digest(new
        {
            mode = "references/6-unified/2", model.SendNames, preview = "oriented-fit-512/1", tag, endpoint = endpoint.AbsoluteUri,
            window, settings.Instruction, temperature = 0, prediction = model.GenerationLimit
        });
        if (model.ObservationPromptKey is { } prompts) configuration = Digest(new { configuration, prompts });
        if (model.Think != "false") configuration = Digest(new { configuration, model.Think });
        return configuration;
    }

    /// <summary>Hashes a canonical JSON representation.</summary>
    private static string Digest<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}
