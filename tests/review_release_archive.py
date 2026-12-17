"""Inspect a CI release ZIP without extracting entries or printing matched text."""

import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
from zipfile import ZipFile

from setup_payload import verified_payload_offset

TEXT = {".cmd", ".config", ".cs", ".json", ".md", ".ps1", ".psm1", ".txt", ".xml", ".yaml", ".yml"}
EXCLUDED = {".avi", ".bin", ".ckpt", ".engine", ".flac", ".gguf", ".jpg", ".log", ".m4a", ".mkv",
            ".mov", ".mp3", ".mp4", ".onnx", ".pdf", ".png", ".pt", ".safetensors", ".wav", ".webm",
            ".7z", ".rar", ".tar", ".zip"}
EXTERNAL = re.compile(r"(?:mpv|mpvnet|ffmpeg|ffprobe|yt-dlp|cublas.*|cudart.*|nvinfer.*)\.(?:dll|exe)\Z", re.I)
SCANS = {
    "credential signature": re.compile(
        r"gh[pousr]_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{40,}|"
        r"(?:AKIA|ASIA)[A-Z0-9]{16}|-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY-----"),
    "signed query": re.compile(r"https?://[^\s'\"]+[?&](?:token|signature|x-amz-signature)=[^\s'\"]+", re.I),
    "consumer email": re.compile(r"[\w.+-]+@(?:gmail\.com|yandex\.(?:ru|com)|mail\.ru|outlook\.com)", re.I),
    "user directory": re.compile(r"[A-Z]:[\\/]Users[\\/][\w.-]+[\\/]|/home/[\w.-]+/", re.I),
}


def verify_approved_playback(package, prefix):
    # Canonical JSON digests from v0.4.0, commit 1d839e5. Changes to other
    # profiles, the style of the JSON, or the order of object keys are harmless.
    expected = {
        "CinemaBalanced": "666287a1e335043fed1b819ef395e7256a10a961f50a49f6701b60e34205806d",
        "AnimeUltra": "0ed9baa8bde6e3e8c9d8b5fed6c0cfb7c80ac50881b3cc2a28ba3faaaa09d297",
        "Original": "076c5171d22c3ebce4183d60b9ed2f036faafbe125b156ef919302a76fdd4e27",
        "Native4KHDR": "4941d51d5f40a3b6a8ed2881110fc4958d5eac009fb74136258637cb8f31ad2d",
    }

    def check(name, value, digest):
        canonical = json.dumps(value, sort_keys=True, separators=(",", ":"), ensure_ascii=True)
        if hashlib.sha256(canonical.encode("ascii")).hexdigest() != digest:
            raise ValueError(f"{name} in the packaged player differs from the approved playback baseline")

    profiles = json.loads(package.read(prefix + "profiles/catalog.json"))
    colors = json.loads(package.read(prefix + "profiles/colors.json"))
    models = json.loads(package.read(prefix + "models/catalog.json"))["models"]
    for name, digest in expected.items():
        check(name, profiles[name], digest)
    modes = {profiles[name]["defaultColorMode"] for name in expected}
    check("Color and HDR settings", {mode: colors[mode] for mode in modes},
          "9e9c4b2c65e3345693ea7d837c23978e9683c6e281df06f484173d4da427e12c")
    used = {filename for name in expected for filename in profiles[name]["models"]}
    pins = {f"{m['directory']}/{m['file']}": m["sha256"] for m in models}
    check("Playback model SHA-256 pins", {name: pins[name] for name in used},
          "165c6fbabd04d56d17effef89802a27d403d6252f052dece462011b68b48d62a")
    print("Approved CinemaBalanced, AnimeUltra, Original, native HDR, cadence and model pins verified in the payload.")


archive_path = Path(os.environ["ARCHIVE"])
project = Path(__file__).resolve().parent.parent
legacy = os.environ.get("AUDIT_PRELICENSE_PACKAGE") == "1"
license_text = (project / "LICENSE").read_text(encoding="utf-8")

with ZipFile(archive_path) as package:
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
        if suffix in TEXT or path.name in {"LICENSE", "NOTICE"}:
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

    root = roots.pop()
    installer = re.fullmatch(r"Ultimate-AI-Player-(\d+\.\d+\.\d+)(-test\.\d+)?-win-x64\.zip", archive_path.name)
    if installer is None or root != archive_path.name.removesuffix("-win-x64.zip"):
        raise ValueError("The installer filename and its root folder must identify the same release")
    if not legacy and package.read(f"{root}/LICENSE").decode().replace("\r\n", "\n") != license_text:
        raise ValueError("The installer must include the project license unchanged")
    for runtime in ("microsoft.netcore.app.runtime.win-x64", "microsoft.windowsdesktop.app.runtime.win-x64"):
        if not any(name.startswith(f"{root.casefold()}/licenses/{runtime}/license") for name in names):
            raise ValueError("Runtime license missing from the installer")

    manifest_data = package.read(f"{root}/package-manifest.json")
    installed = {path: digest for path, digest in json.loads(manifest_data).items() if not path.endswith("/")}
    prefix = f"{root}/app/"
    if tuple(map(int, installer[1].split("."))) >= (0, 4, 1):
        verify_approved_playback(package, prefix + "Session/Baseline/")
    entries = {file.filename.removeprefix(prefix) for file in files if file.filename.startswith(prefix)}
    if entries != installed.keys():
        raise ValueError("Installer manifest does not cover exactly the app payload")
    for name, digest in installed.items():
        with package.open(prefix + name) as stream:
            if hashlib.file_digest(stream, "sha256").hexdigest() != digest:
                raise ValueError("Installer payload hash mismatch")
    print(f"Verified all {len(installed)} installer payload hashes.")

catalog = archive_path.parent / "SHA256SUMS.txt"
checksums = dict((name, digest) for digest, name in
                 (line.split(maxsplit=1) for line in catalog.read_text(encoding="utf-8-sig").splitlines()))
manifest = archive_path.parent / "package-manifest.json"
if manifest.read_bytes() != manifest_data:
    raise ValueError("The standalone manifest differs from the installer manifest")
if checksums.get(f"{prefix}UltimateAIPlayer.exe") != installed["UltimateAIPlayer.exe"]:
    raise ValueError("Launcher hash differs from the checksum catalog")

assets = {archive_path, manifest}
for browser in ("chromium", "firefox"):
    expected = project / "browser" / browser / "manifest.json"
    source_manifest = json.loads(expected.read_text(encoding="utf-8"))
    version = installer[1] if legacy else source_manifest["version"]
    if not legacy and installer[2] is None and version != installer[1]:
        raise ValueError("The stable browser manifest version must match the installer version")
    extension = archive_path.parent / f"Ultimate-AI-Player-{version}-{browser}-extension.zip"
    assets.add(extension)
    with ZipFile(extension) as package:
        scripts = {"background.js", "handoff.js", "public-link.js", "inspect-videos.js",
                   "popup.html", "popup.css", "popup.js", "frame-scope.js"}
        files = {"manifest.json", "background.js"} if legacy else {"manifest.json", "LICENSE"} | scripts
        if package.testzip() is not None or sorted(package.namelist()) != sorted(files):
            raise ValueError("Unexpected or invalid browser package contents")
        if legacy:
            # The retained pre-license 0.3.1 was built from 62186eff, before the video chooser.
            original = {
                "background.js": "bb3a26473edf6197c46cf5d2a0cc4d606d847fe9baa074e84d4a06f1f9c76f4c",
                "chromium": "5dd1ad690964937db05c7c81ffe4a95bc250d67b991a63dc4996e790906eeca0",
                "firefox": "127923cc253ddbe102eb279baefa8ee9d16d18d18abe5bf4f84cae63fecb780c",
            }
            for entry, key in (("background.js", "background.js"), ("manifest.json", browser)):
                if hashlib.sha256(package.read(entry).replace(b"\r\n", b"\n")).hexdigest() != original[key]:
                    raise ValueError("Legacy browser package differs from the reviewed 0.3.1 source")
        else:
            for entry in files:
                source = expected if entry == "manifest.json" else (
                    project / "LICENSE" if entry == "LICENSE" else project / "browser" / entry)
                if package.read(entry).decode().replace("\r\n", "\n") != source.read_text(encoding="utf-8"):
                    raise ValueError("Browser package differs from reviewed sources")
first_run_exe = archive_path.with_name(f"{root}-Setup-win-x64.exe")
setup = archive_path.with_name(f"{root}-setup-win-x64.zip")
if not legacy and tuple(map(int, installer[1].split("."))) >= (0, 4, 1):
    if not first_run_exe.is_file():
        raise ValueError("The standalone first-install EXE is missing")
    verified_payload_offset(first_run_exe, archive_path)
    assets.add(first_run_exe)
    print("The standalone Windows setup EXE contains the exact audited update ZIP.")
elif not legacy and setup.is_file():
    assets.add(setup)
    prefix = f"{root}-setup/"
    expected = {archive_path.name, "UltimateAIPlayer.Setup.exe", "INSTALL.txt", "УСТАНОВКА.txt",
                "LICENSE", "THIRD_PARTY_NOTICES.md"}
    with ZipFile(setup) as package:
        if sorted(package.namelist()) != sorted(prefix + name for name in expected):
            raise ValueError("Unexpected files in the graphical setup archive")
        with package.open(prefix + archive_path.name) as nested, archive_path.open("rb") as original:
            if hashlib.file_digest(nested, "sha256").digest() != hashlib.file_digest(original, "sha256").digest():
                raise ValueError("The graphical setup includes a different launcher archive")
        for name in expected - {archive_path.name, "UltimateAIPlayer.Setup.exe"}:
            payload = package.read(prefix + name).decode("utf-8-sig").replace("\r\n", "\n")
            if payload != (project / name).read_text(encoding="utf-8-sig"):
                raise ValueError("Graphical setup instructions or license differ from reviewed sources")
        with package.open(prefix + "UltimateAIPlayer.Setup.exe") as executable:
            if executable.read(2) != b"MZ":
                raise ValueError("The graphical setup executable does not have a Windows PE header")
    print("Graphical setup contains the exact launcher ZIP, reviewed instructions, and license.")
if {path for path in archive_path.parent.iterdir() if path.is_file()} != assets | {catalog}:
    raise ValueError("Unexpected files in the release artifact")
for path in assets:
    with path.open("rb") as stream:
        if hashlib.file_digest(stream, "sha256").hexdigest() != checksums.get(path.name):
            raise ValueError("Published asset hash differs from the checksum catalog")
print("Standalone manifest, checksums and both browser packages verified.")
print(f"Installer ZIP SHA-256: {checksums[archive_path.name]}")
if first_run_exe in assets:
    print(f"Standalone setup EXE SHA-256: {checksums[first_run_exe.name]}")
