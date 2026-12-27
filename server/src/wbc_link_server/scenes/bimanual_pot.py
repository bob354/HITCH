"""Bimanual cooking-pot transfer scene (``bimanual_pot``):
A wide, heavy (1.35 kg, 22 cm diameter) hollow two-handled Dutch-oven cooking pot rests on a source table
in front of the Unitree G1 humanoid and must be carried with BOTH hands onto a round trivet mat on a second table."""

from __future__ import annotations

import math
from itertools import product

import mujoco
import numpy as np

from wbc_link_server.scenes import household, household_materials
from wbc_link_server.scenes.geometry import box

KIND = "bimanual_pot"

# Pot geometry constants (metres & kg)
POT_RADIUS = 0.110       # 22 cm outer diameter -> too wide for a single Dex3 hand span (~10 cm)
POT_HEIGHT = 0.150       # 15 cm tall
POT_WALL = 0.013         # 1.3 cm wall thickness
POT_BASE_THICK = 0.018   # 1.8 cm heavy bottom base
POT_SEGMENTS = 20        # convex box segments forming the hollow cylindrical wall
POT_MASS = 1.35          # 1.35 kg total mass

# Visual colors (Le Creuset crimson enamel body, dark cast-iron interior, brushed steel rim, matte black handles)
COLOR_BODY = [0.80, 0.19, 0.13, 1.0]
COLOR_INNER = [0.15, 0.16, 0.19, 1.0]
COLOR_RIM = [0.84, 0.86, 0.89, 1.0]
COLOR_HANDLE = [0.14, 0.15, 0.17, 1.0]
COLOR_TRIVET = [0.95, 0.78, 0.12, 1.0]  # bright yellow heat-resistant round trivet mat on destination table


def _rotation(yaw: float) -> np.ndarray:
    c, s = math.cos(yaw), math.sin(yaw)
    return np.array([[c, -s], [s, c]])


def make_scene(seed: int = 0) -> dict:
    """Create scene specification for ``bimanual_pot`` compatible with ``sim_bridge`` and ``scenes.success``."""
    rng = np.random.default_rng([seed, 2026])

    # Source table straight ahead of the robot
    src_height = float(rng.uniform(0.70, 0.74))
    src_half = [0.33, 0.44]  # 0.66 m deep x 0.88 m wide rectangular table
    source = {
        "id": "source",
        "kind": "table",
        "center": [0.82, float(rng.uniform(-0.04, 0.04))],
        "yaw": float(rng.uniform(-0.05, 0.05)),
        "half_xy": src_half,
        "height": src_height,
        "board": 0.045,
        "surfaces": [
            {
                "id": "source_0",
                "geom": "source_support_0",
                "shape": "box",
                "height": src_height,
                "half_xy": src_half,
                "radius": None,
            }
        ],
    }

    # Destination table on the left (or right for odd seeds if desired; keep left by default, alternate slightly)
    side = 1.0 if (seed % 2 == 0) else -1.0
    side_word = "left" if side > 0 else "right"
    dst_height = float(rng.uniform(0.70, 0.74))
    dst_radius = 0.46
    # Place destination table at ~80 deg to the side with a comfortable ~0.78 m turning aisle
    dst_center = [
        0.22 + float(rng.uniform(-0.05, 0.05)),
        side * (1.18 + float(rng.uniform(-0.04, 0.05))),
    ]
    dst_yaw = float(side * (math.pi / 2) + rng.uniform(-0.08, 0.08))
    destination = {
        "id": "destination",
        "kind": "round_table",
        "center": dst_center,
        "yaw": dst_yaw,
        "half_xy": [dst_radius, dst_radius],
        "height": dst_height,
        "board": 0.045,
        "surfaces": [
            {
                "id": "destination_0",
                "geom": "destination_support_0",
                "shape": "disk",
                "height": dst_height,
                "half_xy": [dst_radius, dst_radius],
                "radius": dst_radius,
            }
        ],
    }

    # Place pot near the front edge of the source table so both arms can reach comfortably after 1 approach step
    pot_local_xy = np.array([-src_half[0] + 0.19, 0.0])
    pot_xy = np.asarray(source["center"]) + _rotation(source["yaw"]) @ pot_local_xy
    pot_z = src_height + POT_HEIGHT / 2.0 + 0.002

    # Placeholder item_0 dict for model_spec (its center reference geom ``item_0_geom`` is used by scenes.success);
    # the full composite hollow pot geoms & handles are attached to ``item_0`` in ``build()``.
    pot_obj = {
        "name": "item_0",
        "type": "cylinder",
        "pos": [float(pot_xy[0]), float(pot_xy[1]), float(pot_z)],
        "size": [0.02, 0.005],
        "mass": 0.05,
        "dynamic": True,
        "visual_only": True,
        "rgba": [0.15, 0.16, 0.19, 0.0],
        "yaw": float(source["yaw"]),
    }

    # Large round trivet mat on the front-center of the destination round table
    trivet_radius = 0.165  # 33 cm trivet mat -> generous target for a 22 cm pot
    trivet_thick = 0.005
    trivet_local_xy = np.array([-dst_radius + 0.24, 0.0])
    trivet_xy = np.asarray(destination["center"]) + _rotation(destination["yaw"]) @ trivet_local_xy
    fixture = {
        "name": "destination_fixture",
        "pos": [float(trivet_xy[0]), float(trivet_xy[1]), float(dst_height)],
        "yaw": float(destination["yaw"]),
        "geoms": [
            {
                "name": "destination_top",
                "type": "cylinder",
                "pos": [0.0, 0.0, trivet_thick / 2.0],
                "size": [trivet_radius, trivet_thick / 2.0],
                "rgba": COLOR_TRIVET,
            }
        ],
    }

    instruction = (
        f"Using both hands together, pick up the red two-handled cooking pot from the rectangular table in front of "
        f"you, carry it over to the round table on your {side_word}, and place it upright onto the yellow round mat. "
        f"Then let go with both hands and make sure the pot stays there."
    )

    materials = household_materials.sample(seed + 14)
    return {
        "kind": KIND,
        "seed": seed,
        "objects": [pot_obj],
        "furniture": [source, destination],
        "fixtures": [fixture],
        "appearance": {"materials": materials},
        "settle_seconds": 0.4,
        "initial_offset": {"heading_deg": 0.0},
        "task": {"instruction": instruction},
        "task_spec": {
            "goal": "place",
            "item": "item_0",
            "item_family": "pot",
            "item_height": POT_HEIGHT,
            "destination": {
                "type": "disk",
                "radius": trivet_radius,
                "floor_z": trivet_thick,
                "centre": [float(trivet_xy[0]), float(trivet_xy[1])],
                "yaw": float(destination["yaw"]),
                "base_z": float(dst_height),
                "on": "destination",
            },
            "destination_hint_deg": int(side * 90),
        },
    }


def _attach_cooking_pot_geoms(spec: mujoco.MjSpec) -> None:
    """Populate ``body('item_0')`` with a physically realistic hollow cooking pot + rim + left/right loop handles."""
    pot_body = spec.body("item_0")
    half_h = POT_HEIGHT / 2.0
    r_mid = POT_RADIUS - POT_WALL / 2.0

    # 1) Heavy induction base disc (lowers CoM for upright stability; total mass ~1.35 kg)
    base_g = pot_body.add_geom(
        name="pot_base",
        type=mujoco.mjtGeom.mjGEOM_CYLINDER,
        pos=[0.0, 0.0, -half_h + POT_BASE_THICK / 2.0],
        size=[POT_RADIUS - 0.002, POT_BASE_THICK / 2.0, 0.0],
        rgba=COLOR_BODY,
        mass=0.55,
    )
    base_g.friction = [1.0, 0.01, 0.001]
    base_g.condim = 4

    # Dark inner cooking floor (visual contrast looking inside the open pot)
    inner_g = pot_body.add_geom(
        name="pot_inner_floor",
        type=mujoco.mjtGeom.mjGEOM_CYLINDER,
        pos=[0.0, 0.0, -half_h + POT_BASE_THICK + 0.001],
        size=[POT_RADIUS - POT_WALL - 0.001, 0.001, 0.0],
        rgba=COLOR_INNER,
        mass=0.0,
    )
    inner_g.contype = 0
    inner_g.conaffinity = 0

    # 2) Hollow cylindrical pot wall (20 convex box segments) + dark inner lining + brushed steel top rim
    chord = 2.0 * r_mid * math.tan(math.pi / POT_SEGMENTS) + 0.002
    wall_h = POT_HEIGHT - POT_BASE_THICK
    wall_z = -half_h + POT_BASE_THICK + wall_h / 2.0
    seg_mass = 0.64 / POT_SEGMENTS

    for i in range(POT_SEGMENTS):
        angle = 2.0 * math.pi * i / POT_SEGMENTS
        ca, sa = math.cos(angle), math.sin(angle)
        quat = [math.cos(angle / 2.0), 0.0, 0.0, math.sin(angle / 2.0)]

        wg = pot_body.add_geom(
            name=f"pot_wall_{i}",
            type=mujoco.mjtGeom.mjGEOM_BOX,
            pos=[r_mid * ca, r_mid * sa, wall_z],
            quat=quat,
            size=[POT_WALL / 2.0, chord / 2.0, wall_h / 2.0],
            rgba=COLOR_BODY,
            mass=seg_mass,
        )
        wg.friction = [1.15, 0.015, 0.002]
        wg.condim = 4

        # Inner dark enamel lining (visual only)
        r_in = POT_RADIUS - POT_WALL - 0.0015
        ig = pot_body.add_geom(
            name=f"pot_lining_{i}",
            type=mujoco.mjtGeom.mjGEOM_BOX,
            pos=[r_in * ca, r_in * sa, wall_z],
            quat=quat,
            size=[0.0015, (chord * 0.90) / 2.0, (wall_h - 0.008) / 2.0],
            rgba=COLOR_INNER,
            mass=0.0,
        )
        ig.contype = 0
        ig.conaffinity = 0

        # Brushed stainless-steel top lip rim (offset +1.5 mm above wall top to prevent coplanar Z-fighting)
        rg = pot_body.add_geom(
            name=f"pot_rim_{i}",
            type=mujoco.mjtGeom.mjGEOM_BOX,
            pos=[(r_mid + 0.001) * ca, (r_mid + 0.001) * sa, half_h - 0.0025],
            quat=quat,
            size=[(POT_WALL + 0.005) / 2.0, (chord + 0.002) / 2.0, 0.004],
            rgba=COLOR_RIM,
            mass=0.003,
        )
        rg.friction = [1.15, 0.015, 0.002]
        rg.condim = 4

    # 3) Two sturdy side U-loop handles along +Y (robot's left hand) and -Y (robot's right hand)
    handle_z = half_h - 0.036  # 3.6 cm below top rim -> catches closed fingers/thumbs cleanly from below
    for side_name, sy in (("left", 1.0), ("right", -1.0)):
        # Two connecting struts from pot wall out to the grip bar
        for strut_idx, sx in enumerate((-0.038, 0.038)):
            sg = pot_body.add_geom(
                name=f"pot_handle_{side_name}_strut_{strut_idx}",
                type=mujoco.mjtGeom.mjGEOM_BOX,
                pos=[sx, sy * (POT_RADIUS + 0.018), handle_z],
                size=[0.009, 0.020, 0.008],
                rgba=COLOR_HANDLE,
                mass=0.015,
            )
            sg.friction = [1.2, 0.015, 0.002]
            sg.condim = 4

        # Outer horizontal grip bar (9.4 cm long, 3.8 cm out from pot wall)
        bg = pot_body.add_geom(
            name=f"pot_handle_{side_name}_bar",
            type=mujoco.mjtGeom.mjGEOM_CAPSULE,
            pos=[0.0, sy * (POT_RADIUS + 0.036), handle_z],
            quat=[math.cos(math.pi / 4.0), 0.0, math.sin(math.pi / 4.0), 0.0],  # capsule aligned along X axis
            size=[0.0095, 0.038, 0.0],
            rgba=COLOR_HANDLE,
            mass=0.025,
        )
        bg.friction = [1.25, 0.015, 0.002]
        bg.condim = 4


def build(layout: dict, xml_path=None) -> mujoco.MjModel:
    """Compile the ``bimanual_pot`` layout into a MuJoCo model (and write ``xml_path`` if given)."""
    from wbc.robot.model import model_spec

    spec = model_spec(layout["objects"])
    for obj in layout["objects"]:
        yaw = obj.get("yaw", 0.0)
        spec.body(obj["name"]).quat = [math.cos(yaw / 2.0), 0.0, 0.0, math.sin(yaw / 2.0)]

    _attach_cooking_pot_geoms(spec)

    for furniture in layout["furniture"]:
        role, kind, yaw = furniture["id"], furniture["kind"], furniture["yaw"]
        body = spec.worldbody.add_body(
            name=role,
            pos=[*furniture["center"], 0.0],
            quat=[math.cos(yaw / 2.0), 0.0, 0.0, math.sin(yaw / 2.0)],
        )
        color = [1.0, 1.0, 1.0, 1.0]
        hx, hy = furniture["half_xy"]
        board = furniture.get("board", household.BOARD_THICKNESS)
        for surface in furniture["surfaces"]:
            center = [0.0, 0.0, surface["height"] - board / 2.0]
            if surface["shape"] == "disk":
                body.add_geom(
                    name=surface["geom"],
                    type=mujoco.mjtGeom.mjGEOM_CYLINDER,
                    pos=center,
                    size=[surface["radius"], board / 2.0, 0.0],
                    rgba=color,
                    friction=[0.7, 0.005, 0.0001],
                )
            else:
                box(body, surface["geom"], center, [hx, hy, board / 2.0], color)
        leg_height = furniture["height"] - board
        leg_half = [max(hx - 0.045, 0.10), max(hy - 0.045, 0.10)]
        if kind == "round_table":
            leg_half = [0.58 * hx, 0.58 * hy]
        for index, (ix, iy) in enumerate(product((-1, 1), repeat=2)):
            box(
                body,
                f"{role}_leg_{index}",
                [ix * leg_half[0], iy * leg_half[1], leg_height / 2.0],
                [0.025, 0.025, leg_height / 2.0],
                [0.27, 0.28, 0.29, 1.0],
            )

    for fixture in layout.get("fixtures", []):
        yaw = fixture.get("yaw", 0.0)
        body = spec.worldbody.add_body(
            name=fixture["name"],
            pos=fixture["pos"],
            quat=[math.cos(yaw / 2.0), 0.0, 0.0, math.sin(yaw / 2.0)],
        )
        for g in fixture["geoms"]:
            geom = body.add_geom(name=g["name"], pos=g["pos"], size=g["size"], rgba=g["rgba"])
            geom.type = mujoco.mjtGeom.mjGEOM_CYLINDER if g["type"] == "cylinder" else mujoco.mjtGeom.mjGEOM_BOX
            if "yaw" in g:
                geom.quat = [math.cos(g["yaw"] / 2.0), 0.0, 0.0, math.sin(g["yaw"] / 2.0)]
            geom.friction = g.get("friction", [0.85, 0.005, 0.0001])
            if g.get("visual_only"):
                geom.contype = geom.conaffinity = 0

    bounds = layout.get("walls") or [[-4.1, 4.1], [-4.1, 4.1]]
    for axis, sign in product((0, 1), (-1, 1)):
        center = [(bounds[0][0] + bounds[0][1]) / 2.0, (bounds[1][0] + bounds[1][1]) / 2.0, 1.4]
        half = [(bounds[0][1] - bounds[0][0]) / 2.0, (bounds[1][1] - bounds[1][0]) / 2.0, 1.4]
        center[axis], half[axis] = bounds[axis][0 if sign < 0 else 1], 0.05
        box(spec.worldbody, f"room_wall_{axis}_{sign}", center, half, household.WALL)

    household_materials.apply(spec, layout)
    model = spec.compile()
    if xml_path is not None:
        xml_path.write_text(spec.to_xml())
    return model
