using ImageCatalog.Core;
using ImageCatalog.Formats;

namespace ImageCatalog.Index;

/// <summary>A selectable identity, optionally allocated but not yet stored.</summary>
public sealed record EditPerson(string Uri, string Name, string[] Aliases, Guid? Id, bool Pending = false, byte[]? Portrait = null)
{
    public string Detail => string.Join(" · ", Aliases.Where(a => a != Name).Distinct());

    /// <summary>Matches every query token against the recorded designations.</summary>
    public bool Matches(string query)
    {
        var key = EditorialText.SearchKey(string.Join(" ", Aliases.Prepend(Name)));
        return EditorialText.SearchKey(query).Split(' ', StringSplitOptions.RemoveEmptyEntries).All(t => key.Contains(t, StringComparison.Ordinal));
    }
}

/// <summary>One editable overlay; only detector-backed boxes carry an occurrence key.</summary>
public sealed record EditZone(Guid Id, FaceRectangle Bounds, string? Person, string? Occurrence = null, bool Locked = false);

/// <summary>Tracks a single in-memory photo draft without opening a long-lived SQL transaction.</summary>
public sealed class PhotoEditSession
{
    internal CatalogStore Store { get; }
    internal PeopleProjection Projection { get; }
    internal string Hash { get; }
    internal bool Append { get; }
    internal Dictionary<string, EditPerson> Directory { get; } = [];
    internal HashSet<string> Whole { get; } = [];
    internal List<EditZone> Boxes { get; } = [];
    private readonly HashSet<string> initialWhole;
    private readonly EditZone[] initialBoxes;
    private readonly HashSet<string> external;
    public ManualSnapshot Snapshot { get; }
    public string Title { get; set; }
    public string Description { get; set; }
    public string Keywords { get; set; }
    public IReadOnlyList<EditZone> Zones => Boxes;
    public IEnumerable<EditPerson> People => Directory.Values.Where(p => Associated(p.Uri));
    internal string? PublicationHash { get; set; }
    public bool Published { get; internal set; }
    public bool Completed { get; internal set; }

    /// <summary>Builds the draft from verified public identities and current eligible catalog links.</summary>
    internal PhotoEditSession(CatalogStore store, PeopleProjection projection, ManualSnapshot snapshot, string hash,
        bool append, EditPerson[] people, EditZone[] detected)
    {
        (Store, Projection, Snapshot, Hash, Append) = (store, projection, snapshot, hash, append);
        Title = snapshot.Title;
        Description = snapshot.Description;
        Keywords = string.Join("\n", snapshot.Keywords);
        foreach (var person in people) Directory.Add(person.Uri, person);
        external = snapshot.People.Select(p => p.Uri).Except(snapshot.Owned).ToHashSet();
        foreach (var person in snapshot.People)
            if (external.Contains(person.Uri)) Directory.TryAdd(person.Uri, new(person.Uri, person.Name, [], null));
        foreach (var link in projection.Links.Where(Eligible).Where(l => l.Face == null))
        {
            string uri = UriFor(link.Person);
            if (!snapshot.RegionOnly.Contains(uri)) Whole.Add(uri);
        }
        Boxes.AddRange(detected);
        Boxes.AddRange(snapshot.Regions.Select(r => new EditZone(r.Id, r.Bounds, r.Person)));
        initialWhole = [.. Whole];
        initialBoxes = [.. Boxes];
    }

    /// <summary>Retains previously exported solid decisions and admits new confirmed links.</summary>
    internal static bool Eligible(ProjectedLink link) => (link.Confirmed || link.ValidSolid) && !link.Ignored && !link.Unknown &&
        !link.Absorbed && !link.Conflict && !string.IsNullOrWhiteSpace(link.Name);

    /// <summary>Uses the existing IPTC UUID scheme.</summary>
    internal static string UriFor(Guid id) => $"urn:uuid:{id:D}";

    /// <summary>Includes imported and staged links immediately.</summary>
    public bool Associated(string uri) => Whole.Contains(uri) || external.Contains(uri) || Boxes.Any(b => b.Person == uri);

    /// <summary>Returns the current primary name without resolving by spelling.</summary>
    public string Name(string? uri) => uri == null ? "Anonyme" : Directory.GetValueOrDefault(uri)?.Name ?? "Identité à vérifier";

    /// <summary>Reserves an ID without writing to the catalog.</summary>
    public EditPerson Create(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Guid id = Store.ReservePerson();
        var person = new EditPerson(UriFor(id), name.Trim(), [], id, true);
        Directory.Add(person.Uri, person);
        return person;
    }

    /// <summary>Stages an independent whole-photo presence.</summary>
    public void Associate(EditPerson person)
    {
        Directory.TryAdd(person.Uri, person);
        if (person.Id != null) Whole.Add(person.Uri);
    }

    /// <summary>Creates a pointer, adding a whole-photo link only when necessary.</summary>
    public EditorialPart Mention(EditPerson person)
    {
        if (!Associated(person.Uri)) Associate(person);
        return new(Name(person.Uri), person.Uri);
    }

    /// <summary>Removes only the independent association, never the underlying identity.</summary>
    public bool RemoveWhole(string uri) => Whole.Remove(uri);

    /// <summary>Creates an anonymous, normalized box with a stable identity.</summary>
    public Guid AddZone(FaceRectangle bounds)
    {
        var id = Guid.NewGuid();
        Boxes.Add(new(id, bounds, null));
        return id;
    }

    /// <summary>Rejects any attempt to edit automatic geometry.</summary>
    public void Move(Guid id, FaceRectangle? bounds)
    {
        int i = Boxes.FindIndex(z => z.Id == id);
        if (i < 0 || Boxes[i].Occurrence != null) throw new InvalidOperationException("Géométrie automatique protégée.");
        if (bounds == null) Boxes.RemoveAt(i);
        else Boxes[i] = Boxes[i] with { Bounds = bounds };
    }

    /// <summary>Changes identity without touching geometry or deleting a person.</summary>
    public void Identify(Guid id, EditPerson? person)
    {
        int i = Boxes.FindIndex(z => z.Id == id);
        if (i < 0 || Boxes[i].Locked) throw new InvalidOperationException("Région ignorée ou à vérifier dans Personnes.");
        if (person != null)
        {
            if (person.Id == null) throw new InvalidOperationException("Choisissez une personne du catalogue pour identifier une zone.");
            Directory.TryAdd(person.Uri, person);
        }
        Boxes[i] = Boxes[i] with { Person = person?.Uri };
    }

    /// <summary>Includes locally staged people in both bounded search scopes.</summary>
    public async Task<EditPerson[]> SearchAsync(string query, bool global, CancellationToken token)
    {
        var local = Directory.Values.Where(p => (Associated(p.Uri) || global && p.Pending) && p.Matches(query)).ToArray();
        if (!global) return local;
        var found = await Task.Run(() => Store.FindEditPeople(query, token), token);
        token.ThrowIfCancellationRequested();
        return local.Concat(found).DistinctBy(p => p.Uri).Take(60).ToArray();
    }

    /// <summary>Reconstructs the original pointer segments without inferring names.</summary>
    public EditorialPart[] Parts(string template)
    {
        var people = Snapshot.People.Select(p => p with { Name = Directory.GetValueOrDefault(p.Uri)?.Name ?? p.Name }).ToArray();
        return EditorialText.Parts(template, new PersonReferences(1, 1, people, Snapshot.Faces));
    }

    /// <summary>Determines which photo links were introduced solely for manual boxes.</summary>
    internal HashSet<string> RequiredWhole() => Whole.Concat(Boxes.Where(b => b.Occurrence == null && b.Person != null)
        .Select(b => b.Person!)).ToHashSet();

    /// <summary>Freezes changes before dispatching storage work.</summary>
    internal ManualEdit Changes()
    {
        var only = RequiredWhole().Except(Whole).Order(StringComparer.Ordinal).ToArray();
        bool links = !initialWhole.SetEquals(Whole) || !Boxes.Where(b => b.Occurrence != null)
            .SequenceEqual(initialBoxes.Where(b => b.Occurrence != null)) ||
            !only.ToHashSet().SetEquals(Snapshot.RegionOnly);
        bool references = Title != Snapshot.Title || Description != Snapshot.Description;
        if (references && People.Any(p => !Snapshot.People.Any(s => s.Uri == p.Uri) &&
            (Title.Contains(p.Uri, StringComparison.Ordinal) || Description.Contains(p.Uri, StringComparison.Ordinal)))) links = true;
        var terms = Keywords.ReplaceLineEndings("\n") == string.Join("\n", Snapshot.Keywords) ? Snapshot.Keywords : ManualEdit.Terms(Keywords);
        return new(Snapshot, Title, Description, terms,
            Boxes.Where(b => b.Occurrence == null).Select(b => new ManualRegion(b.Id, b.Bounds, b.Person)).ToArray(), only, links);
    }

    public bool Dirty => Changes().Changed;

    /// <summary>Checks an exact occurrence URI and its owner, or a person in the current draft.</summary>
    public bool CanReference(string? target, string? type)
    {
        if (target == null) return false;
        if (type == "person") return Associated(target);
        return type == "face" && Snapshot.Faces.Any(face => face.Uri == target &&
            Boxes.Any(b => b.Occurrence != null && face.Uri.EndsWith(":" + b.Occurrence, StringComparison.Ordinal) &&
                b.Person == face.PersonUri));
    }

    /// <summary>Prevents an existing face pointer from silently switching its subject.</summary>
    internal void ValidatePointers()
    {
        foreach (var template in new[] { Title, Description })
        {
            foreach (var node in System.Xml.Linq.XElement.Parse(template).Elements())
            {
                string? target = (string?)node.Attribute("target");
                if (CanReference(target, (string?)node.Attribute("type"))) continue;
                throw new InvalidDataException("Mention sans association valide. Sélectionnez-la pour la remplacer, la convertir en texte ou la supprimer.");
            }
        }
    }

    /// <summary>Runs coordinated publication away from the dispatcher.</summary>
    public Task SaveAsync(CancellationToken token = default) => Task.Run(() => Store.SaveEditorAsync(this, token), token);
}
