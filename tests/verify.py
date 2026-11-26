import argparse
import json
from pathlib import Path
import struct
import subprocess


ROOT = Path(__file__).resolve().parents[1]
OUTPUT = ROOT / ".build" / "verify"


def fixture(path, variant="valid"):
    positions = [(-0.8, -0.7, 0), (0.8, -0.7, 0), (0, 0.7, 0)]
    binary = b"".join(struct.pack("<6f", *point, 0, 0, 1) for point in positions)
    binary += struct.pack("<3H", 0, 1, 65535 if variant == "bad-index" else 2)
    model = {
        "asset": {"version": "2.0"},
        "scene": 0,
        "scenes": [{"nodes": [0]}],
        "nodes": [
            {"translation": [0, 0.25, 0], "children": [1, 2]},
            {"name": "Left", "mesh": 0, "translation": [-1, 0, 0]},
            {"name": "Right", "mesh": 1, "matrix": [
                -1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 1, 0, 0, 1
            ]},
        ],
        "meshes": [
            {"primitives": [{"attributes": {"POSITION": 0, "NORMAL": 1}, "indices": 2, "material": 0}]},
            {"primitives": [{"attributes": {"POSITION": 0}, "material": 1}]},
        ],
        "materials": [
            {"name": "Warm", "pbrMetallicRoughness": {"baseColorFactor": [0.8, 0.3, 0.12, 1]}},
            {"name": "Cool", "pbrMetallicRoughness": {"baseColorFactor": [0.12, 0.45, 0.8, 1]}},
        ],
        "accessors": [
            {"bufferView": 0, "count": 3, "componentType": 5126, "type": "VEC3"},
            {"bufferView": 0, "byteOffset": 12, "count": 3, "componentType": 5126, "type": "VEC3"},
            {"bufferView": 1, "count": 3, "componentType": 5123, "type": "SCALAR"},
        ],
        "bufferViews": [
            {"buffer": 0, "byteLength": 72, "byteStride": 24},
            {"buffer": 0, "byteOffset": 72, "byteLength": 6},
        ],
        "buffers": [{"byteLength": len(binary)}],
    }
    if variant == "cycle":
        model["nodes"][2]["children"] = [0]
    if variant == "unsupported":
        model["extensionsRequired"] = ["KHR_draco_mesh_compression"]
    if variant == "out-of-bounds":
        model["accessors"][1]["byteOffset"] = 16
    json_bytes = json.dumps(model, separators=(",", ":")).encode()
    json_bytes += b" " * (-len(json_bytes) % 4)
    binary += b"\0" * (-len(binary) % 4)
    chunks = struct.pack("<II", len(json_bytes), 0x4E4F534A) + json_bytes
    chunks += struct.pack("<II", len(binary), 0x004E4942) + binary
    path.write_bytes(struct.pack("<III", 0x46546C67, 2, 12 + len(chunks)) + chunks)


def verify(exe, name, mode, expected_error=None):
    model = OUTPUT / f"{name}.glb"
    report = OUTPUT / f"{name}-{mode}.json"
    fixture(model, name)
    completed = subprocess.run([exe, "--verify", model, report, mode], timeout=45, check=False)
    result = json.loads(report.read_text(encoding="utf-8"))
    if expected_error:
        assert completed.returncode == 1 and not result["success"] and expected_error in result["error"], result
    elif mode == "cancel":
        assert completed.returncode == 0 and result == {"success": True, "cancelled": True}, result
    else:
        assert completed.returncode == 0 and result["success"], result
        assert result["vertices"] == 6 and result["triangles"] == 2, result
        assert [(p["Node"], p["Material"]) for p in result["parts"]] == [("Left", "Warm"), ("Right", "Cool")], result
        assert all(abs(a - b) < 1e-5 for a, b in zip(result["minimum"], [-1.8, -0.45, 0])), result
        assert all(abs(a - b) < 1e-5 for a, b in zip(result["maximum"], [1.8, 0.95, 0])), result
        if mode in ("gpu", "warp"):
            assert result["foregroundPixels"] > 100 and result["resizedPixels"] > 100, result
        if mode == "warp":
            assert result["warp"] is True, result
    print(f"{name}/{mode}: passed", result.get("foregroundPixels") or "")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--mode", choices=["cpu", "gpu", "warp"], default="gpu")
    parser.add_argument("--app-dir", type=Path, default=ROOT / ".build" / "app")
    args = parser.parse_args()
    OUTPUT.mkdir(parents=True, exist_ok=True)
    exe = args.app_dir.resolve() / "HumanDuck.exe"
    verify(exe, "valid", "cpu")
    verify(exe, "bad-index", "cpu", "三角索引越界")
    verify(exe, "cycle", "cpu", "循环")
    verify(exe, "unsupported", "cpu", "KHR_draco_mesh_compression")
    verify(exe, "out-of-bounds", "cpu", "访问越界")
    verify(exe, "valid", "cancel")
    if args.mode != "cpu":
        verify(exe, "valid", args.mode)
        verify(exe, "valid", "worker")


if __name__ == "__main__":
    main()
