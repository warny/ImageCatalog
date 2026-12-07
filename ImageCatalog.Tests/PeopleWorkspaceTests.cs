using ImageCatalog.Core;
using ImageCatalog.Index;

namespace ImageCatalog.Tests;

/// <summary>Exercises the person commands against a real catalog, including restart and rollback.</summary>
internal static class PeopleWorkspaceTests
{
    /// <summary>Verifies explicit editing preserves identities, search and compatible historical data.</summary>
    internal static async Task RunAsync(string temporary, Action<bool, string> assert)
    {
        string folder = Directory.CreateDirectory(Path.Combine(temporary, "people-editor")).FullName;
        string otherRoot = Directory.CreateDirectory(Path.Combine(folder, "other-root")).FullName;
        string first = Path.Combine(folder, "alpha.jpg"), second = Path.Combine(otherRoot, "beta.jpg");
        using (var picture = new ImageMagick.MagickImage(ImageMagick.MagickColors.White, 80, 40))
        {
            picture.Write(first);
            picture.Write(second);
        }

        string path = Path.Combine(folder, "people.imc");
        var store = CatalogStore.Create(path);
        var root = store.GetOrAddRoot(folder);
        store.GetOrAddRoot(otherRoot);
        await new CatalogIndexer(store, root).RunAsync([first, second], default);
        Guid firstId = store.FindPhotographId(first)!.Value, secondId = store.FindPhotographId(second)!.Value;
        var geometry = new DetectedFace(new(.2f, .2f, .35f, .35f), .8f);
        var left = store.ImportDetection(firstId, PhotoFaceDetection.FromInference(first,
            SourceStamp.Read(first), 80, 40, "test-model", [geometry, geometry])).ToArray();
        var right = store.ImportDetection(secondId, PhotoFaceDetection.FromInference(second,
            SourceStamp.Read(second), 80, 40, "test-model", [geometry])).Single();
        var source = store.CreatePersonWithFaces("Zoé", [left[0].FaceOccurrenceId]);
        var destination = store.CreatePersonWithFaces("Jeanne", [right.FaceOccurrenceId]);
        var unnamed = store.CreatePersonWithFaces(null, []);
        assert(store.SearchPeople(null, false).Single().PersonId == unnamed &&
            store.ListOccurrences(new(Anonymous: true, Ignored: false, StorageRootId: root.StorageRootId, FileName: "alpha")).Single()
                .FaceOccurrenceId == left[1].FaceOccurrenceId, "Filters preserve anonymous faces and unnamed identities.");

        var originalIdentity = store.ReadPersonIdentity(unnamed);
        var editedIdentity = new PersonIdentity("Élodie", "王", "Élodie 王", "1980-02-29", "Notes");
        store.SavePersonIdentity(unnamed, originalIdentity, editedIdentity, default);
        assert(store.ReadPersonIdentity(unnamed) == editedIdentity && store.SearchPeople("Élodie", null).Single().PersonId == unnamed,
            "The identity form saves structured Unicode fields and updates search.");
        bool staleIdentityRejected = false;
        try { store.SavePersonIdentity(unnamed, originalIdentity, editedIdentity with { Notes = null }, default); }
        catch (IOException) { staleIdentityRejected = true; }
        assert(staleIdentityRejected && store.ReadPersonIdentity(unnamed) == editedIdentity,
            "A stale identity update cannot overwrite the saved fields.");
        store.SavePersonIdentity(unnamed, editedIdentity, originalIdentity, default);
        assert(store.ReadPersonIdentity(unnamed) == originalIdentity &&
            store.PersonNames(unnamed).Single().NameType == PersonNameType.Former,
            "An identity can become unnamed while retaining the former name.");

        store.SaveNameVariant(unnamed, null, "Lili", PersonNameType.Nickname, "2001-01-01", "2005-12-31", default);
        var nickname = store.PersonNames(unnamed).Single(item => item.DisplayName == "Lili");
        store.SaveNameVariant(unnamed, nickname, "Lili 王", PersonNameType.SpellingVariant, null, "2006-12-31", default);
        assert(store.PersonNames(unnamed).Single(item => item.PersonNameId == nickname.PersonNameId) is
            { DisplayName: "Lili 王", ValidFrom: null, ValidTo: "2006-12-31", NameType: PersonNameType.SpellingVariant } &&
            store.SearchPeople("Lili", null).Single().PersonId == unnamed,
            "An edited name variant preserves its ID, searchable Unicode and optional validity.");

        assert(store.ListOccurrences(new(FromDate: "2020-01-01")).Count == 0 &&
            store.PersonPhotographLocations(source, 0, 60, toDate: "2020-01-01").Count == 0,
            "An explicit capture period excludes undated occurrences and photographs.");
        var seen = store.ListOccurrences(new(Anonymous: true)).Single();
        store.SetFacesIgnored([seen.FaceOccurrenceId], true);
        bool staleFaceRejected = false;
        try { store.CreatePersonWithFaces("Sélection périmée", [seen.FaceOccurrenceId], [seen], default); }
        catch (IOException) { staleFaceRejected = true; }
        assert(staleFaceRejected && store.SearchPeople("Sélection périmée", null).Count == 0,
            "Stale face selection cannot create a person after another operation changes review status.");
        store.SetFacesIgnored([seen.FaceOccurrenceId], false);

        Reject(() => store.CreatePersonWithFaces("À annuler", [left[1].FaceOccurrenceId, left[0].FaceOccurrenceId]));
        assert(store.SearchPeople("À annuler", null).Count == 0 &&
            store.ListOccurrences(new(Anonymous: true)).Single().FaceOccurrenceId == left[1].FaceOccurrenceId,
            "An invalid batch rolls back both the new person and previously inserted links.");
        store.SetFacesIgnored([left[1].FaceOccurrenceId], true);
        assert(store.ListOccurrences(new(Anonymous: true, Ignored: true)).Count == 1, "The ignored face is still consultable.");
        Reject(() => store.AssociateFaces(source, [left[1].FaceOccurrenceId]));
        store.SetFacesIgnored([left[1].FaceOccurrenceId], false);
        store.AssociateFaces(source, [left[1].FaceOccurrenceId]);

        store.AddPersonName(source, "Zoé ancienne");
        store.AddPersonName(destination, "Zoé ancienne");
        store.AddPersonName(source, "Zoé nouvelle", primary: true);
        assert(store.SearchPeople("Zoé", true).Any(p => p.PersonId == source && p.PrimaryName == "Zoé nouvelle") &&
            store.PersonNames(source).Any(name => name.DisplayName == "Zoé" && name.NameType == PersonNameType.Former),
            "Renaming a person preserves the identity and prior name.");
        var observation = (await store.ReadAsync(firstId, default)).First().Expectation!;
        var connection = new PeopleCatalogIdentity(store.CatalogId, store.CatalogPrefix);
        var checkedChange = new PersonAssociationChange(connection, [observation], destination);
        store.ChangePeopleAssociations(checkedChange);
        Reject(() => store.ChangePeopleAssociations(checkedChange with { TargetPersonId = null }));
        var movedLink = (await store.ReadAsync(firstId, default)).Single(row => row.PersonAssociationId == observation.PersonAssociationId);
        assert(movedLink.PersonId == destination, "A stale selection cannot remove or reassign a link moved by another command.");
        store.ChangePeopleAssociations(new(connection, [movedLink.Expectation!], source));
        long writes = store.WriteCount;
        store.AssociateFaces(source, [left[0].FaceOccurrenceId]);
        assert(store.WriteCount == writes, "Repeating a compatible confirmation preserves its identity without a write.");

        store.SetRepresentative(source, left[0].FaceOccurrenceId);
        await store.ConfirmAsync(new(Guid.CreateVersion7(), firstId, source, null), default);
        await store.ConfirmAsync(new(Guid.CreateVersion7(), firstId, destination, null), default);
        store.MergePeople(source, destination);
        var merged = await store.ReadAsync(firstId, default);
        assert(merged.Count == 3 && merged.All(link => link.PersonId == destination) &&
            merged.Count(link => link.FaceOccurrenceId is null && link.AppliesToCurrentContent) == 1 &&
            store.PersonPhotographs(destination).Count == 2 && store.PersonPhotographLocations(destination, 0, 60).Select(row => row.Location.StorageRootId).Distinct().Count() == 2, "Merge deduplicates whole-photo links and exposes both associated photos.");
        assert(store.ListPeople().Single(item => item.PersonId == destination).RepresentativeFaceOccurrenceId == left[0].FaceOccurrenceId &&
            store.PersonNames(destination).Count(item => item.DisplayName == "Zoé ancienne") == 1,
            "The destination inherits the source portrait and deduplicates identical aliases.");

        Guid association = merged.First(link => link.FaceOccurrenceId == left[0].FaceOccurrenceId.ToString("N")).PersonAssociationId;
        var split = store.SplitPerson(destination, "Brigitte", [association]);
        var reopened = CatalogStore.Open(path);
        assert((await reopened.ReadAsync(firstId, default)).Any(link => link.PersonAssociationId == association && link.PersonId == split) &&
            reopened.ListPeople().Single(item => item.PersonId == destination).RepresentativeFaceOccurrenceId is null &&
            reopened.Search(new(Text: "Brigitte")).Single().PhotographId == firstId,
            "Split keeps the association identity, clears an invalid portrait and updates FTS across restart.");
        var alias = reopened.AddPersonName(split, "Surnom");
        reopened.RenamePersonAlias(split, alias, "Bri");
        assert(reopened.PersonNames(split).Single(item => item.DisplayName == "Bri").PersonNameId == alias,
            "An edited alias retains its stable name identifier.");
        reopened.EditPersonName(split, alias, remove: false);
        var prior = reopened.PersonNames(split).Single(item => item.DisplayName == "Brigitte");
        reopened.EditPersonName(split, prior.PersonNameId, remove: true);
        reopened.ReassignMany(destination, [association]);
        reopened.DissociateMany([association]);
        assert(reopened.SearchPeople("Bri", true).Single().PersonId == split &&
            reopened.ListOccurrences(new(Anonymous: true)).Single().FaceOccurrenceId == left[0].FaceOccurrenceId,
            "Alias promotion, reassignment and dissociation persist without deleting the occurrence.");

        var original = reopened.CreatePerson("1970-01-01", "Source");
        var survivor = reopened.CreatePerson("1980-01-01", "Destination");
        var final = reopened.CreatePersonWithFaces("Dernière identité", []);
        reopened.AddPersonName(original, "Nom source", primary: true);
        reopened.AddPersonName(survivor, "Nom destination", primary: true);
        var preview = reopened.PreviewPersonMerge(original, survivor);
        assert(preview.BirthDateConflict && preview.NotesConflict, "A merge preview exposes personal information conflicts.");
        Reject(() => reopened.MergePeople(preview, new(), default));
        var operation = reopened.MergePeople(preview, new(PersonMergeChoice.Source, PersonMergeChoice.Combine), default);
        assert(reopened.ResolvePersonId(original) == survivor && !reopened.ListPeople().Any(row => row.PersonId == original) &&
            reopened.PersonOperations(original).Single().OperationId == operation,
            "An absorbed identity remains resolvable and visible through its journal.");
        CatalogPeopleChange? undoNotice = null;
        bool restoredAtNotification = false;
        reopened.PeopleChanged += change =>
        {
            if (change.Kind != CatalogPeopleChangeKind.MergeUndone) return;
            undoNotice = change;
            restoredAtNotification = reopened.ResolvePersonId(original) == original;
        };
        reopened.UndoPersonMerge(operation);
        assert(restoredAtNotification && undoNotice is not null &&
            undoNotice.PersonIds.Contains(original) && undoNotice.PersonIds.Contains(survivor),
            "Undo notifies both identities only after the redirects have been restored.");
        var restored = reopened.PreviewPersonMerge(original, survivor);
        assert(restored.Source.Notes == "Source" && restored.Target.Notes == "Destination" &&
            restored.Source.BirthDate == "1970-01-01" && reopened.ResolvePersonId(original) == original,
            "An exact undo restores both original records.");
        var committed = reopened.MergePeople(restored, new(PersonMergeChoice.Target, PersonMergeChoice.Combine), default);
        reopened.AddPersonName(survivor, "Modifié après fusion");
        Reject(() => reopened.UndoPersonMerge(committed));
        var onward = reopened.PreviewPersonMerge(survivor, final);
        reopened.MergePeople(onward, new(), default);
        assert(reopened.ResolvePersonId(original) == final && reopened.ResolvePersonId(survivor) == final,
            "Successive fusions resolve the two absorbed identities to the surviving identity.");

        int validNotifications = 0;
        reopened.PeopleChanged += _ => throw new InvalidOperationException("test observer");
        reopened.PeopleChanged += change =>
        {
            if (change.Kind == CatalogPeopleChangeKind.Identity &&
                reopened.ListPeople().Any(row => change.PersonIds.Contains(row.PersonId))) validNotifications++;
        };
        reopened.CreatePersonWithFaces("Notification", []);
        Reject(() => reopened.CreatePersonWithFaces("Aucune notification", [Guid.Empty]));
        assert(validNotifications == 1, "Observers see committed data, and an observer failure does not invalidate a commit.");

        var primaryBefore = reopened.PersonNames(destination).First(name => name.IsPrimary).DisplayName;
        var viewerQuery = new PeopleProjectionQuery("", null, 0, destination, false, new(), 0, secondId, 60, false,
            PeopleProjectionView.Viewer);
        var writer = CatalogStore.Open(path);
        var viewer = reopened.ReadPeopleProjection(viewerQuery, default,
            () => writer.AddPersonName(destination, "Après le point de lecture", primary: true));
        assert(viewer.Directory.Single(person => person.PersonId == destination).PrimaryName == primaryBefore &&
            viewer.Associations.Any(link => link.Association.PersonId == destination) &&
            viewer.Associations.Where(link => link.Association.PersonId == destination).All(link => link.Name == primaryBefore) &&
            reopened.ReadPeopleProjection(viewerQuery, default).Directory.Single(person => person.PersonId == destination)
                .PrimaryName == "Après le point de lecture",
            "A concurrent write cannot mix the old directory and new link names in one viewer snapshot.");

        /// <summary>Requires a rejected transactional request.</summary>
        static void Reject(Action operation)
        {
            try { operation(); }
            catch (Exception ex) when (ex is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException) { return; }
            throw new InvalidOperationException("The invalid operation unexpectedly succeeded.");
        }
    }
}
