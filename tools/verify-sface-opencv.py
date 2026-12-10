"""Compare local R3b results with OpenCV without exporting photos or representations."""

import argparse
import csv
import hashlib
import itertools
import json
import math
from pathlib import Path
import sqlite3

import cv2
import numpy as np
import onnxruntime as ort

MODEL_HASH = "0ba9fbfa01b5270c96627c4ef784da859931e02f04419c829e83484087c34e79"
SAMPLE_SQL = """
    SELECT hex(o.FaceOccurrenceId), root.RootPath, p.RelativePath, o.SortOrder, d.Width, d.Height,
           o.X,o.Y,o.Width,o.Height,
           o.RightEyeX,o.RightEyeY,o.LeftEyeX,o.LeftEyeY,o.NoseX,o.NoseY,
           o.RightMouthX,o.RightMouthY,o.LeftMouthX,o.LeftMouthY,
           s.Representation
    FROM RecognitionProcessing s JOIN RecognitionProvider rp USING(RecognitionProviderId)
    JOIN FaceOccurrence o USING(FaceOccurrenceId)
    JOIN Photograph p USING(PhotographId)
    JOIN Detection d ON d.DetectionId=o.DetectionId
    JOIN StorageRoot root USING(StorageRootId)
    WHERE rp.Provider='opencv-sface' AND rp.ImplementationVersion='2'
      AND rp.ModelSha256=? AND rp.ContractVersion=1 AND rp.RepresentationDimensions=128
      AND s.State=1 AND s.ContentVersion=p.ContentVersion
      AND s.EffectiveOrientation=coalesce(p.Orientation,1)
      AND p.CurrentDetectionId=o.DetectionId AND p.ContentVerificationPending=0
      AND p.Availability=0 AND o.IsIgnored=0 AND o.RightEyeX IS NOT NULL
      AND s.Representation IS NOT NULL
    ORDER BY p.PhotographRowId,o.SortOrder LIMIT ?
"""


def read_sample(path, limit):
    """Read a bounded sample of current representations from a read-only catalog."""
    with sqlite3.connect(path.resolve().as_uri() + "?mode=ro", uri=True) as db:
        return db.execute(SAMPLE_SQL, (MODEL_HASH, limit)).fetchall()


def vector(values):
    """Check the stored or inferred float32 vector before measuring it in float64."""
    values = np.asarray(values).reshape(-1)
    if values.dtype.kind != "f" or values.dtype.itemsize != 4 or values.size != 128:
        raise ValueError("Expected 128 float32 components.")
    promoted = values.astype(np.float64)
    if not np.isfinite(promoted).all() or np.linalg.norm(promoted) == 0:
        raise ValueError("Expected a finite nonzero vector.")
    return promoted


def cosine(left, right):
    """Compute cosine without modifying the input vectors."""
    return float(np.clip(np.dot(left, right) / (np.linalg.norm(left) * np.linalg.norm(right)), -1, 1))


def errors(left, right):
    """Measure cosine distance, relative L2 distance and the largest component difference."""
    delta = left - right
    return (1 - cosine(left, right), float(np.linalg.norm(delta) / np.linalg.norm(right)),
            float(np.max(np.abs(delta))))


def summarize(values):
    """Return bounded aggregate statistics without leaking individual vectors or labels."""
    if not values:
        return None
    samples = np.asarray(values)
    return dict(count=len(values), minimum=samples.min(axis=0).tolist(),
                median=np.median(samples, axis=0).tolist(), maximum=samples.max(axis=0).tolist())


def compare(sample, recognizer, session, repeated, labels, thresholds):
    """Compare engines on one OpenCV tensor, then compare the independently aligned CLI output."""
    same_tensor, full_path, repeat, reference_repeat = [], [], [], []
    annotated = []
    for row in sample:
        identity, root, relative, order, width, height, *geometry, blob = row
        # The catalog stores normalized coordinates in the visually oriented frame.
        path = Path(root) / relative
        bgr = cv2.imdecode(np.frombuffer(path.read_bytes(), np.uint8), cv2.IMREAD_COLOR)
        if bgr is None or bgr.shape[:2] != (height, width):
            raise ValueError("Source dimensions differ from the oriented detection. Reindex the test catalog.")
        face = np.asarray([value * (width if index % 2 == 0 else height)
                           for index, value in enumerate(geometry)] + [1], dtype=np.float32)
        aligned = recognizer.alignCrop(bgr, face.reshape(1, -1))
        tensor = cv2.dnn.blobFromImage(aligned, 1, (112, 112), (0, 0, 0), swapRB=True, crop=False)
        opencv = vector(recognizer.feature(aligned))
        native = vector(session.run(["fc1"], {"data": tensor})[0])
        stored = vector(np.frombuffer(blob, dtype="<f4"))
        same_tensor.append(errors(native, opencv))
        full_path.append(errors(stored, opencv))
        reference_repeat.append(errors(vector(session.run(["fc1"], {"data": tensor})[0]), native))
        if repeated is not None:
            repeat.append(errors(stored, vector(np.frombuffer(repeated[identity], dtype="<f4"))))
        if (relative, order) in labels:
            annotated.append((labels[(relative, order)], stored))

    same_person, different_person = [], []
    for (first_label, first), (second_label, second) in itertools.combinations(annotated, 2):
        bucket = same_person if first_label == second_label else different_person
        bucket.append(cosine(first, second))
    return dict(
        metrics=["cosine_distance", "relative_l2", "max_absolute"],
        same_tensor=summarize(same_tensor), full_path=summarize(full_path),
        repeated_reference_input=summarize(reference_repeat), repeated_cli_catalog=summarize(repeat),
        annotations=annotation_report(annotated, len(labels), same_person, different_person, thresholds) if labels else None,
    )



def read_labels(path):
    """Reject duplicate assignments, invalid rows and missing anonymous labels."""
    labels = {}
    with path.open(newline="", encoding="utf-8-sig") as source:
        reader = csv.DictReader(source)
        if reader.fieldnames != ["relative_path", "sort_order", "label"]:
            raise ValueError("Expected relative_path,sort_order,label CSV header.")
        for row in reader:
            relative, order, label = row["relative_path"], int(row["sort_order"]), row["label"]
            key = (relative, order)
            if None in row or not relative.strip() or order < 0 or not label.strip():
                raise ValueError(f"Invalid annotation at CSV line {reader.line_num}.")
            if key in labels:
                raise ValueError(f"Duplicate or conflicting annotation at CSV line {reader.line_num}.")
            labels[key] = label
    if not labels:
        raise ValueError("The annotations CSV is empty.")
    return labels


def annotation_report(annotated, supplied, same, different, thresholds):
    """Summarize anonymous pair distributions and exploratory threshold mistakes."""
    def distribution(scores):
        if not scores:
            return dict(count=0, minimum=None, p10=None, median=None, p90=None, maximum=None)
        return dict(zip(("count", "minimum", "p10", "median", "p90", "maximum"),
                        [len(scores), *np.quantile(scores, [0, .1, .5, .9, 1]).tolist()]))

    overlap = None
    if same and different:
        lower, upper = max(min(same), min(different)), min(max(same), max(different))
        if lower <= upper:
            overlap = [lower, upper]
    return dict(
        annotated_occurrences=len(annotated), outside_sample=supplied - len(annotated),
        distinct_labels=len({label for label, _ in annotated}),
        missing_pair_types=[name for name, scores in (("same_label", same), ("different_labels", different)) if not scores],
        same_label_cosine=distribution(same), different_label_cosine=distribution(different), overlap=overlap,
        thresholds=[dict(minimum=threshold, false_rejections=sum(score < threshold for score in same),
                         false_admissions=sum(score >= threshold for score in different))
                    for threshold in sorted(set(thresholds))],
    )


def main():
    """Validate the model and print aggregate results from a local authorized test catalog."""
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--model", type=Path, required=True)
    parser.add_argument("--catalog", type=Path, required=True)
    parser.add_argument("--repeat-catalog", type=Path)
    parser.add_argument("--labels", type=Path)
    parser.add_argument("--threshold", type=float, action="append", help="Exploratory cosine threshold; repeat for several values.")
    parser.add_argument("--warnings", action="store_true", help="Enable ONNX Runtime warnings.")
    parser.add_argument("--limit", type=int, default=30, choices=range(1, 101), metavar="1..100")
    args = parser.parse_args()
    with args.model.open("rb") as source:
        if hashlib.file_digest(source, "sha256").hexdigest() != MODEL_HASH:
            parser.error("The local SFace model does not match the pinned SHA-256.")
    sample = read_sample(args.catalog, args.limit)
    if not sample:
        parser.error("No fresh SFace representations with landmarks in the sample.")
    repeated = None
    if args.repeat_catalog:
        repeated = {row[0]: row[-1] for row in read_sample(args.repeat_catalog, args.limit)}
        if repeated.keys() != {row[0] for row in sample}:
            parser.error("Repeated catalog does not have the same sampled occurrence IDs.")
    thresholds = args.threshold or [.2, .4, .6, .8]
    if any(not math.isfinite(value) or not -1 <= value <= 1 for value in thresholds):
        parser.error("Cosine thresholds must be finite values between -1 and 1.")
    if args.threshold and not args.labels:
        parser.error("--threshold requires --labels.")
    try:
        labels = read_labels(args.labels) if args.labels else {}
    except (OSError, ValueError, AttributeError, TypeError) as error:
        parser.error(str(error))
    options = ort.SessionOptions()
    options.log_severity_level = 2 if args.warnings else 3  # Warning or Error, scoped to this session.
    session = ort.InferenceSession(str(args.model), sess_options=options, providers=["CPUExecutionProvider"])
    recognizer = cv2.FaceRecognizerSF.create(str(args.model), "")
    result = compare(sample, recognizer, session, repeated, labels, thresholds)
    print(json.dumps(dict(opencv=cv2.__version__, onnxruntime=ort.__version__, **result), indent=2))


if __name__ == "__main__":
    main()
