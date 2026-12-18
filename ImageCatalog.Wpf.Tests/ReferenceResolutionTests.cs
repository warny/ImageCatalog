using ImageCatalog.Core;
using ImageCatalog.Formats;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Features.Analysis;
using ImageCatalog.Wpf.Features.Settings;
using ImageMagick;
using ImageCatalog.Wpf.Features.DirectoryNavigation;

namespace ImageCatalog.Wpf.Tests;

internal static partial class Program
{
    /// <summary>Produces a local pointer without a network dependency.</summary>
    private sealed class ReferenceFixture : IReferencedIntelligence
    {
        /// <inheritdoc />
        public Task<ReferencedText> AnalyzeReferencedAsync(byte[] png, PersonReferences references, string instruction, CancellationToken token)
        {
            var info = new MagickImageInfo(png);
            Assert(info.Width == 512 && info.Height == 256, "Preserve complete rectangular field");
            return Task.FromResult(new ReferencedText(references.Persist("<ptr type=\"person\" target=\"#IC_P1\"/>"),
                references.Persist("En promenade"), ["été", "lac", "arbre"]));
        }
    }

    /// <summary>Resolves an external name offline and checks targeted indexing and replay notifications.</summary>
    private static async Task CheckReferenceResolutionAsync(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "reference-resolution")).FullName;
        string image = Path.Combine(folder, "picture.jpg"), xmp = Path.ChangeExtension(image, "xmp");
        using (var frame = new MagickImage(MagickColors.White, 800, 400)) frame.Write(image);
        await File.WriteAllTextAsync(xmp, """
            <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns:p="http://iptc.org/std/Iptc4xmpExt/2008-02-29/">
              <rdf:Description rdf:about=""><p:PersonInImageWDetails><rdf:Bag><rdf:li rdf:parseType="Resource">
                <p:PersonName><rdf:Alt><rdf:li xml:lang="x-default">Anne</rdf:li></rdf:Alt></p:PersonName>
                <p:PersonId><rdf:Bag><rdf:li>urn:example:abc</rdf:li></rdf:Bag></p:PersonId>
              </rdf:li></rdf:Bag></p:PersonInImageWDetails></rdf:Description>
            </rdf:RDF>
            """);
        await new XmpFaceCache().ProcessReferencesAsync(image, new ReferenceFixture(), "fixture", "", default);
        var store = CatalogStore.Create(Path.Combine(folder, "photos.imc"));
        await new CatalogIndexer(store, store.GetOrAddRoot(folder)).RunAsync([image], default);
        string data = await File.ReadAllTextAsync(xmp);
        await File.WriteAllTextAsync(xmp, data.Replace(">Anne</rdf:li></rdf:Alt></p:PersonName>", ">Marianne</rdf:li></rdf:Alt></p:PersonName>"));
        var preferences = new CatalogPreferences(Url: "invalid", ActiveCatalogPath: store.Path) { ActiveCatalog = store };
        var request = new AnalysisRequest(folder, [image], "", preferences, false, ResolveOnly: true);
        var progress = new ProgressLog();
        var runner = new AnalysisRunner();
        for (int i = 0; i < 2; i++)
            await runner.RunAsync(request, progress, _ => throw new Exception("Unexpected classic checkpoint"), _ => { }, default);
        Assert(progress.Updates.Count(p => p.FileChanged) == 1 && store.Search(new(Text: "Marianne")).Count == 1,
            "Offline resolution updates the catalog once");
        string changed = (await File.ReadAllTextAsync(xmp)).Replace(">Marianne</rdf:li></rdf:Alt></p:PersonName>",
            ">Mathilde</rdf:li></rdf:Alt></p:PersonName>");
        await File.WriteAllTextAsync(xmp, changed);
        var pending = new ReferenceReport();
        await runner.RunAsync(request with { Preferences = preferences with { ActiveCatalog = null }, Report = pending },
            progress, _ => throw new Exception("Unexpected classic checkpoint"), _ => { }, default);
        Assert(pending.CatalogErrors == 1 && pending.Modified == 1 && store.Search(new(Text: "Mathilde")).Count == 0,
            "A missing active catalog cannot undo the offline publication");
        var retry = new ReferenceReport();
        byte[] before = await File.ReadAllBytesAsync(xmp);
        await runner.RunAsync(request with { Report = retry }, progress, _ => throw new Exception("Unexpected checkpoint"), _ => { }, default);
        var after = await File.ReadAllBytesAsync(xmp);
        Assert(retry.Unchanged == 1 && retry.Indexed == 1 && store.Search(new(Text: "Mathilde")).Count == 1 &&
            before.SequenceEqual(after), "Repair the index after restart without rewriting XMP");
        var restore = new ReferenceReport();
        await runner.RunAsync(request with { Report = restore, Restoration = ImageCatalog.Formats.Metadata.RestoreMode.Complete },
            progress, _ => throw new Exception("Unexpected checkpoint"), _ => { }, default);
        Assert(restore.Modified == 1 && restore.Indexed == 1 && store.Search(new(Text: "Mathilde")).Count == 1,
            "Standalone recovery updates the active index without losing identity text");
        using var session = new DirectorySession(new BrowserStub((path, _) =>
            Task.FromResult(new DirectorySelection(path, [image]))));
        await session.SelectAsync(folder);
        var prompts = new List<string>();
        using var model = new AnalysisViewModel(session, () => new CatalogPreferences(), () => "Tournette",
            new AnalysisRunner(() => new SemanticTransport(inspect: prompts.Add)));
        foreach (var command in new[] { model.Analyze, model.Reanalyze })
        {
            prompts.Clear();
            await command.ExecuteAsync();
            Assert(prompts.Count == 3 && prompts.All(p => p.Contains("crochets")) &&
                prompts.First().Contains("Mathilde") && prompts.First().Contains("IC_P1") &&
                prompts.Last().Contains("Mathilde"), "Both public commands send referenced HTTP requests: " + model.Message);
        }
    }
}
