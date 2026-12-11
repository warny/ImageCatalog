"""Compare a local grouping partition against anonymous CSV annotations."""

import argparse
from collections import defaultdict
from contextlib import closing
import csv
import itertools
import json
from pathlib import Path
import sqlite3


def read_labels(path):
    """Read each anonymous annotation once."""
    with path.open(newline="", encoding="utf-8-sig") as source:
        rows = csv.DictReader(source)
        if rows.fieldnames != ["relative_path", "sort_order", "label"]:
            raise ValueError("Expected relative_path,sort_order,label CSV header.")
        labels = {}
        for row in rows:
            key = row["relative_path"], int(row["sort_order"])
            if key in labels or key[1] < 0 or not key[0] or not row["label"]:
                raise ValueError(f"Invalid or duplicate annotation on line {rows.line_num}.")
            labels[key] = row["label"]
    if not labels:
        raise ValueError("No annotations to compare.")
    return labels


def compare(catalog, labels):
    """Count correct and incorrect pairs while keeping names and identifiers local."""
    with closing(sqlite3.connect(catalog.resolve().as_uri() + "?mode=ro", uri=True)) as db:
        db.execute("BEGIN")
        if db.execute("SELECT count(*) FROM StorageRoot").fetchone()[0] != 1:
            raise ValueError("Annotations require exactly one storage root.")
        rows = db.execute("""
            SELECT p.RelativePath,o.SortOrder,a.PersonId,g.ReviewStatus,
                CASE WHEN json_extract(ambiguity.Evidence,'$.Reason')='UnavailableReferences' THEN 2
                     WHEN ambiguity.FaceOccurrenceId IS NOT NULL THEN 1 ELSE 0 END
            FROM Photograph p JOIN FaceOccurrence o ON o.DetectionId=p.CurrentDetectionId AND o.PhotographId=p.PhotographId
            LEFT JOIN PersonAssociation a USING(FaceOccurrenceId)
            LEFT JOIN GroupingAssociationReview g USING(PersonAssociationId)
            LEFT JOIN GroupingAmbiguity ambiguity ON ambiguity.FaceOccurrenceId=o.FaceOccurrenceId AND a.PersonAssociationId IS NULL
                AND json_extract(ambiguity.Policy,'$.Version')=2 AND json_extract(ambiguity.Evidence,'$.Retired') IS NULL
                AND EXISTS(SELECT 1 FROM RecognitionProcessing r JOIN RecognitionProvider rp USING(RecognitionProviderId)
                    WHERE r.FaceOccurrenceId=o.FaceOccurrenceId AND r.RecognitionProviderId=ambiguity.RecognitionProviderId
                        AND r.State=1 AND r.Representation IS NOT NULL AND r.ContentVersion=p.ContentVersion
                        AND r.EffectiveOrientation=coalesce(p.Orientation,1)
                        AND rp.PurgeGeneration=json_extract(ambiguity.Evidence,'$.Generation')
                        AND lower(hex(r.RecognitionProcessingVersionId))=replace(json_extract(ambiguity.Evidence,'$.Target.ProcessingVersionId'),'-',''))
                AND NOT EXISTS(SELECT 1 FROM GroupingRejection rejection WHERE rejection.FaceOccurrenceId=o.FaceOccurrenceId
                    AND rejection.CreatedUtc>ambiguity.EvaluatedUtc)
                AND NOT EXISTS(SELECT 1 FROM json_each(ambiguity.Evidence,'$.References') reference
                    WHERE NOT EXISTS(SELECT 1 FROM PersonAssociation candidate
                        JOIN RecognitionProcessing r USING(FaceOccurrenceId) JOIN FaceOccurrence f USING(FaceOccurrenceId)
                        JOIN Photograph photo ON photo.PhotographId=f.PhotographId
                        WHERE lower(hex(candidate.FaceOccurrenceId))=replace(json_extract(reference.value,'$.Occurrence.FaceOccurrenceId'),'-','')
                            AND lower(hex(candidate.PersonId))=replace(json_extract(reference.value,'$.Person'),'-','')
                            AND r.RecognitionProviderId=ambiguity.RecognitionProviderId AND r.State=1 AND r.Representation IS NOT NULL
                            AND lower(hex(r.RecognitionProcessingVersionId))=replace(json_extract(reference.value,'$.Occurrence.ProcessingVersionId'),'-','')
                            AND r.ContentVersion=photo.ContentVersion AND r.EffectiveOrientation=coalesce(photo.Orientation,1)
                            AND photo.CurrentDetectionId=f.DetectionId AND photo.ContentVerificationPending=0 AND photo.Availability=0 AND f.IsIgnored=0))
            WHERE o.IsIgnored=0 AND p.ContentVerificationPending=0 AND p.Availability=0
            """)
        found = {}
        for relative, order, owner, status, ambiguous in rows:
            key = relative, order
            if key not in labels:
                continue
            if key in found:
                raise ValueError("An annotation matches multiple current occurrences.")
            found[key] = owner, status, ambiguous

    groups = defaultdict(list)
    correct = split = incorrect = true_separate = unassigned_pairs = 0
    for key, (owner, _, _) in found.items():
        if owner is not None:
            groups[owner].append(labels[key])
    for first, second in itertools.combinations(found, 2):
        a, b = found[first][0], found[second][0]
        same = labels[first] == labels[second]
        if a is None or b is None:
            unassigned_pairs += 1
        elif a == b:
            if same:
                correct += 1
            else:
                incorrect += 1
        elif same:
            split += 1
        else:
            true_separate += 1
    return dict(annotations=len(labels), matched=len(found), absent=len(labels.keys() - found.keys()),
                expected_people=len(set(labels.values())), grouped_people=len(groups),
                correct_pairs=correct, false_splits=split, false_merges=incorrect,
                correct_separations=true_separate, unassigned_pairs=unassigned_pairs,
                unassigned_occurrences=sum(owner is None for owner, _, _ in found.values()),
                ambiguous=sum(status == 1 for _, _, status in found.values()),
                references_unavailable=sum(status == 2 for _, _, status in found.values()),
                fragile=sum(status == 3 for _, status, _ in found.values()),
                review=sum(status == 4 for _, status, _ in found.values()))


def main():
    """Print an aggregate JSON report for a read-only comparison."""
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--catalog", type=Path, required=True)
    parser.add_argument("--labels", type=Path, required=True)
    args = parser.parse_args()
    try:
        print(json.dumps(compare(args.catalog, read_labels(args.labels)), indent=2))
    except (OSError, sqlite3.Error, ValueError, TypeError) as error:
        parser.error(str(error))


if __name__ == "__main__":
    main()
