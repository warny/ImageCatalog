using ImageCatalog.Core;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore : ICatalogPeopleEditor
{
    /// <summary>Creates a person and confirms the supplied anonymous occurrences atomically.</summary>
    public Guid CreatePersonWithFaces(string? name, IReadOnlyList<Guid> faces) => CreatePersonWithFaces(name, faces, null, default);

    /// <summary>Creates an identity only if the selected faces still match the displayed state.</summary>
    public Guid CreatePersonWithFaces(string? name, IReadOnlyList<Guid> faces, IReadOnlyList<CatalogOccurrenceSummary>? observed, CancellationToken token) => WritePeople((db, tx) =>
    {
        ValidateFaces(db, tx, observed, token);
        Guid person = InsertPerson(db, tx, name);
        AttachFaces(db, tx, person, faces);
        return person;
    }, person => new(CatalogPeopleChangeKind.Identity, [person], [], faces), token);

    /// <summary>Confirms a selection of currently anonymous, non-ignored occurrences as a single transaction.</summary>
    public void AssociateFaces(Guid person, IReadOnlyList<Guid> faces) => AssociateFaces(person, faces, null, default);

    /// <summary>Validates observed selection state before attaching its faces.</summary>
    public void AssociateFaces(Guid person, IReadOnlyList<Guid> faces, IReadOnlyList<CatalogOccurrenceSummary>? observed, CancellationToken token) =>
        WritePeople((db, tx) =>
        {
            ValidateFaces(db, tx, observed, token);
            return AttachFaces(db, tx, person, faces);
        }, _ => new(CatalogPeopleChangeKind.Association, [person], [], faces), token, changed => changed);

    /// <summary>Removes all selected associations atomically.</summary>
    public void DissociateMany(IReadOnlyList<Guid> associations) => ChangeAssociations(null, null, associations, default);

    /// <summary>Moves explicit links from one or more owners in one transaction.</summary>
    public void ReassignMany(Guid target, IReadOnlyList<Guid> associations) => ChangeAssociations(null, target, associations, default);

    /// <summary>Verifies the selected ownership and applicability before applying an atomic correction.</summary>
    public void ChangePeopleAssociations(PersonAssociationChange request, CancellationToken token = default) =>
        WritePeople((db, tx) =>
        {
            ValidateAssociationChange(db, tx, request, token);
            EditAssociations(db, tx, null, request.TargetPersonId,
                request.Associations.Select(item => item.PersonAssociationId).ToArray(), token);
            return true;
        }, _ => DescribeAssociationChange(request, CatalogPeopleChangeKind.Association), token);

    /// <summary>Scinds precisely the links seen in the selection and journals both identities.</summary>
    public Guid SplitPerson(Guid source, string? name, PersonAssociationChange request, CancellationToken token) =>
        WritePeople((db, tx) =>
        {
            ValidateAssociationChange(db, tx, request, token);
            if (request.Associations.Count == 0 || request.Associations.Any(item => item.PersonId != source))
                throw StaleObservation();
            Guid target = InsertPerson(db, tx, name);
            var before = CaptureRelationship(db, tx, source, target);
            EditAssociations(db, tx, source, target, request.Associations.Select(item => item.PersonAssociationId).ToArray(), token);
            RecordRelationshipOperation(db, tx, source, target, split: true, before);
            return target;
        }, target => DescribeAssociationChange(request with { TargetPersonId = target }, CatalogPeopleChangeKind.Split), token);

    /// <summary>Summarizes the ids affected by a checked batch.</summary>
    private static CatalogPeopleChange DescribeAssociationChange(PersonAssociationChange request, CatalogPeopleChangeKind kind) =>
        new(kind, request.Associations.Select(item => item.PersonId).Concat(new[] { request.TargetPersonId }.OfType<Guid>()).Distinct().ToArray(),
            request.Associations.Select(item => item.PhotographId).Distinct().ToArray(),
            request.Associations.Select(item => item.FaceOccurrenceId).OfType<Guid>().Distinct().ToArray());

    /// <summary>Compares every captured link inside the same transaction that will edit it.</summary>
    private void ValidateAssociationChange(SqliteConnection db, SqliteTransaction tx,
        PersonAssociationChange request, CancellationToken token)
    {
        if (request.Catalog != new PeopleCatalogIdentity(CatalogId, CatalogPrefix)) throw StaleObservation();
        foreach (var selected in request.Associations)
        {
            token.ThrowIfCancellationRequested();
            using var command = Command(db, tx, AssociationExpectationSql + " WHERE a.PersonAssociationId=$id",
                [("$id", Bytes(selected.PersonAssociationId))]);
            using var row = command.ExecuteReader();
            if (!row.Read() || ReadAssociationExpectation(row) != selected)
                throw new InvalidOperationException("Les associations ont changé. Actualisez la sélection.");
        }
    }

    private const string AssociationExpectationColumns = """
        a.PersonAssociationId,a.PersonId,a.PhotographId,a.FaceOccurrenceId,f.DetectionId,f.IsIgnored,
        current.PersonAssociationId IS NOT NULL,p.ContentVersion,p.CurrentDetectionId
        """;

    private const string AssociationExpectationFrom = """
         FROM PersonAssociation a JOIN Photograph p USING(PhotographId)
        LEFT JOIN FaceOccurrence f USING(FaceOccurrenceId)
        LEFT JOIN ApplicablePersonAssociation current USING(PersonAssociationId)
        """;

    private const string AssociationExpectationSql = "SELECT " + AssociationExpectationColumns + AssociationExpectationFrom;

    /// <summary>Decodes the immutable baseline used by manual link commands.</summary>
    private static PersonAssociationExpectation ReadAssociationExpectation(SqliteDataReader row) =>
        new(Id((byte[])row[0]), Id((byte[])row[1]), Id((byte[])row[2]), OptionalId(row, 3),
            OptionalId(row, 4), row.IsDBNull(5) ? null : row.GetBoolean(5), row.GetBoolean(6), row.GetInt64(7), OptionalId(row, 8));

    /// <summary>Explicitly regenerates one portrait after checking the recorded original version.</summary>
    public async Task RepairPortraitAsync(Guid occurrence, IFacePortraitBatchExtractor extractor, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var source = PortraitSource(occurrence) ?? throw new IOException("Cette version de l’original est indisponible.");
        if (SourceStamp.Read(source.Path) != source.Stamp) throw StaleObservation();
        var portrait = (await extractor.ExtractBatchAsync(source, source.Occurrences, token).ConfigureAwait(false)).Single();
        token.ThrowIfCancellationRequested();
        if (SourceStamp.Read(source.Path) != source.Stamp || PortraitSource(occurrence) is not { } latest ||
            latest.Stamp != source.Stamp || latest.Path != source.Path) throw StaleObservation();
        SavePortraits([(occurrence, portrait.Png)]);
    }

    /// <summary>Reads the exact original fingerprint and a single face for on-demand portrait reconstruction.</summary>
    public PhotoFaceDetection? PortraitSource(Guid occurrence)
    {
        using var db = Connect(readOnly: true);
        return PortraitSource(db, null, occurrence);
    }

    /// <summary>Reads PortraitSource within the supplied SQLite snapshot.</summary>
    private PhotoFaceDetection? PortraitSource(SqliteConnection db, SqliteTransaction? tx, Guid occurrence)
    {
        using var command = Command(db, tx, """
            SELECT r.RootPath,p.RelativePath,d.SourceLength,d.SourceLastWriteUtc,d.Width,d.Height,d.DetectorIdentity,
                   f.XmpOccurrenceId,f.X,f.Y,f.Width,f.Height,f.Confidence
            FROM FaceOccurrence f JOIN Detection d USING(DetectionId)
            JOIN Photograph p ON p.PhotographId=f.PhotographId JOIN StorageRoot r USING(StorageRootId)
            WHERE f.FaceOccurrenceId=$id AND p.Availability=0 AND p.ContentVerificationPending=0
                AND p.FileLength=d.SourceLength AND p.LastWriteUtc=d.SourceLastWriteUtc
            """, [("$id", Bytes(occurrence))]);
        using var row = command.ExecuteReader();
        if (!row.Read()) return null;
        var path = System.IO.Path.Combine(row.GetString(0), row.GetString(1));
        var face = new DetectedFace(new(row.GetFloat(8), row.GetFloat(9), row.GetFloat(10), row.GetFloat(11)), row.GetFloat(12));
        return new(path, new(row.GetInt64(2), row.GetInt64(3)), (uint)row.GetInt64(4), (uint)row.GetInt64(5),
            row.GetString(6), [new(Text(row, 7) ?? occurrence.ToString("N"), face)]);
    }

    /// <summary>Moves selected associations to a distinct new person, preserving each association identifier.</summary>
    public Guid SplitPerson(Guid source, string? name, IReadOnlyList<Guid> associations) => Write((db, tx) =>
    {
        if (associations.Count == 0) throw new InvalidOperationException("Sélectionnez les associations à déplacer.");
        RequirePerson(db, tx, source);
        var target = InsertPerson(db, tx, name);
        var before = CaptureRelationship(db, tx, source, target);
        EditAssociations(db, tx, source, target, associations, default);
        RecordRelationshipOperation(db, tx, source, target, split: true, before);
        return target;
    });

    /// <summary>Convenience entry point for a merge with no ambiguous personal information.</summary>
    public void MergePeople(Guid source, Guid target) => MergePeople(PreviewPersonMerge(source, target), new(), default);

    /// <summary>Promotes an existing name in place or removes an explicitly selected non-primary alias.</summary>
    public void EditPersonName(Guid person, Guid name, bool remove) => EditPersonName(person, name, remove, null, default);

    /// <summary>Promotes or removes a secondary name only if the selected fields are unchanged.</summary>
    public void EditPersonName(Guid person, Guid name, bool remove, CatalogPersonName? observed, CancellationToken token) => WritePeople((db, tx) =>
    {
        RequirePerson(db, tx, person);
        var owner = Bytes(person);
        var id = Bytes(name);
        if (observed is not null && Scalar(db, tx, """
            SELECT 1 FROM PersonName WHERE PersonNameId=$id AND PersonId=$person
            AND DisplayName=$name AND NameType=$kind AND IsPrimary=$primary
            AND FirstName IS $first AND LastName IS $last AND ValidFrom IS $from AND ValidTo IS $to
            """, ("$id", id), ("$person", owner), ("$name", observed.DisplayName), ("$kind", (int)observed.NameType),
            ("$primary", observed.IsPrimary ? 1 : 0), ("$first", observed.FirstName), ("$last", observed.LastName),
            ("$from", observed.ValidFrom), ("$to", observed.ValidTo)) is null) throw StaleObservation();
        if (remove)
        {
            if (Execute(db, tx, "DELETE FROM PersonName WHERE PersonId=$owner AND PersonNameId=$id AND IsPrimary=0",
                ("$owner", owner), ("$id", id)) != 1)
                throw new InvalidOperationException("Seuls les alias peuvent être supprimés.");
        }
        else
        {
            Execute(db, tx, "UPDATE PersonName SET IsPrimary=0,NameType=1 WHERE PersonId=$owner AND IsPrimary=1", ("$owner", owner));
            if (Execute(db, tx, "UPDATE PersonName SET IsPrimary=1,NameType=0 WHERE PersonId=$owner AND PersonNameId=$id",
                ("$owner", owner), ("$id", id)) != 1)
                throw new InvalidOperationException("Nom introuvable.");
        }
        TouchPerson(db, tx, person);
        RefreshPersonSearch(db, tx, person);
        return true;
    }, _ => new(CatalogPeopleChangeKind.Name, [person], [], []), token);

    /// <inheritdoc />
    public void RenamePersonAlias(Guid person, Guid name, string displayName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        WritePeople((db, tx) =>
        {
            RequirePerson(db, tx, person);
            if (Execute(db, tx, """
                UPDATE PersonName SET DisplayName=$name,NormalizedName=$key
                WHERE PersonNameId=$id AND PersonId=$person AND IsPrimary=0
                """, ("$name", displayName.Trim()), ("$key", PersonKey(displayName)),
                ("$id", Bytes(name)), ("$person", Bytes(person))) != 1)
                throw new InvalidOperationException("Alias introuvable. Utilisez Renommer pour le nom principal.");
            TouchPerson(db, tx, person);
            RefreshPersonSearch(db, tx, person);
            return true;
        }, _ => new(CatalogPeopleChangeKind.Name, [person], [], []));
    }

    /// <summary>Applies or removes exclusion from the anonymous review queue without deleting face data.</summary>
    public void SetFacesIgnored(IReadOnlyList<Guid> faces, bool ignore) => SetFacesIgnored(faces, ignore, null, default);

    /// <summary>Humanly confirms the displayed automatic links, preserving their identifiers and evaluations.</summary>
    public void ConfirmAutomaticFaces(IReadOnlyList<CatalogOccurrenceSummary> observed, CancellationToken token = default) =>
        WritePeople((db, tx) =>
        {
            ValidateFaces(db, tx, observed, token);
            foreach (var face in observed)
            {
                token.ThrowIfCancellationRequested();
                if (face.PersonId is not { } person ||
                    ConfirmGroupingFace(db, tx, person, face.FaceOccurrenceId, face.AssociationId) is not { } photo)
                    throw StaleObservation();
                RefreshSearch(db, tx, photo);
            }
            return observed.Count != 0;
        }, _ => new(CatalogPeopleChangeKind.Association, observed.Select(face => face.PersonId!.Value).Distinct().ToArray(),
            observed.Select(face => face.PhotographId).Distinct().ToArray(), observed.Select(face => face.FaceOccurrenceId).ToArray()),
            token, changed => changed);

    /// <summary>Changes review status only for faces still matching the observed selection.</summary>
    public void SetFacesIgnored(IReadOnlyList<Guid> faces, bool ignore, IReadOnlyList<CatalogOccurrenceSummary>? observed, CancellationToken token) => WritePeople((db, tx) =>
    {
        ValidateFaces(db, tx, observed, token);
        foreach (var face in faces.Distinct())
            if (Execute(db, tx, """
                UPDATE FaceOccurrence SET IsIgnored=$ignore WHERE FaceOccurrenceId=$id AND ($ignore=0 OR NOT EXISTS(
                    SELECT 1 FROM PersonAssociation WHERE FaceOccurrenceId=$id))
                """, ("$ignore", ignore ? 1 : 0), ("$id", Bytes(face))) != 1)
                throw new InvalidOperationException("Visage introuvable ou encore associé. Dissociez-le avant de l’ignorer.");
        return true;
    }, _ => new(CatalogPeopleChangeKind.Ignored, [], [], faces), token);

    /// <summary>Rejects changed ownership, detection, ignore state or original content for an observed face.</summary>
    private static void ValidateFaces(SqliteConnection db, SqliteTransaction tx, IReadOnlyList<CatalogOccurrenceSummary>? observed, CancellationToken token)
    {
        if (observed is null) return;
        foreach (var face in observed)
        {
            token.ThrowIfCancellationRequested();
            using var command = Command(db, tx, $"""
                SELECT f.PhotographId,f.DetectionId,p.CurrentDetectionId IS f.DetectionId,f.IsIgnored,
                       a.PersonId,p.ContentVerificationPending,p.ContentVersion,a.PersonAssociationId,a.ConfirmedUtc IS NOT NULL,a.ModifiedUtc,p.FileLength,p.LastWriteUtc,coalesce(p.Orientation,1),({HumanGroupingConflict})
                FROM FaceOccurrence f JOIN Photograph p USING(PhotographId)
                LEFT JOIN PersonAssociation a USING(FaceOccurrenceId) WHERE f.FaceOccurrenceId=$id
                """, [("$id", Bytes(face.FaceOccurrenceId))]);
            using var row = command.ExecuteReader();
            if (!row.Read() || row.GetBoolean(13) != face.HasHumanConflict || OptionalId(row, 0) != face.PhotographId || OptionalId(row, 1) != face.DetectionId ||
                row.GetBoolean(2) != face.IsCurrent || row.GetBoolean(3) != face.IsIgnored || OptionalId(row, 4) != face.PersonId ||
                row.GetBoolean(5) != face.VerificationPending || row.GetInt64(6) != face.ContentVersion ||
                OptionalId(row, 7) != face.AssociationId || row.GetBoolean(8) != face.IsHumanConfirmed ||
                (row.IsDBNull(9) ? (long?)null : row.GetInt64(9)) != face.LinkModifiedUtc ||
                face.ValidationSource is { } source && (source.Stamp != new SourceStamp(row.GetInt64(10), row.GetInt64(11)) ||
                    source.Orientation != row.GetInt32(12)))
                throw StaleObservation();
        }
    }

    /// <summary>Resolves an existing catalog photograph using the same ordered storage roots as the indexer.</summary>
    public Guid? FindPhotographId(string path)
    {
        path = System.IO.Path.GetFullPath(path);
        using var db = Connect(readOnly: true);
        using var tx = db.BeginTransaction(deferred: true);
        foreach (var root in ReadRoots(db, tx).Where(root => ContainsPath(root.RootPath, path)))
            if (Find(db, tx, root, RelativePath(root, path)) is { } photo) return photo.PhotographId;
        return null;
    }

    /// <summary>Inserts a new stable identity and optional first name.</summary>
    private Guid InsertPerson(SqliteConnection db, SqliteTransaction tx, string? name, Guid? reserved = null)
    {
        var person = reserved ?? identifiers.Next();
        Execute(db, tx, "INSERT INTO Person(PersonId,CreatedUtc,ModifiedUtc) VALUES($id,$now,$now)",
            ("$id", Bytes(person)), ("$now", Now()));
        if (!string.IsNullOrWhiteSpace(name))
            Execute(db, tx, """
                INSERT INTO PersonName(PersonNameId,PersonId,DisplayName,NormalizedName,IsPrimary,NameType,CreatedUtc)
                VALUES($id,$person,$name,$key,1,0,$now)
                """, ("$id", Bytes(identifiers.Next())), ("$person", Bytes(person)),
                ("$name", name.Trim()), ("$key", PersonKey(name)), ("$now", Now()));
        return person;
    }

    /// <summary>Rejects a missing person even when an operation has no associations.</summary>
    private static void RequirePerson(SqliteConnection db, SqliteTransaction tx, Guid person)
    {
        if (Scalar(db, tx, "SELECT 1 FROM Person WHERE PersonId=$id AND NOT EXISTS(SELECT 1 FROM PersonMerge WHERE SourcePersonId=$id)", ("$id", Bytes(person))) is null)
            throw new InvalidOperationException("Personne introuvable.");
    }

    /// <summary>A positive decision covers the active destination and all sources flattened into it by merge.</summary>
    private static bool ClearDestinationVetoes(SqliteConnection db, SqliteTransaction tx, Guid person, Guid face) =>
        Execute(db, tx, """
            DELETE FROM GroupingRejection WHERE FaceOccurrenceId=$face AND
                (PersonId=$person OR PersonId IN (SELECT SourcePersonId FROM PersonMerge WHERE TargetPersonId=$person))
            """, ("$face", Bytes(face)), ("$person", Bytes(person))) != 0;

    /// <summary>Binds selected faces by stable occurrence ID after checking their current eligibility.</summary>
    private bool AttachFaces(SqliteConnection db, SqliteTransaction tx, Guid person, IReadOnlyList<Guid> faces)
    {
        RequirePerson(db, tx, person);
        var affected = new HashSet<Guid>();
        bool corrected = false;
        foreach (var face in faces.Distinct())
        {
            corrected |= ClearDestinationVetoes(db, tx, person, face);
            var owner = Scalar(db, tx, """
                SELECT a.PersonId FROM FaceOccurrence f JOIN Photograph p USING(PhotographId)
                LEFT JOIN PersonAssociation a USING(FaceOccurrenceId)
                WHERE f.FaceOccurrenceId=$face AND f.IsIgnored=0 AND p.CurrentDetectionId=f.DetectionId
                  AND p.ContentVerificationPending=0
                """, ("$face", Bytes(face)));
            if (owner is byte[] existing)
            {
                if (Id(existing) != person)
                    throw new InvalidOperationException("Ce visage appartient déjà à une autre personne. Réaffectez-le explicitement.");
                if (ConfirmGroupingFace(db, tx, person, face) is { } confirmedPhoto) affected.Add(confirmedPhoto);
                continue;
            }
            if (owner is null)
                throw new InvalidOperationException("La sélection contient un visage indisponible, ignoré ou historique.");
            var photo = Scalar(db, tx, """
                INSERT INTO PersonAssociation(PersonAssociationId,PersonId,PhotographId,FaceOccurrenceId,Origin,ConfirmedUtc,CreatedUtc,ModifiedUtc)
                SELECT $id,$person,f.PhotographId,f.FaceOccurrenceId,0,$now,$now,$now
                FROM FaceOccurrence f JOIN Photograph p USING(PhotographId)
                WHERE f.FaceOccurrenceId=$face AND f.IsIgnored=0 AND p.CurrentDetectionId=f.DetectionId
                  AND p.ContentVerificationPending=0
                RETURNING PhotographId
                """, ("$id", Bytes(identifiers.Next())), ("$person", Bytes(person)), ("$face", Bytes(face)), ("$now", Now()));
            if (photo is not byte[] key) throw new InvalidOperationException("La sélection contient un visage ignoré ou devenu historique.");
            RetireGroupingAmbiguity(db, tx, face);
            affected.Add(Id(key));
        }
        foreach (var photo in affected) RefreshSearch(db, tx, photo);
        return corrected || affected.Count != 0;
    }
}
