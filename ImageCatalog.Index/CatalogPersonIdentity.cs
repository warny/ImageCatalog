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
        if (edited.BirthDate is { } date && !DateOnly.TryParseExact(date,  ["yyyy-MM-dd", System.Globalization.CultureInfo.CurrentCulture.DateTimeFormat.ShortDatePattern], CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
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

    /// <summary>Updates a name variant against the fields that the editor actually observed.</summary>
    public void SaveNameVariant(Guid person, CatalogPersonName? observed, string display, PersonNameType kind,
        string? validFrom, string? validTo, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(display);
        if (kind is < PersonNameType.Former or > PersonNameType.SpellingVariant)
            throw new ArgumentOutOfRangeException(nameof(kind));
        ValidateNameDates(validFrom, validTo);
        display = display.Trim();
        WritePeople((db, tx) =>
        {
            RequirePerson(db, tx, person);
            byte[] owner = Bytes(person);
            if (observed is null)
                Execute(db, tx, """
                    INSERT INTO PersonName(PersonNameId,PersonId,DisplayName,NormalizedName,IsPrimary,NameType,CreatedUtc,ValidFrom,ValidTo)
                    VALUES($id,$person,$display,$key,0,$kind,$now,$from,$to)
                    """, ("$id", Bytes(identifiers.Next())), ("$person", owner), ("$display", display),
                    ("$key", PersonKey(display)), ("$kind", (int)kind), ("$now", Now()), ("$from", validFrom), ("$to", validTo));
            else if (observed.PersonId != person || observed.IsPrimary || Execute(db, tx, """
                UPDATE PersonName SET DisplayName=$display,NormalizedName=$key,NameType=$kind,ValidFrom=$from,ValidTo=$to
                WHERE PersonNameId=$id AND PersonId=$person AND IsPrimary=0 AND DisplayName=$old AND NameType=$oldKind
                      AND ValidFrom IS $oldFrom AND ValidTo IS $oldTo
                """, ("$id", Bytes(observed.PersonNameId)), ("$person", owner), ("$display", display),
                ("$key", PersonKey(display)), ("$kind", (int)kind), ("$from", validFrom), ("$to", validTo),
                ("$old", observed.DisplayName), ("$oldKind", (int)observed.NameType),
                ("$oldFrom", observed.ValidFrom), ("$oldTo", observed.ValidTo)) != 1)
                throw StaleObservation();
            TouchPerson(db, tx, person);
            RefreshPersonSearch(db, tx, person);
            return true;
        }, _ => new(CatalogPeopleChangeKind.Name, [person], [], []), token);
    }

    private static void ValidateNameDates(string? from, string? to)
    {
        bool Valid(string? input) => input is null ||
            DateOnly.TryParseExact(input, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
        if (!Valid(from) || !Valid(to) || from is not null && to is not null && string.CompareOrdinal(from, to) > 0)
            throw new ArgumentException("Indiquez des dates de validité ordonnées au format AAAA-MM-JJ.");
    }

    private static PersonIdentity ReadIdentity(SqliteConnection db, SqliteTransaction? tx, Guid person)
    {
        using var command = Command(db, tx, """
            SELECT n.FirstName,n.LastName,n.DisplayName,p.BirthDate,p.Notes
            FROM Person p LEFT JOIN PersonName n ON n.PersonId=p.PersonId AND n.IsPrimary=1
            WHERE p.PersonId=$id AND NOT EXISTS(SELECT 1 FROM PersonLifecycle WHERE PersonId=$id AND State=2) AND NOT EXISTS(SELECT 1 FROM PersonMerge WHERE SourcePersonId=p.PersonId)
            """, [("$id", Bytes(person))]);
        using var row = command.ExecuteReader();
        if (!row.Read()) throw StaleObservation();
        string? Value(int i) => row.IsDBNull(i) ? null : row.GetString(i);
        return new(Value(0), Value(1), Value(2), Value(3), Value(4));
    }
}
