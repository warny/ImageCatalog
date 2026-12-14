using ImageCatalog.Core;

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

/// <summary>Shared selection rules for directory and occurrence actions in every presentation.</summary>
internal static class PeopleActions
{
    /// <summary>Checks the full selection without promoting one arbitrary member.</summary>
    internal static bool Allows(string operation, PersonState? state, Guid? ownerId, CatalogOccurrenceSummary[] faces)
    {
        bool personSelected = ownerId.HasValue;
        if (operation == "unknown") return state == PersonState.Active;
        if (operation == "visible") return state == PersonState.Unknown;
        if (operation is "delete" or "candidates") return personSelected;
        if (operation is "veto" or "repair-portrait" or "face-photo") return faces.Length == 1;
        return operation switch
        {
            "review" => faces is [var row] && row.HasEvaluation,
            "attach" => faces.Length > 0 && faces.All(face => face is { IsCurrent: true, VerificationPending: false, IsIgnored: false }),
            "create-attach" => faces.Length > 0 && faces.All(face => face.CanAssociate),
            "confirm-auto" => faces.Length > 0 && faces.All(face => face.IsCurrent && face.PersonId is not null &&
                face.AutomaticStatus is AutomaticFaceStatus.Founder or AutomaticFaceStatus.Solid or AutomaticFaceStatus.Fragile or AutomaticFaceStatus.NeedsReview),
            "ignore" => faces.Length > 0 && faces.All(face => face is { IsIgnored: false, PersonId: null }),
            "restore" => faces.Length > 0 && faces.All(face => face.IsIgnored),
            "representative" => personSelected && faces is [var representative] &&
                                representative.PersonId == ownerId,
            "dissociate" => faces.Length > 0 && faces.All(face => face.Expectation is not null),
            "split" => personSelected && faces.Length > 0 &&
                       faces.All(face => face.Expectation?.PersonId == ownerId),
            _ => false
        };
    }
}
