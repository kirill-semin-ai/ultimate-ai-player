"""Inspect a CI release ZIP without extracting entries or printing matched text."""

import os
from pathlib import PurePosixPath
import re
from zipfile import ZipFile

TEXT = {".cmd", ".config", ".cs", ".json", ".md", ".ps1", ".psm1", ".txt", ".xml", ".yaml", ".yml"}
EXCLUDED = {".avi", ".bin", ".ckpt", ".engine", ".flac", ".gguf", ".jpg", ".log", ".m4a", ".mkv",
            ".mov", ".mp3", ".mp4", ".onnx", ".pdf", ".png", ".pt", ".safetensors", ".wav", ".webm"}
EXTERNAL = re.compile(r"(?:mpv|mpvnet|ffmpeg|ffprobe|yt-dlp|cublas.*|cudart.*|nvinfer.*)\.(?:dll|exe)\Z", re.I)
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
    private_text = 0
    names = set()
    roots = set()
    for entry in files:
        path = PurePosixPath(entry.filename)
        if (len(path.parts) < 2 or path.is_absolute() or any(part in {"..", ".git"} for part in path.parts)
                or "\\" in entry.filename or ":" in entry.filename or entry.filename.casefold() in names):
            raise ValueError("Package contains an unsafe or duplicate path")
        names.add(entry.filename.casefold())
        roots.add(path.parts[0])
        suffix = path.suffix.casefold()
        excluded += suffix in EXCLUDED or bool(EXTERNAL.fullmatch(path.name))
        if suffix in TEXT:
            review_count += 1
            if entry.file_size > 4 * 1024 * 1024:
                raise ValueError("Package contains unexpectedly large text")
            payload = package.read(entry).decode("utf-8-sig", errors="replace")
            for name, pattern in SCANS.items():
                matched = bool(pattern.search(payload) or pattern.search(entry.filename))
                counts[name] += matched
                if name in {"consumer email", "user directory"} and matched and path.parts[1] != "licenses":
                    private_text += 1
    print(f"Archive: {len(files)} entries, {review_count} text files, {excluded} model/media/diagnostics candidates.")
    for name, count in counts.items():
        print(f"{name}: {count}")
    required = ("package-manifest.json", "app/ultimateaiplayer.exe", "app/ultimateaiplayer.updater.exe")
    if (len(roots) != 1 or any(f"{root.casefold()}/{name}" not in names for root in roots for name in required)
            or review_count == 0 or excluded or private_text or counts["credential signature"] or counts["signed query"]):
        raise SystemExit("Archive requires owner review")
