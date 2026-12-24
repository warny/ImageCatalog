using ImageCatalog.Core;
using ImageCatalog.Index;
using ImageCatalog.Wpf.Features.People;
using ImageCatalog.Wpf.Features.PhotoCatalog;

namespace ImageCatalog.Wpf.Tests;

internal static partial class Program
{
    /// <summary>Checks the texts and edit rules separated from the WPF controls.</summary>
    private static void CheckPresentation()
    {
        CheckPeopleEdit();
        CheckAmbiguityTexts();
        CheckGroupingConclusions();
    }

    /// <summary>Creates a current, free and associable face.</summary>
    private static CatalogOccurrenceSummary CreateFace() => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null,
        true, false, null, true, new(.1f, .2f, .2f, .2f), .95f, PortraitAvailability.Stored, RelativePath: "photo.jpg");

    /// <summary>Checks which edits need a selection or a confirmation.</summary>
    private static void CheckPeopleEdit()
    {
        /// <summary>Creates an edit without a selected person or name.</summary>
        static PeopleEdit Create(string operation, params CatalogOccurrenceSummary[] faces) => new(operation, 1, faces, [], null, null, null, null);
        var (first, second) = (CreateFace(), CreateFace());
        Assert(Create("ignore").LacksSelection && Create("split", first).LacksSelection && !Create("rename").LacksSelection,
            "Face and link edits require their own selection.");
        Assert(!Create("attach", first).RequiresConfirmation && Create("attach", first, second).RequiresConfirmation,
            "Only a bulk association of free faces is confirmed.");
        Assert(Create("ignore", first).RequiresConfirmation && !Create("create").RequiresConfirmation, "Ignoring a face is always confirmed.");
        var target = Guid.NewGuid();
        var attach = Create("attach", first, second with { PersonId = Guid.NewGuid(), IsHumanConfirmed = true }) with { Target = target, TargetLabel = "Alice" };
        Assert(attach.DescribeImpact().StartsWith("Associer à Alice ?\n1 nouveau(x) · 0 à confirmer · 0 inchangé(s)\n1 transfert(s), dont 1 confirmé(s)", StringComparison.Ordinal),
            "The confirmation separates new faces from transfers.");
    }

    /// <summary>Checks that historical evidence is never presented as current.</summary>
    private static void CheckAmbiguityTexts()
    {
        var person = Guid.Parse("11111111-2222-3333-4444-555555abcdef");
        var candidate = new AmbiguousCandidate(person, null, PersonState.Unknown, [], person, null, 2, true);
        Assert(AmbiguityPresentation.Label(candidate) == "Rang 2 · Sans nom · abcdef · Inconnue · Rejetée", "A candidate label exposes its rank and state.");
        var reference = new CandidateReference(Guid.NewGuid(), true, null, null, Guid.NewGuid(), true, false);
        Assert(AmbiguityPresentation.DescribeRole(reference) == "Ancrage · Meilleure · Historique" &&
            AmbiguityPresentation.DescribeScore(reference) == "Score historique indisponible", "A historical reference is labeled as such.");
        var review = new AmbiguityReview(Guid.NewGuid(), CreateFace(), "", .01, new("test"), [candidate], DateTime.UnixEpoch,
            Guid.NewGuid(), 1, 3, AmbiguityCause.Margin | AmbiguityCause.Tie) { ManualReview = true };
        string text = AmbiguityPresentation.Summarize(review);
        Assert(text.StartsWith("Aucune candidature admissible · visage libre · ", StringComparison.Ordinal) &&
            text.Contains("Marge insuffisante · Égalité\nÉvaluation historique · validité automatique non établie.", StringComparison.Ordinal),
            "An exhausted manual review explains its causes and its validity.");
        Assert(AmbiguityPresentation.Summarize(review with { Invalidated = true }).Contains("Preuve historique invalidée", StringComparison.Ordinal),
            "An invalidated proof is explicit.");
    }

    /// <summary>Checks the priority of the conclusions of a grouping.</summary>
    private static void CheckGroupingConclusions()
    {
        var policy = new PersonGroupingPolicy("test");
        var report = new PersonGroupingReport(policy, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0) { CurrentOccurrences = 2, UsableRepresentations = 2 };
        Assert(GroupingPresentation.Conclude(report, 0).StartsWith("Périmètre vide", StringComparison.Ordinal), "An empty scope wins.");
        Assert(GroupingPresentation.Conclude(report, 1) == "Nouveaux rattachements", "New links precede ambiguities.");
        Assert(GroupingPresentation.Conclude(report with { Conflicts = 1 }, 1).StartsWith("Publication interrompue", StringComparison.Ordinal),
            "A conflict precedes the new links.");
        Assert(GroupingPresentation.Conclude(report with { Created = 0 }, 1) == "Candidatures à examiner", "Ambiguities ask for a review.");
        Assert(GroupingPresentation.Conclude(report with { Created = 0, Ambiguous = 0 }, 1).StartsWith("Périmètre à jour", StringComparison.Ordinal),
            "A scope without work is up to date.");
        Assert(GroupingPresentation.Describe(report, policy, 1).Length == 6, "The report details six topics.");
    }
}
