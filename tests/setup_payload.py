"""Inspect the raw update ZIP resource that is stored inside single-EXE Setup."""

import hashlib
import mmap
from pathlib import Path
import shutil
import sys


def verified_payload_offset(installer: Path, update_archive: Path) -> int:
    length = update_archive.stat().st_size
    with update_archive.open("rb") as update:
        marker = update.read(64)
        if len(marker) != 64 or not marker.startswith(b"PK\x03\x04"):
            raise ValueError("The reference update ZIP does not start with a local file header")
        update.seek(0)
        digest = hashlib.file_digest(update, "sha256").digest()

    offsets = []
    with installer.open("rb") as executable, mmap.mmap(executable.fileno(), 0, access=mmap.ACCESS_READ) as mapped:
        if mapped[:2] != b"MZ":
            raise ValueError("The graphical setup executable does not have a Windows PE header")
        offset = mapped.find(marker)
        while offset != -1:
            # Keep the embedded ZIP mapped instead of making a second large in-memory copy.
            if offset + length <= len(mapped):
                with memoryview(mapped)[offset:offset + length] as candidate:
                    if hashlib.sha256(candidate).digest() == digest:
                        offsets.append(offset)
            offset = mapped.find(marker, offset + len(marker))
    if len(offsets) != 1:
        raise ValueError("Setup must contain one byte-for-byte copy of the audited update ZIP")
    return offsets[0]


if __name__ == "__main__":
    installer, archive, tampered = map(Path, sys.argv[1:])
    offset = verified_payload_offset(installer, archive)
    # Damage one byte well within the embedded archive while leaving the app host and
    # bundle metadata intact. Setup must still start and reject the payload itself.
    position = offset + archive.stat().st_size // 2
    if tampered.exists():
        raise FileExistsError(tampered)
    shutil.copyfile(installer, tampered)
    with tampered.open("r+b") as target:
        target.seek(position)
        original = target.read(1)
        target.seek(position)
        target.write(bytes([original[0] ^ 1]))
