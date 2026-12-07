using System.Globalization;
using ImageCatalog.Core;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

/// <summary>Editable fields of an active identity and its primary name.</summary>
public sealed record PersonIdentity(string? FirstName, string? LastName, string? DisplayName, string? BirthDate, string? Notes);

public sealed partial class CatalogStore
{
    /// <summary>Reads the current fields used as the baseline for an explicit edit.</summary>
    public PersonIdentity ReadPersonIdentity(Guid person)
    {
        using var db = Connect(readOnly: true);
        return ReadIdentity(db, null, person);
    }

    /// <summary>Saves one coherent identity update and retains any replaced primary name.</summary>
    public void SavePersonIdentity(Guid person, PersonIdentity observed, PersonIdentity edited, CancellationToken token)
    {
        if (edited.BirthDate is { } date && !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            throw new ArgumentException("Indiquez une date au format AAAA-MM-JJ.");
        if (edited.DisplayName is null && (edited.FirstName is not null || edited.LastName is not null))
            edited = edited with { DisplayName = string.Join(" ", new[] { edited.FirstName, edited.LastName }.OfType<string>()) };
        WritePeople((db, tx) =>
        {
            if (ReadIdentity(db, tx, person) != observed) throw StaleObservation();
            if (edited == observed) return false;
            var id = Bytes(person);
            Execute(db, tx, "UPDATE Person SET BirthDate=$birth,Notes=$notes,ModifiedUtc=$utc WHERE PersonId=$id",
                ("$birth", edited.BirthDate), ("$notes", edited.Notes), ("$utc", Now()), ("$id", id));
            if (edited.DisplayName != observed.DisplayName || edited.FirstName != observed.FirstName || edited.LastName != observed.LastName)
            {
                Execute(db, tx, "UPDATE PersonName SET IsPrimary=0,NameType=1 WHERE PersonId=$id AND IsPrimary=1", ("$id", id));
                if (edited.DisplayName is { } name)
                    Execute(db, tx, """
                        INSERT INTO PersonName(PersonNameId,PersonId,DisplayName,NormalizedName,FirstName,LastName,IsPrimary,NameType,CreatedUtc)
                        VALUES($nameId,$id,$display,$key,$first,$last,1,0,$utc)
                        """, ("$nameId", Bytes(identifiers.Next())), ("$id", id), ("$display", name), ("$key", PersonKey(name)),
                        ("$first", edited.FirstName), ("$last", edited.LastName), ("$utc", Now()));
                RefreshPersonSearch(db, tx, person);
            }
            return true;
        }, _ => new(CatalogPeopleChangeKind.Identity, [person], [], []), token, changed => changed);
    }

    private static PersonIdentity ReadIdentity(SqliteConnection db, SqliteTransaction? tx, Guid person)
    {
        using var command = Command(db, tx, """
            SELECT n.FirstName,n.LastName,n.DisplayName,p.BirthDate,p.Notes
            FROM Person p LEFT JOIN PersonName n ON n.PersonId=p.PersonId AND n.IsPrimary=1
            WHERE p.PersonId=$id AND NOT EXISTS(SELECT 1 FROM PersonMerge WHERE SourcePersonId=p.PersonId)
            """, [("$id", Bytes(person))]);
        using var row = command.ExecuteReader();
        if (!row.Read()) throw StaleObservation();
        string? Value(int i) => row.IsDBNull(i) ? null : row.GetString(i);
        return new(Value(0), Value(1), Value(2), Value(3), Value(4));
    }
}
