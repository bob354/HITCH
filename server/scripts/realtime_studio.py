"""Real-time interactive HITCH Web Studio:
Streams live 1st-person (G1 head camera) + 3rd-person (cutaway whole-body MuJoCo) MJPEG video
alongside a real-time Skill Set & Harness Planner visualizer."""

from __future__ import annotations

import argparse
import io
import json
import math
import os
import re
import threading
import time
import traceback
from dataclasses import replace
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from types import SimpleNamespace
from urllib.parse import urlparse

import mujoco
import numpy as np
from PIL import Image, ImageDraw, ImageFont
from scipy.spatial.transform import Rotation

from wbc.agent import loop, prompts
from wbc.agent.backends import Profile, open_backend
from wbc.agent.tools import Tools
from wbc.core import target as targets
from wbc.paths import data_root
from wbc.robot import eye as head
from wbc.session import client
from wbc_link_server.scenes import bimanual_pot, tabletop_pick
from wbc_link_server.sensors.frame_ring import FrameRing
from wbc_link_server.sensors.vr_bridge import VrBridgeServer

PANEL_W, PANEL_H = 640, 400
TOP_H = 38
CANVAS_W = PANEL_W * 2
CANVAS_H = TOP_H + PANEL_H

SKILL_DEFS = [
    {"id": "perceive", "name": "perceive", "label": "Active 3D Perception", "group": "Perception"},
    {"id": "walk", "name": "walk", "label": "Bipedal Locomotion", "group": "Whole-Body"},
    {"id": "height", "name": "height", "label": "Pelvis Height / Crouch", "group": "Whole-Body"},
    {"id": "torso", "name": "torso", "label": "Torso Pitch & Waist Yaw", "group": "Whole-Body"},
    {"id": "right_hand", "name": "hands.right", "label": "Right Arm Mink IK", "group": "Manipulation"},
    {"id": "left_hand", "name": "hands.left", "label": "Left Arm Mink IK", "group": "Manipulation"},
    {"id": "grip", "name": "grip", "label": "Dex3-1 3-Finger Grasp", "group": "Manipulation"},
    {"id": "eye", "name": "eye", "label": "2-Axis Head Gimbal Gaze", "group": "Perception"},
    {"id": "finish", "name": "finish", "label": "Task Finish & Verification", "group": "Lifecycle"},
]


def wrap_angle_deg(a: float) -> float:
    return (a + 180.0) % 360.0 - 180.0


DEICTIC_RE = re.compile(r"\b(?:the\s+)?this\b", re.IGNORECASE)
DEFAULT_GAZE_DEMO_INSTRUCTION = (
    "Take the this from the long counter with one hand; you do not need to put it anywhere"
)


def has_deictic_this(text: str) -> bool:
    return bool(DEICTIC_RE.search(text or ""))


def resolve_deictic_instruction(template: str, label: str) -> str:
    clean = (label or "").strip()
    if not clean or not has_deictic_this(template):
        return template

    def _repl(match: re.Match) -> str:
        phrase = f"the {clean}"
        return phrase[0].upper() + phrase[1:] if match.start() == 0 else phrase

    return DEICTIC_RE.sub(_repl, template, count=1)


def _patch_scene_spec_for_gaze(sim_dir: Path | None, resolved_instruction: str, target_body: str) -> None:
    """Atomically update scene_spec.json so ground-truth scenes.success verifies the gaze-selected item."""
    if sim_dir is None:
        return
    spec_path = sim_dir / "scene_spec.json"
    if not spec_path.is_file():
        return
    try:
        spec = json.loads(spec_path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return
    spec.setdefault("task", {})["instruction"] = resolved_instruction
    task_spec = spec.get("task_spec")
    if isinstance(task_spec, dict) and target_body:
        matched = next(
            (o for o in (spec.get("objects") or []) if isinstance(o, dict) and o.get("name") == target_body),
            None,
        )
        if matched is not None:
            task_spec["item"] = target_body
            kind = str(matched.get("type") or "")
            size = matched.get("size") or []
            if kind == "sphere" and len(size) >= 1:
                task_spec["item_height"] = float(2.0 * size[0])
            elif kind == "cylinder" and len(size) >= 2:
                task_spec["item_height"] = float(2.0 * size[1])
            elif kind == "box" and len(size) >= 3:
                task_spec["item_height"] = float(2.0 * size[2])
            if matched.get("shape"):
                task_spec["item_family"] = str(matched["shape"])
        low = resolved_instruction.lower()
        if "do not need to put it anywhere" in low or ("hold it" in low and "into" not in low and "onto" not in low):
            task_spec["goal"] = "pick"
    tmp = spec_path.with_suffix(".json.tmp")
    tmp.write_text(json.dumps(spec, indent=2), encoding="utf-8")
    tmp.replace(spec_path)


class StudioState:
    """Thread-safe shared state between the agent runner, MuJoCo renderer, and HTTP server."""

    def __init__(self) -> None:
        self.lock = threading.Lock()
        self.frame_cond = threading.Condition()
        self.latest_jpeg: bytes = b""
        self.jpeg_seq: int = 0

        # User 3rd-person camera controls
        self.cam_az_offset: float = 0.0
        self.cam_elevation: float = -23.0
        self.cam_distance: float = 2.65

        # Precompute seed descriptions for bimanual_pot (0..5) and tabletop_pick (0..25)
        self.presets_by_scene: dict[str, list[dict]] = {"bimanual_pot": [], "tabletop_pick": []}
        for s in range(0, 6):
            try:
                spec = bimanual_pot.make_scene(s)
                inst = spec.get("task", {}).get("instruction", "")
                self.presets_by_scene["bimanual_pot"].append({"seed": s, "instruction": inst})
            except Exception:
                pass
        for s in range(0, 26):
            try:
                spec = tabletop_pick.make_scene(s)
                inst = spec.get("task", {}).get("instruction", "")
                self.presets_by_scene["tabletop_pick"].append({"seed": s, "instruction": inst})
            except Exception:
                pass

        self.gaze_event = threading.Event()
        self.reset_episode_state()
        self.runner_thread: threading.Thread | None = None
        self.stop_requested: bool = False

    def reset_episode_state(self) -> None:
        self.running: bool = False
        self.phase: str = "idle"
        self.phase_detail: str = "Ready to launch a live episode"
        self.phase_started: float = time.time()
        self.scene_name: str = "bimanual_pot"
        self.hand_mode: str = "dex3"
        self.seed: int = 0
        self.paused_mode: bool = True
        self.instruction: str = ""
        self.instruction_template: str = ""
        self.gaze_live: dict | None = None
        self.gaze_locked: dict | None = None
        self.gaze_event.clear()
        self.episode_id: str = ""
        self.session_url: str | None = None
        self.sim_dir: Path | None = None
        self.turn: int = 0
        self.sim_time: float = 0.0

        # Live robot telemetry
        self.eye_yaw: float = 0.0
        self.eye_pitch: float = 45.0
        self.pelvis_height: float = 0.75
        self.torso_lean: float = 0.0
        self.torso_turn: float = 0.0
        self.left_grip: str = "open"
        self.right_grip: str = "open"

        # Active perceive points on current frame
        self.perceive_points: list[dict] = []

        # Skill cards state
        self.skills: dict[str, dict] = {
            d["id"]: {
                **d,
                "active": False,
                "count": 0,
                "last_turn": 0,
                "summary": "Idle",
                "status": "idle",
            }
            for d in SKILL_DEFS
        }
        self.active_skill_ids: list[str] = []
        self.timeline: list[dict] = []
        self.final_result: dict | None = None

    def snapshot(self) -> dict:
        with self.lock:
            now = time.time()
            return {
                "running": self.running,
                "phase": self.phase,
                "phase_detail": self.phase_detail,
                "phase_elapsed_s": round(now - self.phase_started, 1),
                "scene_name": self.scene_name,
                "hand_mode": self.hand_mode,
                "seed": self.seed,
                "paused_mode": self.paused_mode,
                "instruction": self.instruction,
                "instruction_template": self.instruction_template,
                "gaze_live": self.gaze_live,
                "gaze_locked": self.gaze_locked,
                "episode_id": self.episode_id,
                "turn": self.turn,
                "sim_time": round(self.sim_time, 2),
                "telemetry": {
                    "eye_yaw": round(self.eye_yaw, 1),
                    "eye_pitch": round(self.eye_pitch, 1),
                    "pelvis_height": round(self.pelvis_height, 2),
                    "torso_lean": round(self.torso_lean, 1),
                    "torso_turn": round(self.torso_turn, 1),
                    "left_grip": self.left_grip,
                    "right_grip": self.right_grip,
                },
                "camera_ctrl": {
                    "az_offset": round(self.cam_az_offset, 1),
                    "elevation": round(self.cam_elevation, 1),
                    "distance": round(self.cam_distance, 2),
                },
                "active_skill_ids": list(self.active_skill_ids),
                "skills": [self.skills[d["id"]] for d in SKILL_DEFS],
                "perceive_points": list(self.perceive_points),
                "timeline": list(reversed(self.timeline[-30:])),
                "final_result": self.final_result,
                "presets_by_scene": self.presets_by_scene,
            }


STATE = StudioState()


class LiveRenderWorker(threading.Thread):
    """Dedicated OpenGL/EGL render thread reading FrameRing at ~16 FPS and encoding split-screen JPEGs."""

    def __init__(self, state: StudioState, fps: float = 16.0) -> None:
        super().__init__(name="egl-live-renderer", daemon=True)
        self.state = state
        self.interval = 1.0 / fps
        self.font = ImageFont.load_default()

        self.loaded_sim_dir: Path | None = None
        self.model: mujoco.MjModel | None = None
        self.data: mujoco.MjData | None = None
        self.ring: FrameRing | None = None
        self.renderer: mujoco.Renderer | None = None
        self.scene_option = mujoco.MjvOption()
        self.scene_option.geomgroup[:] = [1, 1, 1, 0, 0, 0]

        self.wall_ids: list[int] = []
        self.saved_wall_alphas: dict[int, float] = {}
        self.furniture_ids: list[int] = []
        self.ego_cam_id: int = 0
        self.ego_movable: bool = True
        self.ego_fixed_pose: tuple[np.ndarray, np.ndarray] | None = None
        self.pelvis_id: int = 0

        self.smooth_lookat: np.ndarray | None = None
        self.smooth_azimuth: float | None = None
        self.disp_yaw: float = 0.0
        self.disp_pitch: float = 45.0

    def _close_sim(self) -> None:
        if self.renderer is not None:
            try:
                self.renderer.close()
            except Exception:
                pass
        self.renderer = None
        self.model = None
        self.data = None
        self.ring = None
        self.loaded_sim_dir = None
        self.smooth_lookat = None
        self.smooth_azimuth = None

    def _try_load_sim(self, sim_dir: Path) -> bool:
        xml_path = sim_dir / "scene.xml"
        ring_path = sim_dir / "camera_frames.npy"
        if not xml_path.is_file() or not ring_path.is_file():
            return False
        try:
            ring = FrameRing(ring_path)
            _ = ring.latest()
            model = mujoco.MjModel.from_xml_path(str(xml_path))
            data = mujoco.MjData(model)
            model.vis.global_.offwidth = PANEL_W
            model.vis.global_.offheight = PANEL_H
            model.vis.quality.offsamples = 4
            model.vis.map.znear = 0.005 / model.stat.extent
            renderer = mujoco.Renderer(model, height=PANEL_H, width=PANEL_W)
        except Exception:
            return False

        self._close_sim()
        self.loaded_sim_dir = sim_dir
        self.model = model
        self.data = data
        self.ring = ring
        self.renderer = renderer

        self.wall_ids = []
        self.furniture_ids = []
        for gid in range(model.ngeom):
            gname = mujoco.mj_id2name(model, mujoco.mjtObj.mjOBJ_GEOM, gid) or ""
            if gname.startswith("room_wall_"):
                self.wall_ids.append(gid)
            if gname in ("source_support_0", "destination_support_0"):
                self.furniture_ids.append(gid)
        self.saved_wall_alphas = {wid: float(model.geom_rgba[wid, 3]) for wid in self.wall_ids}

        ego_cam = model.camera("ego")
        self.ego_cam_id = ego_cam.id
        ego_link = model.body(int(ego_cam.bodyid[0])).name
        self.ego_movable = ego_link == "torso_link"
        self.ego_fixed_pose = (ego_cam.pos.copy(), ego_cam.quat.copy())
        self.pelvis_id = model.body("pelvis").id
        return True

    def _render_standby(self, status_text: str) -> bytes:
        canvas = Image.new("RGB", (CANVAS_W, CANVAS_H), (13, 19, 33))
        draw = ImageDraw.Draw(canvas)
        draw.line([(PANEL_W, 0), (PANEL_W, CANVAS_H)], fill=(45, 58, 82), width=2)
        draw.line([(0, TOP_H), (CANVAS_W, TOP_H)], fill=(45, 58, 82), width=1)
        draw.text((14, 12), "1ST-PERSON VIEW (G1 HEAD CAM)", fill=(148, 163, 184), font=self.font)
        draw.text((PANEL_W + 14, 12), "3RD-PERSON VIEW (WHOLE-BODY CUTAWAY)", fill=(148, 163, 184), font=self.font)
        draw.text((PANEL_W // 2 - 150, TOP_H + PANEL_H // 2 - 10), status_text, fill=(125, 211, 252), font=self.font)
        draw.text((PANEL_W + PANEL_W // 2 - 150, TOP_H + PANEL_H // 2 - 10), status_text, fill=(125, 211, 252), font=self.font)
        buf = io.BytesIO()
        canvas.save(buf, format="JPEG", quality=80)
        return buf.getvalue()

    def _render_active(self) -> bytes | None:
        assert self.model is not None and self.data is not None and self.ring is not None and self.renderer is not None
        try:
            sample = self.ring.latest()
        except Exception:
            return None

        sim_t = float(sample["time"])
        self.data.qpos[:] = sample["qpos"]
        self.data.qvel[:] = sample["qvel"]
        self.data.time = sim_t
        mujoco.mj_forward(self.model, self.data)

        with self.state.lock:
            self.state.sim_time = sim_t
            target_yaw = self.state.eye_yaw
            target_pitch = self.state.eye_pitch
            perceive_pts = list(self.state.perceive_points)
            az_off = self.state.cam_az_offset
            elev = self.state.cam_elevation
            dist = self.state.cam_distance
            phase = self.state.phase
            turn = self.state.turn

        # Smooth head pan/tilt visually
        self.disp_yaw = 0.65 * self.disp_yaw + 0.35 * target_yaw
        self.disp_pitch = 0.65 * self.disp_pitch + 0.35 * target_pitch

        # 1) 1st-person head camera (all walls opaque)
        for wid, alpha in self.saved_wall_alphas.items():
            self.model.geom_rgba[wid, 3] = alpha
        if self.ego_movable:
            pos, rot = head.mujoco_in_torso(SimpleNamespace(yaw_deg=self.disp_yaw, pitch_deg=self.disp_pitch))
            self.model.cam_pos[self.ego_cam_id] = pos
            self.model.cam_quat[self.ego_cam_id] = Rotation.from_matrix(rot).as_quat(scalar_first=True)
        elif self.ego_fixed_pose is not None:
            self.model.cam_pos[self.ego_cam_id], self.model.cam_quat[self.ego_cam_id] = self.ego_fixed_pose

        self.renderer.update_scene(self.data, camera="ego", scene_option=self.scene_option)
        rgb_ego = self.renderer.render().copy()

        # 2) 3rd-person tracking camera with near-wall cutaway
        pelvis_pos = self.data.body(self.pelvis_id).xpos.copy()
        pelvis_mat = self.data.body(self.pelvis_id).xmat.reshape(3, 3)
        with self.state.lock:
            self.state.pelvis_height = float(pelvis_pos[2])

        forward = pelvis_mat[:, 0]
        heading_deg = float(np.degrees(np.arctan2(forward[1], forward[0])))
        target_azimuth = heading_deg + 180.0 - 38.0 + az_off

        if self.furniture_ids:
            f_xy = np.mean([self.data.geom_xpos[gid][:2] for gid in self.furniture_ids], axis=0)
            dist_f = float(np.linalg.norm(f_xy - pelvis_pos[:2]))
            w_f = 0.28 if dist_f < 2.2 else 0.15
            target_lookat = np.array(
                [
                    (1.0 - w_f) * pelvis_pos[0] + w_f * f_xy[0],
                    (1.0 - w_f) * pelvis_pos[1] + w_f * f_xy[1],
                    0.72,
                ]
            )
        else:
            target_lookat = np.array([pelvis_pos[0], pelvis_pos[1], 0.72])

        if self.smooth_lookat is None or self.smooth_azimuth is None:
            self.smooth_lookat = target_lookat
            self.smooth_azimuth = target_azimuth
        else:
            self.smooth_lookat = 0.85 * self.smooth_lookat + 0.15 * target_lookat
            diff = wrap_angle_deg(target_azimuth - self.smooth_azimuth)
            self.smooth_azimuth = self.smooth_azimuth + 0.08 * diff

        ext_cam = mujoco.MjvCamera()
        ext_cam.type = mujoco.mjtCamera.mjCAMERA_FREE
        ext_cam.distance = dist
        ext_cam.elevation = elev
        ext_cam.lookat[:] = self.smooth_lookat
        ext_cam.azimuth = self.smooth_azimuth

        az_rad = math.radians(ext_cam.azimuth)
        el_rad = math.radians(ext_cam.elevation)
        ray_dir = np.array([math.cos(el_rad) * math.cos(az_rad), math.cos(el_rad) * math.sin(az_rad), math.sin(el_rad)])
        cam_pos = self.smooth_lookat - ext_cam.distance * ray_dir
        to_cam = cam_pos[:2] - self.smooth_lookat[:2]
        for wid in self.wall_ids:
            w_vec = self.data.geom_xpos[wid][:2] - self.smooth_lookat[:2]
            if float(np.dot(w_vec, to_cam)) > 0.25 * float(np.linalg.norm(w_vec)) * float(np.linalg.norm(to_cam) + 1e-6):
                self.model.geom_rgba[wid, 3] = 0.0
            else:
                self.model.geom_rgba[wid, 3] = self.saved_wall_alphas[wid]

        self.renderer.update_scene(self.data, camera=ext_cam, scene_option=self.scene_option)
        rgb_3rd = self.renderer.render().copy()

        # 3) Compose split-screen canvas
        canvas = Image.new("RGB", (CANVAS_W, CANVAS_H), (15, 23, 42))
        ego_pil = Image.fromarray(rgb_ego)
        if perceive_pts:
            edraw = ImageDraw.Draw(ego_pil)
            for p in perceive_pts:
                u, v = p.get("uv", [500, 500])
                px = int(round(float(u) / 1000.0 * (PANEL_W - 1)))
                py = int(round(float(v) / 1000.0 * (PANEL_H - 1)))
                r = 6
                edraw.ellipse((px - r - 2, py - r - 2, px + r + 2, py + r + 2), fill=(0, 0, 0))
                edraw.ellipse((px - r, py - r, px + r, py + r), fill=(52, 211, 153), outline=(6, 78, 59), width=2)
                lbl = f"{p['idx']}"
                if p.get("xyz"):
                    lbl += f" ({p['xyz'][0]:.2f},{p['xyz'][1]:.2f},{p['xyz'][2]:.2f})"
                edraw.text((px + 9, py - 8), lbl, fill=(0, 0, 0), font=self.font)
                edraw.text((px + 8, py - 9), lbl, fill=(167, 243, 208), font=self.font)

        canvas.paste(ego_pil, (0, TOP_H))
        canvas.paste(Image.fromarray(rgb_3rd), (PANEL_W, TOP_H))

        draw = ImageDraw.Draw(canvas)
        draw.line([(PANEL_W, 0), (PANEL_W, CANVAS_H)], fill=(71, 85, 105), width=3)
        draw.line([(0, TOP_H - 1), (CANVAS_W, TOP_H - 1)], fill=(51, 65, 85), width=1)

        ego_hdr = f"1ST-PERSON (G1 HEAD CAM)  |  yaw={self.disp_yaw:+.0f} deg, pitch={self.disp_pitch:.0f} deg"
        if perceive_pts:
            ego_hdr += f"  [PERCEIVE x{len(perceive_pts)}]"
        draw.text((14, 12), ego_hdr, fill=(56, 189, 248) if perceive_pts else (241, 245, 249), font=self.font)

        third_hdr = f"3RD-PERSON (WHOLE-BODY LIVE)  |  sim t={sim_t:5.1f}s  |  Turn {turn}  |  {phase.upper()}"
        draw.text((PANEL_W + 14, 12), third_hdr, fill=(241, 245, 249), font=self.font)

        buf = io.BytesIO()
        canvas.save(buf, format="JPEG", quality=82)
        return buf.getvalue()

    def run(self) -> None:
        while True:
            t0 = time.monotonic()
            with self.state.lock:
                sim_dir = self.state.sim_dir
                phase = self.state.phase

            jpeg: bytes | None = None
            if sim_dir is not None:
                if self.loaded_sim_dir != sim_dir:
                    self._try_load_sim(sim_dir)
                if self.loaded_sim_dir == sim_dir:
                    jpeg = self._render_active()

            if jpeg is None:
                msg = "STARTING MUJOCO SIMULATOR..." if phase == "starting_sim" else "STANDBY - CLICK 'RUN LIVE'"
                if self.loaded_sim_dir is not None and sim_dir is None:
                    self._close_sim()
                jpeg = self._render_standby(msg)

            with self.state.frame_cond:
                self.state.latest_jpeg = jpeg
                self.state.jpeg_seq += 1
                self.state.frame_cond.notify_all()

            elapsed = time.monotonic() - t0
            if elapsed < self.interval:
                time.sleep(self.interval - elapsed)


def parse_perceive_output(points: list[list[int]], text: str) -> list[dict]:
    """Parse 3D coordinates from perceive tool output lines."""
    out = []
    xyz_by_idx: dict[int, list[float]] = {}
    for line in text.splitlines():
        m = re.search(r"^\s*(\d+)\.\s*image point.*→\s*\(([-\d.]+),\s*([-\d.]+),\s*([-\d.]+)\)", line)
        if m:
            xyz_by_idx[int(m.group(1))] = [float(m.group(2)), float(m.group(3)), float(m.group(4))]
    for i, uv in enumerate(points, start=1):
        out.append({"idx": i, "uv": uv, "xyz": xyz_by_idx.get(i)})
    return out


def parse_observation_telemetry(text: str, state: StudioState) -> None:
    """Update body telemetry from observation text returned by execute/observe."""
    m_pelvis = re.search(r"pelvis\s+([\d.]+)\s+m\s+high", text)
    if m_pelvis:
        state.pelvis_height = float(m_pelvis.group(1))
    m_torso = re.search(r"Torso:\s+leaned\s+([-\d]+)°\s+and\s+turned\s+([-\d]+)°", text)
    if m_torso:
        state.torso_lean = float(m_torso.group(1))
        state.torso_turn = float(m_torso.group(2))
    m_left = re.search(r"Left hand:.*?Fingers\s+(open|closed)", text)
    if m_left:
        state.left_grip = m_left.group(1)
    m_right = re.search(r"Right hand:.*?Fingers\s+(open|closed)", text)
    if m_right:
        state.right_grip = m_right.group(1)
    m_cam = re.search(r"Camera \(eye\):\s+yaw\s+([-\d]+)°.*?pitch\s+([-\d]+)°", text)
    if m_cam:
        state.eye_yaw = float(m_cam.group(1))
        state.eye_pitch = float(m_cam.group(2))


def decompose_tool_call(turn: int, call_name: str, args: dict, state: StudioState) -> tuple[list[str], list[str]]:
    """Decompose a VLM tool call into active Whole-Body Harness skills and human-readable badges."""
    for sk in state.skills.values():
        sk["active"] = False
    activated: list[str] = []
    badges: list[str] = []

    def activate(sid: str, summary: str, badge: str) -> None:
        sk = state.skills[sid]
        sk["active"] = True
        sk["count"] += 1
        sk["last_turn"] = turn
        sk["summary"] = summary
        sk["status"] = "running"
        activated.append(sid)
        badges.append(badge)

    if call_name == "perceive":
        pts = args.get("points") or []
        activate("perceive", f"Querying {len(pts)} 2D->3D depth rays", f"perceive ({len(pts)} pts)")
    elif call_name == "finish":
        ok = bool(args.get("success"))
        activate("finish", f"Claim: {'SUCCESS' if ok else 'FAIL'}", f"finish (success={ok})")
    elif call_name == "execute":
        if "walk" in args and args["walk"]:
            w = args["walk"]
            if "target" in w:
                tx, ty = w["target"]
                tdeg = w.get("turn_deg", 0)
                activate("walk", f"target=[{tx:.2f}, {ty:.2f}]m, turn={tdeg} deg", f"walk [{tx:.2f},{ty:.2f}] {tdeg}deg")
            elif "footsteps" in w:
                n = len(w["footsteps"])
                activate("walk", f"{n} explicit footsteps", f"walk ({n} steps)")
            state.perceive_points = []
        if "height" in args and args["height"] is not None:
            h = args["height"]
            h_str = h if isinstance(h, str) else f"{float(h):.2f} m"
            activate("height", f"target={h_str}", f"height={h_str}")
        if "torso" in args and args["torso"]:
            t = args["torso"]
            p, y = t.get("pitch_deg", 0), t.get("yaw_deg", 0)
            activate("torso", f"lean={p} deg, yaw={y} deg", f"torso ({p}deg, {y}deg)")
        hands = args.get("hands") or {}
        for side, sid in (("right", "right_hand"), ("left", "left_hand")):
            if side in hands and hands[side]:
                hcfg = hands[side]
                parts = []
                if "waypoints" in hcfg and hcfg["waypoints"]:
                    wps = hcfg["waypoints"]
                    last_p = wps[-1].get("position", [0, 0, 0])
                    ori = wps[-1].get("orientation", {})
                    palm = ori.get("palm", "vec" if "normal" in ori else "keep")
                    parts.append(f"{len(wps)} wp -> [{last_p[0]:.2f},{last_p[1]:.2f},{last_p[2]:.2f}] ({palm})")
                if hcfg.get("home"):
                    parts.append("home")
                if "follow" in hcfg:
                    parts.append(f"follow={hcfg['follow']}")
                if parts:
                    activate(sid, ", ".join(parts), f"{side}_arm ({parts[0]})")
                if "grip" in hcfg:
                    gval = hcfg["grip"]
                    if side == "right":
                        state.right_grip = gval
                    else:
                        state.left_grip = gval
                    activate("grip", f"{side}={gval.upper()} (L:{state.left_grip}, R:{state.right_grip})", f"grip.{side}={gval}")
        if "eye" in args and args["eye"]:
            e = args["eye"]
            ey, ep = e.get("yaw_deg", 0), e.get("pitch_deg", 45)
            state.eye_yaw = float(ey)
            state.eye_pitch = float(ep)
            activate("eye", f"yaw={ey:+d} deg, pitch={ep} deg", f"eye ({ey:+d},{ep}deg)")

    state.active_skill_ids = activated
    return activated, badges


def run_live_episode(
    scene_name: str,
    hand_mode: str,
    seed: int,
    custom_instruction: str,
    paused_mode: bool,
    backend_name: str,
    wait_for_gaze: bool = False,
) -> None:
    """Background worker executing one live HITCH episode with full skill instrumentation."""
    if scene_name not in ("bimanual_pot", "tabletop_pick"):
        scene_name = "bimanual_pot"
    if hand_mode not in ("dex3", "rubber"):
        hand_mode = "dex3"
    os.environ["WBC_HAND"] = hand_mode
    root = data_root()
    base_task = prompts.Task.load(scene_name)
    target = f"sim://{scene_name}?seed={seed}" + ("&paused=1" if paused_mode else "")
    if custom_instruction.strip():
        base_task = replace(base_task, text=custom_instruction.strip())

    with STATE.lock:
        STATE.reset_episode_state()
        STATE.running = True
        STATE.stop_requested = False
        STATE.scene_name = scene_name
        STATE.hand_mode = hand_mode
        STATE.seed = seed
        STATE.paused_mode = paused_mode
        STATE.phase = "starting_sim"
        STATE.phase_detail = f"Launching MuJoCo ({scene_name}, hand={hand_mode}, seed={seed})..."
        STATE.phase_started = time.time()

    started_session: str | None = None
    sim_dir: Path | None = None
    try:
        profile = Profile.load(backend_name)
        real_backend = open_backend(profile)

        reply = client.connect(target, root=root)
        started_session = reply["session"]
        if targets.is_sim(target):
            sim_dir = root / "sessions" / reply["session_id"] / "runtime" / "sim"

        scene_inst = custom_instruction.strip()
        if not scene_inst and sim_dir is not None and (sim_dir / "scene_spec.json").is_file():
            spec = json.loads((sim_dir / "scene_spec.json").read_text())
            scene_inst = spec.get("task", {}).get("instruction", "")

        with STATE.lock:
            STATE.session_url = started_session
            STATE.sim_dir = sim_dir
            STATE.instruction = scene_inst
            STATE.instruction_template = scene_inst if wait_for_gaze else ""

        if STATE.stop_requested:
            raise InterruptedError("Stopped by user")

        if wait_for_gaze:
            with STATE.lock:
                STATE.phase = "waiting_for_gaze"
                STATE.phase_detail = "Scene staged in HitchVR — gaze at target object and confirm to run."
                STATE.phase_started = time.time()
                STATE.gaze_locked = None
                STATE.gaze_event.clear()

            while not STATE.stop_requested:
                if STATE.gaze_event.wait(timeout=0.2):
                    break

            if STATE.stop_requested:
                raise InterruptedError("Stopped by user")

            with STATE.lock:
                locked = dict(STATE.gaze_locked or {})
            locked_label = str(locked.get("label") or "").strip()
            locked_body = str(locked.get("body") or "").strip()
            resolved = resolve_deictic_instruction(scene_inst, locked_label) if locked_label else scene_inst
            if not has_deictic_this(scene_inst) and locked.get("resolved_instruction"):
                resolved = str(locked["resolved_instruction"]).strip() or resolved
            scene_inst = resolved
            _patch_scene_spec_for_gaze(sim_dir, scene_inst, locked_body)
            with STATE.lock:
                STATE.instruction = scene_inst
                STATE.phase = "vlm_thinking"
                STATE.phase_detail = f"Gaze locked on {locked_label or locked_body} — starting HITCH-27B..."
                STATE.phase_started = time.time()

        class InstrumentedBackend:
            def __init__(self, inner):
                self.inner = inner
                self.profile = inner.profile

            def complete(self, messages, tool_specs, cache_key=None):
                if STATE.stop_requested:
                    raise InterruptedError("Stopped by user")
                with STATE.lock:
                    STATE.turn += 1
                    cur_turn = STATE.turn
                    STATE.phase = "vlm_thinking"
                    STATE.phase_detail = f"Turn {cur_turn}: HITCH-27B analyzing head-cam RGB & choosing skills..."
                    STATE.phase_started = time.time()
                return self.inner.complete(messages, tool_specs, cache_key=cache_key)

        orig_tools_run = Tools.run

        def instrumented_tools_run(self_tools, call):
            if STATE.stop_requested:
                raise InterruptedError("Stopped by user")
            try:
                args = json.loads(call.arguments or "{}")
            except Exception:
                args = {}

            t_start = time.time()
            with STATE.lock:
                cur_turn = STATE.turn
                activated, badges = decompose_tool_call(cur_turn, call.name, args, STATE)
                STATE.phase = "planner_executing"
                STATE.phase_detail = f"Turn {cur_turn}: Executing -> {', '.join(badges) or call.name}"
                STATE.phase_started = t_start
                entry = {
                    "id": call.id,
                    "turn": cur_turn,
                    "tool": call.name,
                    "skills": activated,
                    "badges": badges,
                    "args": args,
                    "status": "running",
                    "verdict": "Executing on Mink planner & 50Hz controller...",
                    "duration_s": 0.0,
                }
                STATE.timeline.append(entry)

            res = orig_tools_run(self_tools, call)
            dur = round(time.time() - t_start, 2)

            refused = (
                "did not pass" in res.text
                or "refused" in res.text.lower()
                or "INVALID_" in res.text
                or "LIMIT" in res.text
                or "UNREACHABLE" in res.text
            ) and "The plan passed its checks" not in res.text

            first_line = res.text.strip().splitlines()[0] if res.text.strip() else "Done"

            with STATE.lock:
                parse_observation_telemetry(res.text, STATE)
                if call.name == "perceive":
                    STATE.perceive_points = parse_perceive_output(args.get("points") or [], res.text)
                sk_status = "refused" if refused else "ok"
                for sid in activated:
                    STATE.skills[sid]["status"] = sk_status
                entry["status"] = sk_status
                entry["verdict"] = first_line[:160]
                entry["duration_s"] = dur
            return res

        Tools.run = instrumented_tools_run
        try:
            task_to_run = replace(base_task, text=scene_inst) if scene_inst else base_task
            episode = loop.run(
                task_to_run,
                InstrumentedBackend(real_backend),
                target=target,
                session=started_session,
                keep=False,
            )
        finally:
            Tools.run = orig_tools_run

        check_res = None
        if started_session:
            try:
                client.call(started_session, "close")
                started_session = None
            except Exception:
                pass
            if sim_dir is not None and (sim_dir / "scene_spec.json").is_file():
                check_res = loop._check(sim_dir)
                episode.record["check"] = check_res
                episode.save()

        with STATE.lock:
            STATE.episode_id = episode.dir.name
            STATE.running = False
            stop_info = episode.record.get("stop", {})
            vlm_claim = bool(stop_info.get("success", False))
            phys_ok = bool(check_res.get("success", False)) if isinstance(check_res, dict) and "success" in check_res else vlm_claim
            STATE.phase = "finished_ok" if phys_ok else "finished_fail"
            if isinstance(check_res, dict) and "success" in check_res:
                if phys_ok:
                    STATE.phase_detail = f"PHYSICS CHECK: SUCCESS in {stop_info.get('turns', STATE.turn)} turns"
                elif vlm_claim and not phys_ok:
                    STATE.phase_detail = (
                        f"PHYSICS CHECK: FAILED (VLM falsely claimed success! final_lift={check_res.get('final_lift_m', 0):.2f}m)"
                    )
                else:
                    STATE.phase_detail = f"PHYSICS CHECK: FAILED in {stop_info.get('turns', STATE.turn)} turns"
                # Update finish skill card & timeline item to reflect ground-truth physics check
                STATE.skills["finish"]["status"] = "ok" if phys_ok else "refused"
                STATE.skills["finish"]["summary"] = (
                    f"Physics={'PASS' if phys_ok else 'FAIL'} (VLM claim={'T' if vlm_claim else 'F'})"
                )
                for item in reversed(STATE.timeline):
                    if item.get("tool") == "finish":
                        item["status"] = "ok" if phys_ok else "refused"
                        if vlm_claim and not phys_ok:
                            item["verdict"] = (
                                f"FALSE POSITIVE: VLM claimed success=True, but MuJoCo physics check FAILED "
                                f"(over_dest={check_res.get('over_destination')}, final_lift={check_res.get('final_lift_m', 0):.2f}m)"
                            )
                        break
            else:
                STATE.phase_detail = f"Finished ({'SUCCESS' if phys_ok else 'FAILED'}) in {stop_info.get('turns', STATE.turn)} turns"
            STATE.phase_started = time.time()
            STATE.final_result = {
                "episode": str(episode.dir),
                "stop": stop_info,
                "check": check_res,
            }
    except InterruptedError:
        with STATE.lock:
            STATE.running = False
            STATE.phase = "stopped"
            STATE.phase_detail = "Episode stopped by user"
            STATE.phase_started = time.time()
    except Exception as exc:
        traceback.print_exc()
        with STATE.lock:
            STATE.running = False
            STATE.phase = "error"
            STATE.phase_detail = f"Error: {exc}"
            STATE.phase_started = time.time()
    finally:
        if started_session:
            try:
                client.call(started_session, "close")
            except Exception:
                pass
        with STATE.lock:
            STATE.session_url = None


HTML_PAGE = """<!DOCTYPE html>
<html lang="en">
<head>
<meta charset="utf-8">
<title>HITCH Real-Time Whole-Body Studio</title>
<style>
  :root {
    --bg: #0b1120;
    --panel: #111827;
    --card: #1e293b;
    --border: #334155;
    --text: #f1f5f9;
    --muted: #94a3b8;
    --accent: #38bdf8;
    --ok: #10b981;
    --warn: #f59e0b;
    --err: #ef4444;
  }
  * { box-sizing: border-box; margin: 0; padding: 0; }
  body {
    font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Inter, Roboto, sans-serif;
    background: var(--bg);
    color: var(--text);
    height: 100vh;
    display: flex;
    flex-direction: column;
    overflow: hidden;
  }
  header {
    background: var(--panel);
    border-bottom: 1px solid var(--border);
    padding: 10px 16px;
    display: flex;
    align-items: center;
    gap: 10px;
    flex-wrap: wrap;
  }
  .brand {
    font-weight: 800;
    font-size: 14.5px;
    color: var(--accent);
    letter-spacing: 0.4px;
    margin-right: 6px;
  }
  select, input[type="number"], input[type="text"] {
    background: var(--card);
    border: 1px solid var(--border);
    color: var(--text);
    padding: 6px 10px;
    border-radius: 6px;
    font-size: 13px;
  }
  select { max-width: 340px; }
  input[type="number"] { width: 68px; }
  input[type="text"] { flex: 1; min-width: 190px; }
  button {
    background: #2563eb;
    color: #fff;
    border: none;
    padding: 7px 14px;
    border-radius: 6px;
    font-weight: 600;
    font-size: 13px;
    cursor: pointer;
    transition: opacity 0.15s;
  }
  button:hover { opacity: 0.9; }
  button.stop { background: #dc2626; }
  button.cam { background: var(--card); border: 1px solid var(--border); padding: 5px 9px; font-size: 12px; }
  label.chk { font-size: 12px; color: var(--muted); display: flex; align-items: center; gap: 5px; cursor: pointer; }

  .main {
    flex: 1;
    display: grid;
    grid-template-columns: minmax(600px, 1fr) 430px;
    overflow: hidden;
  }
  .left-pane {
    display: flex;
    flex-direction: column;
    padding: 12px;
    gap: 10px;
    overflow-y: auto;
  }
  .video-box {
    background: #050811;
    border: 1px solid var(--border);
    border-radius: 10px;
    overflow: hidden;
    display: flex;
    flex-direction: column;
    align-items: center;
  }
  .video-box img {
    width: 100%;
    height: auto;
    display: block;
  }
  .cam-bar {
    width: 100%;
    background: var(--panel);
    border-top: 1px solid var(--border);
    padding: 8px 12px;
    display: flex;
    justify-content: space-between;
    align-items: center;
    font-size: 12px;
    gap: 8px;
  }
  .task-banner {
    background: var(--panel);
    border: 1px solid var(--border);
    border-radius: 8px;
    padding: 10px 14px;
    display: flex;
    justify-content: space-between;
    align-items: center;
    gap: 12px;
  }
  .task-text { font-size: 13.5px; color: #e2e8f0; line-height: 1.4; }
  .phase-pill {
    padding: 5px 11px;
    border-radius: 999px;
    font-size: 12px;
    font-weight: 700;
    white-space: nowrap;
    background: #1e3a8a;
    color: #93c5fd;
  }
  .phase-pill.vlm_thinking { background: #4c1d95; color: #ddd6fe; animation: pulse 1.2s infinite; }
  .phase-pill.waiting_for_gaze { background: #0e7490; color: #cffafe; animation: pulse 1.2s infinite; }
  .phase-pill.planner_executing { background: #065f46; color: #a7f3d0; animation: pulse 1.2s infinite; }
  .phase-pill.finished, .phase-pill.finished_ok { background: #166534; color: #bbf7d0; }
  .phase-pill.finished_fail, .phase-pill.error, .phase-pill.stopped { background: #991b1b; color: #fecaca; }

  @keyframes pulse {
    0%, 100% { opacity: 1; }
    50% { opacity: 0.68; }
  }

  .telemetry-grid {
    display: grid;
    grid-template-columns: repeat(5, 1fr);
    gap: 8px;
  }
  .t-card {
    background: var(--panel);
    border: 1px solid var(--border);
    border-radius: 8px;
    padding: 8px 10px;
  }
  .t-label { font-size: 11px; color: var(--muted); text-transform: uppercase; }
  .t-val { font-size: 14px; font-weight: 700; margin-top: 3px; color: var(--accent); }

  .right-pane {
    background: var(--panel);
    border-left: 1px solid var(--border);
    display: flex;
    flex-direction: column;
    overflow: hidden;
  }
  .section-hdr {
    padding: 10px 14px;
    border-bottom: 1px solid var(--border);
    font-size: 12px;
    font-weight: 700;
    text-transform: uppercase;
    letter-spacing: 0.5px;
    color: var(--muted);
    display: flex;
    justify-content: space-between;
  }
  .skills-grid {
    padding: 10px 12px;
    display: grid;
    grid-template-columns: 1fr 1fr;
    gap: 8px;
    border-bottom: 1px solid var(--border);
  }
  .skill-card {
    background: var(--card);
    border: 1.5px solid var(--border);
    border-radius: 8px;
    padding: 8px 10px;
    transition: all 0.2s ease;
  }
  .skill-card.full { grid-column: span 2; }
  .skill-card.active {
    border-color: var(--accent);
    box-shadow: 0 0 14px rgba(56, 189, 248, 0.35);
    background: #172554;
  }
  .skill-card.active.refused {
    border-color: var(--warn);
    box-shadow: 0 0 14px rgba(245, 158, 11, 0.35);
    background: #3b2106;
  }
  .sk-top { display: flex; justify-content: space-between; align-items: center; }
  .sk-name { font-weight: 700; font-size: 12.5px; color: #f8fafc; font-family: monospace; }
  .sk-count {
    font-size: 11px;
    padding: 1px 6px;
    border-radius: 99px;
    background: #0f172a;
    color: var(--muted);
  }
  .skill-card.active .sk-count { background: var(--accent); color: #020617; font-weight: 700; }
  .sk-lbl { font-size: 11px; color: var(--muted); margin-top: 1px; }
  .sk-sum {
    font-size: 11.5px;
    color: #cbd5e1;
    margin-top: 5px;
    font-family: monospace;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .timeline {
    flex: 1;
    overflow-y: auto;
    padding: 10px 12px;
    display: flex;
    flex-direction: column;
    gap: 8px;
  }
  .tl-item {
    background: var(--card);
    border: 1px solid var(--border);
    border-left: 3px solid var(--accent);
    border-radius: 6px;
    padding: 8px 10px;
    font-size: 12px;
  }
  .tl-item.ok { border-left-color: var(--ok); }
  .tl-item.refused { border-left-color: var(--warn); }
  .tl-head { display: flex; justify-content: space-between; font-weight: 700; margin-bottom: 4px; }
  .badges { display: flex; flex-wrap: wrap; gap: 4px; margin-bottom: 5px; }
  .badge {
    background: #0f172a;
    border: 1px solid #38bdf855;
    color: #7dd3fc;
    font-family: monospace;
    font-size: 11px;
    padding: 2px 6px;
    border-radius: 4px;
  }
  .tl-verdict { color: #cbd5e1; font-size: 11.5px; line-height: 1.35; }
  details summary { cursor: pointer; font-size: 11px; color: var(--muted); margin-top: 4px; }
  pre {
    margin-top: 4px;
    background: #090d16;
    padding: 6px;
    border-radius: 4px;
    font-size: 10.5px;
    overflow-x: auto;
    color: #93c5fd;
  }
</style>
</head>
<body>
<header>
  <div class="brand">HITCH REAL-TIME STUDIO</div>
  <select id="sceneSelect" onchange="onSceneChange()" title="Scene">
    <option value="bimanual_pot" selected>Scene: bimanual_pot (2-Hand Cooking Pot)</option>
    <option value="tabletop_pick">Scene: tabletop_pick (1-Hand Objects)</option>
  </select>
  <select id="handSelect" title="Robot Hands">
    <option value="dex3" selected>Hands: Dex3-1 (3-Finger)</option>
    <option value="rubber">Hands: Rubber (Palm Clamp)</option>
  </select>
  <select id="presetSelect" onchange="onPresetChange()"></select>
  <input type="number" id="seedInput" value="0" min="0" max="9999" title="Scene Seed">
  <input type="text" id="customInst" placeholder="Optional: custom English instruction (leave empty for scene default)...">
  <label class="chk" title="Uncheck for continuous unpaused real-time physics while VLM thinks">
    <input type="checkbox" id="pausedChk" checked> Pause sim during VLM think
  </label>
  <button id="runBtn" onclick="startEpisode()">&#9654; Run Live</button>
  <button id="gazeDemoBtn" style="background:#0891b2;" onclick="stageSeed7Gaze()" title="Load tabletop_pick seed 7 into HitchVR and wait for gaze confirmation">&#128065; Seed 7 Gaze</button>
  <button class="stop" id="stopBtn" onclick="stopEpisode()">&#9632; Stop</button>
</header>

<div class="main">
  <div class="left-pane">
    <div class="task-banner">
      <div>
        <div style="font-size:11px;color:var(--muted);text-transform:uppercase;">Active Task &amp; Harness Phase</div>
        <div class="task-text" id="taskText">Select a seed above and click Run Live to watch HITCH-27B operate the Unitree G1 in real time.</div>
        <div class="task-text" id="gazeLine" style="font-size:12px;color:#67e8f9;margin-top:4px;display:none;"></div>
      </div>
      <div style="display:flex;align-items:center;gap:8px;">
        <button id="confirmGazeBtn" style="background:#059669;display:none;" onclick="confirmGaze()">&#10003; Confirm Gaze</button>
        <div class="phase-pill" id="phasePill">IDLE</div>
      </div>
    </div>

    <div class="video-box">
      <img src="/stream.mjpg" alt="Live Split-Screen Stream">
      <div class="cam-bar">
        <span style="color:var(--muted)" id="phaseDetail">Waiting...</span>
        <div style="display:flex;gap:6px;align-items:center;">
          <span style="color:var(--muted)">3rd-Person Cam:</span>
          <button class="cam" onclick="adjCam(-25, 0, 0)">&#8634; Orbit L</button>
          <button class="cam" onclick="adjCam(25, 0, 0)">&#8635; Orbit R</button>
          <button class="cam" onclick="adjCam(0, 0, -0.35)">&#65291; Zoom In</button>
          <button class="cam" onclick="adjCam(0, 0, 0.35)">&#65293; Zoom Out</button>
          <button class="cam" onclick="adjCam(0, 0, 0, true)">Reset</button>
        </div>
      </div>
    </div>

    <div class="telemetry-grid">
      <div class="t-card"><div class="t-label">Pelvis Height</div><div class="t-val" id="tPelvis">0.75 m</div></div>
      <div class="t-card"><div class="t-label">Torso Lean / Yaw</div><div class="t-val" id="tTorso">0° / 0°</div></div>
      <div class="t-card"><div class="t-label">Head Gimbal (Eye)</div><div class="t-val" id="tEye">0° / 45°</div></div>
      <div class="t-card"><div class="t-label">Dex3 Fingers (L / R)</div><div class="t-val" id="tGrip">OPEN / OPEN</div></div>
      <div class="t-card"><div class="t-label">Turn / Sim Clock</div><div class="t-val" id="tClock">T0 · 0.0s</div></div>
    </div>
  </div>

  <div class="right-pane">
    <div class="section-hdr">
      <span>Whole-Body Harness Skill Set</span>
      <span id="activeSkillCount" style="color:var(--accent)">0 active</span>
    </div>
    <div class="skills-grid" id="skillsGrid"></div>

    <div class="section-hdr">
      <span>Live Tool &amp; Skill Execution Feed</span>
      <span id="turnBadge">0 calls</span>
    </div>
    <div class="timeline" id="timelineBox"></div>
  </div>
</div>

<script>
let allPresets = {};
let populatedScene = "";
let lastTimelineSig = "";

function populatePresets(sceneName, selectedSeed) {
  const list = allPresets[sceneName] || [];
  const sel = document.getElementById("presetSelect");
  sel.innerHTML = list.map(p =>
    `<option value="${p.seed}" ${p.seed === selectedSeed ? 'selected' : ''}>Seed ${p.seed}: ${p.instruction.slice(0, 56)}...</option>`
  ).join("");
  populatedScene = sceneName;
}

function onSceneChange() {
  const sc = document.getElementById("sceneSelect").value;
  populatePresets(sc, 0);
  document.getElementById("seedInput").value = "0";
}

function onPresetChange() {
  const sel = document.getElementById("presetSelect");
  document.getElementById("seedInput").value = sel.value;
}

async function startEpisode() {
  const scene = document.getElementById("sceneSelect").value || "bimanual_pot";
  const hand = document.getElementById("handSelect").value || "dex3";
  const seed = parseInt(document.getElementById("seedInput").value || "0", 10);
  const custom_instruction = document.getElementById("customInst").value || "";
  const paused_mode = document.getElementById("pausedChk").checked;
  const r = await fetch("/api/start", {
    method: "POST",
    headers: {"Content-Type": "application/json"},
    body: JSON.stringify({scene, hand, seed, custom_instruction, paused_mode})
  });
  if (r.status === 409) {
    await stopEpisode();
    setTimeout(startEpisode, 900);
  }
}

async function stopEpisode() {
  await fetch("/api/stop", {method: "POST"});
}

async function stageSeed7Gaze() {
  document.getElementById("sceneSelect").value = "tabletop_pick";
  populatePresets("tabletop_pick", 7);
  document.getElementById("seedInput").value = "7";
  document.getElementById("handSelect").value = "dex3";
  document.getElementById("customInst").value = "Take the this from the long counter with one hand; you do not need to put it anywhere";
  await startEpisode();
}

async function confirmGaze() {
  await fetch("/api/gaze/confirm", {
    method: "POST",
    headers: {"Content-Type": "application/json"},
    body: JSON.stringify({})
  });
}

async function adjCam(dAz, dEl, dDist, reset=false) {
  await fetch("/api/camera", {
    method: "POST",
    headers: {"Content-Type": "application/json"},
    body: JSON.stringify({d_az: dAz, d_el: dEl, d_dist: dDist, reset})
  });
}

function renderSkills(skills) {
  const box = document.getElementById("skillsGrid");
  box.innerHTML = skills.map(sk => {
    const cls = ["skill-card", sk.active ? "active" : "", sk.status === "refused" ? "refused" : "", sk.id === "finish" ? "full" : ""].join(" ");
    return `<div class="${cls}">
      <div class="sk-top">
        <span class="sk-name">${sk.name}</span>
        <span class="sk-count">x${sk.count}</span>
      </div>
      <div class="sk-lbl">${sk.label}</div>
      <div class="sk-sum" title="${sk.summary}">${sk.summary}</div>
    </div>`;
  }).join("");
}

function renderTimeline(items, finalRes) {
  const sig = JSON.stringify([items.map(i => [i.id, i.status, i.verdict]), finalRes]);
  if (sig === lastTimelineSig) return;
  lastTimelineSig = sig;
  const box = document.getElementById("timelineBox");
  let html = "";
  if (finalRes && finalRes.check) {
    const ok = finalRes.check.success;
    html += `<div class="tl-item ${ok ? 'ok' : 'refused'}">
      <div class="tl-head"><span>GROUND-TRUTH SCENE CHECK</span><span>${ok ? 'SUCCESS' : 'FAILED'}</span></div>
      <div class="tl-verdict">upright=${finalRes.check.upright}, max_lift=${(finalRes.check.maximum_lift_m||0).toFixed(3)}m, final_lift=${(finalRes.check.final_lift_m||0).toFixed(3)}m</div>
    </div>`;
  }
  html += items.map(it => {
    const badges = (it.badges || []).map(b => `<span class="badge">${b}</span>`).join("");
    return `<div class="tl-item ${it.status}">
      <div class="tl-head">
        <span>Turn ${it.turn} &middot; ${it.tool}()</span>
        <span style="color:var(--muted)">${it.status === 'running' ? 'RUNNING...' : it.duration_s + 's'}</span>
      </div>
      <div class="badges">${badges}</div>
      <div class="tl-verdict">${it.verdict}</div>
      <details><summary>JSON arguments</summary><pre>${JSON.stringify(it.args, null, 1)}</pre></details>
    </div>`;
  }).join("");
  box.innerHTML = html;
}

async function pollState() {
  try {
    const r = await fetch("/api/state");
    const s = await r.json();
    if (s.presets_by_scene && !populatedScene) {
      allPresets = s.presets_by_scene;
      const curScene = document.getElementById("sceneSelect").value || s.scene_name || "bimanual_pot";
      populatePresets(curScene, s.seed || 0);
    }
    document.getElementById("taskText").textContent = s.instruction || "Standby — Choose a seed or enter a custom command and click Run Live.";
    const gazeEl = document.getElementById("gazeLine");
    const confirmBtn = document.getElementById("confirmGazeBtn");
    if (s.gaze_live && s.gaze_live.label) {
      const pct = Math.round((s.gaze_live.confidence || 0) * 100);
      const dist = (s.gaze_live.distance_m || 0).toFixed(2);
      const preview = s.gaze_live.resolved_instruction ? ` · "${s.gaze_live.resolved_instruction}"` : "";
      gazeEl.textContent = `VR Gaze: ${s.gaze_live.label} (${pct}% @ ${dist}m)${preview}`;
      gazeEl.style.display = "block";
    } else if (s.phase === "waiting_for_gaze") {
      gazeEl.textContent = "VR Gaze: Look at one of the objects in HitchVR...";
      gazeEl.style.display = "block";
    } else {
      gazeEl.style.display = "none";
    }
    confirmBtn.style.display = s.phase === "waiting_for_gaze" ? "inline-block" : "none";
    const pill = document.getElementById("phasePill");
    pill.className = "phase-pill " + s.phase;
    pill.textContent = `${s.phase.replace('_', ' ').toUpperCase()} (${s.phase_elapsed_s}s)`;
    document.getElementById("phaseDetail").textContent = s.phase_detail;

    document.getElementById("tPelvis").textContent = s.telemetry.pelvis_height.toFixed(2) + " m";
    document.getElementById("tTorso").textContent = `${s.telemetry.torso_lean}° / ${s.telemetry.torso_turn}°`;
    document.getElementById("tEye").textContent = `${s.telemetry.eye_yaw > 0 ? '+' : ''}${s.telemetry.eye_yaw}° / ${s.telemetry.eye_pitch}°`;
    document.getElementById("tGrip").textContent = `${s.telemetry.left_grip.toUpperCase()} / ${s.telemetry.right_grip.toUpperCase()}`;
    document.getElementById("tClock").textContent = `T${s.turn} · ${s.sim_time.toFixed(1)}s`;

    document.getElementById("activeSkillCount").textContent = `${s.active_skill_ids.length} active`;
    document.getElementById("turnBadge").textContent = `${s.timeline.length} calls`;
    renderSkills(s.skills);
    renderTimeline(s.timeline, s.final_result);
  } catch (e) {}
  setTimeout(pollState, 220);
}
pollState();
</script>
</body>
</html>
"""


class StudioHandler(BaseHTTPRequestHandler):
    def log_message(self, fmt: str, *args) -> None:
        return

    def _send_json(self, payload: dict, status: int = 200) -> None:
        raw = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(raw)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(raw)

    def do_GET(self) -> None:
        parsed = urlparse(self.path)
        if parsed.path == "/":
            raw = HTML_PAGE.encode("utf-8")
            self.send_response(HTTPStatus.OK)
            self.send_header("Content-Type", "text/html; charset=utf-8")
            self.send_header("Content-Length", str(len(raw)))
            self.end_headers()
            self.wfile.write(raw)
            return

        if parsed.path == "/api/state":
            self._send_json(STATE.snapshot())
            return

        if parsed.path == "/stream.mjpg":
            self.send_response(HTTPStatus.OK)
            self.send_header("Age", "0")
            self.send_header("Cache-Control", "no-cache, private")
            self.send_header("Pragma", "no-cache")
            self.send_header("Content-Type", "multipart/x-mixed-replace; boundary=frame")
            self.end_headers()
            last_seq = -1
            try:
                while True:
                    with STATE.frame_cond:
                        if STATE.jpeg_seq == last_seq:
                            STATE.frame_cond.wait(timeout=1.0)
                        jpeg = STATE.latest_jpeg
                        last_seq = STATE.jpeg_seq
                    if not jpeg:
                        continue
                    self.wfile.write(b"--frame\r\n")
                    self.wfile.write(b"Content-Type: image/jpeg\r\n")
                    self.wfile.write(f"Content-Length: {len(jpeg)}\r\n\r\n".encode("ascii"))
                    self.wfile.write(jpeg)
                    self.wfile.write(b"\r\n")
                    self.wfile.flush()
            except (BrokenPipeError, ConnectionResetError):
                return
            return

        self.send_error(HTTPStatus.NOT_FOUND)

    def do_POST(self) -> None:
        parsed = urlparse(self.path)
        length = int(self.headers.get("Content-Length", "0"))
        body = json.loads(self.rfile.read(length).decode("utf-8")) if length > 0 else {}

        if parsed.path == "/api/start":
            with STATE.lock:
                if STATE.running:
                    self._send_json({"ok": False, "error": "Episode already running; click Stop first"}, 409)
                    return
                scene_name = str(body.get("scene", "bimanual_pot"))
                hand_mode = str(body.get("hand", "dex3"))
                seed = int(body.get("seed", 0))
                custom_inst = str(body.get("custom_instruction", ""))
                paused_mode = bool(body.get("paused_mode", True))
                wait_for_gaze = bool(body.get("wait_for_gaze", has_deictic_this(custom_inst)))
                t = threading.Thread(
                    target=run_live_episode,
                    args=(scene_name, hand_mode, seed, custom_inst, paused_mode, "hitch", wait_for_gaze),
                    daemon=True,
                )
                STATE.runner_thread = t
                t.start()
            self._send_json({"ok": True, "wait_for_gaze": wait_for_gaze})
            return

        if parsed.path == "/api/gaze":
            with STATE.lock:
                STATE.gaze_live = {
                    "body": str(body.get("body") or ""),
                    "label": str(body.get("label") or ""),
                    "confidence": round(float(body.get("confidence") or 0.0), 4),
                    "null_confidence": round(float(body.get("null_confidence") or 1.0), 4),
                    "distance_m": round(float(body.get("distance_m") or 0.0), 3),
                    "sigma_deg": round(float(body.get("sigma_deg") or 0.0), 2),
                    "resolved_instruction": str(body.get("resolved_instruction") or ""),
                    "distribution": body.get("distribution") if isinstance(body.get("distribution"), dict) else {},
                    "updated_at": time.time(),
                }
            self._send_json({"ok": True})
            return

        if parsed.path == "/api/gaze/confirm":
            with STATE.lock:
                if STATE.phase != "waiting_for_gaze":
                    self._send_json({"ok": False, "error": f"Not waiting for gaze (phase={STATE.phase})"}, 409)
                    return
                live = STATE.gaze_live or {}
                target_body = str(body.get("body") or live.get("body") or "").strip()
                target_label = str(body.get("label") or live.get("label") or "").strip()
                conf = float(body.get("confidence") if "confidence" in body else live.get("confidence", 0.0))
                if not target_label and not target_body:
                    self._send_json({"ok": False, "error": "No gaze target currently detected"}, 400)
                    return
                template = STATE.instruction_template or STATE.instruction
                resolved = str(body.get("resolved_instruction") or "").strip()
                if not resolved or has_deictic_this(resolved):
                    resolved = resolve_deictic_instruction(template, target_label)
                STATE.gaze_locked = {
                    "body": target_body,
                    "label": target_label,
                    "confidence": round(conf, 4),
                    "resolved_instruction": resolved,
                }
                locked_copy = dict(STATE.gaze_locked)
                STATE.gaze_event.set()
            self._send_json({"ok": True, "locked": locked_copy})
            return

        if parsed.path == "/api/stop":
            with STATE.lock:
                STATE.stop_requested = True
                STATE.gaze_event.set()
                ses_url = STATE.session_url
            if ses_url:
                threading.Thread(target=lambda: client.call(ses_url, "close"), daemon=True).start()
            self._send_json({"ok": True})
            return

        if parsed.path == "/api/camera":
            with STATE.lock:
                if body.get("reset"):
                    STATE.cam_az_offset = 0.0
                    STATE.cam_elevation = -23.0
                    STATE.cam_distance = 2.65
                else:
                    STATE.cam_az_offset += float(body.get("d_az", 0.0))
                    STATE.cam_elevation = max(-70.0, min(-5.0, STATE.cam_elevation + float(body.get("d_el", 0.0))))
                    STATE.cam_distance = max(1.2, min(5.5, STATE.cam_distance + float(body.get("d_dist", 0.0))))
            self._send_json({"ok": True})
            return

        self.send_error(HTTPStatus.NOT_FOUND)


def _vr_state_snapshot() -> dict:
    with STATE.lock:
        locked = STATE.gaze_locked or {}
        return {
            "sim_dir": STATE.sim_dir,
            "scene": STATE.scene_name,
            "seed": STATE.seed,
            "hand": STATE.hand_mode,
            "instruction": STATE.instruction,
            "instruction_template": STATE.instruction_template,
            "gaze_target_body": locked.get("body", ""),
            "gaze_target_label": locked.get("label", ""),
            "eye_yaw": STATE.eye_yaw,
            "eye_pitch": STATE.eye_pitch,
            "phase": STATE.phase,
            "detail": STATE.phase_detail,
            "turn": STATE.turn,
            "skills": list(STATE.active_skill_ids),
        }


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--host", default="127.0.0.1")
    p.add_argument("--port", type=int, default=18790)
    p.add_argument("--fps", type=float, default=16.0)
    p.add_argument("--vr-port", type=int, default=18801, help="TCP port for Unity VR pose bridge (0 to disable)")
    args = p.parse_args()

    render_worker = LiveRenderWorker(STATE, fps=args.fps)
    render_worker.start()

    vr_bridge: VrBridgeServer | None = None
    if args.vr_port > 0:
        vr_bridge = VrBridgeServer(
            host=args.host,
            port=args.vr_port,
            fps=30.0,
            provider=_vr_state_snapshot,
        ).start()
        print(f"HITCH VR Pose Bridge listening on tcp://{args.host}:{vr_bridge.port}", flush=True)

    server = ThreadingHTTPServer((args.host, args.port), StudioHandler)
    print(f"HITCH Real-Time Studio listening on http://{args.host}:{args.port}", flush=True)
    try:
        server.serve_forever()
    finally:
        if vr_bridge is not None:
            vr_bridge.stop()


if __name__ == "__main__":
    main()
