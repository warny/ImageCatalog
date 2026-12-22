using ImageCatalog.Core;
using ImageCatalog.Formats;
using Microsoft.Data.Sqlite;
using System.Security.Cryptography;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore
{
    /// <summary>Hashes the stream without materializing the original in memory.</summary>
    private static async Task<string> EditorDigestAsync(Stream stream, CancellationToken token) =>
        Convert.ToHexString(await SHA256.HashDataAsync(stream, token));

    /// <summary>Allocates an unused catalog-prefixed identity without inserting a row.</summary>
    internal Guid ReservePerson() => identifiers.Next();

    /// <summary>Loads a bounded selection including aliases and already available portraits.</summary>
    internal EditPerson[] FindEditPeople(string query, CancellationToken token)
    {
        using var db = Connect(readOnly: true);
        var terms = EditorialText.SearchKey(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        db.CreateFunction("MatchesEdit", (string names) =>
        {
            token.ThrowIfCancellationRequested();
            string key = EditorialText.SearchKey(names);
            return terms.All(t => key.Contains(t, StringComparison.Ordinal));
        });
        using var cmd = Command(db, null, """
            SELECT n.PersonId FROM PersonName n
            WHERE n.IsPrimary=1 AND NOT EXISTS(SELECT 1 FROM PersonLifecycle WHERE PersonId=n.PersonId)
              AND NOT EXISTS(SELECT 1 FROM PersonMerge WHERE SourcePersonId=n.PersonId)
              AND ($empty OR MatchesEdit((SELECT group_concat(DisplayName || ' ' || coalesce(FirstName,'') || ' ' ||
                coalesce(LastName,''),' ') FROM PersonName WHERE PersonId=n.PersonId)))
            ORDER BY n.NormalizedName,n.PersonId LIMIT 60
            """, [("$empty", terms.Length == 0)]);
        List<Guid> ids = [];
        using (var row = cmd.ExecuteReader())
            while (row.Read()) ids.Add(Id((byte[])row[0]));
        return ids.Select(id => EditIdentity(db, id, token)).ToArray();
    }

    /// <summary>Reads stored display labels and a single existing portrait, never invoking extraction.</summary>
    private EditPerson EditIdentity(SqliteConnection db, Guid id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var names = PersonNames(db, null, id);
        var primary = names.Single(n => n.IsPrimary).DisplayName;
        var portrait = Scalar(db, null, """
            SELECT f.FaceOccurrenceId FROM PersonAssociation a JOIN FacePortrait f USING(FaceOccurrenceId)
            JOIN Person p USING(PersonId) WHERE a.PersonId=$id
            ORDER BY f.FaceOccurrenceId=p.RepresentativeFaceOccurrenceId DESC,a.CreatedUtc LIMIT 1
            """, ("$id", Bytes(id))) as byte[];
        var aliases = names.SelectMany(n => new[] { n.DisplayName, n.FirstName, n.LastName })
            .OfType<string>().Distinct().ToArray();
        return new(PhotoEditSession.UriFor(id), primary, aliases, id, Portrait: portrait == null ? null : GetPortrait(Id(portrait))?.Png);
    }

    /// <summary>Captures a source digest without loading the complete image into memory.</summary>
    private static async Task<string> EditorDigestAsync(string image, CancellationToken token)
    {
        await using var stream = File.OpenRead(image);
        return await EditorDigestAsync(stream, token);
    }

    /// <summary>Opens a read-only session for an indexed photograph, with no recognition dependencies.</summary>
    public Task<PhotoEditSession> OpenEditorAsync(string image, bool append = false, CancellationToken token = default) =>
        Task.Run(async () =>
        {
            string path = System.IO.Path.GetFullPath(image);
            var context = ReadConfirmedContext(path) ?? throw new InvalidOperationException("Indexez cette photo dans le catalogue ouvert avant de la modifier.");
            var root = Roots().Single(r => r.StorageRootId == context.StorageRootId);
            var projected = ProjectPeople(new(context.PhotographId!.Value, root, path), null) ?? throw StaleObservation();
            var snapshot = await new XmpFaceCache(append).OpenManualAsync(path, token);
            var hash = await EditorDigestAsync(path, token);
            if (snapshot.Digest != null && snapshot.Digest != hash || snapshot.Stamp != projected.Stamp || SourceStamp.Read(path) != projected.Stamp ||
                projected.Hash is { Length: > 0 } && projected.Hash != hash)
                throw new IOException("Original différent de la version indexée. Actualisez le catalogue.");
            using var db = Connect(readOnly: true);
            if (projected.Links.Any(l => !l.Confirmed) && snapshot.Input.Exported.Length != 0)
            {
                var verified = new CatalogIndexer(this, root, append).VerifiedEditorLinks(snapshot.Input);
                projected = projected with
                {
                    Links = projected.Links.Select(l => l with { ValidSolid = verified.Contains(l.Association) }).ToArray()
                };
            }
            var links = projected.Links.Where(PhotoEditSession.Eligible).ToArray();
            var people = links.Select(l => l.Person).Distinct().Select(id => EditIdentity(db, id, token)).ToArray();
            List<EditZone> faces = [];
            if (projected.Detection is { } detection)
            {
                using var cmd = Command(db, null, """
                    SELECT FaceOccurrenceId,XmpOccurrenceId,IsIgnored FROM FaceOccurrence WHERE DetectionId=$id
                    """, [("$id", Bytes(projected.DetectionId!.Value))]);
                using var row = cmd.ExecuteReader();
                while (row.Read())
                {
                    var id = Id((byte[])row[0]);
                    string occurrence = row.GetString(1);
                    var link = projected.Links.SingleOrDefault(l => l.Face == id);
                    bool locked = row.GetBoolean(2) || link != null && !PhotoEditSession.Eligible(link);
                    var box = detection.Occurrences.Single(o => o.Id == occurrence).Face.Rectangle;
                    faces.Add(new(id, box, locked || link == null ? null : PhotoEditSession.UriFor(link.Person), occurrence, locked));
                }
            }
            return new PhotoEditSession(this, projected, snapshot, hash, append, people, [.. faces]);
        }, token);

    /// <summary>Applies only explicit differences using the shared human confirmation and removal rules.</summary>
    private XmpIdentity[] ApplyEditorLinks(SqliteConnection db, SqliteTransaction tx, PhotoEditSession session, CancellationToken token)
    {
        var photo = session.Projection.Photo.PhotographId;
        var initial = session.Projection.Links.Where(PhotoEditSession.Eligible).ToArray();
        var whole = session.RequiredWhole();
        var desired = new List<XmpIdentity>();
        foreach (var person in session.People.Where(p => p.Id != null))
        {
            var id = person.Id!.Value;
            if (person.Pending) InsertPerson(db, tx, person.Name, id);
            RequirePerson(db, tx, id);
            if (PersonNames(db, tx, id).SingleOrDefault(n => n.IsPrimary)?.DisplayName != person.Name ||
                Scalar(db, tx, "SELECT 1 FROM PersonLifecycle WHERE PersonId=$id", ("$id", Bytes(id))) != null)
                throw new IOException("Identité renommée ou devenue indisponible. Rechargez la photo.");
        }
        foreach (var link in initial)
        {
            string uri = PhotoEditSession.UriFor(link.Person);
            if (link.Face == null ? !whole.Contains(uri) : !session.Boxes.Any(b => b.Id == link.Face && b.Person == uri))
                EditAssociations(db, tx, link.Person, null, [link.Association], token);
        }
        foreach (string uri in whole)
        {
            var person = session.Directory[uri];
            var id = person.Id!.Value;
            var prior = initial.SingleOrDefault(l => l.Person == id && l.Face == null);
            var association = prior?.Association ?? identifiers.Next();
            if (prior == null)
                Execute(db, tx, """
                    INSERT INTO PersonAssociation(PersonAssociationId,PersonId,PhotographId,Origin,ConfirmedUtc,
                        CreatedUtc,ModifiedUtc,ConfirmedContentVersion) VALUES($id,$person,$photo,0,$now,$now,$now,$version)
                    """, ("$id", Bytes(association)), ("$person", Bytes(id)), ("$photo", Bytes(photo)),
                    ("$now", Now()), ("$version", session.Projection.Version));
            desired.Add(new(person.Name, null, id, association));
        }
        foreach (var box in session.Boxes.Where(b => b.Occurrence != null && b.Person != null))
        {
            var person = session.Directory[box.Person!];
            var id = person.Id!.Value;
            if (!initial.Any(l => l.Person == id && l.Face == box.Id))
                AttachFaces(db, tx, id, [box.Id]);
            var key = (byte[])Scalar(db, tx, "SELECT PersonAssociationId FROM PersonAssociation WHERE FaceOccurrenceId=$face",
                ("$face", Bytes(box.Id)))!;
            desired.Add(new(person.Name, box.Occurrence, id, Id(key)));
        }
        RefreshSearch(db, tx, photo);
        return [.. desired.OrderBy(n => n.Association)];
    }

    /// <summary>Rolls back identities on publication failure and retries only indexing after a committed publication.</summary>
    internal async Task SaveEditorAsync(PhotoEditSession session, CancellationToken token)
    {
        var edit = session.Changes();
        if (session.Completed || !edit.Changed) return;
        session.ValidatePointers();
        var before = session.Projection;
        var photo = before.Photo;
        if (!session.Published)
        {
            token.ThrowIfCancellationRequested();
            bool replaced = false;
            try
            {
                WritePeople((db, tx) =>
                {
                    var now = ProjectPeople(photo, null) ?? throw StaleObservation();
                    if (now.Stamp != before.Stamp || now.Version != before.Version || now.DetectionId != before.DetectionId ||
                        !now.Links.SequenceEqual(before.Links.Select(l => l with { ValidSolid = false })) || now.GroupingEpoch != before.GroupingEpoch)
                        throw new IOException("Associations ou photo modifiées. Rechargez avant d’enregistrer.");
                    var names = edit.PublishPeople ? ApplyEditorLinks(db, tx, session, token) : [];
                    var result = new XmpFaceCache(session.Append).SaveManualAsync(edit, CatalogId, now.Detection, names,
                        session.Hash, token).GetAwaiter().GetResult();
                    replaced = result.Changed;
                    session.PublicationHash = result.ContentHash;
                    return true;
                }, _ => new(CatalogPeopleChangeKind.Association,
                    session.People.Where(p => p.Id != null).Select(p => p.Id!.Value).ToArray(), [photo.PhotographId],
                    session.Boxes.Where(b => b.Occurrence != null).Select(b => b.Id).ToArray(), photo.Path));
            }
            catch (Exception ex) when (replaced)
            {
                throw new IOException("XMP publié, transaction du catalogue non confirmée. Vérifiez le compagnon et sa sauvegarde avant de réconcilier.", ex);
            }
            session.Published = true;
        }
        try
        {
            var index = new CatalogIndexer(this, photo.Root, session.Append);
            var id = await index.SynchronizeAsync(photo.Path, CancellationToken.None);
            if (id != photo.PhotographId || session.PublicationHash == null || index.RequiresSynchronization(photo.Path, session.PublicationHash))
                throw new IOException("Le compagnon indexé ne correspond pas à la publication.");
            session.Completed = true;
        }
        catch (Exception ex)
        {
            throw new IOException("XMP et identités enregistrés. Actualisation de l’index incomplète. Réessayez l’enregistrement pour réconcilier.", ex);
        }
    }
}
