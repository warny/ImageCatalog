using System.Text;
using ImageCatalog.Core;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore : IPersonAssociationReader, IPersonAssociationEditor
{
    /// <summary>Creates a person independently of their optional names.</summary>
    public Guid CreatePerson(string? birthDate = null, string? notes = null) => Write((db, tx) =>
    {
        var personId = identifiers.Next();
        Execute(db, tx, "INSERT INTO Person(PersonId,BirthDate,Notes,CreatedUtc,ModifiedUtc) VALUES($id,$birth,$notes,$now,$now)",
            ("$id", Bytes(personId)), ("$birth", birthDate), ("$notes", notes), ("$now", Now()));
        return personId;
    });

    /// <summary>Adds a variant or replaces the primary name while retaining its predecessor.</summary>
    public Guid AddPersonName(Guid personId, string name, PersonNameType kind = PersonNameType.Alias, bool primary = false,
        string? firstName = null, string? lastName = null, string? validFrom = null, string? validTo = null,
        PersonIdentity? observedIdentity = null, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return WritePeople((db, tx) =>
        {
            RequirePerson(db, tx, personId);
            if (observedIdentity is not null && ReadIdentity(db, tx, personId) != observedIdentity)
                throw StaleObservation();
            var id = identifiers.Next();
            if (primary)
            {
                var known = Scalar(db, tx, """
                    SELECT PersonNameId FROM PersonName WHERE PersonId=$person AND DisplayName=$name
                    AND FirstName IS $first AND LastName IS $last AND ValidFrom IS $from AND ValidTo IS $to
                    ORDER BY IsPrimary DESC,CreatedUtc,PersonNameId LIMIT 1
                    """, ("$person", Bytes(personId)), ("$name", name.Trim()), ("$first", firstName),
                    ("$last", lastName), ("$from", validFrom), ("$to", validTo));
                Execute(db, tx, "UPDATE PersonName SET IsPrimary=0,NameType=1 WHERE PersonId=$person AND IsPrimary=1",
                    ("$person", Bytes(personId)));
                if (known is byte[] key)
                {
                    Execute(db, tx, "UPDATE PersonName SET IsPrimary=1,NameType=0 WHERE PersonNameId=$id", ("$id", key));
                    TouchPerson(db, tx, personId);
                    RefreshPersonSearch(db, tx, personId);
                    return Id(key);
                }
            }
            Execute(db, tx, "INSERT INTO PersonName VALUES($id,$person,$first,$last,$display,$key,$primary,$type,$now,$from,$to)",
                ("$id", Bytes(id)), ("$person", Bytes(personId)), ("$display", name.Trim()), ("$key", PersonKey(name)),
                ("$first", firstName), ("$last", lastName), ("$from", validFrom), ("$to", validTo),
                ("$primary", primary ? 1 : 0), ("$type", primary ? 0 : (int)kind), ("$now", Now()));
            TouchPerson(db, tx, personId);
            RefreshPersonSearch(db, tx, personId);
            return id;
        }, _ => new(CatalogPeopleChangeKind.Name, [personId], [], []), token);
    }

    /// <summary>Lists all names in stable order without merging namesakes.</summary>
    public IReadOnlyList<CatalogPersonName> PersonNames(Guid personId)
    {
        using var db = Connect(readOnly: true);
        return PersonNames(db, null, personId);
    }

    /// <summary>Reads PersonNames within the supplied SQLite snapshot.</summary>
    private IReadOnlyList<CatalogPersonName> PersonNames(SqliteConnection db, SqliteTransaction? tx, Guid personId)
    {
        using var cmd = Command(db, tx, """
            SELECT PersonNameId,DisplayName,FirstName,LastName,IsPrimary,NameType,ValidFrom,ValidTo FROM PersonName
            WHERE PersonId=$id ORDER BY IsPrimary DESC,CreatedUtc,PersonNameId
            """, [("$id", Bytes(personId))]);
        using var rows = cmd.ExecuteReader();
        var names = new List<CatalogPersonName>();
        while (rows.Read())
            names.Add(new(Id((byte[])rows[0]), personId, rows.GetString(1), Text(rows, 2), Text(rows, 3),
                rows.GetBoolean(4), (PersonNameType)rows.GetInt32(5), Text(rows, 6), Text(rows, 7)));
        return names;
    }

    /// <summary>Reads the photo identity, current detection, and confirmed names inside one short SQLite snapshot.</summary>
    internal ConfirmedPhotographContext? ReadConfirmedContext(string path, Action? afterObservation = null)
    {
        using var db = Connect(readOnly: true);
        using var tx = db.BeginTransaction(deferred: true);
        foreach (var root in ReadRoots(db, tx).Where(root => ContainsPath(root.RootPath, path)))
        {
            var relative = RelativePath(root, path);
            if (Find(db, tx, root, relative) is not { } photo) continue;
            afterObservation?.Invoke();
            var dependencies = ConfirmedNameDependencies(db, tx, photo.PhotographId);
            var names = dependencies.Select(item => item.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            string? key = null;
            if (names.Length != 0)
            {
                var entries = dependencies.Select(item => new { item.PersonAssociationId, item.PersonNameId, item.Name });
                var wholePhotoVersions = dependencies.Where(item => item.ContentVersion is not null)
                    .Select(item => new { item.PersonAssociationId, item.ContentVersion }).ToArray();
                var bytes = wholePhotoVersions.Length == 0
                    ? System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(entries)
                    : System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { Entries = entries, WholePhotoVersions = wholePhotoVersions });
                key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            }
            return new(photo.Stamp, names, key, photo.PhotographId, root.StorageRootId, relative, photo.Revision, photo.CurrentDetectionId);
        }
        return null;
    }

    /// <summary>Returns named associations applicable to the photograph within the same SQL snapshot.</summary>
    private static IReadOnlyList<(Guid PersonAssociationId, Guid PersonNameId, string Name, long? ContentVersion)> ConfirmedNameDependencies(
        SqliteConnection db, SqliteTransaction tx, Guid photographId)
    {
        using var cmd = Command(db, tx, """
            SELECT a.PersonAssociationId,n.PersonNameId,n.DisplayName,stored.ConfirmedContentVersion
            FROM PersonName n JOIN ApplicablePersonAssociation a USING(PersonId)
            JOIN PersonAssociation stored USING(PersonAssociationId)
            WHERE a.PhotographId=$id AND n.IsPrimary=1 AND stored.ConfirmedUtc IS NOT NULL
            ORDER BY a.PersonAssociationId,n.PersonNameId
            """, [("$id", Bytes(photographId))]);
        using var rows = cmd.ExecuteReader();
        var result = new List<(Guid, Guid, string, long?)>();
        while (rows.Read()) result.Add((Id((byte[])rows[0]), Id((byte[])rows[1]), rows.GetString(2), Integer(rows, 3)));
        return result;
    }

    /// <summary>Offers explicit identity matches or name candidates without creating or confirming associations.</summary>
    public IReadOnlyList<PersonNameSuggestion> Suggest(ExternalPersonAnnotation annotation)
    {
        using var db = Connect(readOnly: true);
        if (annotation.ExplicitPersonId is { } explicitId &&
            Scalar(db, null, "SELECT 1 FROM Person WHERE PersonId=$id", ("$id", Bytes(explicitId))) is not null)
        {
            var resolved = Scalar(db, null, "SELECT TargetPersonId FROM PersonMerge WHERE SourcePersonId=$id",
                ("$id", Bytes(explicitId))) is byte[] target ? Id(target) : explicitId;
            if (Scalar(db, null, "SELECT 1 FROM PersonLifecycle WHERE PersonId=$id", ("$id", Bytes(resolved))) is not null) return [];
            var known = PersonNames(resolved).FirstOrDefault();
            return [new(resolved, known?.DisplayName ?? annotation.Name, known?.NameType ?? PersonNameType.Preferred, true)];
        }
        using var cmd = Command(db, null, """
            SELECT PersonId,DisplayName,NameType FROM PersonName WHERE NormalizedName=$key AND PersonId NOT IN (SELECT PersonId FROM PersonLifecycle)
            ORDER BY IsPrimary DESC,CreatedUtc,PersonNameId
            """, [("$key", PersonKey(annotation.Name))]);
        using var rows = cmd.ExecuteReader();
        var results = new Dictionary<Guid, PersonNameSuggestion>();
        while (rows.Read())
        {
            var id = Id((byte[])rows[0]);
            results.TryAdd(id, new(id, rows.GetString(1), (PersonNameType)rows.GetInt32(2), false));
        }
        return results.Values.ToArray();
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ConfirmedPersonAssociation>> ReadAsync(Guid photographId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var db = Connect(readOnly: true);
        using var cmd = Command(db, null, AssociationExpectationSql +
            " WHERE a.PhotographId=$photo AND a.ConfirmedUtc IS NOT NULL ORDER BY a.PersonAssociationId", [("$photo", Bytes(photographId))]);
        using var rows = cmd.ExecuteReader();
        var result = new List<ConfirmedPersonAssociation>();
        while (rows.Read())
        {
            token.ThrowIfCancellationRequested();
            var expected = ReadAssociationExpectation(rows);
            result.Add(new(expected.PersonAssociationId, photographId, expected.PersonId, expected.FaceOccurrenceId?.ToString("N"))
            { AppliesToCurrentContent = expected.AppliesToCurrentContent, Expectation = expected });
        }
        return Task.FromResult<IReadOnlyList<ConfirmedPersonAssociation>>(result);
    }

    /// <summary>Confirms a whole photograph using a catalog-generated identifier for a new association.</summary>
    public Task ConfirmWholePhotographAsync(Guid photographId, Guid personId, CancellationToken token) =>
        ConfirmWholePhotographAsync(photographId, personId, null, token);

    /// <summary>Confirms the photograph only if the displayed content version is unchanged.</summary>
    public async Task ConfirmWholePhotographAsync(Guid photographId, Guid personId, long? observedContentVersion, CancellationToken token)
    {
        var entries = await ReadAsync(photographId, token);
        var existing = entries.FirstOrDefault(entry => entry.PersonId == personId && entry.FaceOccurrenceId is null);
        if (existing?.AppliesToCurrentContent == true && (observedContentVersion is null || existing.Expectation?.ContentVersion == observedContentVersion)) return;
        await ConfirmAsync(existing ?? new(identifiers.Next(), photographId, personId, null), observedContentVersion, token);
    }

    /// <inheritdoc />
    public Task ConfirmAsync(ConfirmedPersonAssociation association, CancellationToken token) => ConfirmAsync(association, null, token);

    /// <summary>Confirms an association against the original version captured by the editor when supplied.</summary>
    private Task ConfirmAsync(ConfirmedPersonAssociation association, long? observedContentVersion, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var face = association.FaceOccurrenceId is { } occurrence ? Bytes(Guid.Parse(occurrence)) : null;
        var location = face is null ? GetMoveSource(association.PhotographId) : default;
        if (face is null && SourceStamp.Read(location.AbsolutePath) != location.Stamp)
            throw StaleObservation();
        WritePeople((db, tx) =>
        {
            RequirePerson(db, tx, association.PersonId);
            var id = Bytes(association.PersonAssociationId);
            var person = Bytes(association.PersonId);
            var photo = Bytes(association.PhotographId);
            var now = Now();
            long? contentVersion = null;
            if (face is null)
            {
                RequireRevision(db, tx, association.PhotographId, location.Revision);
                contentVersion = Scalar(db, tx, """
                    SELECT ContentVersion FROM Photograph WHERE PhotographId=$photo AND Availability=0 AND ContentVerificationPending=0
                    """, ("$photo", photo)) as long? ?? throw StaleObservation();
                if (observedContentVersion is { } version && contentVersion != version) throw StaleObservation();
                if (Execute(db, tx, """
                    UPDATE PersonAssociation SET ConfirmedContentVersion=$version,ConfirmedUtc=$now,ModifiedUtc=$now
                    WHERE PersonAssociationId=$id AND PersonId=$person AND PhotographId=$photo AND FaceOccurrenceId IS NULL
                        AND ConfirmedContentVersion IS NOT $version
                    """, ("$version", contentVersion), ("$now", now), ("$id", id), ("$person", person), ("$photo", photo)) == 1)
                {
                    RefreshSearch(db, tx, association.PhotographId);
                    return true;
                }
            }
            if (face is not null && ConfirmGroupingFace(db, tx, association.PersonId, Id(face), association.PersonAssociationId) == association.PhotographId)
            {
                RefreshSearch(db, tx, association.PhotographId);
                return true;
            }
            Execute(db, tx, """
                INSERT INTO PersonAssociation(PersonAssociationId,PersonId,PhotographId,FaceOccurrenceId,Origin,
                    ConfirmedUtc,CreatedUtc,ModifiedUtc,ConfirmedContentVersion)
                VALUES($id,$person,$photo,$face,0,$stamp,$stamp,$stamp,$version)
                """, ("$id", id), ("$person", person), ("$photo", photo), ("$face", face), ("$stamp", now), ("$version", contentVersion));
            if (face is not null)
            {
                ClearDestinationVetoes(db, tx, association.PersonId, Id(face));
                RetireGroupingAmbiguity(db, tx, Id(face));
            }
            RefreshSearch(db, tx, association.PhotographId);
            return true;
        }, _ => new(CatalogPeopleChangeKind.Association, [association.PersonId], [association.PhotographId],
            face is null ? [] : [Id(face)]), token);
        return Task.CompletedTask;
    }

    /// <summary>Removes one explicit association and clears any representative portrait relying on it.</summary>
    public void Dissociate(Guid personAssociationId) => ChangeAssociations(null, null, [personAssociationId], default);

    /// <inheritdoc />
    public Task ReassignAsync(Guid from, Guid to, IReadOnlyList<Guid> associationIds, CancellationToken token)
    {
        if (from != to) ChangeAssociations(from, to, associationIds, token);
        return Task.CompletedTask;
    }

    /// <summary>Sets or clears the representative occurrence with SQLite ownership enforcement.</summary>
    public void SetRepresentative(Guid personId, Guid? faceOccurrenceId) =>
        SetRepresentative(personId, faceOccurrenceId, null, false, default);

    /// <summary>Changes the representative only if the explicit choice still matches the displayed record.</summary>
    public void SetRepresentative(Guid personId, Guid? faceOccurrenceId, Guid? expected, bool checkExpected, CancellationToken token) => WritePeople((db, tx) =>
    {
        RequirePerson(db, tx, personId);
        if (checkExpected)
        {
            var current = Scalar(db, tx, "SELECT RepresentativeFaceOccurrenceId FROM Person WHERE PersonId=$id", ("$id", Bytes(personId)));
            if ((current is byte[] key ? Id(key) : (Guid?)null) != expected) throw StaleObservation();
        }
        return Execute(db, tx, "UPDATE Person SET RepresentativeFaceOccurrenceId=$face,ModifiedUtc=$now WHERE PersonId=$person",
            ("$face", faceOccurrenceId is { } id ? Bytes(id) : null), ("$now", Now()), ("$person", Bytes(personId)));
    }, _ => new(CatalogPeopleChangeKind.Portrait, [personId], [], faceOccurrenceId is { } face ? [face] : []), token);

    /// <summary>Changes only explicitly supplied associations and refreshes the affected photos atomically.</summary>
    private void ChangeAssociations(Guid? from, Guid? to, IReadOnlyList<Guid> ids, CancellationToken token) =>
        Write((db, tx) => { EditAssociations(db, tx, from, to, ids, token); return true; });

    /// <summary>Applies selected association changes inside the caller’s transaction.</summary>
    private static void EditAssociations(SqliteConnection db, SqliteTransaction tx, Guid? from, Guid? to,
        IReadOnlyList<Guid> ids, CancellationToken token)
    {
        if (to is { } receivingPerson) RequirePerson(db, tx, receivingPerson);
        if (from is { } sendingPerson) RequirePerson(db, tx, sendingPerson);
        var affected = new HashSet<Guid>();
        foreach (var id in ids.Distinct())
        {
            token.ThrowIfCancellationRequested();
            var key = Bytes(id);
            if (Scalar(db, tx, """
                SELECT PhotographId FROM PersonAssociation WHERE PersonAssociationId=$id AND ($from IS NULL OR PersonId=$from)
                """, ("$id", key), ("$from", from is { } former ? Bytes(former) : null)) is not byte[] photo)
                throw new InvalidOperationException("Association confirmée introuvable.");
            if (to is { } destination && Scalar(db, tx, "SELECT FaceOccurrenceId FROM PersonAssociation WHERE PersonAssociationId=$id",
                ("$id", key)) is byte[] occurrence) ClearDestinationVetoes(db, tx, destination, Id(occurrence));
            if (to is { } currentTarget && Scalar(db, tx, "SELECT 1 FROM PersonAssociation WHERE PersonAssociationId=$id AND PersonId=$target",
                ("$id", key), ("$target", Bytes(currentTarget))) is not null) continue;
            // A human move or dissociation vetoes the old face/person pair, including after a merge.
            Execute(db, tx, """
                INSERT INTO GroupingRejection(FaceOccurrenceId,PersonId,CreatedUtc)
                SELECT FaceOccurrenceId,PersonId,$now FROM PersonAssociation
                WHERE PersonAssociationId=$id AND FaceOccurrenceId IS NOT NULL
                ON CONFLICT(FaceOccurrenceId,PersonId) DO UPDATE SET CreatedUtc=excluded.CreatedUtc
                """, ("$id", key), ("$now", Now()));
            Execute(db, tx, """
                UPDATE Person SET RepresentativeFaceOccurrenceId=NULL,ModifiedUtc=$now
                WHERE (PersonId,RepresentativeFaceOccurrenceId) IN
                    (SELECT PersonId,FaceOccurrenceId FROM PersonAssociation WHERE PersonAssociationId=$id)
                """, ("$now", Now()), ("$id", key));
            if (to is { } target)
                Execute(db, tx, "UPDATE PersonAssociation SET PersonId=$person,ConfirmedUtc=$now,ModifiedUtc=$now WHERE PersonAssociationId=$id",
                    ("$person", Bytes(target)), ("$now", Now()), ("$id", key));
            else Execute(db, tx, "DELETE FROM PersonAssociation WHERE PersonAssociationId=$id", ("$id", key));
            affected.Add(Id(photo));
        }
        foreach (var photo in affected) RefreshSearch(db, tx, photo);
        token.ThrowIfCancellationRequested();
    }

    /// <summary>Confirms a current automatic link without changing its identifier or original provenance.</summary>
    private static Guid? ConfirmGroupingFace(SqliteConnection db, SqliteTransaction tx, Guid person, Guid face, Guid? association = null)
    {
        if (Scalar(db, tx, """
            UPDATE PersonAssociation SET ConfirmedUtc=$now,ModifiedUtc=$now
            WHERE PersonId=$person AND FaceOccurrenceId=$face AND ConfirmedUtc IS NULL AND
                ($association IS NULL OR PersonAssociationId=$association) AND
                EXISTS(SELECT 1 FROM ApplicablePersonAssociation current
                       WHERE current.PersonAssociationId=PersonAssociation.PersonAssociationId)
            RETURNING PhotographId
            """, ("$person", Bytes(person)), ("$face", Bytes(face)), ("$now", Now()),
            ("$association", association is { } id ? Bytes(id) : null)) is not byte[] photo) return null;
        ClearDestinationVetoes(db, tx, person, face);
        return Id(photo);
    }

    /// <summary>Marks a person as modified after an editorial name change.</summary>
    private static void TouchPerson(SqliteConnection db, SqliteTransaction tx, Guid personId) =>
        Execute(db, tx, "UPDATE Person SET ModifiedUtc=$now WHERE PersonId=$id", ("$now", Now()), ("$id", Bytes(personId)));

    /// <summary>Normalizes case, canonical Unicode composition and whitespace for name proposals.</summary>
    private static string PersonKey(string name) =>
        string.Join(" ", name.Normalize(NormalizationForm.FormC).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
}
