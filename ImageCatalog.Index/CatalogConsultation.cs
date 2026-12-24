using ImageCatalog.Core;
using Microsoft.Data.Sqlite;

namespace ImageCatalog.Index;

public sealed partial class CatalogStore : ICatalogPeopleReader
{
    /// <inheritdoc />
    public IReadOnlyList<CatalogStorageRoot> ListStorageRoots(int offset = 0, int limit = 100)
    {
        ValidatePage(offset, limit);
        using var db = Connect(readOnly: true);
        using var cmd = Command(db, null, """
            SELECT StorageRootId,RootPath,LastAvailableUtc FROM StorageRoot ORDER BY StorageRootId LIMIT $limit OFFSET $offset
            """, [("$limit", limit), ("$offset", offset)]);
        using var rows = cmd.ExecuteReader();
        var result = new List<CatalogStorageRoot>();
        while (rows.Read()) result.Add(new(Id((byte[])rows[0]), rows.GetString(1), Integer(rows, 2)));
        return result;
    }

    /// <inheritdoc />
    public CatalogPhotographLocation? PhotographLocation(Guid photographId)
    {
        using var db = Connect(readOnly: true);
        return PhotographLocation(db, null, photographId);
    }

    /// <summary>Reads PhotographLocation within the supplied SQLite snapshot.</summary>
    private CatalogPhotographLocation? PhotographLocation(SqliteConnection db, SqliteTransaction? tx, Guid photographId)
    {
        using var cmd = Command(db, tx, """
            SELECT p.StorageRootId,r.RootPath,p.RelativePath,p.Width,p.Height,p.Availability,p.ContentVersion
            FROM Photograph p JOIN StorageRoot r USING(StorageRootId) WHERE p.PhotographId=$id
            """, [("$id", Bytes(photographId))]);
        using var row = cmd.ExecuteReader();
        return !row.Read() ? null : new(photographId, Id((byte[])row[0]), row.GetString(2),
            System.IO.Path.Combine(row.GetString(1), row.GetString(2)), (uint?)Integer(row, 3), (uint?)Integer(row, 4),
            (PhotographAvailability)row.GetInt32(5), ContentVersion: row.GetInt64(6));
    }

    /// <inheritdoc />
    public IReadOnlyList<CatalogPersonSummary> ListPeople(int offset = 0, int limit = 100) => SearchPeople(null, null, offset, limit);

    /// <summary>Counts the review categories entirely in SQLite.</summary>
    public (long People, long Unnamed, long AnonymousFaces, long IgnoredFaces) PeopleCounts()
    {
        using var db = Connect(readOnly: true);
        using var command = Command(db, null, """
            SELECT
              (SELECT count(*) FROM Person p WHERE p.PersonId NOT IN (SELECT PersonId FROM PersonLifecycle) AND NOT EXISTS(SELECT 1 FROM PersonMerge WHERE SourcePersonId=p.PersonId)),
              (SELECT count(*) FROM Person p WHERE p.PersonId NOT IN (SELECT PersonId FROM PersonLifecycle) AND NOT EXISTS(SELECT 1 FROM PersonMerge WHERE SourcePersonId=p.PersonId)
                 AND NOT EXISTS(SELECT 1 FROM PersonName n WHERE n.PersonId=p.PersonId AND n.IsPrimary=1)),
              (SELECT count(*) FROM Photograph p
                CROSS JOIN FaceOccurrence f ON f.DetectionId=p.CurrentDetectionId AND f.PhotographId=p.PhotographId
                WHERE p.ContentVerificationPending=0 AND f.IsIgnored=0
                  AND NOT EXISTS(SELECT 1 FROM PersonAssociation a WHERE a.FaceOccurrenceId=f.FaceOccurrenceId)),
              (SELECT count(*) FROM FaceOccurrence f WHERE f.IsIgnored=1)
            """, []);
        using var row = command.ExecuteReader();
        row.Read();
        return (row.GetInt64(0), row.GetInt64(1), row.GetInt64(2), row.GetInt64(3));
    }

    /// <summary>Finds primary names and aliases while retaining distinct identities.</summary>
    public IReadOnlyList<CatalogPersonSummary> SearchPeople(string? text, bool? named, int offset = 0, int limit = 100)
    {
        using var db = Connect(readOnly: true);
        return SearchPeople(db, null, text, named, offset, limit);
    }

    /// <summary>Counts hidden active identities without including absorbed sources.</summary>
    public long UnknownPeopleCount()
    {
        using var db = Connect(readOnly: true);
        return Long(db, null, "SELECT count(*) FROM PersonLifecycle l WHERE NOT EXISTS(SELECT 1 FROM PersonMerge WHERE SourcePersonId=l.PersonId)");
    }

    /// <summary>Pages a lifecycle category independently of name availability.</summary>
    public IReadOnlyList<CatalogPersonSummary> SearchPeople(PersonState state, string? text, bool? named, int offset = 0, int limit = 100)
    {
        using var db = Connect(readOnly: true);
        return SearchPeople(db, null, text, named, offset, limit, state);
    }

    /// <summary>Reads SearchPeople within the supplied SQLite snapshot.</summary>
    private IReadOnlyList<CatalogPersonSummary> SearchPeople(SqliteConnection db, SqliteTransaction? tx, string? text, bool? named, int offset, int limit, PersonState? state = PersonState.Active)
    {
        ValidatePage(offset, limit);
        using var cmd = Command(db, tx, $"""
            WITH candidacies AS MATERIALIZED (
                SELECT coalesce(m.TargetPersonId,unhex(json_extract(ref.value,'$.Person'),'-')) AS owner,
                       count(DISTINCT proof.FaceOccurrenceId) AS total
                FROM GroupingAmbiguity proof JOIN json_each(proof.Evidence,'$.References') ref
                LEFT JOIN PersonMerge m ON m.SourcePersonId=unhex(json_extract(ref.value,'$.Person'),'-')
                JOIN FaceOccurrence f ON f.FaceOccurrenceId=proof.FaceOccurrenceId
                GROUP BY owner)
            SELECT p.PersonId,n.DisplayName,coalesce(p.RepresentativeFaceOccurrenceId,(
                SELECT a.FaceOccurrenceId FROM PersonAssociation a JOIN FacePortrait b USING(FaceOccurrenceId)
                WHERE a.PersonId=p.PersonId ORDER BY a.CreatedUtc,a.FaceOccurrenceId LIMIT 1)),
              (SELECT count(DISTINCT a.PhotographId) FROM ApplicablePersonAssociation a WHERE a.PersonId=p.PersonId),
              (SELECT count(DISTINCT a.PhotographId) FROM PersonAssociation a WHERE a.PersonId=p.PersonId AND NOT EXISTS (
                 SELECT 1 FROM ApplicablePersonAssociation current WHERE current.PersonId=p.PersonId AND current.PhotographId=a.PhotographId)),
              p.RepresentativeFaceOccurrenceId,
              (SELECT count(*) FROM PersonAssociation a WHERE a.PersonId=p.PersonId AND a.FaceOccurrenceId IS NOT NULL),
              (SELECT count(*) FROM {GroupingReview} g WHERE g.PersonId=p.PersonId AND g.ReviewStatus=3),
              (SELECT count(*) FROM {GroupingReview} g WHERE g.PersonId=p.PersonId AND g.ReviewStatus=4
                  AND NOT EXISTS(SELECT 1 FROM AutomaticAssociationDecision decision JOIN FaceOccurrence o ON o.FaceOccurrenceId=g.FaceOccurrenceId
                    JOIN Photograph p USING(PhotographId)
                    WHERE decision.PersonAssociationId=g.PersonAssociationId AND ({CompatibleFounder}))),
              (SELECT count(*) FROM PersonAssociation a WHERE a.PersonId=p.PersonId AND a.ConfirmedUtc IS NOT NULL AND ({HumanGroupingConflict})),
              (life.PersonId IS NOT NULL),coalesce(c.total,0)
            FROM Person p LEFT JOIN PersonLifecycle life USING(PersonId)
            LEFT JOIN candidacies c ON c.owner=p.PersonId LEFT JOIN PersonName n ON n.PersonId=p.PersonId AND n.IsPrimary=1
            WHERE NOT EXISTS(SELECT 1 FROM PersonMerge WHERE SourcePersonId=p.PersonId)
            AND ($state IS NULL OR (life.PersonId IS NOT NULL)=$state)
            AND ($named IS NULL OR (n.PersonNameId IS NOT NULL)=$named)
            AND ($text IS NULL OR EXISTS (SELECT 1 FROM PersonName alias
                WHERE alias.PersonId=p.PersonId AND (instr(alias.NormalizedName,$text)>0
                  OR instr(upper(alias.FirstName),$text)>0 OR instr(upper(alias.LastName),$text)>0)))
            ORDER BY n.NormalizedName,p.PersonId LIMIT $limit OFFSET $offset
            """, [("$limit", limit), ("$offset", offset), ("$named", Flag(named)), ("$state", (int?)state),
                ("$text", string.IsNullOrWhiteSpace(text) ? null : PersonKey(text))]);
        using var rows = cmd.ExecuteReader();
        var result = new List<CatalogPersonSummary>();
        while (rows.Read())
            result.Add(new(Id((byte[])rows[0]), Text(rows, 1), rows.IsDBNull(2) ? null : Id((byte[])rows[2]), rows.GetInt64(3), rows.GetInt64(4), OptionalId(rows, 5), rows.GetInt64(6)) { State = (PersonState)rows.GetInt32(10), Candidacies = rows.GetInt64(11), FragileAssociations = rows.GetInt64(7), AssociationsToReview = rows.GetInt64(8), HumanConflicts = rows.GetInt64(9) });
        return result;
    }

    // A deleted upstream reference can invalidate a surviving link even across several hops.
    private const string GroupingReview = """
        (SELECT base.PersonAssociationId,base.PersonId,base.FaceOccurrenceId,
            CASE WHEN base.ReviewStatus<>0 AND proof.Kind IS NOT NULL AND (
                 proof.OriginalPersonId<>base.PersonId OR NOT ValidDecision(proof.Evidence,proof.Policy,proof.OriginalPersonId,
                    proof.RecognitionProviderId,base.FaceOccurrenceId,proof.ProcessingVersionId,proof.Kind,proof.Similarity,
                    (SELECT TechnicalIdentity FROM RecognitionProvider WHERE RecognitionProviderId=proof.RecognitionProviderId))
                 OR proof.OccurrenceId<>base.FaceOccurrenceId
                 OR NOT EXISTS(SELECT 1 FROM FaceOccurrence f JOIN Photograph photo USING(PhotographId)
                     WHERE f.FaceOccurrenceId=base.FaceOccurrenceId
                       AND f.PhotographId=unhex(json_extract(proof.Evidence,'$.Target.PhotographId'),'-')
                       AND f.DetectionId=unhex(json_extract(proof.Evidence,'$.Target.DetectionId'),'-')
                       AND photo.ContentVersion=json_extract(proof.Evidence,'$.Target.ContentVersion')
                       AND coalesce(photo.Orientation,1)=json_extract(proof.Evidence,'$.Target.EffectiveOrientation'))
                 OR json_extract(proof.Evidence,'$.Invalidated')=1
                 OR coalesce(json_extract(proof.Policy,'$.Version'),0) NOT IN (2,3)
                 OR (json_extract(proof.Policy,'$.Version')=3 AND (
                     json_extract(proof.Evidence,'$.Format') IS NOT 1 OR (proof.Kind<>0 AND NOT EXISTS (
                         SELECT 1 FROM json_each(proof.Evidence,'$.References') ref
                         WHERE json_extract(ref.value,'$.Rank')=1 AND json_extract(ref.value,'$.SelectedAnchor')=1
                           AND json_extract(ref.value,'$.Anchor')=1
                           AND json_extract(ref.value,'$.Cosine')=json_extract(proof.Evidence,'$.AnchorScore')
                           AND unhex(json_extract(ref.value,'$.Person'),'-')=base.PersonId))
                     OR EXISTS (SELECT 1 FROM json_each(proof.Evidence,'$.References') ref
                        WHERE NOT EXISTS (SELECT 1 FROM PersonAssociation link
                            JOIN FaceOccurrence f USING(FaceOccurrenceId) JOIN Photograph photo ON photo.PhotographId=f.PhotographId
                            LEFT JOIN AutomaticAssociationDecision dep USING(PersonAssociationId)
                            WHERE link.FaceOccurrenceId=unhex(json_extract(ref.value,'$.Occurrence.FaceOccurrenceId'),'-')
                              AND f.DetectionId=unhex(json_extract(ref.value,'$.Occurrence.DetectionId'),'-')
                              AND photo.PhotographId=unhex(json_extract(ref.value,'$.Occurrence.PhotographId'),'-')
                              AND photo.ContentVersion=json_extract(ref.value,'$.Occurrence.ContentVersion')
                              AND coalesce(photo.Orientation,1)=json_extract(ref.value,'$.Occurrence.EffectiveOrientation')
                              AND (link.ConfirmedUtc IS NOT NULL OR (json_extract(ref.value,'$.HumanAnchor')=0
                                AND dep.Kind IN (0,1) AND dep.OriginalPersonId=link.PersonId
                                AND (dep.Kind=0 OR dep.ProcessingVersionId=unhex(json_extract(ref.value,'$.Occurrence.ProcessingVersionId'),'-'))
                                AND (json_extract(ref.value,'$.Anchor')=0 OR dep.Kind=0)
                                AND dep.RecognitionProviderId=proof.RecognitionProviderId AND json_extract(dep.Evidence,'$.Invalidated') IS NOT 1)))))))
                 THEN 4 ELSE base.ReviewStatus END AS ReviewStatus
         FROM GroupingAssociationReview base LEFT JOIN AutomaticAssociationDecision proof USING(PersonAssociationId))
        """;

    // A fresh explicit decision supersedes encounters recorded for an earlier confirmation.
    // The fallback covers redirects created before encounter information was recorded.
    private const string HumanGroupingConflict = """
        a.ConfirmedUtc IS NOT NULL AND EXISTS(
            SELECT 1 FROM GroupingRejection rejection LEFT JOIN PersonMerge redirect ON redirect.SourcePersonId=rejection.PersonId
            WHERE rejection.FaceOccurrenceId=a.FaceOccurrenceId AND (
                (redirect.TargetPersonId=a.PersonId AND redirect.MergedUtc>=a.ConfirmedUtc AND NOT EXISTS(
                    SELECT 1 FROM PersonOperation operation WHERE operation.SourcePersonId=redirect.SourcePersonId
                        AND operation.Kind=0 AND operation.UndoneUtc IS NULL
                        AND json_type(operation.BeforeJson,'$.EncounteredHumanConflicts')='array'))
                OR ((redirect.TargetPersonId=a.PersonId OR rejection.PersonId=a.PersonId) AND EXISTS(
                    SELECT 1 FROM PersonMerge merged JOIN PersonOperation operation ON operation.SourcePersonId=merged.SourcePersonId
                    JOIN json_each(operation.BeforeJson,'$.EncounteredHumanConflicts') conflict
                    WHERE merged.TargetPersonId=a.PersonId AND operation.Kind=0 AND operation.UndoneUtc IS NULL
                        AND json_extract(conflict.value,'$[0].Text')=lower(hex(a.PersonAssociationId))
                        AND json_extract(conflict.value,'$[1].Integer')=a.ConfirmedUtc
                        AND json_extract(conflict.value,'$[2].Text')=lower(hex(rejection.PersonId))))
                OR ((redirect.TargetPersonId=a.PersonId OR rejection.PersonId=a.PersonId) AND EXISTS(
                    SELECT 1 FROM PersonMerge merged JOIN PersonOperation operation ON operation.SourcePersonId=merged.SourcePersonId
                    JOIN json_each(operation.BeforeJson,'$.Grouping.MovedHumanConflicts') conflict
                    WHERE merged.TargetPersonId=a.PersonId AND operation.TargetPersonId=rejection.PersonId
                        AND operation.Kind=0 AND operation.UndoneUtc IS NULL
                        AND json_extract(conflict.value,'$[0].Text')=lower(hex(a.PersonAssociationId))
                        AND json_extract(conflict.value,'$[1].Integer')=a.ConfirmedUtc))))
        """;

    // A founder has no scored dependency to invalidate when the same facial input is recalculated.
    private const string CompatibleFounder = """
        decision.Kind=0 AND ValidDecision(decision.Evidence,decision.Policy,decision.OriginalPersonId,
            decision.RecognitionProviderId,o.FaceOccurrenceId,decision.ProcessingVersionId,decision.Kind,decision.Similarity,
            (SELECT TechnicalIdentity FROM RecognitionProvider WHERE RecognitionProviderId=decision.RecognitionProviderId)) AND decision.OriginalPersonId=g.PersonId AND decision.OccurrenceId=o.FaceOccurrenceId
        AND p.CurrentDetectionId=o.DetectionId AND p.ContentVerificationPending=0 AND p.Availability=0 AND o.IsIgnored=0
        AND json_extract(decision.Evidence,'$.Target.ContentVersion')=p.ContentVersion
        AND json_extract(decision.Evidence,'$.Target.EffectiveOrientation')=coalesce(p.Orientation,1)
        AND lower(hex(o.DetectionId))=replace(json_extract(decision.Evidence,'$.Target.DetectionId'),'-','')
        AND EXISTS(SELECT 1 FROM RecognitionProcessing r WHERE r.RecognitionProviderId=decision.RecognitionProviderId
            AND r.FaceOccurrenceId=o.FaceOccurrenceId AND r.ContentVersion=p.ContentVersion
            AND r.EffectiveOrientation=coalesce(p.Orientation,1) AND r.State=1 AND r.Representation IS NOT NULL)
        """;

    // This is a technical check of the last stored evaluation. Live policy and recursive validity
    // are evaluated by the campaign, outside the paged catalog projection.
    private const string CurrentAmbiguityEvidence = """
        p.CurrentDetectionId=o.DetectionId AND p.ContentVerificationPending=0 AND p.Availability=0 AND o.IsIgnored=0
        AND (json_extract(ambiguity.Policy,'$.Version')=2 OR
             (json_extract(ambiguity.Policy,'$.Version')=3 AND json_extract(ambiguity.Evidence,'$.Format') IS 1))
        AND json_extract(ambiguity.Evidence,'$.Invalidated') IS NOT 1
        AND json_extract(ambiguity.Evidence,'$.Retired') IS NULL
        AND EXISTS(SELECT 1 FROM RecognitionProcessing r JOIN RecognitionProvider rp USING(RecognitionProviderId)
            WHERE r.FaceOccurrenceId=o.FaceOccurrenceId AND r.RecognitionProviderId=ambiguity.RecognitionProviderId
                AND r.ContentVersion=p.ContentVersion AND r.EffectiveOrientation=coalesce(p.Orientation,1)
                AND r.State=1 AND r.Representation IS NOT NULL AND rp.PurgeGeneration=json_extract(ambiguity.Evidence,'$.Generation')
                AND lower(hex(r.RecognitionProcessingVersionId))=replace(json_extract(ambiguity.Evidence,'$.Target.ProcessingVersionId'),'-',''))
        AND NOT EXISTS(SELECT 1 FROM GroupingRejection rejection
            WHERE rejection.FaceOccurrenceId=o.FaceOccurrenceId AND rejection.CreatedUtc>ambiguity.EvaluatedUtc)
        AND NOT EXISTS(SELECT 1 FROM json_each(ambiguity.Evidence,'$.References') reference
            WHERE NOT EXISTS(SELECT 1 FROM PersonAssociation candidate
                LEFT JOIN AutomaticAssociationDecision dep USING(PersonAssociationId)
                JOIN RecognitionProcessing r USING(FaceOccurrenceId) JOIN FaceOccurrence f USING(FaceOccurrenceId)
                JOIN Photograph photo ON photo.PhotographId=f.PhotographId
                WHERE candidate.FaceOccurrenceId=unhex(json_extract(reference.value,'$.Occurrence.FaceOccurrenceId'),'-')
                    AND (json_extract(ambiguity.Policy,'$.Version')=2 OR candidate.ConfirmedUtc IS NOT NULL OR
                        (json_extract(reference.value,'$.HumanAnchor')=0 AND dep.Kind IN (0,1)
                         AND json_extract(dep.Evidence,'$.Invalidated') IS NOT 1))
                    AND candidate.PersonId=unhex(json_extract(reference.value,'$.Person'),'-')
                    AND r.RecognitionProviderId=ambiguity.RecognitionProviderId AND r.State=1 AND r.Representation IS NOT NULL
                    AND lower(hex(r.RecognitionProcessingVersionId))=replace(json_extract(reference.value,'$.Occurrence.ProcessingVersionId'),'-','')
                    AND r.ContentVersion=photo.ContentVersion AND r.EffectiveOrientation=coalesce(photo.Orientation,1)
                    AND photo.CurrentDetectionId=f.DetectionId AND photo.ContentVerificationPending=0 AND photo.Availability=0 AND f.IsIgnored=0))
        """;

    /// <inheritdoc />
    public IReadOnlyList<CatalogOccurrenceSummary> ListOccurrences(CatalogOccurrenceQuery query)
    {
        using var db = Connect(readOnly: true);
        return ListOccurrences(db, null, query);
    }

    /// <summary>Reads ListOccurrences within the supplied SQLite snapshot.</summary>
    private IReadOnlyList<CatalogOccurrenceSummary> ListOccurrences(SqliteConnection db, SqliteTransaction? tx, CatalogOccurrenceQuery query)
    {
        ValidatePage(query.Offset, query.Limit);
        bool queue = query is { Current: true, Anonymous: true, Ignored: false, VerificationPending: false };
        const string ordinary = "FaceOccurrence o JOIN Photograph p USING(PhotographId)";
        const string reviewQueue = "Photograph p CROSS JOIN FaceOccurrence o ON o.DetectionId=p.CurrentDetectionId AND o.PhotographId=p.PhotographId";
        string from = queue ? reviewQueue : ordinary;
        string order = OrderOccurrences(query, queue);
        // Keep the occurrence key index usable for reverse lookup and single-reference reads.
        string candidateFilter = query.CandidatePerson.HasValue ? """
            AND (o.FaceOccurrenceId IN (
                SELECT proof.FaceOccurrenceId FROM GroupingAmbiguity proof, json_each(proof.Evidence,'$.References') ref
                LEFT JOIN PersonMerge m ON m.SourcePersonId=unhex(json_extract(ref.value,'$.Person'),'-')
                WHERE coalesce(m.TargetPersonId,unhex(json_extract(ref.value,'$.Person'),'-'))=$candidate))
            """ : "";
        using var cmd = Command(db, tx, $"""
            SELECT o.FaceOccurrenceId,o.PhotographId,o.DetectionId,o.XmpOccurrenceId,p.CurrentDetectionId IS o.DetectionId,
                   o.IsIgnored,a.PersonId,b.FaceOccurrenceId IS NOT NULL,o.X,o.Y,o.Width,o.Height,o.Confidence,
                   CASE WHEN b.ExtractorVersion=$version THEN 0 WHEN b.FaceOccurrenceId IS NOT NULL THEN 4
                        WHEN p.CurrentDetectionId IS NOT d.DetectionId AND
                             (p.FileLength<>d.SourceLength OR p.LastWriteUtc<>d.SourceLastWriteUtc) THEN 3
                        WHEN p.Availability=0 AND p.ContentVerificationPending=0 THEN 1 ELSE 2 END,a.PersonAssociationId,p.RelativePath,
                   applicable.PersonAssociationId IS NOT NULL,p.ContentVersion,p.CurrentDetectionId,n.DisplayName,p.ContentVerificationPending,
                   CASE WHEN g.ReviewStatus=4 AND ({CompatibleFounder}) THEN 1
                     ELSE coalesce(g.ReviewStatus, CASE WHEN a.PersonAssociationId IS NOT NULL OR ambiguity.FaceOccurrenceId IS NULL THEN 0
                        WHEN NOT ({CurrentAmbiguityEvidence}) THEN 6
                        WHEN json_extract(ambiguity.Evidence,'$.Reason')='UnavailableReferences' THEN 7 ELSE 5 END) END AS AutomaticStatus,
                   decision.Similarity, a.ConfirmedUtc IS NOT NULL, coalesce(a.Origin<>2,0), ({HumanGroupingConflict}) AS HumanConflict,
                   {ValidationSourceColumns},life.PersonId IS NOT NULL,ambiguity.FaceOccurrenceId IS NOT NULL,
                   json_extract(decision.Policy,'$.Policy.AdmissionThreshold'),
                   json_extract(decision.Policy,'$.Policy.ReliableReferenceThreshold'),
                   json_extract(decision.Evidence,'$.AnchorScore'),a.ModifiedUtc,
                   $candidate IS NOT NULL AND EXISTS(SELECT 1 FROM GroupingRejection veto
                       LEFT JOIN PersonMerge m ON m.SourcePersonId=veto.PersonId
                       WHERE veto.FaceOccurrenceId=o.FaceOccurrenceId AND coalesce(m.TargetPersonId,veto.PersonId)=$candidate),
                   json_extract(decision.Evidence,'$.Reason') IS 'IncompleteCreation'
            FROM {from} JOIN Detection d ON d.DetectionId=o.DetectionId
            JOIN StorageRoot r ON r.StorageRootId=p.StorageRootId
            LEFT JOIN PersonAssociation a ON a.FaceOccurrenceId=o.FaceOccurrenceId
            LEFT JOIN {GroupingReview} g ON g.PersonAssociationId=a.PersonAssociationId
            LEFT JOIN AutomaticAssociationDecision decision ON decision.PersonAssociationId=a.PersonAssociationId
            LEFT JOIN PersonLifecycle life ON life.PersonId=a.PersonId
            LEFT JOIN GroupingAmbiguity ambiguity ON ambiguity.FaceOccurrenceId=o.FaceOccurrenceId
            LEFT JOIN FacePortrait b ON b.FaceOccurrenceId=o.FaceOccurrenceId
            LEFT JOIN ApplicablePersonAssociation applicable ON applicable.PersonAssociationId=a.PersonAssociationId
            LEFT JOIN PersonName n ON n.PersonId=a.PersonId AND n.IsPrimary=1
            WHERE {(query.ExactOccurrence.HasValue ? "o.FaceOccurrenceId=$exact" : "$exact IS NULL")}
            AND ($ambiguous=0 OR (a.PersonAssociationId IS NULL AND ambiguity.FaceOccurrenceId IS NOT NULL AND json_extract(ambiguity.Evidence,'$.Reason') IS NULL
                AND (({CurrentAmbiguityEvidence}) OR (
                    json_extract(ambiguity.Evidence,'$.ManualReview')=1 AND p.CurrentDetectionId=o.DetectionId
                    AND p.ContentVerificationPending=0 AND o.IsIgnored=0
                    AND EXISTS(SELECT 1 FROM json_each(ambiguity.Evidence,'$.References') ref
                        JOIN Person candidate ON candidate.PersonId=unhex(json_extract(ref.value,'$.Person'),'-')
                        WHERE NOT EXISTS(SELECT 1 FROM PersonMerge WHERE SourcePersonId=candidate.PersonId)
                          AND NOT EXISTS(SELECT 1 FROM GroupingRejection veto LEFT JOIN PersonMerge m ON m.SourcePersonId=veto.PersonId
                            WHERE veto.FaceOccurrenceId=o.FaceOccurrenceId AND coalesce(m.TargetPersonId,veto.PersonId)=candidate.PersonId))))))
            {candidateFilter}
            AND ($photo IS NULL OR o.PhotographId=$photo) AND ($person IS NULL OR a.PersonId=$person)
            AND ($current IS NULL OR (p.CurrentDetectionId IS o.DetectionId)=$current OR o.FaceOccurrenceId=$focus)
            AND ($anonymous IS NULL OR (a.PersonId IS NULL)=$anonymous)
            AND ($ignored IS NULL OR o.IsIgnored=$ignored)
            AND ($pending IS NULL OR p.ContentVerificationPending=$pending)
            AND ($root IS NULL OR p.StorageRootId=$root)
            AND ($file IS NULL OR instr(lower(p.RelativePath),lower($file))>0)
            AND ($from IS NULL OR p.CaptureDate >= $from)
            AND ($to IS NULL OR substr(p.CaptureDate,1,10) <= $to)
            ORDER BY {order} LIMIT $limit OFFSET $offset
            """, [("$photo", query.PhotographId is { } photo ? Bytes(photo) : null),
                ("$person", query.PersonId is { } person ? Bytes(person) : null), ("$current", Flag(query.Current)),
                ("$anonymous", Flag(query.Anonymous)), ("$ignored", Flag(query.Ignored)), ("$pending", Flag(query.VerificationPending)),
                ("$root", query.StorageRootId is { } root ? Bytes(root) : null), ("$file", query.FileName), ("$from", query.FromDate), ("$to", query.ToDate),
                ("$limit", query.Limit), ("$offset", query.Offset), ("$version", PortraitVersion),
                ("$ambiguous", query.AmbiguousOnly ? 1 : 0),
                ("$exact", query.ExactOccurrence is { } exact ? Bytes(exact) : null), ("$candidate", query.CandidatePerson is { } candidate ? Bytes(candidate) : null),
                ("$focus", query.FocusedOccurrence is { } focus ? Bytes(focus) : null)]);
        using var rows = cmd.ExecuteReader();
        var result = new List<CatalogOccurrenceSummary>();
        while (rows.Read()) result.Add(ReadOccurrence(rows, query.CandidatePerson.HasValue));
        return result;
    }

    /// <summary>Builds a stable order, preceded by the requested occurrence when a focus is supplied.</summary>
    private static string OrderOccurrences(CatalogOccurrenceQuery query, bool queue)
    {
        string order = queue ? "p.PhotographRowId,o.SortOrder" : "p.PhotographRowId,d.CreatedUtc,o.DetectionId,o.SortOrder";
        const string captureDate = "CASE WHEN substr(p.CaptureDate,1,10)=date(p.CaptureDate,'+0 days') THEN julianday(p.CaptureDate) END";
        order = query.Sort switch
        {
            OccurrenceSort.Chronological => $"(({captureDate}) IS NULL),({captureDate})," + order,
            OccurrenceSort.Review => "(CASE WHEN HumanConflict=1 THEN 0 WHEN AutomaticStatus=4 THEN 1 WHEN AutomaticStatus=3 THEN 2 " +
                "WHEN AutomaticStatus IN (5,6,7) THEN 3 WHEN AutomaticStatus=2 THEN 4 WHEN AutomaticStatus=1 THEN 5 ELSE 6 END)," + order,
            _ => order
        };
        return query.FocusedOccurrence.HasValue ? "(o.FaceOccurrenceId IS NOT $focus)," + order : order;
    }

    /// <summary>Maps one row of the occurrence query, whose columns are read by position.</summary>
    private CatalogOccurrenceSummary ReadOccurrence(SqliteDataReader row, bool forCandidate)
    {
        var (face, photograph, detection) = (Id((byte[])row[0]), Id((byte[])row[1]), Id((byte[])row[2]));
        var person = OptionalId(row, 6);
        var association = OptionalId(row, 14);
        bool ignored = row.GetBoolean(5);
        long content = row.GetInt64(17);
        var expectation = association is { } link ? new PersonAssociationExpectation(link, person!.Value, photograph, face, detection,
            ignored, row.GetBoolean(16), content, OptionalId(row, 18)) : null;
        return new(face, photograph, detection, Text(row, 3), row.GetBoolean(4), ignored, person, row.GetBoolean(7),
            new(row.GetFloat(8), row.GetFloat(9), row.GetFloat(10), row.GetFloat(11)), row.GetFloat(12),
            (PortraitAvailability)row.GetInt32(13), association, row.GetString(15), expectation, Text(row, 19), row.GetBoolean(20), content)
        {
            AutomaticStatus = (AutomaticFaceStatus)row.GetInt32(21), AssociationSimilarity = OptionalDouble(row, 22),
            IsHumanConfirmed = row.GetBoolean(23), IsHumanAssociation = row.GetBoolean(24), HasHumanConflict = row.GetBoolean(25),
            ValidationSource = ReadValidationSource(row, 26), CatalogId = CatalogId,
            UnknownOwner = row.GetBoolean(38), HasEvaluation = row.GetBoolean(39),
            Admission = OptionalDouble(row, 40), Reliable = OptionalDouble(row, 41), AnchorSimilarity = OptionalDouble(row, 42),
            LinkModifiedUtc = row.IsDBNull(43) ? null : row.GetInt64(43), CandidateRejected = row.GetBoolean(44),
            IncompleteCreation = row.GetBoolean(45), CandidateResolved = forCandidate && association.HasValue
        };
    }

    /// <summary>Reads an optional floating-point column.</summary>
    private static double? OptionalDouble(SqliteDataReader row, int column) => row.IsDBNull(column) ? null : row.GetDouble(column);

    private const string ValidationSourceColumns = """
        p.PhotographId,d.DetectionId,r.RootPath,p.RelativePath,p.ContentVersion,p.FileLength,p.LastWriteUtc,
        coalesce(p.Orientation,1),d.Width,d.Height,
        p.CurrentDetectionId IS d.DetectionId AND p.ContentVerificationPending=0 AND p.Availability=0
            AND d.SourceLength=p.FileLength AND d.SourceLastWriteUtc=p.LastWriteUtc,
        p.Availability
        """;

    /// <summary>Revalidates the source of a realized tile after asynchronous pixel acquisition.</summary>
    public FaceValidationSource? ReadFaceValidationSource(Guid occurrence)
    {
        using var db = Connect(readOnly: true);
        using var command = Command(db, null, $"""
            SELECT {ValidationSourceColumns}
            FROM FaceOccurrence o JOIN Photograph p USING(PhotographId)
            JOIN Detection d ON d.DetectionId=o.DetectionId
            JOIN StorageRoot r ON r.StorageRootId=p.StorageRootId WHERE o.FaceOccurrenceId=$face
            """, [("$face", Bytes(occurrence))]);
        using var rows = command.ExecuteReader();
        return rows.Read() ? ReadValidationSource(rows, 0) : null;
    }

    /// <summary>Copies source metadata without reading original pixels or portrait BLOBs.</summary>
    private static FaceValidationSource ReadValidationSource(SqliteDataReader row, int i) =>
        new(Id((byte[])row[i]), Id((byte[])row[i+1]), System.IO.Path.Combine(row.GetString(i+2), row.GetString(i+3)),
            row.GetInt64(i+4), new(row.GetInt64(i+5), row.GetInt64(i+6)), row.GetInt32(i+7), row.GetInt32(i+8),
            row.GetInt32(i+9), row.GetBoolean(i+10), (PhotographAvailability)row.GetInt32(i+11));

    /// <inheritdoc />
    public IReadOnlyList<IndexedPhotograph> PersonPhotographs(Guid personId, long afterRowId = 0, int limit = 100) =>
        Search(new(PersonIds: [personId], AfterRowId: afterRowId, Limit: limit), includeHistoricalAssociations: true);

    /// <summary>Pages photo locations across all roots without loading metadata or creating per-photo connections.</summary>
    public IReadOnlyList<(long Cursor, CatalogPhotographLocation Location)> PersonPhotographLocations(Guid personId, long cursor, int limit, bool includeHistorical = false, string? fromDate = null, string? toDate = null)
    {
        using var db = Connect(readOnly: true);
        return PersonPhotographLocations(db, null, personId, cursor, limit, includeHistorical, fromDate, toDate);
    }

    /// <summary>Reads PersonPhotographLocations within the supplied SQLite snapshot.</summary>
    private IReadOnlyList<(long Cursor, CatalogPhotographLocation Location)> PersonPhotographLocations(SqliteConnection db, SqliteTransaction? tx, Guid personId, long cursor, int limit, bool includeHistorical, string? fromDate, string? toDate)
    {
        ValidatePage(0, limit);
        using var cmd = Command(db, tx, """
            SELECT p.PhotographRowId,p.PhotographId,p.StorageRootId,r.RootPath,p.RelativePath,p.Width,p.Height,p.Availability,
                CASE WHEN EXISTS (SELECT 1 FROM ApplicablePersonAssociation a WHERE a.PersonId=$id AND a.PhotographId=p.PhotographId) THEN 0
                     WHEN p.ContentVerificationPending=1 THEN 2 ELSE 1 END
            FROM Photograph p JOIN StorageRoot r USING(StorageRootId)
            WHERE p.PhotographRowId>$cursor AND ($from IS NULL OR p.CaptureDate >= $from)
                AND ($to IS NULL OR substr(p.CaptureDate,1,10) <= $to) AND (
                p.PhotographId IN (SELECT a.PhotographId FROM ApplicablePersonAssociation a WHERE a.PersonId=$id)
                OR ($historical=1 AND p.PhotographId IN (SELECT a.PhotographId FROM PersonAssociation a WHERE a.PersonId=$id)))
            ORDER BY p.PhotographRowId LIMIT $limit
            """, [("$id", Bytes(personId)), ("$cursor", cursor), ("$limit", limit), ("$historical", includeHistorical ? 1 : 0), ("$from", fromDate), ("$to", toDate)]);
        using var rows = cmd.ExecuteReader();
        var result = new List<(long, CatalogPhotographLocation)>();
        while (rows.Read())
            result.Add((rows.GetInt64(0), new(Id((byte[])rows[1]), Id((byte[])rows[2]), rows.GetString(4),
                System.IO.Path.Combine(rows.GetString(3), rows.GetString(4)), (uint?)Integer(rows, 5),
                (uint?)Integer(rows, 6), (PhotographAvailability)rows.GetInt32(7), (PersonPhotoAssociationState)rows.GetInt32(8))));
        return result;
    }

    /// <summary>Validates an offset page.</summary>
    private static void ValidatePage(int offset, int limit)
    {
        if (offset < 0 || limit is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(limit));
    }

    /// <summary>Maps an optional boolean to a SQLite comparison value.</summary>
    private static int? Flag(bool? value) => value.HasValue ? (value.Value ? 1 : 0) : null;
}
