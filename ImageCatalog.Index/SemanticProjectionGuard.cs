using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using ImageCatalog.Core;

namespace ImageCatalog.Index;

/// <summary>Checks that the identities of a companion are still those authorized by the catalog.</summary>
internal sealed class SemanticProjectionGuard(CatalogStore catalog)
{
    private readonly ConcurrentDictionary<string, (long Epoch, HashSet<Guid> Faces)> proofs = new();

    /// <summary>Compares a companion with one consistent catalog observation.</summary>
    /// <param name="input">The captured companion.</param>
    /// <param name="root">The storage root of the photograph.</param>
    /// <param name="source">The indexed photograph, or null when it is unknown.</param>
    /// <param name="requireComplete">Fails on a missing confirmed reference instead of reporting it for repair.</param>
    public SemanticProjectionState Inspect(ReferenceInput input, StorageRoot root, IndexedSource? source, bool requireComplete)
    {
        bool owned = input.Exported.Length > 0 && input.PublicationOwner ==
            Convert.ToHexString(SHA256.HashData(catalog.CatalogId.ToByteArray()));
        if (source == null) return owned ? throw Stale(input) : new(true, null, []);
        var current = catalog.ProjectPeople(new(source.PhotographId, root, input.Path), null)
            ?? throw new IOException("Projection SQLite indisponible.");
        if (input.Stamp != current.Stamp) throw new IOException($"Original modifié depuis l’indexation : {input.Path}");
        var retained = owned ? CheckExports(input, current) : [];
        bool complete = current.Links.Where(IsConfirmedName).All(link => IsReferenced(input, current, link));
        if (!complete && requireComplete)
            throw new InvalidDataException($"Identité ou région SQLite non synchronisée dans {input.Path}. Synchroniser les personnes avec les identifiants IPTC persistants et les régions MWG avant l’analyse.");
        return new(complete, current, retained);
    }

    /// <summary>Requires each exported association to exist unchanged in the catalog.</summary>
    /// <returns>The automatic associations that remain valid.</returns>
    private HashSet<Guid> CheckExports(ReferenceInput input, PeopleProjection current)
    {
        var links = current.Links.Where(link => IsApplicable(link) && (link.Face == null || link.Occurrence != null))
            .ToLookup(link => ($"urn:uuid:{link.Person:D}", link.Name, link.Occurrence));
        foreach (var person in input.People.Where(person => person.ManualRegions is { Length: > 0 }))
            if (!links[(person.Uri, person.Name, null)].Any(link => link.Confirmed)) throw Stale(input);
        HashSet<Guid> retained = [];
        var automatic = new Dictionary<string, List<ProjectedLink>>();
        foreach (var exported in input.Exported)
        {
            var candidates = links[(exported.PersonUri, exported.Name, exported.Occurrence)]
                .Where(link => exported.Association == null || link.Association == exported.Association).ToArray();
            if (candidates is not [var link] || HasForeignRegion(input, current, exported, link)) throw Stale(input);
            if (link.Confirmed) continue;
            if (link.Policy == null) throw Stale(input);
            if (!automatic.TryGetValue(link.Policy, out var group)) automatic.Add(link.Policy, group = []);
            group.Add(link);
            retained.Add(link.Association);
        }
        foreach (var (policy, group) in automatic)
        {
            var proven = ReadProof(input, policy, current.GroupingEpoch);
            if (group.Any(link => link.Face == null || !proven.Contains(link.Face.Value))) throw Stale(input);
        }
        return retained;
    }

    /// <summary>Detects a companion region that differs from the current detection of the same occurrence.</summary>
    private static bool HasForeignRegion(ReferenceInput input, PeopleProjection current, ExportedAssociation exported, ProjectedLink link) =>
        link.Occurrence != null && input.Faces.Any(face => face.PersonUri == exported.PersonUri &&
            face.Uri.EndsWith(":" + link.Occurrence, StringComparison.Ordinal) && !IsCurrentRegion(current, link.Occurrence, face));

    /// <summary>Requires the same inference version, occurrence and rectangle.</summary>
    private static bool IsCurrentRegion(PeopleProjection current, string? occurrence, SemanticFace face) =>
        current.Detection is { } detection && face.Uri == $"urn:imagecatalog:face:{detection.InferenceVersion:N}:{occurrence}" &&
        detection.Occurrences.Any(item => item.Id == occurrence && item.Face.Rectangle == face.Region);

    /// <summary>Evaluates the solid faces of a policy once per grouping epoch.</summary>
    private HashSet<Guid> ReadProof(ReferenceInput input, string policy, long epoch)
    {
        if (proofs.TryGetValue(policy, out var proof) && proof.Epoch == epoch) return proof.Faces;
        using var document = JsonDocument.Parse(policy);
        var settings = document.RootElement.GetProperty("Policy").Deserialize<PersonGroupingPolicy>() ?? throw Stale(input);
        proof = catalog.SolidFaces(settings, default);
        if (proof.Epoch != epoch) throw Stale(input);
        proofs[policy] = proof;
        return proof.Faces;
    }

    /// <summary>Excludes identities and faces withheld by the catalog.</summary>
    private static bool IsApplicable(ProjectedLink link) => !link.Unknown && !link.Absorbed && !link.Ignored && !link.Conflict;

    /// <summary>Selects the human links that a companion must contain.</summary>
    private static bool IsConfirmedName(ProjectedLink link) =>
        link.Confirmed && IsApplicable(link) && !string.IsNullOrWhiteSpace(link.Name);

    /// <summary>Finds the person and, for a localized link, its exact region in the companion.</summary>
    private static bool IsReferenced(ReferenceInput input, PeopleProjection current, ProjectedLink link)
    {
        string uri = $"urn:uuid:{link.Person:D}";
        if (!input.People.Any(person => person.Uri == uri && person.Name == link.Name)) return false;
        return link.Face == null || link.Occurrence != null &&
            input.Faces.Any(face => face.PersonUri == uri && IsCurrentRegion(current, link.Occurrence, face));
    }

    /// <summary>Describes an exported association that must not reach a model.</summary>
    private static InvalidDataException Stale(ReferenceInput input) =>
        new($"Association exportée devenue incompatible dans {input.Path}. Synchroniser les personnes avant de relancer l’analyse.");
}

/// <summary>Reports whether every confirmed reference is present, with the automatic links that remain valid.</summary>
internal sealed record SemanticProjectionState(bool Complete, PeopleProjection? Projection, HashSet<Guid> Retained);
