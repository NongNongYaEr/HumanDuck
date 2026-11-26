"""Package a model-free UE stage and a private x64 .NET Desktop runtime."""
import argparse
import json
import os
from pathlib import Path, PurePosixPath
import re
import tempfile
import zipfile

from package_clean import ROOT, WINDOWS, checked_file


GAME = "HumanDuckEmbeddedPreview"
GAME_MATERIALS = {"M_HumanDuck_Imported", "M_HumanDuck_SculptClay"}
MODEL_FILES = {".abc", ".bvh", ".dna", ".fbx", ".glb", ".gltf", ".hduck", ".hduckchar", ".obj",
               ".onnx", ".pth", ".safetensors", ".usd", ".usda", ".usdc", ".usdz", ".blend"}
CRT_LIBRARIES = {"concrt140.dll", "msvcp140.dll", "msvcp140_1.dll", "msvcp140_2.dll",
                 "msvcp140_atomic_wait.dll", "msvcp140_codecvt_ids.dll", "vccorlib140.dll",
                 "vcruntime140.dll", "vcruntime140_1.dll", "vcruntime140_threads.dll"}


def version_dirs(folder, major=None):
    return {tuple(map(int, d.name.split("."))): d for d in folder.iterdir()
            if d.is_dir() and re.fullmatch(r"\d+\.\d+\.\d+", d.name)
            and (major is None or d.name.split(".")[0] == str(major))}


def frameworks(root):
    components = ("Microsoft.NETCore.App", "Microsoft.WindowsDesktop.App")
    versions = [version_dirs(root / "shared" / name, 8) for name in components]
    compatible = versions[0].keys() & versions[1].keys()
    if not compatible:
        raise ValueError("An x64 .NET 8 installation with matching desktop and core frameworks is required.")
    version = max(compatible)
    hosts = {v: d for v, d in version_dirs(root / "host/fxr").items() if v >= version}
    if not hosts:
        raise ValueError("No compatible .NET hostfxr found.")
    # The native apphost resolves app-local hostfxr first, and that host searches ./shared.
    yield "hostfxr.dll", checked_file(hosts[min(hosts)], "hostfxr.dll")
    for paths in versions:
        base = paths[version]
        for item in sorted(base.rglob("*")):
            if item.is_file() and (item.suffix.lower() in {".dll", ".exe", ".json"} or item.name == ".version"):
                name = item.relative_to(root).as_posix()
                yield name, checked_file(root, name)
    yield "Licenses/dotnet-LICENSE.txt", checked_file(root, "LICENSE.txt")
    yield "Licenses/dotnet-ThirdPartyNotices.txt", checked_file(root, "ThirdPartyNotices.txt")


def stage_files(stage):
    meta = checked_file(stage, "Stage.json")
    desc = json.loads(meta.read_text(encoding="utf-8-sig"))
    if desc.get("success") is not True or desc.get("sceneOnly") is not True or desc.get("configuration") != "Shipping" or (
            {"characterClass", "characterPackageSha256", "stageRoot", "binary", "baseDirectory", "project"} & desc.keys()):
        raise ValueError("A relocatable scene-only build is required.")
    windows = stage / "Windows"
    project = json.loads(checked_file(windows, f"{GAME}/{GAME}.uproject").read_text(encoding="utf-8-sig"))
    disabled = {plugin["Name"] for plugin in project.get("Plugins", []) if plugin.get("Enabled") is False}
    if not {"Takes", "NamingTokens"}.issubset(disabled):
        raise ValueError("Rebuild the model-free runtime with the release configuration for recording plugins.")
    cfg = checked_file(windows, f"{GAME}/Config/DefaultGame.ini").read_text(encoding="utf-8-sig")
    if not re.search(r"^SceneOnly=True\s*$", cfg, re.M) or re.search(r"^\s*Character\s*=", cfg, re.M | re.I):
        raise ValueError("The preview configuration is bound to a character.")
    manifests = ("Manifest_NonUFSFiles_Win64.txt", "Manifest_UFSFiles_Win64.txt")
    names = set()
    for manifest in manifests:
        for row in checked_file(windows, manifest).read_text(encoding="utf-8-sig").splitlines():
            name = row.split("\t", 1)[0]
            if name:
                names.add(name)
    required = {f"{GAME}/Content/HumanDuck/{name}.uasset" for name in GAME_MATERIALS}
    required.update({f"{GAME}/Binaries/Win64/{GAME}Library-Win64-Shipping.dll", f"{GAME}/{GAME}.uproject",
                     f"{GAME}/Config/DefaultGame.ini", "Engine/Content/Maps/Entry.umap",
                     "Engine/GlobalShaderCache-PCD3D_SM6.bin", f"{GAME}/AssetRegistry.bin"})
    if not required.issubset(names):
        raise ValueError("UE staging inventory is incomplete.")
    yield "Lumen/Stage.json", meta
    for name in sorted(names):
        p = PurePosixPath(name)
        # The retail D3D12 runtime needs D3D12Core. The SDK validation layer is for development.
        if p.name.casefold() == "d3d12sdklayers.dll":
            continue
        lower = {part.lower() for part in p.parts}
        if p.suffix.lower() in MODEL_FILES or lower & {"saved", "intermediate", "demolibrary", "characters", "metahumans"}:
            raise ValueError(f"Unexpected model, cache or personal content in stage: {name}")
        if p.parts[:2] == (GAME, "Content"):
            material = len(p.parts) == 4 and p.parts[2] == "HumanDuck" and (
                p.stem in GAME_MATERIALS and p.suffix in {".uasset", ".uexp", ".ubulk"})
            shader = len(p.parts) == 3 and any(
                p.name == f"{prefix}-{library}-PCD3D_SM6-PCD3D_SM6.{extension}"
                for library in ("Global", GAME)
                for prefix, extension in (("ShaderArchive", "ushaderbytecode"), ("ShaderTypeInfo", "stinfo")))
            if not (material or shader):
                raise ValueError(f"Unexpected project content: {name}")
        elif p.parts[0] not in {"Engine", GAME} and name != "NOTICES.txt":
            raise ValueError(f"Unexpected stage path: {name}")
        yield "Lumen/Windows/" + name, checked_file(windows, name)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app-dir", type=Path, default=ROOT / ".build/app")
    parser.add_argument("--stage", type=Path, required=True)
    parser.add_argument("--dotnet-root", type=Path, default=Path(os.environ.get("ProgramFiles", ".")) / "dotnet")
    parser.add_argument("--vc-redist", type=Path, required=True, help="x64/Microsoft.VC143.CRT directory")
    parser.add_argument("--engine-root", type=Path, required=True, help="Installed UE 5.8, for its third-party notices")
    parser.add_argument("--output", type=Path, default=ROOT / "dist/HumanDuck-0.1-clean-Lumen-win-x64.zip")
    args = parser.parse_args()
    files = [(name, checked_file(args.app_dir, name)) for name in WINDOWS]
    files.extend(stage_files(args.stage))
    files.extend(frameworks(args.dotnet_root))
    files.extend((name, checked_file(args.vc_redist, name)) for name in sorted(CRT_LIBRARIES))
    # Include the upstream notice collection supplied with the installed engine as plain texts.
    notices = args.engine_root / "Engine/Source/ThirdParty/Licenses"
    if not notices.is_dir():
        raise ValueError("The engine installation is missing its third-party license collection.")
    for item in sorted(notices.rglob("*")):
        if item.is_file() and item.suffix.lower() in {".txt", ".license"}:
            name = item.relative_to(notices).as_posix()
            files.append(("Licenses/UnrealEngine/" + name, checked_file(notices, name)))
    names = [n for n, _ in files]
    if len(names) != len({n.casefold() for n in names}):
        raise ValueError("Duplicate output path.")
    output = args.output.resolve()
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=output.parent, suffix=".tmp", delete=False) as tmp:
        partial = Path(tmp.name)
    try:
        with zipfile.ZipFile(partial, "w", zipfile.ZIP_DEFLATED, compresslevel=6) as archive:
            for name, path in files:
                archive.write(path, name)
        with zipfile.ZipFile(partial) as archive:
            if archive.namelist() != names or archive.testzip() is not None:
                raise ValueError("Damaged release archive.")
        os.replace(partial, output)
    finally:
        partial.unlink(missing_ok=True)
    print(f"{output}: {len(files)} files, {output.stat().st_size} bytes")


if __name__ == "__main__":
    main()
