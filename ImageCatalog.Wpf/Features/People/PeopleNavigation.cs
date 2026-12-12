namespace ImageCatalog.Wpf.Features.People;

/// <summary>Identifies the data and presentation behind each workspace tab.</summary>
internal enum WorkspaceTab { Faces, Photos, Names, Viewer }

/// <summary>Distinguishes the review queues from the selected person's own faces.</summary>
internal enum FaceCategory { Anonymous, Ignored, Person, Candidates, Ambiguous }

/// <summary>Describes a category transition and its default face filters.</summary>
internal sealed record PeopleNavigation(WorkspaceTab Tab, FaceCategory? Category, bool? Current, bool? Ignored)
{
    /// <summary>Resolves the category's default filters and opens the corresponding gallery.</summary>
    internal static PeopleNavigation ToFaces(FaceCategory category) =>
        new(WorkspaceTab.Faces, category, category is FaceCategory.Anonymous or FaceCategory.Candidates or FaceCategory.Ambiguous ? true : null, category == FaceCategory.Ignored);
}
