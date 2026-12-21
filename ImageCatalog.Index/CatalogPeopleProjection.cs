using ImageCatalog.Core;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

/// <summary>Identifies the secondary projections loaded alongside the visible people directory.</summary>
public enum PeopleProjectionView { Faces, Photos, Names, Viewer }

/// <summary>Captures a bounded request for one people workspace projection.</summary>
public sealed record PeopleProjectionQuery(string Search, bool? Named, int Offset, Guid? Person, bool PersonFaces,
    CatalogOccurrenceQuery Occurrences, long Cursor, Guid? Photograph, int Limit, bool IncludeHistorical, PeopleProjectionView View, PersonState? State = PersonState.Active);

/// <summary>Pairs an editable association with its display name from the same observation.</summary>
public sealed record NamedPeopleAssociation(ConfirmedPersonAssociation Association, string? Name, bool HumanConfirmed = true);

/// <summary>Groups the directory and the active tab's materialized relational data.</summary>
public sealed record CatalogPeopleProjection(IReadOnlyList<CatalogPersonSummary> Directory,
    IReadOnlyList<CatalogOccurrenceSummary> Faces, IReadOnlyList<CatalogPersonName> Names,
    IReadOnlyList<(long Cursor, CatalogPhotographLocation Location)> Photos,
    IReadOnlyList<NamedPeopleAssociation> Associations, CatalogPhotographLocation? Photograph, PhotoFaceDetection? Geometry);

public sealed partial class CatalogStore
{
    /// <summary>Reads the directory and one tab from the same short-lived SQLite transaction.</summary>
    public CatalogPeopleProjection ReadPeopleProjection(PeopleProjectionQuery query, CancellationToken token) =>
        ReadPeopleProjection(query, token, null);

    /// <summary>Allows a deterministic concurrent writer after the snapshot's first observation.</summary>
    internal CatalogPeopleProjection ReadPeopleProjection(PeopleProjectionQuery query, CancellationToken token, Action? afterDirectory)
    {
        token.ThrowIfCancellationRequested();
        using var db = Connect(readOnly: true);
        using var tx = db.BeginTransaction(deferred: true);
        var directory = SearchPeople(db, tx, query.Search, query.Named, query.Offset, query.Limit, query.State);
        afterDirectory?.Invoke();
        token.ThrowIfCancellationRequested();
        Guid? owner = directory.Any(row => row.PersonId == query.Person) ? query.Person : null;
        return query.View switch
        {
            PeopleProjectionView.Photos when owner is { } person => new(directory, [], [],
                PersonPhotographLocations(db, tx, person, query.Cursor, query.Limit, query.IncludeHistorical,
                    query.Occurrences.FromDate, query.Occurrences.ToDate), [], null, null),
            PeopleProjectionView.Names when owner is { } person => new(directory, [], PersonNames(db, tx, person), [], [], null, null),
            PeopleProjectionView.Faces when !query.PersonFaces || owner.HasValue =>
                new(directory, ListOccurrences(db, tx, query.Occurrences), [], [], [], null, null),
            PeopleProjectionView.Viewer when query.Photograph is { } photo => ReadViewer(db, tx, directory, photo, query.Limit, query.Occurrences.FocusedOccurrence, token),
            _ => new(directory, [], [], [], [], null, null)
        };
    }

    /// <summary>Reads verified geometry and named links without touching original files or portrait BLOBs.</summary>
    private CatalogPeopleProjection ReadViewer(SqliteConnection db, SqliteTransaction tx,
        IReadOnlyList<CatalogPersonSummary> directory, Guid photo, int limit, Guid? focusedOccurrence, CancellationToken token)
    {
        var faces = ListOccurrences(db, tx, new(PhotographId: photo, Current: true, Limit: limit, FocusedOccurrence: focusedOccurrence));
        var geometry = faces.FirstOrDefault(face => face.IsCurrent) is { } first ? PortraitSource(db, tx, first.FaceOccurrenceId) : null;
        using var cmd = Command(db, tx, "SELECT " + AssociationExpectationColumns + ",n.DisplayName,a.ConfirmedUtc IS NOT NULL" + AssociationExpectationFrom +
            " LEFT JOIN PersonName n ON n.PersonId=a.PersonId AND n.IsPrimary=1 WHERE a.PhotographId=$photo ORDER BY a.PersonAssociationId",
            [("$photo", Bytes(photo))]);
        var links = new List<NamedPeopleAssociation>();
        using (var rows = cmd.ExecuteReader())
        {
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                var expected = ReadAssociationExpectation(rows);
                links.Add(new(new(expected.PersonAssociationId, photo, expected.PersonId, expected.FaceOccurrenceId?.ToString("N"))
                {
                    AppliesToCurrentContent = expected.AppliesToCurrentContent,
                    Expectation = expected
                }, Text(rows, 9), rows.GetBoolean(10)));
            }
        }
        return new(directory, faces, [], [], links, PhotographLocation(db, tx, photo), geometry);
    }
}
