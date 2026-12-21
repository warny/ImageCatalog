"""Verify actual XMP recovery with ImageMagick, ExifTool and the Release CLI."""

import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET

EXIF = "http://ns.adobe.com/exif/1.0/"
CLI = ["dotnet", "ImageCatalog.Cli/bin/Release/net10.0/ImageCatalog.Cli.dll", "--restore-xmp"]
TOOL = [os.getenv("EXIFTOOL", "exiftool")]


def run(*args):
    """Run one external tool and decode its UTF-8 output."""
    return subprocess.check_output(args, encoding="utf-8")


def digest(path):
    """Fingerprint exact file bytes to detect unintended rewrites."""
    return hashlib.sha256(path.read_bytes()).digest()


def verify(folder):
    """Exercise complementary, conflicting, restricted and extreme GPS groups."""
    image = folder / "test.jpg"
    side = image.with_suffix(".xmp")
    run(shutil.which("magick") or "convert", "-size", "320x200", "xc:gray", image)
    run(*TOOL, "-overwrite_original", "-GPSLatitude=90", "-GPSLatitudeRef=N",
        "-GPSLongitude=180", "-GPSLongitudeRef=W", "-GPSAltitude=10", "-GPSAltitudeRef#=1", image)
    before = digest(image)
    for fields, complete in [({}, True), ({"Latitude": "90"}, True), ({"Longitude": "180,0W"}, True),
                             ({"Altitude": "10/1", "AltitudeRef": "1"}, True),
                             ({"Latitude": "89", "Altitude": "10/1", "AltitudeRef": "1"}, False),
                             ({"Latitude": "91"}, False), ({"Altitude": "10/1", "AltitudeRef": "0"}, False)]:
        body = "".join(f"<e:GPS{k}>{v}</e:GPS{k}>" for k, v in fields.items())
        side.write_text(f'<r:RDF xmlns:r="http://www.w3.org/1999/02/22-rdf-syntax-ns#" xmlns:e="{EXIF}">'
                        f'<r:Description r:about="">{body}</r:Description></r:RDF>', encoding="utf-8")
        report = json.loads(run(*CLI, image).splitlines()[0])
        assert ("Conflit GPS" in str(report)) != complete, (fields, report)
        root = ET.parse(side)
        for key, value in fields.items():
            assert root.findtext(f".//{{{EXIF}}}GPS{key}") == value
        if complete:
            data = json.loads(run(*TOOL, "-j", "-n", "-GPSLatitude", "-GPSLongitude", "-GPSAltitude",
                                  "-GPSAltitudeRef", side))[0]
            assert (data["GPSLatitude"], data["GPSLongitude"], data["GPSAltitude"],
                    data["GPSAltitudeRef"]) == (90, -180, -10, 1), data
        else:
            assert root.find(f".//{{{EXIF}}}GPSLongitude") is None
        saved = digest(side)
        run(*CLI, image)
        assert saved == digest(side)
    side.unlink()
    run(*CLI, image, "--property", f"{{{EXIF}}}GPSLatitude")
    assert not side.exists() or "GPSLatitude" not in side.read_text(encoding="utf-8")
    assert before == digest(image)
    print("GPS recovery, conflicts, selection and idempotence passed.")


if __name__ == "__main__":
    if not __debug__:
        raise RuntimeError("Enable Python assertions for this verification.")
    with tempfile.TemporaryDirectory() as directory:
        verify(Path(directory))
