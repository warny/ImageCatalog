using ImageCatalog.Wpf.Features.DirectoryNavigation.Network;

namespace ImageCatalog.Wpf.Features.DirectoryNavigation.Autocomplete;

/// <summary>Contains the displayed name and the path used for completion.</summary>
public sealed record DirectorySuggestion(string Name, string Path, bool IsServer = false);

/// <summary>Returns immediate completion candidates without changing the selected directory.</summary>
public interface IDirectorySuggestionProvider
{
    /// <summary>Retrieves a bounded set of candidates for the current text.</summary>
    Task<IReadOnlyList<DirectorySuggestion>> SuggestAsync(string text, CancellationToken token);
}

/// <summary>Completes paths from immediate directories, known computers, and visible shares.</summary>
public sealed class DirectorySuggestionProvider(IDirectoryBrowser browser, NetworkLocations network, int limit = 30)
    : IDirectorySuggestionProvider
{
    /// <summary>Checks whether the text completes a server name without any share lookup.</summary>
    public static bool IsServerPrefix(string text) => UncPath.TryParse(text, out var unc) &&
        unc.Share is null && (text.LastIndexOfAny(['\\', '/']) < 2 || text.Length == 2);

    /// <inheritdoc />
    public async Task<IReadOnlyList<DirectorySuggestion>> SuggestAsync(string text, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        int separator = text.LastIndexOfAny(['\\', '/']);
        var prefix = text[(separator + 1)..];
        IEnumerable<DirectorySuggestion> candidates;
        if (UncPath.TryParse(text, out var unc))
        {
            if (IsServerPrefix(text))
                candidates = network.Computers().Select(computer => new DirectorySuggestion(
                    computer.Name, @"\\" + computer.Name, IsServer: true));
            else if (unc.Share is null || (unc.Directories.Count == 0 && separator < unc.ServerPath.Length + 1))
            {
                var shares = await network.SharesAsync(unc.Server, refresh: false, token).ConfigureAwait(false);
                candidates = shares.Select(name => new DirectorySuggestion(name, unc.ServerPath + "\\" + name));
            }
            else candidates = await DirectoriesAsync(text[..(separator + 1)], token).ConfigureAwait(false);
        }
        else
        {
            if (text.StartsWith(@"\\", StringComparison.Ordinal)) return [];
            candidates = separator < 0
                ? (await browser.RootsAsync().ConfigureAwait(false)).Select(path => new DirectorySuggestion(path.TrimEnd('\\', '/'), path))
                : await DirectoriesAsync(text[..(separator + 1)], token).ConfigureAwait(false);
        }

        token.ThrowIfCancellationRequested();
        return candidates.Where(candidate => candidate.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .OrderBy(candidate => candidate.Name, StringComparer.OrdinalIgnoreCase).Take(int.Max(0, limit)).ToArray();
    }

    /// <summary>Projects immediate child directories onto completion candidates.</summary>
    private async Task<IEnumerable<DirectorySuggestion>> DirectoriesAsync(string parent, CancellationToken token)
    {
        var paths = await browser.ChildrenAsync(parent, token).ConfigureAwait(false);
        return paths.Select(path => new DirectorySuggestion(UncPath.Leaf(path), path));
    }
}
