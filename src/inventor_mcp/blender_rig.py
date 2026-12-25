"""Runs inside Blender (robot_export.make_blend starts it): turn an exported .glb into a rigged .blend,
with one bone per mechanism that can only turn about, or slide along, its own axis.

blender --background --factory-startup --python-exit-code 1 --python blender_rig.py -- in.glb out.blend
"""
import sys
import bpy
from mathutils import Matrix, Vector

src, dst = sys.argv[sys.argv.index("--") + 1:]
bpy.ops.wm.read_factory_settings(use_empty=True)  # no default cube, camera or light
bpy.ops.import_scene.gltf(filepath=src)
view = bpy.context.view_layer
view.update()

joints = [o for o in bpy.context.scene.objects if "joint" in o]
rest = {o: o.matrix_world.copy() for o in joints}


def owner(o):
    o = o.parent
    while o and "joint" not in o:
        o = o.parent
    return o


owners = {o: owner(o) for o in joints}
rig = bpy.data.objects.new("Robot rig", bpy.data.armatures.new("Robot rig"))
bpy.context.scene.collection.objects.link(rig)
rig.show_in_front = True
view.objects.active = rig

bpy.ops.object.mode_set(mode="EDIT")
bones = {}
for o in joints:
    x, y, z = o["joint"]["axis"]  # node-local, glTF axes
    axis = (rest[o].to_quaternion() @ Vector((x, -z, y))).normalized()
    b = rig.data.edit_bones.new(o.name)
    b.head = rest[o].translation
    b.tail = b.head + axis * 0.1  # bone Y = joint axis
    b.use_deform = False
    bones[o] = b.name
for o, parent in owners.items():
    if parent:
        rig.data.edit_bones[bones[o]].parent = rig.data.edit_bones[bones[parent]]
bpy.ops.object.mode_set(mode="OBJECT")

for o in bpy.context.scene.objects:  # moving the rig object moves the whole robot
    if o.parent is None and o is not rig and o not in owners:
        o.parent = rig
for o in joints:
    joint, name = o["joint"], bones[o]
    o.parent, o.parent_type, o.parent_bone = rig, "BONE", name
    bone = rig.data.bones[name]
    # Blender hangs bone children from the tail
    o.matrix_parent_inverse = (bone.matrix_local @ Matrix.Translation((0, bone.length, 0))).inverted()
    o.matrix_basis = rest[o]
    p = rig.pose.bones[name]
    p.rotation_mode = "YXZ"  # default is quaternion; Y first avoids gimbal lock at 90 degrees
    p.lock_scale = (True,) * 3
    slide = joint["type"] == "prismatic"
    p.lock_location = (True, not slide, True)
    p.lock_rotation = (True, slide, True)
    if "min" in joint:
        c = p.constraints.new("LIMIT_LOCATION" if slide else "LIMIT_ROTATION")
        c.owner_space = "LOCAL"
        c.use_transform_limit = True
        if slide:
            c.use_min_y = c.use_max_y = True
        else:
            c.use_limit_y = True
        c.min_y, c.max_y = joint["min"], joint["max"]  # metres or radians from the exported pose

for m in bpy.data.materials:
    m.use_transparency_overlap = False  # clear parts: only the nearest surface, or their triangles show as a grid
for m in bpy.data.materials:  # Inventor's wood is a picture; give it grain in the same colour
    if "wood" in f"{m.get('category', '')} {m.name}".lower():
        nodes, links = m.node_tree.nodes, m.node_tree.links
        base = next(n for n in nodes if n.type == "BSDF_PRINCIPLED").inputs["Base Color"]
        color = tuple(base.default_value)
        coords, stretch, noise, ramp = (nodes.new(f"ShaderNode{k}") for k in ("TexCoord", "Mapping", "TexNoise", "ValToRGB"))
        stretch.inputs["Scale"].default_value = (6, 90, 90)  # long thin streaks along X
        noise.inputs["Detail"].default_value = 4
        ramp.color_ramp.elements[0].position, ramp.color_ramp.elements[1].position = 0.3, 0.65
        ramp.color_ramp.elements[0].color = (*(c * 0.6 for c in color[:3]), 1)
        ramp.color_ramp.elements[1].color = color
        links.new(coords.outputs["Object"], stretch.inputs["Vector"])
        links.new(stretch.outputs["Vector"], noise.inputs["Vector"])
        links.new(noise.outputs["Fac"], ramp.inputs["Fac"])
        links.new(ramp.outputs["Color"], base)

for m in bpy.data.materials:  # faint layer lines
    if m.get("category") == "PETG print":
        nodes, links = m.node_tree.nodes, m.node_tree.links
        coords, wave, bump = (nodes.new(f"ShaderNode{k}") for k in ("TexCoord", "TexWave", "Bump"))
        # shortcut: layers stack along the part's own Z (Y here: the importer turns the axes), not how it was really printed
        wave.bands_direction = "Y"
        wave.inputs["Scale"].default_value = 785  # one line per 0.4 mm; real 0.2 mm layers only shimmer
        bump.inputs["Strength"].default_value = 0.4
        bump.inputs["Distance"].default_value = 0.0001
        links.new(coords.outputs["Object"], wave.inputs["Vector"])
        links.new(wave.outputs["Fac"], bump.inputs["Height"])
        links.new(bump.outputs["Normal"], next(n for n in nodes if n.type == "BSDF_PRINCIPLED").inputs["Normal"])

for o in bpy.context.scene.objects:
    if o.type == "EMPTY":
        o.hide_set(True)
for screen in bpy.data.screens:  # Blender's own view is about 15 m back; a robot would open as a dot
    for area in screen.areas:
        if area.type == "VIEW_3D":
            area.spaces.active.region_3d.view_distance = 2
bpy.ops.wm.save_as_mainfile(filepath=dst, compress=True)
