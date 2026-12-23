using System.IO;
using System.Windows.Media.Imaging;
using ImageCatalog.Core;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Features.FaceRegions;
using ImageCatalog.Wpf.Features.ImageGallery;
using ImageCatalog.Wpf.Features.PhotoCatalog;
using ImageCatalog.Wpf.Infrastructure;

namespace ImageCatalog.Wpf.Features.People;

/// <summary>Exposes the optional portrait used by a visible result item.</summary>
internal interface IPortraitRow { Guid? PortraitId { get; } }

/// <summary>Labels a person without deriving identity from their name.</summary>
internal sealed record PersonRow(CatalogPersonSummary Summary) : IPortraitRow
{
    public Guid? PortraitId => Summary.RepresentativeFaceOccurrenceId;
    public string Label => (Summary.PrimaryName ?? $"Sans nom · {Summary.PersonId.ToString("N")[^6..]}") +
        (Summary.State switch { PersonState.Unknown => " · Inconnue", _ => "" }) +
        (Summary.RequiresAssociationReview ? " · Liens signalés" : "");
}

/// <summary>Describes a selectable catalog occurrence with explicit history and availability.</summary>
internal sealed record FaceRow(CatalogOccurrenceSummary Summary, string? Person) : IPortraitRow
{
    public Guid? PortraitId => Summary.FaceOccurrenceId;
    public string Label => $"{(Person ?? "Sans association")} · {(Summary.VerificationPending ? "Continuité à vérifier" : Summary.IsCurrent ? "Courant" : "Historique")}" +
        $"{(Summary.IsIgnored ? " · Ignoré" : "")} · Détection {Summary.Confidence:P0}" +
        (Summary.AutomaticStatus switch
        {
            AutomaticFaceStatus.Founder => " · Fondateur automatique",
            AutomaticFaceStatus.Solid => " · Dernière preuve automatique solide",
            AutomaticFaceStatus.Fragile => " · Automatique fragile",
            AutomaticFaceStatus.NeedsReview => " · Preuve automatique historique ou à réexaminer",
            AutomaticFaceStatus.Ambiguous => " · Dernière évaluation : attribution ambiguë",
            AutomaticFaceStatus.HistoricalAmbiguity => " · Ambiguïté historique",
            AutomaticFaceStatus.ReferencesUnavailable => " · Attribution différée lors du dernier regroupement",
            _ => ""
        }) +
        (Summary.IsHumanAssociation ? " · Manuel" : "") +
        (Summary.IsHumanConfirmed ? " · Validé humainement" : "") +
        (Summary.HasHumanConflict ? " · Décisions humaines contradictoires" : "") +
        (Summary.AssociationSimilarity is { } similarity ? $" · Cosinus {similarity:F4}" : "") +
        (Summary.PortraitAvailability switch
        {
            PortraitAvailability.Unavailable => " · Original inaccessible",
            PortraitAvailability.OriginalVersionUnavailable => " · Ancienne version indisponible",
            PortraitAvailability.ExtractorOutdated => " · Portrait à actualiser",
            PortraitAvailability.Missing => " · Portrait à générer",
            _ => ""
        });
}

/// <summary>Shows one registered storage root, or all roots.</summary>
internal sealed record RootRow(Guid? Id, string Label);

/// <summary>Connects a photograph's catalog location to the existing thumbnail presentation.</summary>
internal sealed record PhotoRow(CatalogPhotographLocation Location, ImageThumbnailViewModel<BitmapSource>? Thumbnail)
{
    public string Label => string.Join(" · ", new[]
    {
        Location.AssociationState == PersonPhotoAssociationState.Historical ? "Association historique" : null,
        Location.AssociationState == PersonPhotoAssociationState.PendingVerification ? "Continuité à vérifier" : null,
        Location.Availability == PhotographAvailability.Available ? null : "Original indisponible"
    }.OfType<string>());
}

/// <summary>Describes a confirmed link, including links that no longer apply to current content.</summary>
internal sealed record AssociationRow(ConfirmedPersonAssociation Association, string Label);

/// <summary>Contains one bounded snapshot of workspace projections.</summary>
internal sealed record PeoplePage(IReadOnlyList<PersonRow> People, IReadOnlyList<FaceRow> Faces,
    IReadOnlyList<CatalogPersonName> Names, IReadOnlyList<PhotoRow> Photos, long NextCursor,
    IReadOnlyList<AssociationRow> Associations, PhotoRow? FocusedPhoto, PhotoFaceDetection? ViewerGeometry);

/// <summary>Adapts catalog operations and bounded image loading to one people window.</summary>
internal sealed class PeopleWorkspace : ViewModel, IDisposable
{
    private readonly ThumbnailLoader thumbnails = new();
    internal PeoplePortraitLoader Portraits { get; }
    internal PeopleValidationImages ValidationImages { get; }
    private readonly CatalogWorkspaceViewModel catalog;
    private readonly FaceDetectionCache faces;
    private readonly FaceDetectionRestoreService restore;
    public CatalogStore Store { get; }
    private ICatalogPeopleEditor Editor => Store;
    public Command IndexPeople => catalog.IndexPeople;
    internal bool IsIndexing => catalog.IsIndexing;
    public Command CancelIndex => catalog.Cancel;
    public string IndexStatus => catalog.Status;

    /// <summary>Keeps imagery and operations scoped to the validated connection.</summary>
    internal PeopleWorkspace(CatalogStore store, CatalogWorkspaceViewModel catalog, FaceDetectionCache faces, FaceDetectionRestoreService restore)
    {
        Store = store;
        thumbnails.OpenAcrossDirectories();
        Portraits = new(store);
        ValidationImages = new(store, thumbnails, Portraits);
        this.catalog = catalog;
        this.faces = faces;
        this.restore = restore;
        catalog.PropertyChanged += OnCatalogStatus;
    }

    /// <summary>Publishes catalog indexing status independently of workspace queries.</summary>
    private void OnCatalogStatus(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(catalog.Status)) Notify(nameof(IndexStatus));
    }

    /// <summary>Loads a bounded page without probing or decoding its photograph originals.</summary>
    internal PeoplePage ReadPage(string search, bool? named, int offset, Guid? person, bool personFaces,
        CatalogOccurrenceQuery occurrences, long cursor, Guid? photo, int limit, bool includeHistorical, int tab, CancellationToken token, PersonState? state = PersonState.Active)
    {
        var result = Store.ReadPeopleProjection(new(search, named, offset, person, personFaces, occurrences,
            cursor, photo, limit, includeHistorical, (PeopleProjectionView)tab, state), token);
        token.ThrowIfCancellationRequested();
        var location = result.Photograph;
        return new(result.Directory.Select(item => new PersonRow(item)).ToArray(),
            result.Faces.Select(face => new FaceRow(face, face.PersonName ?? (face.PersonId.HasValue ? "Sans nom" : null))).ToArray(),
            result.Names, result.Photos.Select(item => CreatePhotoRow(item.Location)).ToArray(),
            result.Photos.Count == 0 ? cursor : result.Photos[^1].Cursor,
            result.Associations.Select(item => new AssociationRow(item.Association,
                $"{new PersonRow(new(item.Association.PersonId, item.Name, null, 0)).Label} · " +
                $"{(item.Association.FaceOccurrenceId is null ? "Photo entière" : "Visage")}" +
                (item.HumanConfirmed ? "" : " · Automatique") +
                (item.Association.AppliesToCurrentContent ? "" : " · Historique"))).ToArray(),
            location is null ? null : CreatePhotoRow(location), result.Geometry);
    }

    internal Action<string>? EditMetadata { get; set; }

    /// <summary>Uses the shared original-aware gallery tile for an indexed path.</summary>
    private PhotoRow CreatePhotoRow(CatalogPhotographLocation location) => new(location,
        location.Availability == PhotographAvailability.Available
            ? new(location.AbsolutePath, thumbnails, faceCache: faces, faceRestore: restore,
                preferAppend: () => catalog.Connection.Settings.Current.Naming == "append") { EditMetadata = EditMetadata }
            : null);

    /// <summary>Builds a transaction request only when its required selections are present.</summary>
    internal Func<Guid?>? PrepareEdit(string operation, Guid? owner, Guid? target, Guid? photo,
        CatalogPersonName? name, string? text, Guid[] faces, PersonAssociationExpectation[] links, CatalogOccurrenceSummary[] selected, Guid? observedPortrait, long? observedPhoto, PersonIdentity? observedIdentity, CancellationToken token)
    {
        return operation switch
        {
            "create" => () => Editor.CreatePersonWithFaces(text, []),
            "create-attach" => () => Store.CreatePersonWithFaces(text, faces, selected, token),
            "attach" when owner is { } id => Wrap(() => Editor.AssignFaces(id, selected, token)),
            "rename" when owner is { } id && !string.IsNullOrWhiteSpace(text) =>
                Wrap(() => Store.AddPersonName(id, text, primary: true, observedIdentity: observedIdentity, token: token)),
            "promote" or "remove-name" when name is not null =>
                Wrap(() => Store.EditPersonName(name.PersonId, name.PersonNameId, operation == "remove-name", name, token)),
            "ignore" or "restore" => Wrap(() => Store.SetFacesIgnored(faces, operation == "ignore", selected, token)),
            _ => PrepareRelationshipEdit(operation, owner, target, photo, text, links, selected, observedPortrait, observedPhoto, token)
        };
    }

    /// <summary>Builds edits for ownership, representatives and confirmations.</summary>
    private Func<Guid?>? PrepareRelationshipEdit(string operation, Guid? owner, Guid? target, Guid? photo,
        string? text, PersonAssociationExpectation[] links, CatalogOccurrenceSummary[] selected, Guid? observedPortrait, long? observedPhoto, CancellationToken token) => operation switch
    {
        "merge" when owner is { } from && target is { } to && from != to => () => { Editor.MergePeople(from, to); return to; },
        "split" when owner is { } from => () => Store.SplitPerson(from, text, NewChange(links, null), token),
        "photo-reassign" when target is { } to => Wrap(() => Store.ChangePeopleAssociations(NewChange(links, to), token)),
        "dissociate" or "photo-dissociate" => Wrap(() => Store.ChangePeopleAssociations(NewChange(links, null), token)),
        "clear-portrait" when owner is { } id => Wrap(() => Store.SetRepresentative(id, null, observedPortrait, true, token)),
        "representative" when selected is [{ PersonId: { } id } face] => Wrap(() => Store.SetRepresentative(id, face.FaceOccurrenceId, observedPortrait, true, token)),
        "whole" when photo is { } photograph && owner is { } id && observedPhoto is { } version =>
            Wrap(() => Store.ConfirmWholePhotographAsync(photograph, id, version, token).GetAwaiter().GetResult()),
        _ => null
    };

    /// <summary>Associates selected baselines with this window’s validated database identity.</summary>
    private PersonAssociationChange NewChange(PersonAssociationExpectation[] links, Guid? target) =>
        new(new(Store.CatalogId, Store.CatalogPrefix), links, target);

    /// <summary>Adapts a write that does not change the selected identity.</summary>
    private static Func<Guid?> Wrap(Action action) => () => { action(); return null; };

    /// <inheritdoc />
    public void Dispose()
    {
        catalog.PropertyChanged -= OnCatalogStatus;
        ValidationImages.Dispose();
        Portraits.Dispose();
        _ = thumbnails.CloseDirectoryAsync();
    }
}
