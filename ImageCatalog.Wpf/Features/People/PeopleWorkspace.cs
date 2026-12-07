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
    public string Label => Summary.PrimaryName ?? $"Sans nom · {Summary.PersonId.ToString("N")[^6..]}";
}

/// <summary>Describes a selectable catalog occurrence with explicit history and availability.</summary>
internal sealed record FaceRow(CatalogOccurrenceSummary Summary, string? Person) : IPortraitRow
{
    public Guid? PortraitId => Summary.FaceOccurrenceId;
    public string Label => $"{(Person ?? "Sans association")} · {(Summary.IsCurrent ? "Courant" : "Historique")}" +
        $"{(Summary.IsIgnored ? " · Ignoré" : "")} · {Summary.Confidence:P0}" +
        (Summary.PortraitAvailability == PortraitAvailability.Unavailable ? " · Portrait indisponible" : "");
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
    IReadOnlyList<AssociationRow> Associations, PhotoRow? FocusedPhoto);

/// <summary>Adapts catalog operations and bounded image loading to one people window.</summary>
internal sealed class PeopleWorkspace : ViewModel, IDisposable
{
    private readonly ThumbnailLoader thumbnails = new();
    private readonly BoundedLruCache<Guid, BitmapSource> portraits = new(16 * 1024 * 1024);
    private readonly SemaphoreSlim portraitLane = new(2);
    private readonly CatalogWorkspaceViewModel catalog;
    private readonly FaceDetectionCache faces;
    private readonly FaceDetectionRestoreService restore;
    public CatalogStore Store { get; }
    private ICatalogPeopleEditor Editor => Store;
    public Command IndexPeople => catalog.IndexPeople;
    public Command CancelIndex => catalog.Cancel;
    public string IndexStatus => catalog.Status;

    /// <summary>Keeps imagery and operations scoped to the validated connection.</summary>
    internal PeopleWorkspace(CatalogStore store, CatalogWorkspaceViewModel catalog, FaceDetectionCache faces, FaceDetectionRestoreService restore)
    {
        Store = store;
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
    internal PeoplePage ReadPage(string search, bool? named, int offset, Guid? person, string scope,
        CatalogOccurrenceQuery occurrences, long cursor, Guid? photo, int limit, bool includeHistorical, CancellationToken token)
    {
        var people = Store.SearchPeople(search, named, offset, limit).Select(item => new PersonRow(item)).ToArray();
        token.ThrowIfCancellationRequested();
        var names = person is { } owner ? Store.PersonNames(owner) : [];
        var rawFaces = scope == "person" && person is null ? [] : Store.ListOccurrences(occurrences);
        var rawPhotos = person is { } selected ? Store.PersonPhotographLocations(selected, cursor, limit, includeHistorical) : [];
        var links = photo is { } selectedPhoto ? Store.ReadAsync(selectedPhoto, token).GetAwaiter().GetResult() : [];
        var personNames = people.ToDictionary(row => row.Summary.PersonId, row => row.Label);
        foreach (var id in links.Select(link => link.PersonId).Distinct())
        {
            token.ThrowIfCancellationRequested();
            if (!personNames.ContainsKey(id)) personNames[id] = new PersonRow(new(id,
                Store.PersonNames(id).FirstOrDefault(name => name.IsPrimary)?.DisplayName, null, 0)).Label;
        }
        var photoRows = new List<PhotoRow>();
        foreach (var item in rawPhotos)
        {
            token.ThrowIfCancellationRequested();
            photoRows.Add(CreatePhotoRow(item.Location));
        }
        var locationForPhoto = photo is { } idForPhoto ? Store.PhotographLocation(idForPhoto) : null;
        return new(people, rawFaces.Select(face => new FaceRow(face, face.PersonName ?? (face.PersonId.HasValue ? "Sans nom" : null))).ToArray(),
            names, photoRows, rawPhotos.Count == 0 ? cursor : rawPhotos[^1].Cursor,
            links.Select(link => new AssociationRow(link, $"{personNames[link.PersonId]} · " +
                $"{(link.FaceOccurrenceId is null ? "Photo entière" : "Visage")}" +
                (link.AppliesToCurrentContent ? "" : " · Historique"))).ToArray(), locationForPhoto is null ? null : CreatePhotoRow(locationForPhoto));
    }

    /// <summary>Uses the shared original-aware gallery tile for an indexed path.</summary>
    private PhotoRow CreatePhotoRow(CatalogPhotographLocation location) => new(location,
        location.Availability == PhotographAvailability.Available
            ? new(location.AbsolutePath, thumbnails, faceCache: faces, faceRestore: restore,
                preferAppend: () => catalog.Connection.Settings.Current.Naming == "append")
            : null);

    /// <summary>Decodes bounded portrait data from SQLite only on demand and shares cached pixels.</summary>
    internal async Task<BitmapSource?> PortraitAsync(Guid id, CancellationToken token)
    {
        if (portraits.TryGet(id, out var cached)) return cached;
        await portraitLane.WaitAsync(token);
        try
        {
            if (portraits.TryGet(id, out cached)) return cached;
            return await Task.Run(async () =>
            {
                byte[]? png = Store.GetPortrait(id)?.Png;
                if (png is null && Store.PortraitSource(id) is { } source)
                {
                    try
                    {
                        if (SourceStamp.Read(source.Path) == source.Stamp)
                            png = (await new ImageCatalog.Faces.FacePreviewExtractor().ExtractBatchAsync(
                                source, source.Occurrences, token)).SingleOrDefault()?.Png;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ImageMagick.MagickException)
                    { return null; }
                }
                if (png is null) return null;
                token.ThrowIfCancellationRequested();
                var bitmap = DecodePortrait(png);
                portraits.Add(id, bitmap, (long)bitmap.PixelWidth * bitmap.PixelHeight * 4);
                return bitmap;
            }, token);
        }
        catch (Exception ex) when (CatalogConnectionViewModel.IsConnectionError(ex)) { return null; }
        finally { portraitLane.Release(); }
    }

    /// <summary>Decodes a PNG into frozen WPF pixels before releasing its binary stream.</summary>
    private static BitmapImage DecodePortrait(byte[] png)
    {
        using var stream = new MemoryStream(png, writable: false);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>Builds a transaction request only when its required selections are present.</summary>
    internal Func<Guid?>? PrepareEdit(string operation, Guid? owner, Guid? target, Guid? photo,
        CatalogPersonName? name, string? text, Guid[] faces, PersonAssociationExpectation[] links, CatalogOccurrenceSummary[] selected, CancellationToken token)
    {
        return operation switch
        {
            "create" => () => Editor.CreatePersonWithFaces(text, []),
            "create-attach" => () => Editor.CreatePersonWithFaces(text, faces),
            "attach" when owner is { } id => Wrap(() => Editor.AssociateFaces(id, faces)),
            "rename" or "alias" when owner is { } id && !string.IsNullOrWhiteSpace(text) =>
                Wrap(() => Store.AddPersonName(id, text, primary: operation == "rename")),
            "edit-alias" when name is { IsPrimary: false } && !string.IsNullOrWhiteSpace(text) =>
                Wrap(() => Editor.RenamePersonAlias(name.PersonId, name.PersonNameId, text)),
            "promote" or "remove-name" when name is not null =>
                Wrap(() => Editor.EditPersonName(name.PersonId, name.PersonNameId, operation == "remove-name")),
            "ignore" or "restore" => Wrap(() => Editor.SetFacesIgnored(faces, operation == "ignore")),
            _ => PrepareRelationshipEdit(operation, owner, target, photo, text, links, selected, token)
        };
    }

    /// <summary>Builds edits for ownership, representatives and confirmations.</summary>
    private Func<Guid?>? PrepareRelationshipEdit(string operation, Guid? owner, Guid? target, Guid? photo,
        string? text, PersonAssociationExpectation[] links, CatalogOccurrenceSummary[] selected, CancellationToken token) => operation switch
    {
        "merge" when owner is { } from && target is { } to && from != to => () => { Editor.MergePeople(from, to); return to; },
        "split" when owner is { } from => () => Store.SplitPerson(from, text, NewChange(links, null), token),
        "reassign" or "photo-reassign" when target is { } to => Wrap(() => Store.ChangePeopleAssociations(NewChange(links, to), token)),
        "dissociate" or "photo-dissociate" => Wrap(() => Store.ChangePeopleAssociations(NewChange(links, null), token)),
        "clear-portrait" when owner is { } id => Wrap(() => Editor.SetRepresentative(id, null)),
        "representative" when selected is [{ PersonId: { } id } face] => Wrap(() => Editor.SetRepresentative(id, face.FaceOccurrenceId)),
        "whole" when photo is { } photograph && owner is { } id => Wrap(() => ConfirmPhotograph(photograph, id)),
        _ => null
    };

    /// <summary>Associates selected baselines with this window’s validated database identity.</summary>
    private PersonAssociationChange NewChange(PersonAssociationExpectation[] links, Guid? target) =>
        new(new(Store.CatalogId, Store.CatalogPrefix), links, target);

    /// <summary>Reconfirms a suspended whole-photo association using its existing identity.</summary>
    private void ConfirmPhotograph(Guid photo, Guid person)
    {
        Store.ConfirmWholePhotographAsync(photo, person, default).GetAwaiter().GetResult();
    }

    /// <summary>Adapts a write that does not change the selected identity.</summary>
    private static Func<Guid?> Wrap(Action action) => () => { action(); return null; };

    /// <inheritdoc />
    public void Dispose()
    {
        catalog.PropertyChanged -= OnCatalogStatus;
        _ = thumbnails.CloseDirectoryAsync();
    }
}
