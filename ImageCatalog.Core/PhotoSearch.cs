namespace ImageCatalog.Core;

/// <summary>Defines literal FTS matching, without exposing SQL or FTS operators.</summary>
public enum WordMatch { All, Any, Phrase }
/// <summary>Lists searchable FTS columns.</summary>
public enum SearchField { Everywhere, Title, Description, Keywords, Persons, FileName }
/// <summary>Lists deterministic primary sort keys.</summary>
public enum PhotoOrder { Relevance, Capture, File, Title, Folder, Modified }
/// <summary>Distinguishes missing evidence from an indexed absence.</summary>
public enum AnalysisPresence { Any, Present, Absent, Unverified }
/// <summary>Describes the last local check independently of model configuration.</summary>
public enum LocalCheck { Any, Current, Rename, Stale, InvalidProjection, Conflict, Error, Missing, ClassicOrExternal, Unknown }
/// <summary>Describes the inspected series without inferring validity for a new selection.</summary>
public enum SeriesCheck { Any, Current, Stale, Incomplete, Unknown, Disabled, Pending }
/// <summary>Compares the observation configuration used at inspection time.</summary>
public enum ConfigurationCheck { Any, Compatible, Changed, Unknown }
/// <summary>Describes the last comparison with catalog associations.</summary>
public enum ProjectionCheck { Any, Complete, Synchronize, Conflict, Unknown }
/// <summary>Combines independent mandatory, alternative and forbidden values.</summary>
public sealed record Criteria<T>(T[] All, T[] Any, T[] None);
/// <summary>Stores an inclusive interval in native units.</summary>
public sealed record Bounds(double? Min = null, double? Max = null);
/// <summary>Describes a portable catalog query with no presentation or file dependencies.</summary>
public sealed record PhotoSearch(
    string Text = "", WordMatch Match = WordMatch.All, string Exclude = "", SearchField Field = SearchField.Everywhere,
    Criteria<Guid>? People = null, Criteria<string>? Keywords = null, bool Confirmed = false,
    DateOnly? From = null, DateOnly? Until = null, bool Undated = false, int? Month = null,
    Guid[]? Roots = null, string Directory = "", bool Recursive = true, PhotographAvailability? Availability = null,
    string Country = "", string Region = "", string City = "", string Place = "", bool? Gps = null,
    string Make = "", string Model = "", string Lens = "", string Format = "",
    Bounds? Iso = null, Bounds? Focal = null, Bounds? Aperture = null, Bounds? Exposure = null,
    Bounds? Width = null, Bounds? Height = null, int? Orientation = null,
    AnalysisPresence Analysis = AnalysisPresence.Any, bool AnonymousFaces = false, bool AnonymousRegions = false,
    bool Review = false, bool Edited = false, PhotoOrder Order = PhotoOrder.Relevance, bool Descending = false,
    Bounds? Latitude = null, Bounds? Longitude = null, CatalogMetadataState? Metadata = null,
    LocalCheck Local = LocalCheck.Any, SeriesCheck Series = SeriesCheck.Any, bool RevisionStale = false,
    bool DocumentaryStale = false, ConfigurationCheck Configuration = ConfigurationCheck.Any,
    ProjectionCheck Projection = ProjectionCheck.Any);
/// <summary>Identifies a result by catalog identity even when the path is offline.</summary>
public sealed record PhotoHit(Guid Id, Guid RootId, string Root, string Relative, string Path, string Name,
    string? Title, string? Description, string? Date, PhotographAvailability Availability, string Keywords,
    Dictionary<Guid,string> Identities, long? Width, long? Height, long? Orientation, AnalysisPresence Analysis, string? Facts);
/// <summary>Returns a bounded page and exact total from one snapshot.</summary>
public sealed record PhotoPage(long Total, List<PhotoHit> Photos, int Offset = 0);
/// <summary>Stores a dynamic definition, independent of the current membership.</summary>
public sealed record AlbumDefinition(PhotoSearch Search, int View = 0, int Size = 160);
/// <summary>Lists albums without deserializing potentially newer definitions.</summary>
public sealed record AlbumInfo(Guid Id, string Name, long Revision, int Version);
