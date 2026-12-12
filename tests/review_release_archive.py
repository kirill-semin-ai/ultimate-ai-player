"""Inspect a CI release ZIP without extracting entries or printing matched text."""

import os
from pathlib import PurePosixPath
import re
from zipfile import ZipFile

TEXT = {".cmd", ".config", ".cs", ".json", ".md", ".ps1", ".psm1", ".txt", ".xml", ".yaml", ".yml"}
EXCLUDED = {".avi", ".bin", ".ckpt", ".engine", ".flac", ".gguf", ".jpg", ".log", ".mkv", ".mov",
            ".mp3", ".mp4", ".onnx", ".pdf", ".png", ".pt", ".safetensors", ".wav", ".webm"}
SCANS = {
    "credential signature": re.compile(
        r"gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{40,}|"
        r"(?:AKIA|ASIA)[A-Z0-9]{16}|-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY-----"),
    "signed query": re.compile(r"https?://[^\s'\"]+[?&](?:token|signature|x-amz-signature)=[^\s'\"]+", re.I),
    "consumer email": re.compile(r"[\w.+-]+@(?:gmail\.com|yandex\.(?:ru|com)|mail\.ru|outlook\.com)", re.I),
    "user directory": re.compile(r"[A-Z]:[\\/]Users[\\/][\w.-]+[\\/]|/home/[\w.-]+/", re.I),
}

with ZipFile(os.environ["ARCHIVE"]) as package:
    files = [entry for entry in package.infolist() if not entry.is_dir()]
    counts = {name: 0 for name in SCANS}
    review_count = 0
    excluded = 0
    for entry in files:
        suffix = PurePosixPath(entry.filename).suffix.casefold()
        excluded += suffix in EXCLUDED
        if suffix in TEXT:
            review_count += 1
            if entry.file_size > 4 * 1024 * 1024:
                raise ValueError("Package contains unexpectedly large text")
            payload = package.read(entry).decode("utf-8-sig", errors="replace")
            for name, pattern in SCANS.items():
                counts[name] += bool(pattern.search(payload) or pattern.search(entry.filename))
    print(f"Archive: {len(files)} entries, {review_count} text files, {excluded} model/media/diagnostics candidates.")
    for name, count in counts.items():
        print(f"{name}: {count}")
    if review_count == 0 or excluded or counts["credential signature"] or counts["signed query"]:
        raise SystemExit("Archive requires owner review")
