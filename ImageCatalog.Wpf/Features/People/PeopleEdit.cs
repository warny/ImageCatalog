using ImageCatalog.Core;
using ImageCatalog.Index;

namespace ImageCatalog.Wpf.Features.People;

/// <summary>Freezes the selections observed when an edit starts, then the choices made in its dialogs.</summary>
/// <param name="Operation">The command identifier without its prefix.</param>
/// <param name="Navigation">The navigation that must still be displayed when writing.</param>
/// <param name="Selected">The selected faces, empty for the operations on photograph links.</param>
/// <param name="Links">The associations expected in the catalog.</param>
/// <param name="Person">The person selected in the directory.</param>
/// <param name="Name">The selected name variant.</param>
/// <param name="Photo">The displayed photograph.</param>
/// <param name="ContentVersion">The displayed version of the photograph.</param>
internal sealed record PeopleEdit(string Operation, long Navigation, CatalogOccurrenceSummary[] Selected,
    PersonAssociationExpectation[] Links, CatalogPersonSummary? Person, CatalogPersonName? Name, Guid? Photo, long? ContentVersion)
{
    internal Guid[] Faces { get; } = Selected.Select(face => face.FaceOccurrenceId).ToArray();
    internal Guid? Owner => Person?.PersonId;
    internal Guid? Target { get; init; }
    internal string? TargetLabel { get; init; }
    internal string? Text { get; init; }
    internal PersonIdentity? ObservedIdentity { get; init; }

    /// <summary>Detects an operation whose required faces or links are not selected.</summary>
    internal bool LacksSelection =>
        Operation is "create-attach" or "attach" or "ignore" or "restore" && Faces.Length == 0 ||
        Operation is "split" or "dissociate" or "photo-dissociate" or "photo-reassign" && Links.Length == 0;

    /// <summary>Requires a confirmation for destructive, transferring and bulk operations.</summary>
    internal bool RequiresConfirmation =>
        Operation is "split" or "dissociate" or "photo-dissociate" or "remove-name" or "ignore" or "photo-reassign" ||
        Operation == "attach" && Links.Length > 0 ||
        Faces.Length > 1 && Operation is "attach" or "create-attach" or "restore";

    /// <summary>Describes the effect submitted to the confirmation.</summary>
    internal string DescribeImpact() => Operation == "attach"
        ? $"Associer à {TargetLabel} ?\n" +
            $"{Selected.Count(f => f.PersonId == null)} nouveau(x) · {Selected.Count(f => f.PersonId == Target && !f.IsHumanConfirmed)} à confirmer · " +
            $"{Selected.Count(f => f.PersonId == Target && f.IsHumanConfirmed)} inchangé(s)\n" +
            $"{Selected.Count(f => f.PersonId != null && f.PersonId != Target)} transfert(s), dont " +
            $"{Selected.Count(f => f.PersonId != Target && f.IsHumanConfirmed)} confirmé(s) manuellement. Les anciennes identités seront rejetées pour ces visages."
        : $"Appliquer cette modification à {int.Max(1, int.Max(Faces.Length, Links.Length))} élément(s) ?";
}
