using System.Diagnostics;
using System.Text.Json;
using ImageCatalog.Core;
using ImageCatalog.Index;
using ImageMagick;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Tests;

/// <summary>Measures catalog Personnes queries and commands with synthetic photographs.</summary>
internal static class PeopleWorkspaceBenchmark
{
    internal static async Task RunAsync(bool largeOnly = false)
    {
        foreach (int count in largeOnly ? new[] { 50000 } : new[] { 100, 500, 5000, 50000 })
        {
            var temp = Directory.CreateTempSubdirectory("imagecatalog-people-bench-");
            try
            {
                if (count == 50000) MeasureLarge(temp.FullName, count);
                else await MeasureAsync(temp.FullName, count);
            }
            finally { temp.Delete(recursive: true); }
        }
    }

    private static async Task MeasureAsync(string folder, int count)
    {
        string[] paths = Enumerable.Range(0, count).Select(i => Path.Combine(folder, $"image-{i:D6}.jpg")).ToArray();
        using (var picture = new MagickImage(MagickColors.White, 80, 40)) picture.Write(paths[0]);
        foreach (var path in paths.Skip(1)) File.Copy(paths[0], path);
        var catalog = CatalogStore.Create(Path.Combine(folder, "people.imc"));
        var root = catalog.GetOrAddRoot(folder);
        var stats = await new CatalogIndexer(catalog, root).RunAsync(paths, default);
        if (stats.Errors != 0) throw new InvalidDataException("Échec d’indexation du scénario Personnes.");
        var people = Enumerable.Range(0, Math.Max(20, count / 10)).Select(i =>
        {
            var id = catalog.CreatePersonWithFaces($"Personne {i:D4}", []);
            catalog.AddPersonName(id, $"Alias {i:D4}", primary: false);
            return id;
        }).ToArray();
        var faces = new List<Guid>(count * 2);
        var region = new DetectedFace(new(.2f, .2f, .2f, .2f), .8f);
        foreach (string path in paths)
        {
            Guid photo = catalog.FindPhotographId(path)!.Value;
            var occurrences = catalog.ImportDetection(photo,
                PhotoFaceDetection.FromInference(path, SourceStamp.Read(path), 80, 40, "fixture", [region, region, region]));
            faces.AddRange(occurrences.Select(face => face.FaceOccurrenceId));
        }
        foreach (var (person, index) in people.Select((person, index) => (person, index)))
            catalog.AssociateFaces(person, [faces[index]]);

        MeasureQueries(catalog, count, people, faces);
    }

    /// <summary>Seeds a relational large sample in one transaction without image or XMP reads.</summary>
    private static void MeasureLarge(string folder, int count)
    {
        var catalog = CatalogStore.Create(Path.Combine(folder, "people.imc"));
        var root = catalog.GetOrAddRoot(folder);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = catalog.Path, Pooling = false, ForeignKeys = true }.ToString());
        db.Open();
        using (var tx = db.BeginTransaction())
        using (var seed = db.CreateCommand())
        {
            seed.Transaction = tx;
            seed.Parameters.AddWithValue("$root", root.StorageRootId.ToByteArray(bigEndian: true));
            seed.Parameters.AddWithValue("$count", count);
            seed.Parameters.AddWithValue("$people", count / 10);
            seed.CommandText = """
                CREATE TEMP TABLE Fixture(i INTEGER PRIMARY KEY, photo BLOB, detection BLOB, person BLOB);
                WITH RECURSIVE seq(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM seq WHERE i<$count)
                INSERT INTO Fixture SELECT i,randomblob(16),randomblob(16),randomblob(16) FROM seq;
                INSERT INTO Photograph(PhotographId,StorageRootId,RelativePath,PathKey,FileName,FileLength,LastWriteUtc,MetadataState,Availability,IndexedUtc)
                SELECT photo,$root,'image-'||i,'image-'||i,'image-'||i,0,0,0,0,0 FROM Fixture;
                INSERT INTO Detection(DetectionId,PhotographId,VersionKey,DetectorIdentity,SourceLength,SourceLastWriteUtc,Width,Height,CreatedUtc,Origin,OccurrenceCount)
                SELECT detection,photo,randomblob(32),'fixture',0,0,80,40,0,0,3 FROM Fixture;
                INSERT INTO FaceOccurrence(FaceOccurrenceId,DetectionId,PhotographId,SortOrder,X,Y,Width,Height,Confidence)
                SELECT randomblob(16),detection,photo,k,.2,.2,.2,.2,.8 FROM Fixture CROSS JOIN (SELECT 0 AS k UNION ALL SELECT 1 UNION ALL SELECT 2);
                UPDATE Photograph SET CurrentDetectionId=(SELECT detection FROM Fixture WHERE i=PhotographRowId);
                INSERT INTO Person(PersonId,CreatedUtc,ModifiedUtc) SELECT person,0,0 FROM Fixture WHERE i<=$people;
                INSERT INTO PersonName(PersonNameId,PersonId,DisplayName,NormalizedName,IsPrimary,NameType,CreatedUtc)
                SELECT randomblob(16),person,printf('Personne %04d',i),printf('PERSONNE %04d',i),1,0,0 FROM Fixture WHERE i<=$people
                UNION ALL SELECT randomblob(16),person,printf('Alias %04d',i),printf('ALIAS %04d',i),0,2,0 FROM Fixture WHERE i<=$people;
                INSERT INTO PersonAssociation(PersonAssociationId,PersonId,PhotographId,FaceOccurrenceId,Origin,ConfirmedUtc,CreatedUtc,ModifiedUtc)
                SELECT randomblob(16),person,photo,FaceOccurrenceId,0,0,0,0
                FROM Fixture JOIN FaceOccurrence ON DetectionId=detection AND SortOrder=0 WHERE i<=$people;
                """;
            seed.ExecuteNonQuery();
            tx.Commit();
        }
        catalog.RebuildSearch();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT person FROM Fixture ORDER BY i LIMIT $count";
        command.Parameters.AddWithValue("$count", count / 10);
        var people = new List<Guid>(count / 10);
        using (var rows = command.ExecuteReader())
            while (rows.Read()) people.Add(new((byte[])rows[0], bigEndian: true));

        command.CommandText = """
            EXPLAIN QUERY PLAN SELECT f.FaceOccurrenceId
            FROM Photograph p JOIN FaceOccurrence f ON f.DetectionId=p.CurrentDetectionId
            WHERE p.ContentVerificationPending=0 AND f.IsIgnored=0
            AND NOT EXISTS(SELECT 1 FROM PersonAssociation a WHERE a.FaceOccurrenceId=f.FaceOccurrenceId)
            ORDER BY p.PhotographRowId LIMIT 60
            """;
        using (var plan = command.ExecuteReader())
            while (plan.Read()) Console.WriteLine($"plan.file-anonymous | {plan.GetString(3)}");

        var faces = new List<Guid>(people);
        for (int page = 0; page < 6; page++)
            faces.AddRange(catalog.ListOccurrences(new(Current: true, Anonymous: true, Ignored: false,
                Offset: page * 120, Limit: 120, VerificationPending: false)).Select(face => face.FaceOccurrenceId));
        MeasureQueries(catalog, count, people.ToArray(), faces);
    }

    /// <summary>Measures the production directory, face queries and edit transactions.</summary>
    private static void MeasureQueries(CatalogStore catalog, int count, Guid[] people, List<Guid> faces)
    {
        var projection = new PeopleProjectionQuery("", null, 0, null, false,
            new(Current: true, Anonymous: true, Ignored: false, Limit: 60, VerificationPending: false),
            0, null, 60, false, PeopleProjectionView.Faces);
        Measure("first-workspace-page", () => catalog.ReadPeopleProjection(projection, default));
        Measure("ten-workspace-pages", () =>
        {
            for (int page = 0; page < 10; page++)
                catalog.ReadPeopleProjection(projection with { Occurrences = projection.Occurrences with { Offset = 60 * page } }, default);
            return 10;
        });
        Measure("directory", () => catalog.ListPeople(limit: 60));
        Measure("counts", () => catalog.PeopleCounts());
        Measure("name", () => catalog.SearchPeople("Personne 0001", null, limit: 60));
        Measure("alias", () => catalog.SearchPeople("Alias 0001", null, limit: 60));
        Measure("anonymous", () => catalog.ListOccurrences(new(Current: true, Anonymous: true, Ignored: false, Limit: 60, VerificationPending: false)));
        Measure("transverse", () => catalog.PersonPhotographLocations(people[0], 0, 60));
        int offset = people.Length;
        foreach (int batch in new[] { 1, 10, 100, 500 })
        {
            if (offset + batch > faces.Count) continue;
            var selection = faces.GetRange(offset, batch);
            Measure($"associate-{batch}", () => { catalog.AssociateFaces(people[0], selection); return batch; });
            offset += batch;
        }
        var preview = catalog.PreviewPersonMerge(people[1], people[0]);
        Measure("merge", () => catalog.MergePeople(preview, new(), default));

        void Measure<T>(string operation, Func<T> run)
        {
            long writes = catalog.WriteCount;
            var timer = Stopwatch.StartNew();
            var result = run();
            timer.Stop();
            GC.KeepAlive(result);
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                operation, photographs = count, occurrences = count * 3, people = people.Length,
                ms = timer.Elapsed.TotalMilliseconds, writes = catalog.WriteCount - writes
            }));
        }
    }
}
