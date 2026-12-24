using ImageCatalog.Core;
using ImageCatalog.Formats.Metadata;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;

namespace ImageCatalog.Formats;

public sealed partial class XmpFaceCache
{
    /// <summary>Caches one bounded observation for byte-verified reuse within the campaign.</summary>
    private sealed record Observation(ReferenceInput Input, AnalysisRecord? Old, byte[]? Bytes, string Path, EditorialSource? Source = null)
    {
        public required Fields Before { get; init; }
        public bool PendingRecovery { get; init; }
    }

    /// <summary>Holds the verified people, regions and technical detection of one companion.</summary>
    private sealed record HumanContext(Publication? Ledger, SemanticPerson[] People, SemanticFace[] Faces,
        PhotoFaceDetection? Detection, int Orientation, string Visual);

    /// <summary>Observes the primary projection and optionally enriches it with cached header metadata.</summary>
    private async Task<Observation> ObserveAsync(string image, string configuration, CancellationToken token, bool inspect = false, bool manualPreview = false)
    {
        image = Path.GetFullPath(image);
        if (!IsOriginal(image) || ThumbnailProvidersConfiguration.Current.ContainsDirectory(Path.GetDirectoryName(image)!)) throw new InvalidDataException("Format non pris en charge.");
        var stamp = SourceStamp.Read(image);
        string path = ResolveForWrite(image);
        var bytes = File.Exists(path) ? await XmpSidecarWriter.ReadBytesAsync(path, token) : null;
        if (FindSnapshot(image, path, stamp, configuration, bytes) is { } saved) return saved;

        var resources = ReadPrimaryResources(bytes, path);
        if (manualPreview && bytes == null)
        {
            resources = [new XElement(Rdf + "Description")];
            Original(image, stamp).Merge(resources, resources[0], RestoreMode.Complete, []);
        }
        string? physicalTitle = Editorial(resources, "title"), physicalDescription = Editorial(resources, "description");
        var edits = ReadCorrections(resources, stamp);
        if (edits is { Regions.Length: > 0 } && !inspect) await VerifyManualRegionsAsync(image, edits, token);
        var before = new Fields(physicalTitle, physicalDescription, XmpMerge.Values(XmpMerge.Find(resources, Dublin + "subject")));
        AnalysisRecord? parsed = null;
        bool pending = false;
        if (Options is { } options) (resources, parsed, pending) = PreviewRecovery(options, image, stamp, resources, edits);

        var human = ReadHumanContext(image, path, stamp, bytes, resources, edits);
        string? title = Editorial(resources, "title"), description = Editorial(resources, "description");
        AnalysisRecord? old = null;
        string? corrected = null;
        if (GetProperty(resources, Analysis) is { } entry)
            (old, corrected) = ReadPreviousAnalysis(entry, parsed, before, human, title, description, adoptEdits: Options?.AdoptEdits == true && !inspect);
        else if (edits == null && !inspect && Options == null && (title != null || description != null)) throw new InvalidDataException("Texte éditorial externe protégé.");
        bool compatible = old != null && old.Visual == human.Visual && old.Configuration == configuration;
        EditorialSource? source = null;
        string contextual = "";
        if (Options != null)
        {
            (source, contextual) = Consolidate(image, resources, Original(image, stamp), ProtectEdits(Options, edits), old,
                title, description, human.People, before.Terms);
            compatible &= old?.Source?.ContextKey == source.ContextKey;
        }
        var input = new ReferenceInput(image, stamp, human.Visual, configuration, human.People, human.Faces, human.Detection, human.Orientation,
            compatible ? old!.Series : null, compatible ? old!.Text : null, corrected ?? EditorialKey(old, title, description),
            bytes == null ? null : Convert.ToHexString(SHA256.HashData(bytes)), contextual, source?.ContextKey ?? "")
        {
            PublicationOwner = human.Ledger?.Owner,
            Exported = ReadExportedAssociations(human.Ledger)
        };
        var observation = new Observation(input, old, bytes, path, source) { Before = before, PendingRecovery = pending };
        if (Options != null && bytes is not { Length: > 65536 } && (snapshots.Count < 512 || snapshots.ContainsKey(image)))
            snapshots[image] = observation;
        return observation;
    }

    /// <summary>Reuses an observation only for the same source, configuration and exact companion bytes.</summary>
    private Observation? FindSnapshot(string image, string path, SourceStamp stamp, string configuration, byte[]? bytes)
    {
        if (Options == null || !snapshots.TryGetValue(image, out var saved) || saved.Path != path ||
            saved.Input.Stamp != stamp || saved.Input.Configuration != configuration) return null;
        bool unchanged = bytes == null ? saved.Bytes == null : saved.Bytes != null && bytes.AsSpan().SequenceEqual(saved.Bytes);
        if (!unchanged) return null;
        if (XmpSidecarWriter.Metrics.Value is { } report) Interlocked.Increment(ref report.SnapshotHits);
        return saved;
    }

    /// <summary>Selects the RDF descriptions of the photograph and rejects an unknown analysis version.</summary>
    private static XElement[] ReadPrimaryResources(byte[]? bytes, string path)
    {
        var doc = bytes == null ? new XDocument(new XElement(Rdf + "RDF")) : XmpSidecarWriter.Parse(bytes, path);
        var resources = doc.Descendants(Rdf + "RDF").Single().Elements(Rdf + "Description")
            .Where(d => d.Attribute(Rdf + "ID") == null && d.Attribute(Rdf + "nodeID") == null &&
                (string?)d.Attribute(Rdf + "about") is null or "").ToArray();
        if (resources.SelectMany(PropertyNames).Any(n => n.LocalName == "Analysis" && n != Analysis &&
            n.NamespaceName.StartsWith("https://warny.github.io/ImageCatalog/ns/analysis/", StringComparison.Ordinal)))
            throw new InvalidDataException("Provenance d’analyse inconnue.");
        return resources;
    }

    /// <summary>Hashes the original so that manual regions are never applied to another content.</summary>
    private static async Task VerifyManualRegionsAsync(string image, Corrections edits, CancellationToken token)
    {
        await using var stream = File.OpenRead(image);
        if (Convert.ToHexString(await SHA256.HashDataAsync(stream, token)) != edits.Digest)
            throw new IOException("Contenu incompatible avec les zones manuelles.");
    }

    /// <summary>Previews the exact same recovery plan used by the final guarded publication.</summary>
    private (XElement[] Resources, AnalysisRecord? Parsed, bool Pending) PreviewRecovery(EnrichmentOptions options,
        string image, SourceStamp stamp, XElement[] resources, Corrections? edits)
    {
        if (resources.Length == 0) resources = [new XElement(Rdf + "Description")];
        var previous = GetProperty(resources, Analysis);
        AnalysisRecord? parsed = null;
        if (previous != null)
        {
            try { parsed = JsonSerializer.Deserialize<AnalysisRecord>(Literal(previous.Parent!, Analysis)!, Strict); }
            catch (JsonException ex) { throw new InvalidDataException("Provenance d’analyse invalide.", ex); }
        }
        bool protectBag = edits?.Keywords == true || previous != null && parsed?.Source?.Policy.Technical != RestoreMode.Preserve;
        bool pending = Original(image, stamp).Merge(resources, resources[0], options.Technical, [], protectBag,
            mergeTerms: edits?.Keywords != true && options.Keywords == EditorialMode.Merge,
            protectTitle: edits?.Title != null, protectDescription: edits?.Description != null);
        return (resources, parsed, pending);
    }

    /// <summary>Verifies every published identity and region before exposing them to a model.</summary>
    private static HumanContext ReadHumanContext(string image, string path, SourceStamp stamp, byte[]? bytes, XElement[] resources, Corrections? edits)
    {
        var ledger = Previous(resources);
        if (ledger != null) CheckPublishedNames(ledger, resources);
        var details = GetProperty(resources, Details);
        PublicProjection projection = new(ExternalPeople(details).Persons, ledger?.PublicV2?.Faces ?? []);
        var detection = projection.Faces.Count == 0 ? null : ReadSnapshot(image, path, stamp, null, bytes!)
            ?? throw new InvalidDataException("Détection périmée.");
        var cache = detection == null ? null : ReadPayload(GetProperty(resources, Ic + "Detection"))!;
        int orientation = (int?)cache?.Attribute("orientation") ?? (edits is { Regions.Length: > 0 } ? edits.Orientation : 0);
        var regions = GetProperty(resources, Mwg + "Regions");
        var index = regions == null ? [] : Resource(regions).Elements(Mwg + "RegionList").Elements(Rdf + "Bag")
            .Elements(Rdf + "li").Where(e => OccurrenceId(e) != null).ToDictionary(e => OccurrenceId(e)!);
        if (ledger != null) CheckDetails(ledger, details, index);
        if (projection.Persons.Count > 128 || projection.Faces.Count > 256)
            throw new InvalidDataException("Contexte humain trop volumineux.");
        var people = projection.Persons.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new SemanticPerson(p.Key, p.Value)).ToArray();
        if (edits != null) AttachManualRegions(people, edits);
        var faces = projection.Faces.OrderBy(p => p.Key, StringComparer.Ordinal).Select(pair =>
        {
            var item = index[pair.Key];
            if (Literal(Resource(item), Mwg + "Name") != ledger!.Regions[pair.Key] ||
                CheckGeometry(cache, regions!, item, ledger, pair.Key) || detection!.InferenceVersion == null)
                throw new InvalidDataException("Région historique ou modifiée.");
            return new SemanticFace($"urn:imagecatalog:face:{detection.InferenceVersion:N}:{pair.Key}", pair.Value,
                detection.Occurrences.Single(o => o.Id == pair.Key).Face.Rectangle);
        }).ToArray();
        // The property names below belong to the persisted digest.
        string visual = Fingerprint(new { stamp, width = detection?.Width, height = detection?.Height, orientation, ids = people.Select(p => p.Uri), faces });
        if (edits is { Regions.Length: > 0 }) visual = Fingerprint(new { visual, edits.Regions });
        return new(ledger, people, faces, detection, orientation, visual);
    }

    /// <summary>Requires each owned name exactly once in the IPTC list.</summary>
    private static void CheckPublishedNames(Publication ledger, XElement[] resources)
    {
        var names = GetProperty(resources, People)?.Elements(Rdf + "Bag").Elements(Rdf + "li").ToArray() ?? [];
        if (ledger.Names.Any(name => names.Count(e => !e.HasElements && e.Value == name) != 1))
            throw new InvalidDataException("PersonInImage modifié extérieurement.");
    }

    /// <summary>Associates the manual rectangles with the people they designate.</summary>
    private static void AttachManualRegions(SemanticPerson[] people, Corrections edits)
    {
        foreach (var group in edits.Regions.Where(r => r.Person != null).GroupBy(r => r.Person))
        {
            int person = Array.FindIndex(people, p => p.Uri == group.Key);
            if (person < 0) throw new InvalidDataException("Association de zone obsolète.");
            people[person] = people[person] with { ManualRegions = group.Select(r => r.Bounds).ToArray() };
        }
    }

    /// <summary>Reads the sealed analysis, or adopts explicit text edits when the campaign allows it.</summary>
    /// <returns>The analysis and, for adopted edits, a key binding the new literals.</returns>
    private static (AnalysisRecord Record, string? Corrected) ReadPreviousAnalysis(XElement entry, AnalysisRecord? parsed, Fields physical,
        HumanContext human, string? title, string? description, bool adoptEdits)
    {
        try { return (ReadAnalysis(entry, physical.Title, physical.Description, parsed), null); }
        catch (InvalidDataException) when (adoptEdits)
        {
            // Verify the private record against the previous rendering before accepting any new literals.
            var candidate = JsonSerializer.Deserialize<AnalysisRecord>(entry.Value, Strict);
            if (candidate?.Source is not { } previous || candidate.Visual != human.Visual) throw;
            var prior = Render(candidate, new PersonReferences(1, 1, human.People, human.Faces));
            var valid = ReadAnalysis(entry, prior.Title, prior.Description);
            return (valid with
            {
                Source = previous with
                {
                    Title = prior.Title == title ? previous.Title : title,
                    Description = prior.Description == description ? previous.Description : description
                }
            }, Fingerprint(new { valid, title, description }));
        }
    }

    /// <summary>Preserves manual fields unless their replacement was explicitly requested.</summary>
    private static EnrichmentOptions ProtectEdits(EnrichmentOptions options, Corrections? edits)
    {
        if (edits == null) return options;
        /// <summary>Protects one edited field.</summary>
        static EditorialMode Protect(bool edited, EditorialMode mode) =>
            edited && mode != EditorialMode.Replace ? EditorialMode.Preserve : mode;
        return options with
        {
            Title = Protect(edits.Title != null, options.Title),
            Description = Protect(edits.Description != null, options.Description),
            Keywords = Protect(edits.Keywords, options.Keywords)
        };
    }

    /// <summary>Identifies the observed editorial state, or null when there is no text.</summary>
    private static string? EditorialKey(AnalysisRecord? old, string? title, string? description) =>
        old != null ? Fingerprint(old with { Published = "" }) :
        title == null && description == null ? null : Fingerprint(new { title, description });

    /// <summary>Lists the associations published by a catalog, using the public projection when private links are absent.</summary>
    private static ExportedAssociation[] ReadExportedAssociations(Publication? ledger)
    {
        if (ledger?.Links is { } links)
            return links.Select(l => new ExportedAssociation($"urn:uuid:{l.Person:D}", l.Name, l.Occurrence, l.Association)).ToArray();
        if (ledger?.PublicV2 is not { } owned) return [];
        return owned.Faces.Select(f => new ExportedAssociation(f.Value, owned.Persons[f.Value], f.Key, null))
            .Concat(owned.Persons.Where(p => !owned.Faces.ContainsValue(p.Key)).Select(p => new ExportedAssociation(p.Key, p.Value, null, null))).ToArray();
    }
}
