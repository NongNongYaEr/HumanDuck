"""Package the reviewed source tree or the model-free Windows desktop build."""

import argparse
from pathlib import Path, PurePosixPath
import os
import stat
import tempfile
import zipfile


ROOT = Path(__file__).resolve().parents[1]
MANIFEST = ROOT / "tools/source-files.txt"
WINDOWS = (
    "HumanDuck.exe", "HumanDuck.dll", "HumanDuck.deps.json", "HumanDuck.runtimeconfig.json",
    "HumanDuck.Dna.dll", "HumanDuck.Viewport.dll", "Viewport.hlsl",
    "README.md", "LICENSE", "LUMEN-EULA.md", "THIRD_PARTY_NOTICES.md", "OpenRigLogic-LICENSE.txt", "nlohmann-LICENSE.txt",
    "FaceBoardLayout-NOTICE.txt",
    "UE/ExportHumanDuckBodyAnimation.py", "UE/ExportHumanDuckFaceAnimation.py",
    "UE/HumanDuckProjectContent.py", "UE/ImportHumanDuck.py", "UE/Import-HumanDuckCharacter.ps1",
    "UE/Install-HumanDuckUE.ps1", "UE/RenderHumanDuckLumen.py", "UE/Render-HumanDuckLumen.ps1",
)


def source_entries():
    names = MANIFEST.read_text(encoding="utf-8").splitlines()
    if not names or names != sorted(names) or len(names) != len({n.casefold() for n in names}):
        raise ValueError("The source manifest must contain sorted, unique relative paths.")
    code = {".cs", ".csproj", ".cpp", ".h", ".hpp", ".i", ".inl", ".hlsl", ".py", ".ps1",
            ".ini", ".uproject", ".uplugin", ".manifest", ".cmake"}
    other = {".gitignore", "LICENSE", "README.md", "LUMEN-EULA.md", "RELEASE_NOTES.md", "THIRD_PARTY_NOTICES.md", "tools/source-files.txt",
             "third_party/OpenRigLogic/LICENSE", "third_party/nlohmann/LICENSE.MIT",
             "src/HumanDuck/FaceBoardLayout.json", "src/HumanDuck/FaceBoardLayout-NOTICE.txt"}
    for name in names:
        if name not in other and PurePosixPath(name).suffix not in code:
            raise ValueError(f"Unexpected source file type: {name}")
    if not other.issubset(names):
        raise ValueError("Missing required notices or repository files in source manifest.")
    return names


def checked_file(folder, name):
    relative = PurePosixPath(name)
    if (not name or name != relative.as_posix() or relative.is_absolute()
            or ".." in relative.parts or "\\" in name or ":" in name):
        raise ValueError(f"Invalid package path: {name!r}")
    path = folder
    for part in relative.parts:
        path = path / part
        info = path.lstat()
        if stat.S_ISLNK(info.st_mode) or getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
            raise ValueError(f"Linked files cannot be packaged: {name}")
    if not path.is_file():
        raise ValueError(f"Expected a regular file: {name}")
    return path


def package(folder, names, output):
    paths = [(name, checked_file(folder, name)) for name in names]
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=output.parent, suffix=".tmp", delete=False) as temporary:
        partial = Path(temporary.name)
    try:
        with zipfile.ZipFile(partial, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as archive:
            for name, path in paths:
                archive.write(path, name)
        with zipfile.ZipFile(partial) as archive:
            if archive.namelist() != list(names) or archive.testzip() is not None:
                raise ValueError("ZIP verification failed.")
        os.replace(partial, output)
    finally:
        partial.unlink(missing_ok=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("edition", choices=("source", "windows"))
    parser.add_argument("--app-dir", type=Path, default=ROOT / ".build/app")
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    source = args.edition == "source"
    suffix = "source" if source else "win-x64"
    output = args.output or ROOT / "dist" / f"HumanDuck-0.1-clean-{suffix}.zip"
    package(ROOT if source else args.app_dir.resolve(), source_entries() if source else WINDOWS, output)
    print(output.resolve())


if __name__ == "__main__":
    main()
