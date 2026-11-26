"""Exercise the released Windows ZIP with a local GPU and read back both imported meshes."""
import argparse
import json
import os
from pathlib import Path
import shutil
import struct
import subprocess
import tempfile
import zipfile
import zlib


ROOT = Path(__file__).resolve().parents[1]


def green_png():
    def chunk(tag, data):
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data))

    row = b"\0" + bytes([28, 234, 32]) * 2
    return (bytes.fromhex("89504e470d0a1a0a") + chunk(b"IHDR", struct.pack(">2I5B", 2, 2, 8, 2, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(row * 2)) + chunk(b"IEND", b""))


def write_fixture(path, textured):
    corners = [(-.65, -.65, 0, 0), (.65, -.65, 1, 0), (.65, .65, 1, 1), (-.65, .65, 0, 1)]
    binary = b"".join(struct.pack("<8f", x, y, 0, 0, 0, 1, u, v) for x, y, u, v in corners)
    views = [{"buffer": 0, "byteLength": len(binary), "byteStride": 32},
             {"buffer": 0, "byteOffset": len(binary), "byteLength": 12}]
    binary += struct.pack("<6H", 0, 1, 2, 0, 2, 3)
    pbr = {"baseColorFactor": [1, 1, 1, 1] if textured else [1, .016, .015, 1]}
    model = {
        "asset": {"version": "2.0"}, "scene": 0, "scenes": [{"nodes": [0]}], "nodes": [{"mesh": 0}],
        "meshes": [{"primitives": [{"attributes": {"POSITION": 0, "NORMAL": 1, "TEXCOORD_0": 2},
                                     "indices": 3, "material": 0}]}],
        "materials": [{"doubleSided": True, "pbrMetallicRoughness": pbr}], "bufferViews": views,
        "accessors": [
            {"bufferView": 0, "componentType": 5126, "count": 4, "type": "VEC3", "min": [-.65, -.65, 0], "max": [.65, .65, 0]},
            {"bufferView": 0, "byteOffset": 12, "componentType": 5126, "count": 4, "type": "VEC3"},
            {"bufferView": 0, "byteOffset": 24, "componentType": 5126, "count": 4, "type": "VEC2"},
            {"bufferView": 1, "componentType": 5123, "count": 6, "type": "SCALAR"},
        ],
    }
    if textured:
        png = green_png()
        views.append({"buffer": 0, "byteOffset": len(binary), "byteLength": len(png)})
        binary += png
        model["images"] = [{"bufferView": 2, "mimeType": "image/png"}]
        model["textures"] = [{"source": 0}]
        pbr["baseColorTexture"] = {"index": 0}
    model["buffers"] = [{"byteLength": len(binary)}]
    desc = json.dumps(model, separators=(",", ":")).encode()
    desc += b" " * (-len(desc) % 4)
    binary += b"\0" * (-len(binary) % 4)
    chunks = struct.pack("<II", len(desc), 0x4E4F534A) + desc + struct.pack("<II", len(binary), 0x004E4942) + binary
    path.write_bytes(struct.pack("<III", 0x46546C67, 2, 12 + len(chunks)) + chunks)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("archive", type=Path)
    parser.add_argument("--work-dir", type=Path, default=ROOT / ".build")
    parser.add_argument("--model", type=Path, help="Also open an existing GLB at startup and capture the rendered model.")
    args = parser.parse_args()
    args.work_dir.mkdir(parents=True, exist_ok=True)
    run = Path(tempfile.mkdtemp(prefix="scene-test-", dir=args.work_dir)).resolve()
    app = run / "app"
    with zipfile.ZipFile(args.archive) as archive:
        archive.extractall(app)
    inputs = [run / "red.glb", run / "green.glb"]
    for path, textured in zip(inputs, (False, True)):
        write_fixture(path, textured)
    env = dict(os.environ, DOTNET_ROOT=str(run / "unused"), DOTNET_ROOT_X64=str(run / "unused"),
               DOTNET_MULTILEVEL_LOOKUP="0", PATH=os.pathsep.join([os.environ["SystemRoot"], str(Path(os.environ["SystemRoot"]) / "System32")]))
    # The retail executable exposes a noninteractive import check in addition to its GUI.
    report = run / "retail.json"
    subprocess.run([app / "HumanDuck.exe", "--verify", inputs[0], report, "cpu"], env=env, timeout=45, check=True)
    info = json.loads(report.read_text(encoding="utf-8"))
    if not info.get("success") or (info["vertices"], info["triangles"]) != (4, 2):
        raise RuntimeError(f"Retail import failed: {info}")
    project = ROOT / "tests/EmbeddedScene/EmbeddedScene.csproj"
    probe = run / "probe"
    feed = run / "offline-feed"
    feed.mkdir()
    subprocess.run(["dotnet", "build", project, "-c", "Release", "-o", probe, f"-p:RestoreSources={feed}",
                    "-p:DebugType=None", "-p:DebugSymbols=false"], check=True)
    for suffix in (".exe", ".dll", ".runtimeconfig.json", ".deps.json"):
        shutil.copyfile(probe / ("EmbeddedScene" + suffix), app / ("EmbeddedScene" + suffix))
    print("Test installation:", app, flush=True)
    subprocess.run([app / "EmbeddedScene.exe", *inputs, run], cwd=app, env=env, timeout=240, check=True)
    if args.model:
        subprocess.run([app / "EmbeddedScene.exe", "--open-file", args.model.resolve(), run / "model"],
                       cwd=app, env=env, timeout=150, check=True)
    print("Captured frames:", run, flush=True)


if __name__ == "__main__":
    main()
