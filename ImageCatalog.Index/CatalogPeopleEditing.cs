using ImageCatalog.Core;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore : ICatalogPeopleEditor
{
    /// <summary>Creates a person and confirms the supplied anonymous occurrences atomically.</summary>
    public Guid CreatePersonWithFaces(string? name, IReadOnlyList<Guid> faces) => Write((db, tx) =>
    {
        Guid person = InsertPerson(db, tx, name);
        AttachFaces(db, tx, person, faces);
        return person;
    });

    /// <summary>Confirms a selection of currently anonymous, non-ignored occurrences as a single transaction.</summary>
    public void AssociateFaces(Guid person, IReadOnlyList<Guid> faces) =>
        Write((db, tx) => { AttachFaces(db, tx, person, faces); return true; });

    /// <summary>Removes all selected associations atomically.</summary>
    public void DissociateMany(IReadOnlyList<Guid> associations) => ChangeAssociations(null, null, associations, default);

    /// <summary>Moves explicit links from one or more owners in one transaction.</summary>
    public void ReassignMany(Guid target, IReadOnlyList<Guid> associations) => ChangeAssociations(null, target, associations, default);

    /// <summary>Reads the exact original fingerprint and a single face for on-demand portrait reconstruction.</summary>
    public PhotoFaceDetection? PortraitSource(Guid occurrence)
    {
        using var db = Connect(readOnly: true);
        using var command = Command(db, null, """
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
        EditAssociations(db, tx, source, target, associations, default);
        return target;
    });

    /// <summary>Merges a source into the surviving identity while retaining applicable whole-photo confirmations.</summary>
    public void MergePeople(Guid source, Guid target) => Write((db, tx) =>
    {
        if (source == target) throw new InvalidOperationException("Choisissez deux personnes distinctes.");
        RequirePerson(db, tx, source);
        RequirePerson(db, tx, target);
        var from = Bytes(source);
        var to = Bytes(target);
        var photos = new List<Guid>();
        using (var command = Command(db, tx, "SELECT DISTINCT PhotographId FROM PersonAssociation WHERE PersonId IN ($from,$to)", [("$from", from), ("$to", to)]))
        using (var rows = command.ExecuteReader())
            while (rows.Read()) photos.Add(Id((byte[])rows[0]));
        var representative = Scalar(db, tx, "SELECT RepresentativeFaceOccurrenceId FROM Person WHERE PersonId=$from", ("$from", from)) as byte[];
        Execute(db, tx, "UPDATE Person SET RepresentativeFaceOccurrenceId=NULL WHERE PersonId=$from", ("$from", from));
        Execute(db, tx, """
            UPDATE PersonAssociation AS target SET ConfirmedContentVersion=(
                SELECT source.ConfirmedContentVersion FROM PersonAssociation source
                WHERE source.PersonId=$from AND source.PhotographId=target.PhotographId AND source.FaceOccurrenceId IS NULL
            ),ModifiedUtc=$now
            WHERE target.PersonId=$to AND target.FaceOccurrenceId IS NULL AND EXISTS(
                SELECT 1 FROM PersonAssociation source JOIN Photograph p USING(PhotographId)
                WHERE source.PersonId=$from AND source.PhotographId=target.PhotographId AND source.FaceOccurrenceId IS NULL
                  AND source.ConfirmedContentVersion=p.ContentVersion
            )
            """, ("$from", from), ("$to", to), ("$now", Now()));
        Execute(db, tx, """
            DELETE FROM PersonAssociation AS source WHERE source.PersonId=$from AND source.FaceOccurrenceId IS NULL
            AND EXISTS (SELECT 1 FROM PersonAssociation target WHERE target.PersonId=$to
                AND target.PhotographId=source.PhotographId AND target.FaceOccurrenceId IS NULL)
            """, ("$from", from), ("$to", to));
        Execute(db, tx, "UPDATE PersonAssociation SET PersonId=$to,ModifiedUtc=$now WHERE PersonId=$from",
            ("$from", from), ("$to", to), ("$now", Now()));
        Execute(db, tx, """
            UPDATE PersonName SET IsPrimary=0,NameType=1 WHERE PersonId=$from AND IsPrimary=1
            AND EXISTS(SELECT 1 FROM PersonName WHERE PersonId=$to AND IsPrimary=1)
            """, ("$from", from), ("$to", to));
        Execute(db, tx, """
            DELETE FROM PersonName AS source WHERE source.PersonId=$from AND source.IsPrimary=0
            AND EXISTS (SELECT 1 FROM PersonName target WHERE target.PersonId=$to
                AND target.DisplayName=source.DisplayName AND target.NameType=source.NameType
                AND target.FirstName IS source.FirstName AND target.LastName IS source.LastName
                AND target.ValidFrom IS source.ValidFrom AND target.ValidTo IS source.ValidTo)
            """, ("$from", from), ("$to", to));
        Execute(db, tx, "UPDATE PersonName SET PersonId=$to WHERE PersonId=$from", ("$from", from), ("$to", to));
        Execute(db, tx, """
            UPDATE Person SET RepresentativeFaceOccurrenceId=coalesce(RepresentativeFaceOccurrenceId,$face),
                BirthDate=coalesce(BirthDate,(SELECT BirthDate FROM Person WHERE PersonId=$from)),
                Notes=CASE WHEN Notes IS NULL THEN (SELECT Notes FROM Person WHERE PersonId=$from)
                    WHEN (SELECT Notes FROM Person WHERE PersonId=$from) IS NULL THEN Notes
                    ELSE Notes || char(10) || (SELECT Notes FROM Person WHERE PersonId=$from) END,ModifiedUtc=$now
            WHERE PersonId=$to
            """, ("$to", to), ("$from", from), ("$face", representative), ("$now", Now()));
        Execute(db, tx, "DELETE FROM Person WHERE PersonId=$from", ("$from", from));
        foreach (var photo in photos) RefreshSearch(db, tx, photo);
        return true;
    });

    /// <summary>Promotes an existing name in place or removes an explicitly selected non-primary alias.</summary>
    public void EditPersonName(Guid person, Guid name, bool remove) => Write((db, tx) =>
    {
        var owner = Bytes(person);
        var id = Bytes(name);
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
    });

    /// <inheritdoc />
    public void RenamePersonAlias(Guid person, Guid name, string displayName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        Write((db, tx) =>
        {
            if (Execute(db, tx, """
                UPDATE PersonName SET DisplayName=$name,NormalizedName=$key
                WHERE PersonNameId=$id AND PersonId=$person AND IsPrimary=0
                """, ("$name", displayName.Trim()), ("$key", PersonKey(displayName)),
                ("$id", Bytes(name)), ("$person", Bytes(person))) != 1)
                throw new InvalidOperationException("Alias introuvable. Utilisez Renommer pour le nom principal.");
            TouchPerson(db, tx, person);
            RefreshPersonSearch(db, tx, person);
            return true;
        });
    }

    /// <summary>Applies or removes exclusion from the anonymous review queue without deleting face data.</summary>
    public void SetFacesIgnored(IReadOnlyList<Guid> faces, bool ignore) => Write((db, tx) =>
    {
        foreach (var face in faces.Distinct())
            if (Execute(db, tx, """
                UPDATE FaceOccurrence SET IsIgnored=$ignore WHERE FaceOccurrenceId=$id AND ($ignore=0 OR NOT EXISTS(
                    SELECT 1 FROM PersonAssociation WHERE FaceOccurrenceId=$id))
                """, ("$ignore", ignore ? 1 : 0), ("$id", Bytes(face))) != 1)
                throw new InvalidOperationException("Visage introuvable ou encore associé. Dissociez-le avant de l’ignorer.");
        return true;
    });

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
    private static Guid InsertPerson(SqliteConnection db, SqliteTransaction tx, string? name)
    {
        var person = Guid.CreateVersion7();
        Execute(db, tx, "INSERT INTO Person(PersonId,CreatedUtc,ModifiedUtc) VALUES($id,$now,$now)",
            ("$id", Bytes(person)), ("$now", Now()));
        if (!string.IsNullOrWhiteSpace(name))
            Execute(db, tx, """
                INSERT INTO PersonName(PersonNameId,PersonId,DisplayName,NormalizedName,IsPrimary,NameType,CreatedUtc)
                VALUES($id,$person,$name,$key,1,0,$now)
                """, ("$id", Bytes(Guid.CreateVersion7())), ("$person", Bytes(person)),
                ("$name", name.Trim()), ("$key", PersonKey(name)), ("$now", Now()));
        return person;
    }

    /// <summary>Rejects a missing person even when an operation has no associations.</summary>
    private static void RequirePerson(SqliteConnection db, SqliteTransaction tx, Guid person)
    {
        if (Scalar(db, tx, "SELECT 1 FROM Person WHERE PersonId=$id", ("$id", Bytes(person))) is null)
            throw new InvalidOperationException("Personne introuvable.");
    }

    /// <summary>Binds selected faces by stable occurrence ID after checking their current eligibility.</summary>
    private static void AttachFaces(SqliteConnection db, SqliteTransaction tx, Guid person, IReadOnlyList<Guid> faces)
    {
        RequirePerson(db, tx, person);
        var affected = new HashSet<Guid>();
        foreach (var face in faces.Distinct())
        {
            var photo = Scalar(db, tx, """
                INSERT INTO PersonAssociation(PersonAssociationId,PersonId,PhotographId,FaceOccurrenceId,Origin,ConfirmedUtc,CreatedUtc,ModifiedUtc)
                SELECT $id,$person,f.PhotographId,f.FaceOccurrenceId,0,$now,$now,$now
                FROM FaceOccurrence f JOIN Photograph p USING(PhotographId)
                WHERE f.FaceOccurrenceId=$face AND f.IsIgnored=0 AND p.CurrentDetectionId=f.DetectionId
                  AND p.ContentVerificationPending=0
                RETURNING PhotographId
                """, ("$id", Bytes(Guid.CreateVersion7())), ("$person", Bytes(person)), ("$face", Bytes(face)), ("$now", Now()));
            if (photo is not byte[] key) throw new InvalidOperationException("La sélection contient un visage ignoré ou devenu historique.");
            affected.Add(Id(key));
        }
        foreach (var photo in affected) RefreshSearch(db, tx, photo);
    }
}
