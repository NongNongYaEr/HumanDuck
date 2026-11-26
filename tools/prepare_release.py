"""Prepare the release notes, runtime terms and SHA-256 list beside the three release ZIPs."""
import argparse
import hashlib
import os
from pathlib import Path
import tempfile
import zipfile

from package_clean import ROOT, checked_file


def checksum(path):
    digest = hashlib.sha256()
    with path.open("rb") as source:
        for block in iter(lambda: source.read(1024 * 1024), b""):
            digest.update(block)
    return digest.hexdigest()


def write_file(path, data):
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as temporary:
        name = Path(temporary.name)
    try:
        name.write_bytes(data)
        os.replace(name, path)
    finally:
        name.unlink(missing_ok=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path, nargs="?", default=ROOT / "dist")
    folder = parser.parse_args().directory.resolve()
    if folder == ROOT:
        parser.error("Choose a release directory separate from the source repository.")
    notes = {name: checked_file(ROOT, name).read_bytes() for name in ("LUMEN-EULA.md", "RELEASE_NOTES.md")}
    shared = {name: checked_file(ROOT, name).read_bytes() for name in ("LICENSE", "README.md", "THIRD_PARTY_NOTICES.md")}
    shared["LUMEN-EULA.md"] = notes["LUMEN-EULA.md"]
    hashes = {}
    for edition in ("source", "win-x64", "Lumen-win-x64"):
        name = f"HumanDuck-0.1-clean-{edition}.zip"
        path = checked_file(folder, name)
        with zipfile.ZipFile(path) as archive:
            expected = shared | notes if edition == "source" else shared
            for member, content in expected.items():
                if archive.read(member) != content:
                    raise ValueError(f"{name} contains an outdated {member}. Rebuild this edition.")
            if archive.testzip() is not None:
                raise ValueError(f"Damaged release ZIP: {name}")
        hashes[name] = checksum(path)
    for name, content in notes.items():
        write_file(folder / name, content)
        hashes[name] = hashlib.sha256(content).hexdigest()
    text = "".join(f"{hashes[name]}  {name}\n" for name in sorted(hashes))
    write_file(folder / "SHA256SUMS.txt", text.encode("ascii"))


if __name__ == "__main__":
    main()
