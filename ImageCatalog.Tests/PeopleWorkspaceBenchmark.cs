using System.Diagnostics;
using System.Text.Json;
using ImageCatalog.Core;
using ImageCatalog.Index;
using ImageMagick;

namespace ImageCatalog.Tests;

/// <summary>Measures catalog Personnes queries and commands with synthetic photographs.</summary>
internal static class PeopleWorkspaceBenchmark
{
    internal static async Task RunAsync()
    {
        foreach (int count in new[] { 100, 500, 5000 })
        {
            var temp = Directory.CreateTempSubdirectory("imagecatalog-people-bench-");
            try { await MeasureAsync(temp.FullName, count); }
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

        Measure("directory", () => catalog.ListPeople(limit: 60));
        Measure("counts", () => catalog.PeopleCounts());
        Measure("name", () => catalog.SearchPeople("Personne 0001", null, limit: 60));
        Measure("alias", () => catalog.SearchPeople("Alias 0001", null, limit: 60));
        Measure("anonymous", () => catalog.ListOccurrences(new(Current: true, Anonymous: true, Ignored: false, Limit: 60)));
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
