using ImageCatalog.Core;
using ImageCatalog.Index;
using Microsoft.Data.Sqlite;
using System.Diagnostics;

namespace ImageCatalog.Tests;

/// <summary>Exercises the public reader on isolated catalogs with no mounted originals.</summary>
internal static class SearchTests
{
    /// <summary>Builds a deterministic distribution of offline results and identity links in one batch.</summary>
    private static (CatalogStore Store, Guid First, Guid Second) Seed(string root, int size)
    {
        var store = CatalogStore.Create(Path.Combine(root, $"search-{size}.imc"));
        var a = store.GetOrAddRoot(Path.Combine(root, "A"));
        var b = store.GetOrAddRoot(Path.Combine(root, "B"));
        var one = store.CreatePersonWithFaces("Alex", []);
        var two = store.CreatePersonWithFaces("Alex", []);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = store.Path }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            BEGIN;
            WITH RECURSIVE seq(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM seq WHERE i<$size)
            INSERT INTO Photograph(PhotographId,StorageRootId,RelativePath,PathKey,FileName,FileLength,LastWriteUtc,
                CaptureDate,Title,MetadataState,Availability,IndexedUtc,Width)
            SELECT randomblob(16),CASE i%2 WHEN 0 THEN $a ELSE $b END,i||'/x.jpg',i||'/x.jpg','x.jpg',5,1,
                CASE WHEN i%5<>0 THEN printf('%04d-07-12',2000+i%20) END,
                CASE WHEN i%3=0 THEN 'Randonnée au lac' WHEN i%5<>0 THEN 'Lac de montagne' END,0,2,1,640 FROM seq;
            INSERT INTO Keyword VALUES(randomblob(16),'Été','ÉTÉ',1),(randomblob(16),'Lac','LAC',1);
            INSERT INTO PhotographKeyword SELECT PhotographId,KeywordId,Name,0 FROM Photograph CROSS JOIN Keyword
                WHERE Name='Été' AND PhotographRowId%3=0 OR Name='Lac' AND PhotographRowId%3=1;
            INSERT INTO PersonAssociation(PersonAssociationId,PersonId,PhotographId,Origin,ConfirmedUtc,CreatedUtc,ModifiedUtc,ConfirmedContentVersion)
                SELECT randomblob(16),$one,PhotographId,0,1,1,1,1 FROM Photograph WHERE PhotographRowId%4=0;
            INSERT INTO PersonAssociation(PersonAssociationId,PersonId,PhotographId,Origin,ConfirmedUtc,CreatedUtc,ModifiedUtc,ConfirmedContentVersion)
                SELECT randomblob(16),$two,PhotographId,0,1,1,1,1 FROM Photograph WHERE PhotographRowId%6=0;
            COMMIT;
            """;
        cmd.Parameters.AddWithValue("$size", size);
        foreach (var (key, id) in new[] { ("$one",one), ("$two",two), ("$a",a.StorageRootId), ("$b",b.StorageRootId) })
            cmd.Parameters.AddWithValue(key, id.ToByteArray(true));
        cmd.ExecuteNonQuery();
        store.RebuildSearch();
        return (store, one, two);
    }

    /// <summary>Validates literal FTS, boolean groups, snapshots, redirects and versioned album backups.</summary>
    internal static void Run(string root, Action<bool,string> check, bool benchmark)
    {
        if (benchmark)
        {
            foreach (int count in new[] { 1000, 10000, 50000, 100000 }) Measure(root, count);
            return;
        }
        var (store, a, b) = Seed(root, 60);
        var empty = CatalogStore.Create(Path.Combine(root, "empty-search.imc"));
        check(empty.FindPhotos(new()).Total == 0, "Empty catalog");
        check(store.FindPhotos(new("randonnée")).Total == 20, "Literal search");
        check(store.FindPhotos(new("lac + \"randonnée\"*")).Total == 20, "Escaped special operators");
        check(store.FindPhotos(new("lac montagne", WordMatch.Phrase)).Total == 0, "Exact phrase");
        check(store.FindPhotos(new("au lac", WordMatch.Phrase)).Total == 20, "Exact positive");
        check(store.FindPhotos(new("lac avalanche", WordMatch.Any, "montagne", SearchField.Title)).Total == 20, "OR minus literal");
        check(store.FindPhotos(new("Alex", Field: SearchField.Persons)).Total == 20, "Homonyms in FTS");
        var person = new PhotoSearch(People: new([a], [], []));
        check(store.FindPhotos(person).Total == 15, "Distinct persistent identities");
        check(store.FindPhotos(new(People: new([a,b], [], []))).Total == 5, "Intersection");
        check(store.FindPhotos(new(People: new([], [a,b], [b]))).Total == 10, "Union minus forbidden");
        check(store.FindPhotos(new(Keywords: new(["e\u0301té"], ["Été","Lac"], ["Lac"]))).Total == 20, "Normalized exact terms");
        check(store.FindPhotos(person with { Text = "lac", From = new(2001,1,1), Month = 7 }).Total == 12, "Combined query");
        check(store.FindPhotos(new(Undated: true, Availability: PhotographAvailability.Unavailable)).Total == 12, "Missing date stays unknown");
        check(store.FindPhotos(new(Analysis: AnalysisPresence.Unverified)).Total == 60, "Unknown facts are not absent");
        check(store.FindPhotos(new(Review:true, AnonymousFaces:true)).Total == 0, "Review uses existing current views");
        var offline = person with { Local = LocalCheck.Unknown, Series = SeriesCheck.Unknown };
        var snapshot = store.SearchScope(offline, default);
        check(snapshot.Count == 15 && snapshot.All(t => t.Availability == PhotographAvailability.Unavailable),
            "Scope respects unknown legacy states and offline identity");
        var ids = store.SearchIds(offline, default);
        check(ids.SetEquals(snapshot.Select(t => t.Id)), "All matching IDs without loading thumbnails");
        ids.Remove(snapshot[0].Id);
        check(store.SearchScope(offline, default, ids).Count == 14 && snapshot.Count == 15, "Exclusion leaves frozen scope intact");
        var saved = store.SaveAlbum("Contrôle", new(offline));
        check(store.ReadAlbum(saved).Search.Local == LocalCheck.Unknown, "Album retains inspection criteria");
        store.DeleteAlbum(saved);
        var byName = new PhotoSearch(Order: PhotoOrder.File);
        check(store.FindPhotos(byName, 0, 30).Photos.Concat(store.FindPhotos(byName, 30, 30).Photos)
            .Select(h => h.Id).Distinct().Count() == 60, "Stable pagination without duplicates");
        var selection = store.FindPhotos(byName, 45, 1).Photos.Single();
        check(store.FindPhotos(byName, limit: 10, anchor: selection.Id).Offset == 40, "Refresh locates the selected identity across pages");
        check(store.FindPhotos(person).Photos.Any(h => h.Identities.ContainsKey(a) && h.Identities.ContainsKey(b)),
            "Result actions distinguish homonymous identities");
        check(store.FindPhotos(new(Directory: Path.Combine(root,"A"), Recursive:true)).Total == 30, "Logical root offline");
        try { store.FindPhotos(new(), token: new(true)); throw new Exception("Ignored cancellation"); }
        catch (OperationCanceledException) { check(true, "Cancelled"); }
        var album = store.SaveAlbum("Famille", new(person));
        var copy = store.SaveAlbum("Copie", store.ReadAlbum(album));
        var changed = store.SaveAlbum("Modifié", new(new("lac")), copy);
        try { store.DeleteAlbum(copy); throw new Exception("Stale album accepted"); }
        catch (InvalidOperationException) { check(true, "Optimistic concurrency"); }
        check(CatalogStore.Open(store.Path).ReadAlbum(changed).Search.Text == "lac", "Persistent changes");
        store.DeleteAlbum(changed);
        store.AddPersonName(a, "Renommé", primary:true);
        check(store.FindPhotos(store.ReadAlbum(album).Search).Total == 15, "Rename");
        string backup = Path.Combine(root, "albums-backup.imc");
        store.BackupTo(backup);
        var restored = CatalogStore.Restore(backup, Path.Combine(root, "albums.imc"));
        check(restored.Albums().Single().Id == album.Id && restored.FindPhotos(restored.ReadAlbum(album).Search).Total == 15, "Backup");
        var source = store.CreatePersonWithFaces("Ancien", []);
        var merged = store.SaveAlbum("Fusion", new(new(People: new([source], [], []))));
        store.MergePeople(source, a);
        check(store.FindPhotos(store.ReadAlbum(merged).Search).Total == 15, "Redirect follows the surviving identity");
        store.ChangePersonState(store.ReviewPersonState(a), PersonState.Unknown);
        check(store.FindPhotos(person).Total == 0 && store.FindPhotos(new("Renommé",Field:SearchField.Persons)).Total == 0,
            "Inactive names cannot contribute identity filters or FTS terms");
        store.DeletePerson(store.ReviewPersonState(a));
        try { store.FindPhotos(store.ReadAlbum(merged).Search); throw new Exception("Deleted identity resolved"); }
        catch (InvalidOperationException) { check(true, "Deletion never falls back to a homonym"); }
        using var db = new SqliteConnection($"Data Source={store.Path}");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "UPDATE SearchAlbum SET Version=2";
        cmd.ExecuteNonQuery();
        try { store.ReadAlbum(album); throw new Exception("Future version accepted"); }
        catch (InvalidDataException) { check(store.Albums().Count == 2, "Future version preserved"); }
    }

    /// <summary>Exercises the v11 upgrade and real EXIF and XMP projections, including offline reuse.</summary>
    internal static async Task MetadataAsync(string root, Action<bool,string> check)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root,"r8-metadata")).FullName;
        var store = CatalogStore.Create(Path.Combine(folder,"photo.imc"));
        string path = Path.Combine(folder,"vue.jpg");
        using (var picture = new ImageMagick.MagickImage(ImageMagick.MagickColors.White,120,80))
        {
            var profile = new ImageMagick.ExifProfile();
            profile.SetValue(ImageMagick.ExifTag.Model, "Camera 8");
            profile.SetValue(ImageMagick.ExifTag.DateTimeOriginal,"2020:06:02 11:15:00");
            picture.SetProfile(profile);
            picture.Write(path);
        }
        var storage = store.GetOrAddRoot(folder);
        var index = new CatalogIndexer(store,storage);
        var id = await index.SynchronizeAsync(path,default);
        check(store.FindPhotos(new(Model:"Camera 8", Analysis: AnalysisPresence.Absent)).Total == 1, "Embedded header without XMP");
        using (var db = new SqliteConnection($"Data Source={store.Path};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "DROP TABLE SearchAlbum; DROP TABLE PhotographFacts; PRAGMA user_version=11; UPDATE CatalogInfo SET SchemaVersion=11";
            cmd.ExecuteNonQuery();
        }
        store = CatalogStore.Open(store.Path);
        check(store.FindPhotos(new(Analysis:AnalysisPresence.Unverified)).Photos.Single().Id == id,
            "Migration preserves identities without claiming to have read companions");
        string companion = Path.ChangeExtension(path,"xmp");
        await File.WriteAllTextAsync(companion, """
            <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
              <rdf:Description rdf:about="" xmlns:ps="http://ns.adobe.com/photoshop/1.0/"
                xmlns:e="http://ns.adobe.com/exif/1.0/" ps:City="Annecy" e:GPSLatitude="45,54N"
                e:GPSLongitude="6,8E" e:ExposureTime="1/125" e:ISOSpeedRatings="250" e:FNumber="28/10" />
            </rdf:RDF>
            """);
        index = new CatalogIndexer(store,storage);
        await index.SynchronizeAsync(path,default);
        var filter = new PhotoSearch(City:"Annecy", Model:"Camera 8", Gps:true, Latitude:new(45,46), Longitude:new(6,7),
            Width:new(115,125), Height:new(80), Iso:new(200,300), Aperture:new(2,3), Exposure:new(null,.01),
            From:new(2020,6,2), Until:new(2020,6,2), Format:".jpg");
        check(store.FindPhotos(filter).Total == 1, "Technical, date and geographic intersection");
        await File.AppendAllTextAsync(companion," ");
        await index.SynchronizeAsync(path,default);
        var target = store.SearchScope(filter, default).Single();
        var assessment = (await new ImageCatalog.Formats.XmpFaceCache().InspectSeriesAsync([path], default)).Single();
        store.RecordInspection(target, assessment);
        check(store.FindPhotos(filter with { Metadata = CatalogMetadataState.Valid, Local = LocalCheck.Unknown }).Total == 0 &&
            store.FindPhotos(filter with { Metadata = CatalogMetadataState.Valid, Series = SeriesCheck.Unknown }).Total == 1,
            "Explicit inspection separates local and collective evidence");
        store.RecordInspection(target, assessment with { Configuration = ConfigurationCheck.Changed,
            Projection = ProjectionCheck.Synchronize, RevisionStale = true }, consolidate: false);
        var inspected = filter with { Projection = ProjectionCheck.Synchronize, Configuration = ConfigurationCheck.Changed,
            Series = SeriesCheck.Disabled };
        var stored = store.SaveAlbum("À synchroniser", new(inspected));
        check(store.FindPhotos(store.ReadAlbum(stored).Search).Total == 1 &&
            store.FindPhotos(inspected with { RevisionStale = true }).Total == 0, "Disabled consolidation is not a pending revision");
        File.Delete(path);
        File.Delete(companion);
        check(store.FindPhotos(filter).Total == 1, "XMP-only change retains EXIF without consulting offline media");
    }

    /// <summary>Keeps the fields of a readable original when its companion is damaged, then restores the companion's own.</summary>
    internal static async Task UnreadableCompanionAsync(string root, Action<bool,string> check)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root,"r8-unreadable")).FullName;
        var store = CatalogStore.Create(Path.Combine(folder,"photo.imc"));
        string path = Path.Combine(folder,"vue.jpg"), companion = Path.ChangeExtension(path,"xmp");
        using (var picture = new ImageMagick.MagickImage(ImageMagick.MagickColors.White,120,80))
        {
            var profile = new ImageMagick.ExifProfile();
            profile.SetValue(ImageMagick.ExifTag.Model,"Camera 8");
            picture.SetProfile(profile);
            picture.Write(path);
        }
        const string valid = """
            <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
              <rdf:Description rdf:about="" xmlns:ps="http://ns.adobe.com/photoshop/1.0/" ps:City="Annecy" />
            </rdf:RDF>
            """;
        var index = new CatalogIndexer(store,store.GetOrAddRoot(folder));
        await File.WriteAllTextAsync(companion,valid);
        await index.SynchronizeAsync(path,default);
        check(store.FindPhotos(new(Model:"Camera 8",City:"Annecy",Gps:false,Analysis:AnalysisPresence.Absent)).Total == 1,
            "A valid companion proves the absence of coordinates and analysis");
        await File.WriteAllTextAsync(companion,"<incomplet");
        try { await index.SynchronizeAsync(path,default); throw new Exception("Damaged companion accepted"); }
        catch (InvalidDataException) { check(true,"Damaged companion reported"); }
        check(store.FindPhotos(new(Model:"Camera 8",Analysis:AnalysisPresence.Unverified)).Total == 1,
            "A damaged companion keeps the original searchable by its own EXIF fields");
        check(store.FindPhotos(new(City:"Annecy")).Total == 0 && store.FindPhotos(new(Gps:false)).Total == 0,
            "A damaged companion supports no claim about its own fields");
        await File.WriteAllTextAsync(companion,valid);
        await index.SynchronizeAsync(path,default);
        check(store.FindPhotos(new(Model:"Camera 8",City:"Annecy",Analysis:AnalysisPresence.Absent)).Total == 1,
            "A repaired companion restores its fields");
    }

    /// <summary>Reports medians of five warm queries including count and managed allocations.</summary>
    private static void Measure(string root, int count)
    {
        var (store, id, second) = Seed(root, count);
        using var db = new SqliteConnection($"Data Source={store.Path};Pooling=False");
        db.Open();
        using var check = db.CreateCommand();
        check.CommandText = "PRAGMA integrity_check";
        if ((string?)check.ExecuteScalar() != "ok") throw new InvalidDataException("integrity_check");
        check.CommandText = "PRAGMA foreign_key_check";
        if (check.ExecuteScalar() != null) throw new InvalidDataException("foreign_key_check");
        Console.WriteLine($"SQLite {count} integrity_check ok, foreign_key_check ok");
        var people = new PhotoSearch(People: new([id],[],[]));
        var album = store.SaveAlbum("Mesure", new(people));
        var anchor = store.FindPhotos(new(), count - 1, 1).Photos.Single().Id;
        /// <summary>Measures complete public calls, including allocation and transaction setup.</summary>
        void Sample(string label, Action operation)
        {
            operation();
            List<double> samples = [];
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 5; i++)
            {
                var timer = Stopwatch.StartNew();
                operation();
                samples.Add(timer.Elapsed.TotalMilliseconds);
            }
            Console.WriteLine($"Scope {count} {label} {samples.Order().ElementAt(2):F2} ms {(GC.GetAllocatedBytesForCurrentThread()-before)/5} B");
        }
        Sample("album", () => store.ReadAlbum(album));
        Sample("anchor", () => store.FindPhotos(new(), anchor: anchor));
        Sample("ids", () => store.SearchIds(new(), default));
        Sample("paths", () => store.SearchScope(new(), default));
        using var cancel = new CancellationTokenSource();
        var elapsed = Stopwatch.StartNew();
        cancel.CancelAfter(5);
        try
        {
            store.FindPhotos(people with { Order = PhotoOrder.Title }, token: cancel.Token);
            Console.WriteLine($"Cancel {count} completed");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            Console.WriteLine($"Cancel {count} {elapsed.Elapsed.TotalMilliseconds:F2} ms including 5 ms delay");
        }
        Console.WriteLine($"Peak {count} {Process.GetCurrentProcess().PeakWorkingSet64} B");
        foreach (var (name, query, skip) in new (string, PhotoSearch, int)[] {
            ("text", new("randonnée"), 0), ("person", people, 0),
            ("mixed", people with { Text="lac", Keywords=new(["Été"],[],[]), From=new(2001,1,1) }, 0),
            ("intersection", new(People:new([id, second], [], [])), 0),
            ("keyword", new(Keywords:new(["Été"], [], [])), 0),
            ("unknown", new(Local:LocalCheck.Unknown, Availability:PhotographAvailability.Unavailable), 0),
            ("first", new(), 0), ("deep", new(), count-80) })
        {
            List<string> plan = [];
            var page = store.FindPhotos(query, skip, explain: plan.Add);
            if (count == 50000) Console.WriteLine(name + " " + string.Join(" | ",plan));
            List<double> samples = [];
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i=0; i<5; i++)
            {
                var timer = Stopwatch.StartNew();
                store.FindPhotos(query,skip);
                samples.Add(timer.Elapsed.TotalMilliseconds);
            }
            Console.WriteLine($"R8 {count} {name} {page.Total} {samples.Order().ElementAt(2):F2} ms {(GC.GetAllocatedBytesForCurrentThread()-before)/5} B");
        }
    }
}
