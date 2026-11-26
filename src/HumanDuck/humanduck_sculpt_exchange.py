"""HumanDuck neutral skin sculpt exchange for Blender 4.5 or newer."""

import hashlib
import math
import os
import struct
import tempfile
from pathlib import Path

import bpy
from bpy.props import StringProperty
from bpy_extras.io_utils import ExportHelper, ImportHelper
from mathutils import Matrix


bl_info = {
    "name": "HumanDuck Sculpt Exchange",
    "author": "HumanDuck",
    "version": (1, 0, 0),
    "blender": (4, 5, 0),
    "location": "File > Import / Export",
    "description": "Edit the neutral HumanDuck skin while preserving original point IDs",
    "category": "Import-Export",
}

HEADER = struct.Struct("<8sIIIIIIQ32s32s")
POINT = struct.Struct("<3f")
TRIANGLE = struct.Struct("<3i")
MAGIC = b"HDSCULPT"
VERSION = 1
SOURCE = 1
RETURN = 2
METERS = 1
KINDS = {1: "头部", 2: "身体"}
POINT_ID = "humanduck_point_id"
POINT_LIMIT = 2_000_000
INDEX_LIMIT = 12_000_000


def triangle_signature(triangles):
    # Face order and cyclic corner rotation may change while winding and connectivity stay the same.
    ordered = sorted(min((a, b, c), (b, c, a), (c, a, b)) for a, b, c in triangles)
    digest = hashlib.sha256()
    for face in ordered:
        digest.update(TRIANGLE.pack(*face))
    return digest.hexdigest()


def import_source(context, path):
    if context.mode != "OBJECT":
        raise ValueError("请先切回物体模式，再打开 Human鸭 底稿。")

    with Path(path).open("rb") as source:
        raw_header = source.read(HEADER.size)
        if len(raw_header) != HEADER.size:
            raise ValueError("Human鸭 雕刻底稿不完整。")
        magic, version, kind, mode, unit, points, indices, _, _, base = HEADER.unpack(raw_header)
        if (magic != MAGIC or version != VERSION or kind not in KINDS or mode != SOURCE or unit != METERS
                or not 3 <= points <= POINT_LIMIT or not 3 <= indices <= INDEX_LIMIT or indices % 3):
            raise ValueError("请选择 Human鸭 导出的中性雕刻底稿。")
        point_data = source.read(points * POINT.size)
        triangle_data = source.read(indices * 4)
        if (len(point_data) != points * POINT.size or len(triangle_data) != indices * 4 or source.read(1)
                or hashlib.sha256(point_data).digest() != base):
            raise ValueError("雕刻底稿的长度或校验值无效。")

    # Convert right-handed, Y-up and +Z-forward HumanDuck meters to Blender Z-up meters.
    positions = [(x, -z, y) for x, y, z in POINT.iter_unpack(point_data)]
    triangles = list(TRIANGLE.iter_unpack(triangle_data))
    if any(not math.isfinite(axis) for point in positions for axis in point):
        raise ValueError("雕刻底稿包含无效顶点坐标。")
    if any(not 0 <= index < points for triangle in triangles for index in triangle):
        raise ValueError("雕刻底稿的三角面索引无效。")

    name = f"HumanDuck · {KINDS[kind]}"
    mesh = bpy.data.meshes.new(name)
    obj = None
    try:
        mesh.from_pydata(positions, [], triangles, shade_flat=False)
        mesh.update()
        mesh.attributes.new(POINT_ID, "INT", "POINT").data.foreach_set("value", range(points))
        obj = bpy.data.objects.new(name, mesh)
        obj["humanduck_sculpt_header"] = raw_header.hex()
        obj["humanduck_sculpt_triangles"] = triangle_signature(triangles)
        context.collection.objects.link(obj)
        for selected in context.selected_objects:
            selected.select_set(False)
        obj.select_set(True)
        context.view_layer.objects.active = obj
    except Exception:
        if obj is not None:
            bpy.data.objects.remove(obj, do_unlink=True)
        bpy.data.meshes.remove(mesh)
        raise
    return obj


def export_result(obj, path):
    if obj is None or obj.type != "MESH" or "humanduck_sculpt_header" not in obj:
        raise ValueError("请选中从 Human鸭 雕刻底稿导入的网格。")
    header = list(HEADER.unpack(bytes.fromhex(obj["humanduck_sculpt_header"])))
    magic, version, kind, mode, unit, point_count, index_count, *_ = header
    if magic != MAGIC or version != VERSION or kind not in KINDS or mode != SOURCE or unit != METERS:
        raise ValueError("当前网格的 Human鸭 底稿标记无效。")
    if obj.mode not in {"OBJECT", "SCULPT"}:
        raise ValueError("请在雕刻或物体模式中导出回传文件。")
    if obj.modifiers or obj.data.shape_keys or obj.use_dynamic_topology_sculpting:
        raise ValueError("请直接雕刻原网格。先移除修改器、形态键或动态拓扑，再回传。")
    identity = Matrix.Identity(4)
    if any(not math.isfinite(value) or abs(value - identity[row][column]) > 1e-6
           for row, values in enumerate(obj.matrix_world) for column, value in enumerate(values)):
        raise ValueError("请恢复对象原始的位置、旋转和缩放，再回传雕刻结果。")

    mesh = obj.data
    ids = mesh.attributes.get(POINT_ID)
    if ids is None or ids.domain != "POINT" or ids.data_type != "INT" or len(mesh.vertices) != point_count:
        raise ValueError("原始顶点身份丢失或顶点数已变化，请重新导入底稿。")
    raw_ids = [0] * point_count
    ids.data.foreach_get("value", raw_ids)
    if min(raw_ids) != 0 or max(raw_ids) != point_count - 1 or len(set(raw_ids)) != point_count:
        raise ValueError("原始顶点身份重复或不完整，请重新导入底稿。")
    if len(mesh.polygons) * 3 != index_count or any(face.loop_total != 3 for face in mesh.polygons):
        raise ValueError("三角面数量或拓扑已经改变，请重新导入底稿。")

    point_data = bytearray(point_count * POINT.size)
    for vertex, index in zip(mesh.vertices, raw_ids):
        x, y, z = vertex.co
        if not all(math.isfinite(axis) for axis in (x, y, z)):
            raise ValueError("雕刻网格包含无效顶点坐标。")
        POINT.pack_into(point_data, index * POINT.size, x, z, -y)
    triangle_data = bytearray(index_count * 4)
    for index, face in enumerate(mesh.polygons):
        TRIANGLE.pack_into(triangle_data, index * TRIANGLE.size, *(raw_ids[vertex] for vertex in face.vertices))
    if triangle_signature(TRIANGLE.iter_unpack(triangle_data)) != obj.get("humanduck_sculpt_triangles"):
        raise ValueError("三角连接、绕向或原始顶点编号已经改变，请重新导入底稿。")

    target = Path(path)
    header[3] = RETURN
    with tempfile.NamedTemporaryFile(dir=target.parent, prefix=".humanduck-", suffix=".tmp", delete=False) as file:
        temporary = Path(file.name)
        try:
            file.write(HEADER.pack(*header))
            file.write(point_data)
            file.write(triangle_data)
            file.close()
            os.replace(temporary, target)
        finally:
            temporary.unlink(missing_ok=True)


class HUMANDUCK_OT_import_sculpt(bpy.types.Operator, ImportHelper):
    bl_idname = "import_mesh.humanduck_sculpt"
    bl_label = "导入 HumanDuck 雕刻底稿"
    bl_options = {"REGISTER", "UNDO"}
    filename_ext = ".hdsculpt"
    filter_glob: StringProperty(default="*.hdsculpt", options={"HIDDEN"})

    def execute(self, context):
        try:
            import_source(context, self.filepath)
        except (OSError, ValueError, RuntimeError, struct.error) as error:
            self.report({"ERROR"}, str(error))
            return {"CANCELLED"}
        self.report({"INFO"}, "底稿已导入，可切换到雕刻模式。")
        return {"FINISHED"}


class HUMANDUCK_OT_export_sculpt(bpy.types.Operator, ExportHelper):
    bl_idname = "export_mesh.humanduck_sculpt"
    bl_label = "导出 HumanDuck 雕刻回传"
    filename_ext = ".hdsculpt"
    filter_glob: StringProperty(default="*.hdsculpt", options={"HIDDEN"})

    def execute(self, context):
        try:
            export_result(context.active_object, self.filepath)
        except (OSError, ValueError, RuntimeError, struct.error) as error:
            self.report({"ERROR"}, str(error))
            return {"CANCELLED"}
        self.report({"INFO"}, "回传文件已写入，请在 Human鸭 自由雕刻中打开。")
        return {"FINISHED"}


def import_menu(menu, _context):
    menu.layout.operator(HUMANDUCK_OT_import_sculpt.bl_idname, text="HumanDuck 雕刻底稿 (.hdsculpt)")


def export_menu(menu, _context):
    menu.layout.operator(HUMANDUCK_OT_export_sculpt.bl_idname, text="HumanDuck 雕刻回传 (.hdsculpt)")


def register():
    bpy.utils.register_class(HUMANDUCK_OT_import_sculpt)
    bpy.utils.register_class(HUMANDUCK_OT_export_sculpt)
    bpy.types.TOPBAR_MT_file_import.append(import_menu)
    bpy.types.TOPBAR_MT_file_export.append(export_menu)


def unregister():
    bpy.types.TOPBAR_MT_file_export.remove(export_menu)
    bpy.types.TOPBAR_MT_file_import.remove(import_menu)
    bpy.utils.unregister_class(HUMANDUCK_OT_export_sculpt)
    bpy.utils.unregister_class(HUMANDUCK_OT_import_sculpt)


if __name__ == "__main__":
    register()
