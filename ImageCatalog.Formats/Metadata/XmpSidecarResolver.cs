namespace ImageCatalog.Formats.Metadata;

/// <summary>Describes existing companions and the unambiguous document selected for reading.</summary>
public sealed record XmpCompanion(string? Selected, string? Alternative = null, string? Ambiguous = null)
{
    public bool Exists => Selected is not null || Ambiguous is not null;
}

/// <summary>Resolves both XMP conventions using a snapshot of the directory.</summary>
public static class XmpSidecarResolver
{
    /// <summary>Returns the canonical companion path for an image and naming convention.</summary>
    public static string PathFor(string image, bool append) => append ? image + ".xmp" : Path.ChangeExtension(image, ".xmp");

    /// <summary>Indexes companions and rejects any stem path claimed by more than one photograph.</summary>
    public static IReadOnlyDictionary<string, XmpCompanion> Index(IEnumerable<string> images, IEnumerable<string> files, bool preferAppend)
    {
        var originals = images.ToArray();
        var existing = files.Where(path => Path.GetExtension(path).Equals(".xmp", StringComparison.OrdinalIgnoreCase))
            .GroupBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Order(StringComparer.Ordinal).ToArray(), StringComparer.OrdinalIgnoreCase);
        var claims = originals.SelectMany(image => new[] { PathFor(image, false), PathFor(image, true) }.Distinct(StringComparer.OrdinalIgnoreCase))
            .GroupBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        return originals.ToDictionary(image => image, Resolve, StringComparer.Ordinal);

        /// <summary>Selects the preferred candidate and retains evidence of conflicts.</summary>
        XmpCompanion Resolve(string image)
        {
            string? stem = Candidate(PathFor(image, false), out var stemConflict);
            string? append = Candidate(PathFor(image, true), out var appendConflict);
            string? first = preferAppend ? append : stem;
            string? second = preferAppend ? stem : append;
            return new(first ?? second, first is null ? null : second, stemConflict ?? appendConflict);
        }

        /// <summary>Finds the actual path and rejects multiple on-disk files or multiple claims.</summary>
        string? Candidate(string path, out string? conflict)
        {
            conflict = null;
            if (!existing.TryGetValue(path, out var matches)) return null;
            if (matches.Length == 1 && claims[path] == 1) return matches[0];
            conflict = matches[0];
            return null;
        }
    }
}
