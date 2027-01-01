using System.Text.RegularExpressions;

namespace Apeiform.Backend.Blender;

/// <summary>
/// Fixed, non-interpolated Blender 5.2 Python scripts for controlled parametric modular modeling,
/// read-only `.blend` inspection, and static risk scanning of arbitrary Python scripts.
/// All user/Manifest parameters are passed strictly via a validated JSON config file (never interpolated into code).
/// </summary>
public static partial class BlenderTemplateScripts
{
    public const string ResultMarker = "__APEIFORM_BLENDER_JSON__";

    public static string[] ScanPythonDanger(string code)
    {
        if (string.IsNullOrWhiteSpace(code))
            return [];

        var findings = new List<string>();
        if (RegexSubprocess().IsMatch(code))
            findings.Add("包含系统进程调用（subprocess / os.system / os.popen）");
        if (RegexDestructiveFs().IsMatch(code))
            findings.Add("包含文件/目录删除调用（shutil.rmtree / os.remove / unlink）");
        if (RegexNetwork().IsMatch(code))
            findings.Add("包含网络访问模块（urllib / requests / http / socket）");
        if (RegexProtectedDirs().IsMatch(code))
            findings.Add("包含受保护目录或越界路径引用（.. / .apeiform / outputs）");
        if (RegexDynamicExec().IsMatch(code))
            findings.Add("包含动态代码执行或原生调用（eval / exec / ctypes / winreg）");
        if (RegexQuitBlender().IsMatch(code))
            findings.Add("包含退出 Blender 指令（wm.quit_blender / sys.exit）");
        return [.. findings];
    }

    [GeneratedRegex(@"\b(subprocess|os\.system|os\.popen|os\.spawn|os\.exec|Popen)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RegexSubprocess();

    [GeneratedRegex(@"\b(shutil\.rmtree|os\.remove|os\.unlink|os\.rmdir|Path\([^)]*\)\.unlink)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RegexDestructiveFs();

    [GeneratedRegex(@"\b(urllib|requests|httpx|aiohttp|http\.client|socket\.)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RegexNetwork();

    [GeneratedRegex(@"(\.\.[/\\]|[/\\]\.apeiform\b|\.apeiform[/\\]|[/\\]outputs\b|outputs[/\\])", RegexOptions.IgnoreCase)]
    private static partial Regex RegexProtectedDirs();

    [GeneratedRegex(@"\b(?:eval|exec|__import__)\s*\(|\b(?:ctypes|winreg)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RegexDynamicExec();

    [GeneratedRegex(@"\b(quit_blender|sys\.exit|os\._exit)\b", RegexOptions.IgnoreCase)]
    private static partial Regex RegexQuitBlender();

    public const string ParametricModelingScript = """
import bpy
import bmesh
import hashlib
import json
import math
import os
import sys
from mathutils import Vector, Matrix

MARKER = "__APEIFORM_BLENDER_JSON__"

def file_sha256(path):
    if not path or not os.path.exists(path):
        return None
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        for chunk in iter(lambda: fh.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()

def read_config():
    argv = sys.argv
    if "--" not in argv:
        raise RuntimeError("Missing '-- <config.json>' argument")
    idx = argv.index("--")
    if idx + 1 >= len(argv):
        raise RuntimeError("Missing config json file path")
    with open(argv[idx + 1], "r", encoding="utf-8") as fh:
        return json.load(fh)

def clear_scene():
    bpy.ops.wm.read_factory_settings(use_empty=True)
    scene = bpy.context.scene
    scene.unit_settings.system = 'METRIC'
    scene.unit_settings.scale_length = 1.0

def add_box_to_bm(bm, cx, cy, cz, sx, sy, sz, mat_idx=0):
    if sx <= 1e-5 or sy <= 1e-5 or sz <= 1e-5:
        return
    m = Matrix.Translation((cx, cy, cz)) @ Matrix.Diagonal((sx, sy, sz, 1.0))
    ret = bmesh.ops.create_cube(bm, size=1.0, matrix=m)
    verts = set(ret["verts"])
    for f in bm.faces:
        if all(v in verts for v in f.verts):
            f.material_index = mat_idx

def build_wall_segment(bm, L, W, H, params, mat_count):
    base_h = min(float(params.get("baseboardHeight") or 0.0), H * 0.25)
    corn_h = min(float(params.get("corniceHeight") or 0.0), H * 0.25)
    trim_idx = 1 if mat_count > 1 else 0
    if base_h > 0.005 or corn_h > 0.005:
        core_w = max(W * 0.88, W - 0.04)
        add_box_to_bm(bm, 0.0, 0.0, H * 0.5, L, core_w, H, 0)
        if base_h > 0.005:
            add_box_to_bm(bm, 0.0, 0.0, base_h * 0.5, L, W, base_h, trim_idx)
        if corn_h > 0.005:
            add_box_to_bm(bm, 0.0, 0.0, H - corn_h * 0.5, L, W, corn_h, trim_idx)
    else:
        add_box_to_bm(bm, 0.0, 0.0, H * 0.5, L, W, H, 0)

def build_arch_wall(bm, L, W, H, params, mat_count):
    arch_w = float(params.get("archWidth") or min(L * 0.6, max(0.4, L - 0.5)))
    arch_h = float(params.get("archHeight") or min(H * 0.72, max(0.6, H - 0.5)))
    segs = max(6, min(48, int(params.get("archSegments") or 16)))
    corn_h = min(float(params.get("corniceHeight") or min(0.22, H * 0.08)), H * 0.2)
    arch_w = max(0.2, min(arch_w, L - 0.16))
    arch_h = max(0.3, min(arch_h, H - max(0.16, corn_h + 0.06)))
    radius = min(arch_w * 0.5, arch_h * 0.45)
    spring_z = max(0.05, arch_h - radius)
    trim_idx = 1 if mat_count > 1 else 0
    core_w = max(W * 0.88, W - 0.04) if corn_h > 0.01 else W

    # Build clean 2D wall silhouette with semicircular arch opening and extrude along Y!
    half_l = L * 0.5
    half_aw = arch_w * 0.5
    half_w = core_w * 0.5

    # Left jamb block: [-half_l, -half_aw] x [0, H]
    pier_w = half_l - half_aw
    add_box_to_bm(bm, -half_l + pier_w * 0.5, 0.0, H * 0.5, pier_w, core_w, H, 0)
    # Right jamb block: [half_aw, half_l] x [0, H]
    add_box_to_bm(bm, half_l - pier_w * 0.5, 0.0, H * 0.5, pier_w, core_w, H, 0)

    # Spandrel above the arch: create clean triangulated/quad wedges from arch curve up to H
    # For each angular segment from pi (left) to 0 (right), build a quad prism between arch curve point and top edge at z=H
    pts_arch = []
    for i in range(segs + 1):
        theta = math.pi * (1.0 - (i / segs))
        ax = math.cos(theta) * half_aw
        az = spring_z + math.sin(theta) * radius
        pts_arch.append((ax, az))

    for i in range(segs):
        x0, z0 = pts_arch[i]
        x1, z1 = pts_arch[i + 1]
        # Build prism in Y in [-half_w, +half_w] for quad (x0,z0)-(x1,z1)-(x1,H)-(x0,H)
        v_f0 = bm.verts.new((x0, -half_w, z0))
        v_f1 = bm.verts.new((x1, -half_w, z1))
        v_f2 = bm.verts.new((x1, -half_w, H))
        v_f3 = bm.verts.new((x0, -half_w, H))
        v_b0 = bm.verts.new((x0, half_w, z0))
        v_b1 = bm.verts.new((x1, half_w, z1))
        v_b2 = bm.verts.new((x1, half_w, H))
        v_b3 = bm.verts.new((x0, half_w, H))
        faces = [
            bm.faces.new((v_f0, v_f1, v_f2, v_f3)),
            bm.faces.new((v_b1, v_b0, v_b3, v_b2)),
            bm.faces.new((v_f0, v_b0, v_b1, v_f1)), # arch soffit
            bm.faces.new((v_f3, v_f2, v_b2, v_b3)), # top
        ]
        for fi, f in enumerate(faces):
            f.material_index = trim_idx if fi == 2 else 0

    # Subtle cornice cap along full L x W so exact outer W is preserved and looks architectural
    if corn_h > 0.01:
        add_box_to_bm(bm, 0.0, 0.0, H - corn_h * 0.5, L, W, corn_h, trim_idx)
        # Matching plinth feet on left & right piers
        plinth_h = min(0.18, H * 0.06)
        add_box_to_bm(bm, -half_l + pier_w * 0.5, 0.0, plinth_h * 0.5, pier_w, W, plinth_h, trim_idx)
        add_box_to_bm(bm, half_l - pier_w * 0.5, 0.0, plinth_h * 0.5, pier_w, W, plinth_h, trim_idx)

def build_pillar(bm, L, W, H, params, mat_count):
    sides = max(4, min(48, int(params.get("sides") or 16)))
    base_h = min(float(params.get("baseHeight") or min(0.25, H * 0.1)), H * 0.3)
    cap_h = min(float(params.get("capitalHeight") or min(0.25, H * 0.1)), H * 0.3)
    trim_idx = 1 if mat_count > 1 else 0
    shaft_h = max(0.05, H - base_h - cap_h)
    if base_h > 0.005:
        add_box_to_bm(bm, 0.0, 0.0, base_h * 0.5, L, W, base_h, trim_idx)
    if cap_h > 0.005:
        add_box_to_bm(bm, 0.0, 0.0, H - cap_h * 0.5, L, W, cap_h, trim_idx)
    rx = L * 0.42
    ry = W * 0.42
    z0 = base_h
    z1 = base_h + shaft_h
    ring0 = []
    ring1 = []
    fluted = bool(params.get("fluted") or False)
    for i in range(sides):
        ang = 2.0 * math.pi * i / sides
        scale = 0.94 if (fluted and i % 2 == 1) else 1.0
        x = math.cos(ang) * rx * scale
        y = math.sin(ang) * ry * scale
        ring0.append(bm.verts.new((x, y, z0)))
        ring1.append(bm.verts.new((x, y, z1)))
    for i in range(sides):
        ni = (i + 1) % sides
        f = bm.faces.new((ring0[i], ring0[ni], ring1[ni], ring1[i]))
        f.material_index = 0
    bm.faces.new(list(reversed(ring0))).material_index = 0
    bm.faces.new(ring1).material_index = 0

def build_steps(bm, L, W, H, params, mat_count):
    count = max(2, min(40, int(params.get("stepCount") or max(3, round(H / 0.18)))))
    nosing = min(float(params.get("nosingDepth") or 0.0), (W / count) * 0.4)
    trim_idx = 1 if mat_count > 1 else 0
    step_d = W / count
    step_h = H / count
    for i in range(count):
        h_i = step_h * (i + 1)
        y_center = -W * 0.5 + step_d * (i + 0.5)
        add_box_to_bm(bm, 0.0, y_center, h_i * 0.5, L, step_d, h_i, 0)
        if nosing > 0.002:
            tread_h = min(0.035, step_h * 0.3)
            ny = y_center - step_d * 0.5 - nosing * 0.5
            # Keep within overall W bounds for i == 0
            if i > 0:
                add_box_to_bm(bm, 0.0, ny, h_i - tread_h * 0.5, L, nosing, tread_h, trim_idx)

def build_window_wall(bm, L, W, H, params, mat_count):
    win_w = float(params.get("windowWidth") or min(L * 0.5, max(0.4, L - 0.6)))
    win_h = float(params.get("windowHeight") or min(H * 0.45, max(0.4, H - 1.2)))
    sill_h = float(params.get("sillHeight") or min(0.9, max(0.2, (H - win_h) * 0.45)))
    frame_t = max(0.02, min(float(params.get("frameThickness") or 0.06), min(win_w, win_h) * 0.25))
    win_w = max(0.2, min(win_w, L - 0.16))
    sill_h = max(0.1, min(sill_h, H - 0.3))
    win_h = max(0.2, min(win_h, H - sill_h - 0.12))
    top_h = H - sill_h - win_h
    pier_w = (L - win_w) * 0.5
    trim_idx = 1 if mat_count > 1 else 0

    add_box_to_bm(bm, -L * 0.5 + pier_w * 0.5, 0.0, H * 0.5, pier_w, W, H, 0)
    add_box_to_bm(bm, L * 0.5 - pier_w * 0.5, 0.0, H * 0.5, pier_w, W, H, 0)
    add_box_to_bm(bm, 0.0, 0.0, sill_h * 0.5, win_w, W, sill_h, 0)
    add_box_to_bm(bm, 0.0, 0.0, sill_h + win_h + top_h * 0.5, win_w, W, top_h, 0)
    # Window inner frame
    fw = max(W * 0.6, 0.04)
    add_box_to_bm(bm, 0.0, 0.0, sill_h + frame_t * 0.5, win_w, fw, frame_t, trim_idx)
    add_box_to_bm(bm, 0.0, 0.0, sill_h + win_h - frame_t * 0.5, win_w, fw, frame_t, trim_idx)
    add_box_to_bm(bm, -win_w * 0.5 + frame_t * 0.5, 0.0, sill_h + win_h * 0.5, frame_t, fw, win_h, trim_idx)
    add_box_to_bm(bm, win_w * 0.5 - frame_t * 0.5, 0.0, sill_h + win_h * 0.5, frame_t, fw, win_h, trim_idx)

def build_box_block(bm, L, W, H, params, mat_count):
    add_box_to_bm(bm, 0.0, 0.0, H * 0.5, L, W, H, 0)

def compute_pivot_shift(L, W, H, convention, offset):
    # Geometry starts centered in X/Y ([-L/2, L/2], [-W/2, W/2]) and resting on Z=0 ([0, H]).
    ox, oy, oz = (float(offset[0]), float(offset[1]), float(offset[2])) if offset and len(offset) == 3 else (0.0, 0.0, 0.0)
    if convention == "bottom_left_back":
        return Vector((L * 0.5 - ox, W * 0.5 - oy, -oz))
    if convention == "center":
        return Vector((-ox, -oy, -H * 0.5 - oz))
    if convention == "origin":
        return Vector((-ox, -oy, -oz))
    if convention == "custom":
        return Vector((-ox, -oy, -oz))
    # default: bottom_center
    return Vector((-ox, -oy, -oz))

def apply_materials(obj, slots):
    palette = [
        (0.72, 0.69, 0.64, 1.0),
        (0.48, 0.49, 0.52, 1.0),
        (0.32, 0.42, 0.54, 1.0),
        (0.58, 0.46, 0.36, 1.0),
    ]
    slot_names = []
    if not slots:
        slots = [{"slotName": "M_Modular_Default", "mode": "tileable", "uvScaleMeters": 1.0}]
    for idx, slot in enumerate(slots):
        name = str(slot.get("slotName") or f"M_Slot_{idx+1}")
        mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
        bsdf = mat.node_tree.nodes.get("Principled BSDF")
        if bsdf is not None:
            col = palette[idx % len(palette)]
            bsdf.inputs["Base Color"].default_value = col
            bsdf.inputs["Roughness"].default_value = 0.62 if idx == 0 else 0.48
        obj.data.materials.append(mat)
        slot_names.append(name)
    return slot_names

def setup_studio_and_render(obj, preview_path):
    scene = bpy.context.scene
    # World neutral dark studio
    world = bpy.data.worlds.new("ApeiformStudioWorld")
    scene.world = world
    world.use_nodes = True
    bg = world.node_tree.nodes.get("Background")
    if bg is not None:
        bg.inputs["Color"].default_value = (0.06, 0.065, 0.08, 1.0)
        bg.inputs["Strength"].default_value = 0.8

    # Compute world bbox of object
    corners = [obj.matrix_world @ Vector(c) for c in obj.bound_box]
    bmin = Vector((min(v.x for v in corners), min(v.y for v in corners), min(v.z for v in corners)))
    bmax = Vector((max(v.x for v in corners), max(v.y for v in corners), max(v.z for v in corners)))
    center = (bmin + bmax) * 0.5
    diag = max((bmax - bmin).length, 0.5)

    # Key, fill, rim lights
    def add_light(name, loc, energy, color, size=2.0):
        ldata = bpy.data.lights.new(name=name, type='AREA')
        ldata.energy = energy
        ldata.color = color
        ldata.size = size
        lobj = bpy.data.objects.new(name=name, object_data=ldata)
        scene.collection.objects.link(lobj)
        lobj.location = loc
        direction = center - lobj.location
        lobj.rotation_euler = direction.to_track_quat('-Z', 'Y').to_euler()
        return lobj

    lights = [
        add_light("KeyLight", center + Vector((diag * 1.4, -diag * 1.6, diag * 1.4)), 240.0 * diag, (1.0, 0.96, 0.92), diag * 0.8),
        add_light("FillLight", center + Vector((-diag * 1.5, -diag * 1.0, diag * 0.8)), 90.0 * diag, (0.78, 0.86, 1.0), diag * 1.0),
        add_light("RimLight", center + Vector((-diag * 0.6, diag * 1.6, diag * 1.1)), 120.0 * diag, (0.85, 0.92, 1.0), diag * 0.6),
    ]

    # Subtle ground plane
    bpy.ops.mesh.primitive_plane_add(size=diag * 6.0, location=(center.x, center.y, bmin.z - 0.002))
    ground = bpy.context.active_object
    ground.name = "_ApeiformPreviewGround"
    gmat = bpy.data.materials.new("_ApeiformGroundMat")
    gmat.use_nodes = True
    gbsdf = gmat.node_tree.nodes.get("Principled BSDF")
    if gbsdf is not None:
        gbsdf.inputs["Base Color"].default_value = (0.09, 0.10, 0.12, 1.0)
        gbsdf.inputs["Roughness"].default_value = 0.85
    ground.data.materials.append(gmat)

    # 3/4 Perspective camera
    cam_data = bpy.data.cameras.new("PreviewCamera")
    cam_data.lens = 42.0
    cam_obj = bpy.data.objects.new("PreviewCamera", cam_data)
    scene.collection.objects.link(cam_obj)
    dist = diag * 1.45
    cam_obj.location = center + Vector((dist * 0.72, -dist * 0.92, dist * 0.48))
    cam_obj.rotation_euler = (center - cam_obj.location).to_track_quat('-Z', 'Y').to_euler()
    scene.camera = cam_obj

    scene.render.resolution_x = 640
    scene.render.resolution_y = 480
    scene.render.resolution_percentage = 100
    scene.render.image_settings.file_format = 'PNG'
    scene.render.filepath = preview_path
    try:
        scene.render.engine = 'BLENDER_EEVEE'
        if hasattr(scene, "eevee") and hasattr(scene.eevee, "taa_render_samples"):
            scene.eevee.taa_render_samples = 16
        bpy.ops.render.render(write_still=True)
    except Exception:
        scene.render.engine = 'BLENDER_WORKBENCH'
        bpy.ops.render.render(write_still=True)

    # Remove helper studio objects before saving final clean asset .blend
    for helper in [*lights, ground, cam_obj]:
        bpy.data.objects.remove(helper, do_unlink=True)

def main():
    cfg = read_config()
    clear_scene()

    task_id = str(cfg.get("taskId") or "")
    code = str(cfg.get("itemCode") or "M01")
    name = str(cfg.get("itemName") or code)
    template = str(cfg.get("templateType") or "box_block")
    L = float(cfg["lengthMeters"])
    W = float(cfg["widthMeters"])
    H = float(cfg["heightMeters"])
    pivot_conv = str(cfg.get("pivotConvention") or "bottom_center")
    pivot_off = cfg.get("pivotOffset") or [0.0, 0.0, 0.0]
    params = cfg.get("parameters") or {}
    slots = cfg.get("materialSlots") or []
    blend_path = cfg["blendPath"]
    export_path = cfg["exportPath"]
    export_format = str(cfg.get("exportFormat") or "glb").lower()
    preview_path = cfg.get("previewPath")

    bm = bmesh.new()
    mat_count = max(1, len(slots))
    if template == "wall_segment":
        build_wall_segment(bm, L, W, H, params, mat_count)
    elif template == "arch_wall":
        build_arch_wall(bm, L, W, H, params, mat_count)
    elif template == "pillar":
        build_pillar(bm, L, W, H, params, mat_count)
    elif template == "steps":
        build_steps(bm, L, W, H, params, mat_count)
    elif template == "window_wall":
        build_window_wall(bm, L, W, H, params, mat_count)
    else:
        build_box_block(bm, L, W, H, params, mat_count)

    bmesh.ops.remove_doubles(bm, verts=bm.verts, dist=1e-5)
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)

    bevel_w = float(params.get("bevelWidth") or 0.0)
    if bevel_w > 0.0005 and len(bm.edges) > 0:
        bmesh.ops.bevel(bm, geom=list(bm.edges), offset=min(bevel_w, min(L, W, H) * 0.15), segments=2, affect='EDGES', clamp_overlap=True)

    # Shift mesh vertices so Object origin at (0,0,0) matches Manifest pivot convention exactly
    shift = compute_pivot_shift(L, W, H, pivot_conv, pivot_off)
    bmesh.ops.translate(bm, verts=bm.verts, vec=shift)

    # Generate box UV coordinates
    uv_layer = bm.loops.layers.uv.verify()
    uv_scale = 1.0
    if slots and isinstance(slots[0], dict) and slots[0].get("uvScaleMeters"):
        uv_scale = max(0.05, float(slots[0]["uvScaleMeters"]))
    for face in bm.faces:
        n = face.normal
        ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
        for loop in face.loops:
            co = loop.vert.co
            if az >= ax and az >= ay:
                loop[uv_layer].uv = (co.x / uv_scale, co.y / uv_scale)
            elif ax >= ay:
                loop[uv_layer].uv = (co.y / uv_scale, co.z / uv_scale)
            else:
                loop[uv_layer].uv = (co.x / uv_scale, co.z / uv_scale)

    mesh = bpy.data.meshes.new(f"{code}_Mesh")
    bm.to_mesh(mesh)
    bm.free()
    mesh.update()

    obj = bpy.data.objects.new(f"{code}_{name}", mesh)
    bpy.context.scene.collection.objects.link(obj)
    bpy.context.view_layer.objects.active = obj
    obj.select_set(True)

    slot_names = apply_materials(obj, slots)

    # Measure exact world-space bounding box & triangle count
    bpy.context.view_layer.update()
    corners = [obj.matrix_world @ Vector(c) for c in obj.bound_box]
    bmin = [min(v.x for v in corners), min(v.y for v in corners), min(v.z for v in corners)]
    bmax = [max(v.x for v in corners), max(v.y for v in corners), max(v.z for v in corners)]
    meas_l = round(bmax[0] - bmin[0], 5)
    meas_w = round(bmax[1] - bmin[1], 5)
    meas_h = round(bmax[2] - bmin[2], 5)

    mesh.calc_loop_triangles()
    tri_count = len(mesh.loop_triangles)

    # Verify dimension tolerance (<= 5mm) and pivot accuracy (<= 2mm)
    dim_ok = (abs(meas_l - L) <= 0.005) and (abs(meas_w - W) <= 0.005) and (abs(meas_h - H) <= 0.005)
    ox, oy, oz = (float(pivot_off[0]), float(pivot_off[1]), float(pivot_off[2])) if pivot_off and len(pivot_off) == 3 else (0.0, 0.0, 0.0)
    if pivot_conv == "bottom_left_back":
        exp_min = (-ox, -oy, -oz)
        pivot_ok = all(abs(bmin[i] - exp_min[i]) <= 0.002 for i in range(3))
    elif pivot_conv == "center":
        mid = [(bmin[i] + bmax[i]) * 0.5 for i in range(3)]
        pivot_ok = all(abs(mid[i] - (-pivot_off[i] if len(pivot_off) == 3 else 0.0)) <= 0.002 for i in range(3))
    else:
        mid_x = (bmin[0] + bmax[0]) * 0.5
        mid_y = (bmin[1] + bmax[1]) * 0.5
        pivot_ok = abs(mid_x - (-ox)) <= 0.002 and abs(mid_y - (-oy)) <= 0.002 and abs(bmin[2] - (-oz)) <= 0.002

    # Ensure output directories exist
    os.makedirs(os.path.dirname(blend_path), exist_ok=True)
    os.makedirs(os.path.dirname(export_path), exist_ok=True)

    # Export glTF/GLB or FBX (modeling object ONLY)
    bpy.ops.object.select_all(action='DESELECT')
    obj.select_set(True)
    bpy.context.view_layer.objects.active = obj
    if export_format == "fbx":
        bpy.ops.export_scene.fbx(filepath=export_path, use_selection=True, apply_unit_scale=True)
    else:
        bpy.ops.export_scene.gltf(filepath=export_path, export_format='GLB', use_selection=True, export_materials='EXPORT')

    # Render local studio preview PNG
    preview_written = False
    if preview_path:
        os.makedirs(os.path.dirname(preview_path), exist_ok=True)
        setup_studio_and_render(obj, preview_path)
        preview_written = os.path.exists(preview_path) and os.path.getsize(preview_path) > 0

    # Save clean .blend file (without temporary studio helpers)
    bpy.ops.wm.save_as_mainfile(filepath=blend_path)

    report = {
        "ok": True,
        "taskId": task_id,
        "objectName": obj.name,
        "measuredLength": meas_l,
        "measuredWidth": meas_w,
        "measuredHeight": meas_h,
        "bboxMin": [round(v, 5) for v in bmin],
        "bboxMax": [round(v, 5) for v in bmax],
        "measuredPivot": [round(obj.location.x, 5), round(obj.location.y, 5), round(obj.location.z, 5)],
        "triangleCount": tri_count,
        "materialSlots": slot_names,
        "dimensionsWithinTolerance": dim_ok,
        "pivotVerified": pivot_ok,
        "blendExists": os.path.exists(blend_path),
        "blendSha256": file_sha256(blend_path),
        "exportExists": os.path.exists(export_path),
        "exportSha256": file_sha256(export_path),
        "previewWritten": preview_written,
        "previewSha256": file_sha256(preview_path) if preview_written else None,
    }
    print(MARKER + json.dumps(report, ensure_ascii=False))

if __name__ == "__main__":
    main()
""";

    public const string SceneInspectScript = """
import bpy
import json
from mathutils import Vector

MARKER = "__APEIFORM_BLENDER_JSON__"

def inspect():
    scene = bpy.context.scene
    objs = []
    mesh_count = 0
    for obj in scene.objects:
        if obj.type == 'MESH':
            mesh_count += 1
        dims = [round(float(obj.dimensions.x), 5), round(float(obj.dimensions.y), 5), round(float(obj.dimensions.z), 5)]
        loc = [round(float(obj.location.x), 5), round(float(obj.location.y), 5), round(float(obj.location.z), 5)]
        tris = 0
        mats = []
        if obj.type == 'MESH' and obj.data is not None:
            obj.data.calc_loop_triangles()
            tris = len(obj.data.loop_triangles)
            mats = [m.name for m in obj.data.materials if m is not None]
        objs.append({
            "name": obj.name,
            "type": obj.type,
            "dimensionsMeters": dims,
            "locationMeters": loc,
            "triangleCount": tris,
            "materialSlots": mats,
        })
    return {
        "sceneName": scene.name,
        "renderEngine": scene.render.engine,
        "objectCount": len(objs),
        "meshCount": mesh_count,
        "objects": objs,
    }

result = inspect()
print(MARKER + json.dumps(result, ensure_ascii=False))
""";

    public const string AssemblyScript = """
import bpy
import hashlib
import json
import math
import os
import sys
from mathutils import Vector

MARKER = "__APEIFORM_BLENDER_JSON__"

def file_sha256(path):
    if not path or not os.path.exists(path):
        return None
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        for chunk in iter(lambda: fh.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()

def read_config():
    argv = sys.argv
    idx = argv.index("--")
    with open(argv[idx + 1], "r", encoding="utf-8") as fh:
        return json.load(fh)

def clear_scene():
    bpy.ops.wm.read_factory_settings(use_empty=True)
    scene = bpy.context.scene
    scene.unit_settings.system = 'METRIC'
    scene.unit_settings.scale_length = 1.0

def snap_axis(value, grid):
    return math.floor(float(value) / grid + 0.5) * grid

def import_source(spec, snap_grid):
    path = spec["path"]
    name = str(spec.get("name") or os.path.splitext(os.path.basename(path))[0])
    before = set(bpy.data.objects)
    ext = os.path.splitext(path)[1].lower()
    if ext in (".glb", ".gltf"):
        bpy.ops.import_scene.gltf(filepath=path)
    elif ext == ".fbx":
        bpy.ops.import_scene.fbx(filepath=path)
    else:
        raise RuntimeError(f"Unsupported source model format: {ext}")
    new_objects = [obj for obj in bpy.data.objects if obj not in before]
    if not new_objects:
        raise RuntimeError(f"Source model contains no importable objects: {path}")
    root = bpy.data.objects.new(f"{name}_ROOT", None)
    bpy.context.scene.collection.objects.link(root)
    for obj in new_objects:
        if obj.parent is None:
            obj.parent = root
    loc = spec.get("position") or [0.0, 0.0, 0.0]
    rot = spec.get("rotationDeg") or [0.0, 0.0, 0.0]
    scale = spec.get("scale") or [1.0, 1.0, 1.0]
    loc_values = [float(loc[0]), float(loc[1]), float(loc[2])]
    if snap_grid:
        loc_values = [snap_axis(value, snap_grid) for value in loc_values]
    root.location = Vector(loc_values)
    root.rotation_euler = (math.radians(float(rot[0])), math.radians(float(rot[1])), math.radians(float(rot[2])))
    root.scale = (float(scale[0]), float(scale[1]), float(scale[2]))
    return root, new_objects

def bbox_for(objects):
    meshes = [obj for obj in objects if obj.type == 'MESH' and obj.data is not None]
    if not meshes:
        raise RuntimeError("Assembly produced no mesh objects.")
    corners = []
    for obj in meshes:
        for corner in obj.bound_box:
            corners.append(obj.matrix_world @ Vector(corner))
    bmin = [min(v.x for v in corners), min(v.y for v in corners), min(v.z for v in corners)]
    bmax = [max(v.x for v in corners), max(v.y for v in corners), max(v.z for v in corners)]
    return bmin, bmax, meshes

def setup_preview(objects, preview_path):
    bmin, bmax, _ = bbox_for(objects)
    center = Vector(((bmin[0] + bmax[0]) * 0.5, (bmin[1] + bmax[1]) * 0.5, (bmin[2] + bmax[2]) * 0.5))
    diag = max((Vector(bmax) - Vector(bmin)).length, 0.5)
    scene = bpy.context.scene
    world = bpy.data.worlds.new("ApeiformAssemblyWorld")
    scene.world = world
    world.use_nodes = True
    bg = world.node_tree.nodes.get("Background")
    if bg is not None:
        bg.inputs["Color"].default_value = (0.06, 0.065, 0.08, 1.0)
        bg.inputs["Strength"].default_value = 0.8
    def add_light(name, loc, energy, color, size):
        data = bpy.data.lights.new(name=name, type='AREA')
        data.energy = energy
        data.color = color
        data.size = size
        obj = bpy.data.objects.new(name=name, object_data=data)
        scene.collection.objects.link(obj)
        obj.location = loc
        obj.rotation_euler = (center - obj.location).to_track_quat('-Z', 'Y').to_euler()
        return obj
    lights = [
        add_light("KeyLight", center + Vector((diag * 1.4, -diag * 1.6, diag * 1.4)), 240.0 * diag, (1.0, 0.96, 0.92), diag * 0.8),
        add_light("FillLight", center + Vector((-diag * 1.5, -diag * 1.0, diag * 0.8)), 90.0 * diag, (0.78, 0.86, 1.0), diag),
        add_light("RimLight", center + Vector((-diag * 0.6, diag * 1.6, diag * 1.1)), 120.0 * diag, (0.85, 0.92, 1.0), diag * 0.6),
    ]
    bpy.ops.mesh.primitive_plane_add(size=diag * 6.0, location=(center.x, center.y, bmin[2] - 0.002))
    ground = bpy.context.active_object
    ground.name = "_ApeiformAssemblyGround"
    ground_mat = bpy.data.materials.new("_ApeiformAssemblyGroundMat")
    ground_mat.use_nodes = True
    ground_bsdf = ground_mat.node_tree.nodes.get("Principled BSDF")
    if ground_bsdf is not None:
        ground_bsdf.inputs["Base Color"].default_value = (0.09, 0.10, 0.12, 1.0)
        ground_bsdf.inputs["Roughness"].default_value = 0.85
    ground.data.materials.append(ground_mat)
    camera_data = bpy.data.cameras.new("AssemblyPreviewCamera")
    camera_data.lens = 42.0
    camera = bpy.data.objects.new("AssemblyPreviewCamera", camera_data)
    scene.collection.objects.link(camera)
    dist = diag * 1.45
    camera.location = center + Vector((dist * 0.72, -dist * 0.92, dist * 0.48))
    camera.rotation_euler = (center - camera.location).to_track_quat('-Z', 'Y').to_euler()
    scene.camera = camera
    scene.render.resolution_x = 640
    scene.render.resolution_y = 480
    scene.render.resolution_percentage = 100
    scene.render.image_settings.file_format = 'PNG'
    scene.render.filepath = preview_path
    try:
        scene.render.engine = 'BLENDER_EEVEE'
        bpy.ops.render.render(write_still=True)
    except Exception:
        scene.render.engine = 'BLENDER_WORKBENCH'
        bpy.ops.render.render(write_still=True)
    for helper in [*lights, ground, camera]:
        bpy.data.objects.remove(helper, do_unlink=True)

def main():
    cfg = read_config()
    clear_scene()
    grid_unit = float(cfg.get("gridUnitMeters") or 0.25)
    snap_grid = float(grid_unit) if cfg.get("snapToGrid", True) else 0.0
    all_objects = []
    source_roots = []
    for spec in cfg.get("sources") or []:
        root, objects = import_source(spec, snap_grid)
        source_roots.append(root)
        all_objects.extend(objects)
    if not all_objects:
        raise RuntimeError("At least one source model is required.")
    bpy.context.view_layer.update()
    if cfg.get("alignToGround", True):
        initial_min, _, _ = bbox_for(all_objects)
        ground_shift = -initial_min[2]
        if abs(ground_shift) > 1e-6:
            for root in source_roots:
                root.location.z += ground_shift
            bpy.context.view_layer.update()
    bmin, bmax, meshes = bbox_for(all_objects)
    measured = [round(bmax[i] - bmin[i], 5) for i in range(3)]
    tri_count = 0
    for obj in meshes:
        obj.data.calc_loop_triangles()
        tri_count += len(obj.data.loop_triangles)
    export_path = cfg["exportPath"]
    blend_path = cfg["blendPath"]
    preview_path = cfg.get("previewPath")
    export_format = str(cfg.get("exportFormat") or "glb").lower()
    os.makedirs(os.path.dirname(export_path), exist_ok=True)
    os.makedirs(os.path.dirname(blend_path), exist_ok=True)
    bpy.ops.object.select_all(action='DESELECT')
    for obj in all_objects + source_roots:
        obj.select_set(True)
    bpy.context.view_layer.objects.active = meshes[0]
    if export_format == "fbx":
        bpy.ops.export_scene.fbx(filepath=export_path, use_selection=True, apply_unit_scale=True)
    else:
        bpy.ops.export_scene.gltf(filepath=export_path, export_format='GLB', use_selection=True, export_materials='EXPORT')
    preview_written = False
    if preview_path:
        os.makedirs(os.path.dirname(preview_path), exist_ok=True)
        setup_preview(all_objects, preview_path)
        preview_written = os.path.exists(preview_path) and os.path.getsize(preview_path) > 0
    try:
        bpy.ops.file.pack_all()
    except Exception:
        pass
    bpy.ops.wm.save_as_mainfile(filepath=blend_path)
    print(MARKER + json.dumps({
        "ok": True,
        "taskId": str(cfg.get("taskId") or ""),
        "sourceCount": len(source_roots),
        "objectCount": len(all_objects),
        "meshCount": len(meshes),
        "triangleCount": tri_count,
        "measuredLength": measured[0],
        "measuredWidth": measured[1],
        "measuredHeight": measured[2],
        "snapToGrid": bool(snap_grid),
        "gridUnitMeters": grid_unit,
        "alignToGround": bool(cfg.get("alignToGround", True)),
        "previewWritten": preview_written,
        "previewSha256": file_sha256(preview_path) if preview_written else None,
        "exportExists": os.path.exists(export_path),
        "exportSha256": file_sha256(export_path),
        "blendExists": os.path.exists(blend_path),
        "blendSha256": file_sha256(blend_path),
    }, ensure_ascii=False))

if __name__ == "__main__":
    main()
""";

    public const string MaterialBindScript = """
import bpy
import hashlib
import json
import math
import os
import sys
from mathutils import Vector

MARKER = "__APEIFORM_BLENDER_JSON__"

def file_sha256(path):
    if not path or not os.path.exists(path):
        return None
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        for chunk in iter(lambda: fh.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()

def read_config():
    argv = sys.argv
    idx = argv.index("--")
    with open(argv[idx + 1], "r", encoding="utf-8") as fh:
        return json.load(fh)

def clear_scene():
    bpy.ops.wm.read_factory_settings(use_empty=True)
    scene = bpy.context.scene
    scene.unit_settings.system = 'METRIC'
    scene.unit_settings.scale_length = 1.0

def import_model(path):
    before = set(bpy.data.objects)
    ext = os.path.splitext(path)[1].lower()
    if ext in (".glb", ".gltf"):
        bpy.ops.import_scene.gltf(filepath=path)
    elif ext == ".fbx":
        bpy.ops.import_scene.fbx(filepath=path)
    else:
        raise RuntimeError(f"Unsupported source model format: {ext}")
    objects = [obj for obj in bpy.data.objects if obj not in before]
    meshes = [obj for obj in objects if obj.type == 'MESH' and obj.data is not None]
    if not meshes:
        raise RuntimeError("Source model contains no mesh objects.")
    return objects, meshes

def load_texture(path, colorspace):
    image = bpy.data.images.load(path, check_existing=True)
    image.colorspace_settings.name = colorspace
    return image

def build_material(textures, material_name):
    material = bpy.data.materials.new(material_name or "M_Apeiform_PBR")
    material.use_nodes = True
    nodes = material.node_tree.nodes
    links = material.node_tree.links
    bound = []
    bsdf = nodes.get("Principled BSDF")
    if bsdf is None:
        bsdf = nodes.new("ShaderNodeBsdfPrincipled")
        output = nodes.get("Material Output") or nodes.new("ShaderNodeOutputMaterial")
        links.new(bsdf.outputs["BSDF"], output.inputs["Surface"])
    if textures.get("baseColor"):
        node = nodes.new("ShaderNodeTexImage")
        node.name = "Apeiform_BaseColor"
        node.label = "BaseColor"
        node.image = load_texture(textures["baseColor"], "sRGB")
        node.image.name = "Apeiform_BaseColor"
        links.new(node.outputs["Color"], bsdf.inputs["Base Color"])
        bound.append("baseColor")
    if textures.get("roughness"):
        node = nodes.new("ShaderNodeTexImage")
        node.name = "Apeiform_Roughness"
        node.label = "Roughness"
        node.image = load_texture(textures["roughness"], "Non-Color")
        node.image.name = "Apeiform_Roughness"
        links.new(node.outputs["Color"], bsdf.inputs["Roughness"])
        bound.append("roughness")
    if textures.get("normal"):
        node = nodes.new("ShaderNodeTexImage")
        node.name = "Apeiform_Normal"
        node.label = "Normal"
        node.image = load_texture(textures["normal"], "Non-Color")
        node.image.name = "Apeiform_Normal"
        normal = nodes.new("ShaderNodeNormalMap")
        normal.name = "Apeiform_NormalMap"
        links.new(node.outputs["Color"], normal.inputs["Color"])
        links.new(normal.outputs["Normal"], bsdf.inputs["Normal"])
        bound.append("normal")
    return material, bound

def bbox_for(objects):
    meshes = [obj for obj in objects if obj.type == 'MESH' and obj.data is not None]
    corners = []
    for obj in meshes:
        for corner in obj.bound_box:
            corners.append(obj.matrix_world @ Vector(corner))
    bmin = [min(v.x for v in corners), min(v.y for v in corners), min(v.z for v in corners)]
    bmax = [max(v.x for v in corners), max(v.y for v in corners), max(v.z for v in corners)]
    return bmin, bmax, meshes

def setup_preview(objects, preview_path):
    bmin, bmax, _ = bbox_for(objects)
    center = Vector(((bmin[0] + bmax[0]) * 0.5, (bmin[1] + bmax[1]) * 0.5, (bmin[2] + bmax[2]) * 0.5))
    diag = max((Vector(bmax) - Vector(bmin)).length, 0.5)
    scene = bpy.context.scene
    world = bpy.data.worlds.new("ApeiformMaterialWorld")
    scene.world = world
    world.use_nodes = True
    bg = world.node_tree.nodes.get("Background")
    if bg is not None:
        bg.inputs["Color"].default_value = (0.06, 0.065, 0.08, 1.0)
        bg.inputs["Strength"].default_value = 0.8
    def add_light(name, loc, energy, color, size):
        data = bpy.data.lights.new(name=name, type='AREA')
        data.energy = energy
        data.color = color
        data.size = size
        obj = bpy.data.objects.new(name=name, object_data=data)
        scene.collection.objects.link(obj)
        obj.location = loc
        obj.rotation_euler = (center - obj.location).to_track_quat('-Z', 'Y').to_euler()
        return obj
    lights = [
        add_light("KeyLight", center + Vector((diag * 1.4, -diag * 1.6, diag * 1.4)), 240.0 * diag, (1.0, 0.96, 0.92), diag * 0.8),
        add_light("FillLight", center + Vector((-diag * 1.5, -diag * 1.0, diag * 0.8)), 90.0 * diag, (0.78, 0.86, 1.0), diag),
        add_light("RimLight", center + Vector((-diag * 0.6, diag * 1.6, diag * 1.1)), 120.0 * diag, (0.85, 0.92, 1.0), diag * 0.6),
    ]
    bpy.ops.mesh.primitive_plane_add(size=diag * 6.0, location=(center.x, center.y, bmin[2] - 0.002))
    ground = bpy.context.active_object
    ground.name = "_ApeiformMaterialGround"
    ground_mat = bpy.data.materials.new("_ApeiformMaterialGroundMat")
    ground_mat.use_nodes = True
    ground_bsdf = ground_mat.node_tree.nodes.get("Principled BSDF")
    if ground_bsdf is not None:
        ground_bsdf.inputs["Base Color"].default_value = (0.09, 0.10, 0.12, 1.0)
        ground_bsdf.inputs["Roughness"].default_value = 0.85
    ground.data.materials.append(ground_mat)
    camera_data = bpy.data.cameras.new("MaterialPreviewCamera")
    camera_data.lens = 42.0
    camera = bpy.data.objects.new("MaterialPreviewCamera", camera_data)
    scene.collection.objects.link(camera)
    dist = diag * 1.45
    camera.location = center + Vector((dist * 0.72, -dist * 0.92, dist * 0.48))
    camera.rotation_euler = (center - camera.location).to_track_quat('-Z', 'Y').to_euler()
    scene.camera = camera
    scene.render.resolution_x = 640
    scene.render.resolution_y = 480
    scene.render.resolution_percentage = 100
    scene.render.image_settings.file_format = 'PNG'
    scene.render.filepath = preview_path
    try:
        scene.render.engine = 'BLENDER_EEVEE'
        bpy.ops.render.render(write_still=True)
    except Exception:
        scene.render.engine = 'BLENDER_WORKBENCH'
        bpy.ops.render.render(write_still=True)
    for helper in [*lights, ground, camera]:
        bpy.data.objects.remove(helper, do_unlink=True)

def main():
    cfg = read_config()
    clear_scene()
    objects, meshes = import_model(cfg["modelPath"])
    textures = cfg.get("textures") or {}
    if not textures:
        raise RuntimeError("At least one material texture is required.")
    material, bound_textures = build_material(textures, cfg.get("materialName") or "M_Apeiform_PBR")
    missing_bindings = sorted(set(textures.keys()) - set(bound_textures))
    if missing_bindings:
        raise RuntimeError("Material texture binding failed: " + ", ".join(missing_bindings))
    for obj in meshes:
        obj.data.materials.clear()
        obj.data.materials.append(material)
        for polygon in obj.data.polygons:
            polygon.material_index = 0
    bpy.context.view_layer.update()
    bmin, bmax, _ = bbox_for(objects)
    measured = [round(bmax[i] - bmin[i], 5) for i in range(3)]
    tri_count = 0
    for obj in meshes:
        obj.data.calc_loop_triangles()
        tri_count += len(obj.data.loop_triangles)
    export_path = cfg["exportPath"]
    blend_path = cfg["blendPath"]
    preview_path = cfg.get("previewPath")
    export_format = str(cfg.get("exportFormat") or "glb").lower()
    os.makedirs(os.path.dirname(export_path), exist_ok=True)
    os.makedirs(os.path.dirname(blend_path), exist_ok=True)
    bpy.ops.object.select_all(action='DESELECT')
    for obj in objects:
        obj.select_set(True)
    bpy.context.view_layer.objects.active = meshes[0]
    if export_format == "fbx":
        bpy.ops.export_scene.fbx(filepath=export_path, use_selection=True, apply_unit_scale=True)
    else:
        bpy.ops.export_scene.gltf(filepath=export_path, export_format='GLB', use_selection=True, export_materials='EXPORT')
    preview_written = False
    if preview_path:
        os.makedirs(os.path.dirname(preview_path), exist_ok=True)
        setup_preview(objects, preview_path)
        preview_written = os.path.exists(preview_path) and os.path.getsize(preview_path) > 0
    try:
        bpy.ops.file.pack_all()
    except Exception:
        pass
    bpy.ops.wm.save_as_mainfile(filepath=blend_path)
    print(MARKER + json.dumps({
        "ok": True,
        "taskId": str(cfg.get("taskId") or ""),
        "meshCount": len(meshes),
        "triangleCount": tri_count,
        "materialName": material.name,
        "textureKinds": sorted(textures.keys()),
        "boundTextureKinds": sorted(bound_textures),
        "measuredLength": measured[0],
        "measuredWidth": measured[1],
        "measuredHeight": measured[2],
        "previewWritten": preview_written,
        "previewSha256": file_sha256(preview_path) if preview_written else None,
        "exportExists": os.path.exists(export_path),
        "exportSha256": file_sha256(export_path),
        "blendExists": os.path.exists(blend_path),
        "blendSha256": file_sha256(blend_path),
    }, ensure_ascii=False))

if __name__ == "__main__":
    main()
""";

    public const string AcceptanceExportScript = """
import bpy
import hashlib
import json
import os
import sys
from mathutils import Vector

MARKER = "__APEIFORM_BLENDER_JSON__"

def file_sha256(path):
    if not path or not os.path.exists(path):
        return None
    h = hashlib.sha256()
    with open(path, "rb") as fh:
        for chunk in iter(lambda: fh.read(65536), b""):
            h.update(chunk)
    return h.hexdigest()

def read_config():
    argv = sys.argv
    idx = argv.index("--")
    with open(argv[idx + 1], "r", encoding="utf-8") as fh:
        return json.load(fh)

def clear_scene():
    bpy.ops.wm.read_factory_settings(use_empty=True)
    scene = bpy.context.scene
    scene.unit_settings.system = 'METRIC'
    scene.unit_settings.scale_length = 1.0

def import_model(path):
    before = set(bpy.data.objects)
    ext = os.path.splitext(path)[1].lower()
    if ext in (".glb", ".gltf"):
        bpy.ops.import_scene.gltf(filepath=path)
    elif ext == ".fbx":
        bpy.ops.import_scene.fbx(filepath=path)
    else:
        raise RuntimeError(f"Unsupported source model format: {ext}")
    objects = [obj for obj in bpy.data.objects if obj not in before]
    meshes = [obj for obj in objects if obj.type == 'MESH' and obj.data is not None]
    if not meshes:
        raise RuntimeError("Source model contains no mesh objects.")
    return objects, meshes

def bbox_for(objects):
    meshes = [obj for obj in objects if obj.type == 'MESH' and obj.data is not None]
    corners = []
    for obj in meshes:
        for corner in obj.bound_box:
            corners.append(obj.matrix_world @ Vector(corner))
    bmin = [min(v.x for v in corners), min(v.y for v in corners), min(v.z for v in corners)]
    bmax = [max(v.x for v in corners), max(v.y for v in corners), max(v.z for v in corners)]
    return bmin, bmax, meshes

def setup_preview(objects, preview_path):
    bmin, bmax, _ = bbox_for(objects)
    center = Vector(((bmin[0] + bmax[0]) * 0.5, (bmin[1] + bmax[1]) * 0.5, (bmin[2] + bmax[2]) * 0.5))
    diag = max((Vector(bmax) - Vector(bmin)).length, 0.5)
    scene = bpy.context.scene
    world = bpy.data.worlds.new("ApeiformAcceptanceWorld")
    scene.world = world
    world.use_nodes = True
    bg = world.node_tree.nodes.get("Background")
    if bg is not None:
        bg.inputs["Color"].default_value = (0.055, 0.06, 0.075, 1.0)
        bg.inputs["Strength"].default_value = 0.85
    def add_light(name, loc, energy, color, size):
        data = bpy.data.lights.new(name=name, type='AREA')
        data.energy = energy
        data.color = color
        data.size = size
        obj = bpy.data.objects.new(name=name, object_data=data)
        scene.collection.objects.link(obj)
        obj.location = loc
        obj.rotation_euler = (center - obj.location).to_track_quat('-Z', 'Y').to_euler()
        return obj
    lights = [
        add_light("AcceptanceKey", center + Vector((diag * 1.45, -diag * 1.55, diag * 1.35)), 250.0 * diag, (1.0, 0.96, 0.92), diag * 0.8),
        add_light("AcceptanceFill", center + Vector((-diag * 1.5, -diag * 1.0, diag * 0.8)), 95.0 * diag, (0.78, 0.86, 1.0), diag),
        add_light("AcceptanceRim", center + Vector((-diag * 0.5, diag * 1.6, diag * 1.1)), 130.0 * diag, (0.85, 0.92, 1.0), diag * 0.65),
    ]
    bpy.ops.mesh.primitive_plane_add(size=diag * 6.0, location=(center.x, center.y, bmin[2] - 0.002))
    ground = bpy.context.active_object
    ground.name = "_ApeiformAcceptanceGround"
    ground_mat = bpy.data.materials.new("_ApeiformAcceptanceGroundMat")
    ground_mat.use_nodes = True
    ground_bsdf = ground_mat.node_tree.nodes.get("Principled BSDF")
    if ground_bsdf is not None:
        ground_bsdf.inputs["Base Color"].default_value = (0.09, 0.10, 0.12, 1.0)
        ground_bsdf.inputs["Roughness"].default_value = 0.85
    ground.data.materials.append(ground_mat)
    camera_data = bpy.data.cameras.new("AcceptancePreviewCamera")
    camera_data.lens = 45.0
    camera = bpy.data.objects.new("AcceptancePreviewCamera", camera_data)
    scene.collection.objects.link(camera)
    dist = diag * 1.55
    camera.location = center + Vector((dist * 0.72, -dist * 0.92, dist * 0.48))
    camera.rotation_euler = (center - camera.location).to_track_quat('-Z', 'Y').to_euler()
    scene.camera = camera
    scene.render.resolution_x = 960
    scene.render.resolution_y = 720
    scene.render.resolution_percentage = 100
    scene.render.image_settings.file_format = 'PNG'
    scene.render.filepath = preview_path
    try:
        scene.render.engine = 'BLENDER_EEVEE'
        bpy.ops.render.render(write_still=True)
    except Exception:
        scene.render.engine = 'BLENDER_WORKBENCH'
        bpy.ops.render.render(write_still=True)
    for helper in [*lights, ground, camera]:
        bpy.data.objects.remove(helper, do_unlink=True)

def main():
    cfg = read_config()
    clear_scene()
    objects, meshes = import_model(cfg["modelPath"])
    scene = bpy.context.scene
    collection = bpy.data.collections.new("Apeiform_Acceptance")
    scene.collection.children.link(collection)
    for obj in objects:
        if collection not in obj.users_collection:
            collection.objects.link(obj)
    bpy.context.view_layer.update()
    bmin, bmax, _ = bbox_for(objects)
    measured = [round(bmax[i] - bmin[i], 5) for i in range(3)]
    tri_count = 0
    materials = []
    for obj in meshes:
        obj.data.calc_loop_triangles()
        tri_count += len(obj.data.loop_triangles)
        materials.extend(mat.name for mat in obj.data.materials if mat is not None)

    glb_path = cfg["glbPath"]
    fbx_path = cfg["fbxPath"]
    blend_path = cfg["blendPath"]
    preview_path = cfg.get("previewPath")
    for target in (glb_path, fbx_path, blend_path, preview_path):
        if target:
            os.makedirs(os.path.dirname(target), exist_ok=True)
    bpy.ops.object.select_all(action='DESELECT')
    for obj in objects:
        obj.select_set(True)
    bpy.context.view_layer.objects.active = meshes[0]
    bpy.ops.export_scene.gltf(filepath=glb_path, export_format='GLB', use_selection=True, export_materials='EXPORT')
    bpy.ops.export_scene.fbx(filepath=fbx_path, use_selection=True, apply_unit_scale=True)
    preview_written = False
    if preview_path:
        setup_preview(objects, preview_path)
        preview_written = os.path.exists(preview_path) and os.path.getsize(preview_path) > 0
    try:
        bpy.ops.file.pack_all()
    except Exception:
        pass
    bpy.ops.wm.save_as_mainfile(filepath=blend_path)
    print(MARKER + json.dumps({
        "ok": True,
        "taskId": str(cfg.get("taskId") or ""),
        "meshCount": len(meshes),
        "objectCount": len(objects),
        "triangleCount": tri_count,
        "materialNames": sorted(set(materials)),
        "collectionNames": [collection.name],
        "measuredLength": measured[0],
        "measuredWidth": measured[1],
        "measuredHeight": measured[2],
        "glbPath": glb_path,
        "fbxPath": fbx_path,
        "blendPath": blend_path,
        "previewPath": preview_path,
        "glbSha256": file_sha256(glb_path),
        "fbxSha256": file_sha256(fbx_path),
        "blendSha256": file_sha256(blend_path),
        "previewWritten": preview_written,
        "previewSha256": file_sha256(preview_path) if preview_written else None,
    }, ensure_ascii=False))

if __name__ == "__main__":
    main()
""";

    public const string ControlledPythonRunnerScript = """
import bpy
import io
import json
import sys
import traceback
from contextlib import redirect_stdout

MARKER = "__APEIFORM_BLENDER_JSON__"

def main():
    argv = sys.argv
    idx = argv.index("--")
    with open(argv[idx + 1], "r", encoding="utf-8") as fh:
        cfg = json.load(fh)
    code = cfg["code"]
    save_path = cfg.get("savePath")
    buf = io.StringIO()
    ns = {"bpy": bpy, "result": {}}
    try:
        with redirect_stdout(buf):
            exec(code, ns, ns)
        if save_path:
            bpy.ops.wm.save_as_mainfile(filepath=save_path)
        res = ns.get("result")
        out = {
            "ok": True,
            "result": res if isinstance(res, (dict, list, str, int, float, bool, type(None))) else repr(res),
            "stdout": buf.getvalue()[:8000],
        }
    except Exception as ex:
        out = {
            "ok": False,
            "error": str(ex),
            "traceback": traceback.format_exc()[:4000],
            "stdout": buf.getvalue()[:8000],
        }
    print(MARKER + json.dumps(out, ensure_ascii=False, default=str))

if __name__ == "__main__":
    main()
""";
}
