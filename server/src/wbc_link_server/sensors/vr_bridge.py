"""Read-only MuJoCo manifest & 30 Hz pose streamer for the Unity VR client.

Reads ``scene.xml``, ``scene_spec.json``, ``session.json``, and ``camera_frames.npy``
(via ``FrameRing``, same pattern as ``viewer.py``) without locking the session or
affecting simulation physics.

Usage:
  python -m wbc_link_server.sensors.vr_bridge --watch-latest --port 18801
  python -m wbc_link_server.sensors.vr_bridge --sim-dir PATH --port 18801
"""

from __future__ import annotations

import argparse
import json
import logging
import signal
import socket
import socketserver
import threading
import time
from collections.abc import Callable
from pathlib import Path
from types import SimpleNamespace

import mujoco
import numpy as np
from scipy.spatial.transform import Rotation

from wbc.core import logs
from wbc.core.eye import Eye
from wbc.paths import data_root
from wbc.robot import eye as head
from wbc_link_server.sensors.frame_ring import FrameRing

log = logging.getLogger("wbc_link_server.sensors.vr_bridge")

GEOM_TYPES = {
    int(mujoco.mjtGeom.mjGEOM_PLANE): "plane",
    int(mujoco.mjtGeom.mjGEOM_SPHERE): "sphere",
    int(mujoco.mjtGeom.mjGEOM_CAPSULE): "capsule",
    int(mujoco.mjtGeom.mjGEOM_CYLINDER): "cylinder",
    int(mujoco.mjtGeom.mjGEOM_BOX): "box",
    int(mujoco.mjtGeom.mjGEOM_MESH): "mesh",
}
VISUAL_GROUPS = (0, 1, 2)

_KNOWN_COLORS: dict[str, tuple[float, float, float]] = {
    "red": (0.85, 0.10, 0.10),
    "blue": (0.10, 0.30, 0.85),
    "green": (0.10, 0.60, 0.20),
    "yellow": (0.95, 0.80, 0.10),
    "purple": (0.50, 0.20, 0.70),
    "orange": (0.90, 0.33, 0.02),
    "cyan": (0.05, 0.70, 0.75),
    "pink": (0.95, 0.45, 0.65),
    "black": (0.08, 0.08, 0.09),
}


def _nearest_color_name(rgba: list[float] | tuple[float, ...] | None) -> str:
    if not rgba or len(rgba) < 3:
        return ""
    r, g, b = float(rgba[0]), float(rgba[1]), float(rgba[2])
    best_name, best_dist = "", float("inf")
    for name, (cr, cg, cb) in _KNOWN_COLORS.items():
        d = (r - cr) ** 2 + (g - cg) ** 2 + (b - cb) ** 2
        if d < best_dist:
            best_name, best_dist = name, d
    return best_name if best_dist <= 0.25 else ""


def _infer_shape_noun(obj: dict) -> str:
    kind = str(obj.get("type") or "")
    size = obj.get("size") or []
    if kind == "sphere":
        return "ball"
    if kind == "cylinder":
        return "cylinder"
    if kind == "box":
        if len(size) >= 3 and (max(size[:3]) - min(size[:3])) < 1e-3:
            return "cube"
        return "box"
    return kind or "object"


def _extract_interactables(spec: dict) -> list[dict]:
    """Build semantic metadata for interactable scene objects (e.g. item_0 -> 'red ball')."""
    out: list[dict] = []
    kind = str(spec.get("kind") or "")
    for obj in spec.get("objects") or []:
        if not isinstance(obj, dict):
            continue
        body = str(obj.get("name") or "")
        if not body:
            continue
        rgba = list(obj.get("rgba") or [0.8, 0.8, 0.8, 1.0])
        if kind == "bimanual_pot" and body == "item_0":
            color = str(obj.get("color") or "red")
            shape = str(obj.get("shape") or "cooking pot")
            label = str(obj.get("label") or "red two-handled cooking pot")
            rgba = [0.80, 0.19, 0.13, 1.0]
        else:
            color = str(obj.get("color") or _nearest_color_name(rgba))
            shape = str(obj.get("shape") or _infer_shape_noun(obj))
            label = str(obj.get("label") or f"{color} {shape}".strip())
        out.append(
            {
                "body": body,
                "label": label,
                "color": color,
                "shape": shape,
                "rgba": _round_list(rgba[:4], 4),
            }
        )
    return out


def _encode(payload: dict) -> bytes:
    return json.dumps(payload, allow_nan=False, separators=(",", ":")).encode("utf-8") + b"\n"


def _round_list(values, digits: int = 5) -> list[float]:
    return [round(float(v), digits) + 0.0 for v in values]


def _read_json_quiet(path: Path) -> dict:
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return {}


def _dynamic_body_flags(model: mujoco.MjModel) -> list[bool]:
    """True for every body that moves (owns a joint or descends from one)."""
    flags = [False] * model.nbody
    for bid in range(1, model.nbody):
        parent = int(model.body_parentid[bid])
        flags[bid] = bool(model.body_jntnum[bid] > 0 or flags[parent])
    return flags


def build_manifest(
    model: mujoco.MjModel,
    data: mujoco.MjData,
    sim_dir: Path,
    session_id: str,
    meta: dict | None = None,
) -> tuple[dict, list[tuple[int, str]]]:
    """Extract visual geoms, static poses, and dynamic body list from a compiled MuJoCo model."""
    meta = meta or {}
    spec = _read_json_quiet(sim_dir / "scene_spec.json")
    bridge = _read_json_quiet(sim_dir / "bridge.json")

    dynamic_flags = _dynamic_body_flags(model)
    body_names = [mujoco.mj_id2name(model, mujoco.mjtObj.mjOBJ_BODY, i) or f"body_{i}" for i in range(model.nbody)]

    visual_body_ids: set[int] = set()
    geoms: list[dict] = []

    for gid in range(model.ngeom):
        if int(model.geom_group[gid]) not in VISUAL_GROUPS:
            continue
        gtype = GEOM_TYPES.get(int(model.geom_type[gid]))
        if gtype is None:
            continue

        matid = int(model.geom_matid[gid])
        rgba = model.mat_rgba[matid] if matid >= 0 else model.geom_rgba[gid]
        if float(rgba[3]) <= 0.01:
            continue

        bid = int(model.geom_bodyid[gid])
        body_name = "world" if bid == 0 else body_names[bid]
        if bid > 0:
            visual_body_ids.add(bid)

        gname = mujoco.mj_id2name(model, mujoco.mjtObj.mjOBJ_GEOM, gid) or f"geom_{gid}"
        entry: dict = {
            "body": body_name,
            "name": gname,
            "type": gtype,
            "rgba": _round_list(rgba, 4),
        }

        if gtype == "mesh":
            mid = int(model.geom_dataid[gid])
            mesh_name = mujoco.mj_id2name(model, mujoco.mjtObj.mjOBJ_MESH, mid) or f"mesh_{mid}"
            # Undo MuJoCo's internal mesh CoM/inertia re-centering so raw STL vertices sit in the exact XML geom frame.
            r_geom = Rotation.from_quat(model.geom_quat[gid], scalar_first=True)
            r_mesh = Rotation.from_quat(model.mesh_quat[mid], scalar_first=True)
            r_raw = r_geom * r_mesh.inv()
            p_raw = model.geom_pos[gid] - r_raw.apply(model.mesh_pos[mid])
            q_raw = r_raw.as_quat(scalar_first=True)
            entry["mesh"] = mesh_name
            entry["pos"] = _round_list(p_raw, 5)
            entry["quat"] = _round_list(q_raw, 5)
            entry["size"] = [0.0, 0.0, 0.0]
        else:
            entry["pos"] = _round_list(model.geom_pos[gid], 5)
            entry["quat"] = _round_list(model.geom_quat[gid], 5)
            entry["size"] = _round_list(model.geom_size[gid], 5)

        if matid >= 0:
            mat_name = mujoco.mj_id2name(model, mujoco.mjtObj.mjOBJ_MATERIAL, matid) or ""
            if mat_name.startswith("household_") and mat_name.endswith("_2d"):
                entry["material"] = mat_name[len("household_") : -len("_2d")]
                entry["texrepeat"] = _round_list(model.mat_texrepeat[matid], 4)
            elif mat_name == "groundplane":
                entry["material"] = "checker"
                entry["texrepeat"] = [1.0, 1.0]

        geoms.append(entry)

    dynamic_bodies: list[tuple[int, str]] = []
    static_poses: dict[str, list[float]] = {}
    all_bodies: list[str] = []

    for bid in sorted(visual_body_ids):
        name = body_names[bid]
        all_bodies.append(name)
        if dynamic_flags[bid]:
            dynamic_bodies.append((bid, name))
        else:
            static_poses[name] = _round_list(np.r_[data.xpos[bid], data.xquat[bid]], 5)

    hand = meta.get("hand") or ("dex3" if "left_hand_thumb_0_link" in body_names else "rubber")
    scene_name = meta.get("scene") or spec.get("kind") or bridge.get("scene") or "unknown"
    seed = meta.get("seed")
    if seed is None:
        seed = spec.get("seed", bridge.get("seed", 0))
    instruction = meta.get("instruction") or spec.get("task", {}).get("instruction", "")
    instruction_template = meta.get("instruction_template") or ""
    interactables = _extract_interactables(spec)
    walls = spec.get("walls")
    if walls is None and any(g["name"].startswith("room_wall_") for g in geoms):
        walls = [[-4.1, 4.1], [-4.1, 4.1]]

    manifest = {
        "type": "manifest",
        "session_id": session_id,
        "scene": str(scene_name),
        "seed": int(seed),
        "hand": str(hand),
        "instruction": str(instruction),
        "instruction_template": str(instruction_template),
        "objects": interactables,
        "walls": walls,
        "bodies": all_bodies,
        "static_poses": static_poses,
        "geoms": geoms,
    }
    return manifest, dynamic_bodies


def compute_ego_pose(
    model: mujoco.MjModel,
    data: mujoco.MjData,
    torso_id: int | None,
    ego_cam_id: int | None,
    ego_movable: bool,
    eye_yaw: float,
    eye_pitch: float,
) -> list[float]:
    """Return [pos_x, pos_y, pos_z, fwd_x, fwd_y, fwd_z, up_x, up_y, up_z, fovy_deg] in MuJoCo world frame."""
    if ego_movable and torso_id is not None:
        pos_local, rot_local = head.mujoco_in_torso(SimpleNamespace(yaw_deg=eye_yaw, pitch_deg=eye_pitch))
        torso_pos = data.xpos[torso_id]
        torso_rot = data.xmat[torso_id].reshape(3, 3)
        cam_pos = torso_pos + torso_rot @ pos_local
        cam_rot = torso_rot @ rot_local
        fwd = -cam_rot[:, 2]
        up = cam_rot[:, 1]
        fovy = float(head.FOVY_DEG)
    elif ego_cam_id is not None:
        cam_pos = data.cam_xpos[ego_cam_id]
        cam_rot = data.cam_xmat[ego_cam_id].reshape(3, 3)
        fwd = -cam_rot[:, 2]
        up = cam_rot[:, 1]
        fovy = float(model.cam_fovy[ego_cam_id])
    else:
        cam_pos = np.array([0.0, 0.0, 1.2])
        fwd = np.array([1.0, 0.0, 0.0])
        up = np.array([0.0, 0.0, 1.0])
        fovy = float(head.FOVY_DEG)
    return _round_list([*cam_pos, *fwd, *up, fovy], 5)


def find_latest_sim_dir(root: Path) -> Path | None:
    """Return the newest open session's runtime/sim directory that has scene.xml and camera_frames.npy."""
    sessions = root / "sessions"
    if not sessions.is_dir():
        return None
    candidates = sorted((p for p in sessions.iterdir() if p.is_dir() and p.name.startswith("ses-")), reverse=True)
    for ses_dir in candidates[:25]:
        record = _read_json_quiet(ses_dir / "session.json")
        if record.get("closed"):
            continue
        sim_dir = ses_dir / "runtime" / "sim"
        if (sim_dir / "scene.xml").is_file() and (sim_dir / "camera_frames.npy").is_file():
            return sim_dir
    return None


def _session_dir_of(sim_dir: Path) -> Path | None:
    if sim_dir.name == "sim" and sim_dir.parent.name == "runtime":
        return sim_dir.parent.parent
    return None


class _ReusableTCPServer(socketserver.ThreadingTCPServer):
    allow_reuse_address = True
    daemon_threads = True


class VrBridgeServer:
    """Read-only background TCP server streaming MuJoCo manifests and 30 Hz poses."""

    def __init__(
        self,
        *,
        host: str = "127.0.0.1",
        port: int = 18801,
        fps: float = 30.0,
        sim_dir: Path | None = None,
        watch_root: Path | None = None,
        provider: Callable[[], dict] | None = None,
    ) -> None:
        self.host = host
        self.port = port
        self.interval = 1.0 / max(1.0, fps)
        self.fixed_sim_dir = sim_dir.resolve() if sim_dir is not None else None
        self.watch_root = (watch_root or data_root()).resolve()
        self.provider = provider

        self._lock = threading.Lock()
        self._stop = threading.Event()
        self._manifest_bytes: bytes | None = None
        self._manifest_seq: int = 0
        self._frame_bytes: bytes = _encode(
            {"type": "standby", "status": {"phase": "idle", "detail": "Waiting for a HITCH simulation session..."}}
        )
        self._frame_seq: int = 0

        self._loaded_sim_dir: Path | None = None
        self._session_id: str = ""
        self._model: mujoco.MjModel | None = None
        self._data: mujoco.MjData | None = None
        self._ring: FrameRing | None = None
        self._dynamic_bodies: list[tuple[int, str]] = []
        self._torso_id: int | None = None
        self._ego_cam_id: int | None = None
        self._ego_movable: bool = False
        self._last_sim_frame: int = -1
        self._last_session_mtime: float = -1.0
        self._cached_session: dict = {}

        self._server: _ReusableTCPServer | None = None
        self._server_thread: threading.Thread | None = None
        self._poll_thread: threading.Thread | None = None

    def start(self) -> VrBridgeServer:
        bridge = self

        class Handler(socketserver.BaseRequestHandler):
            def handle(self) -> None:
                try:
                    self.request.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
                    self.request.settimeout(2.0)
                except OSError:
                    pass
                sent_manifest = -1
                sent_frame = -1
                sent_at = 0.0
                try:
                    while not bridge._stop.is_set():
                        with bridge._lock:
                            m_seq = bridge._manifest_seq
                            m_bytes = bridge._manifest_bytes
                            f_seq = bridge._frame_seq
                            f_bytes = bridge._frame_bytes
                        now = time.monotonic()
                        if m_bytes is not None and m_seq != sent_manifest:
                            self.request.sendall(m_bytes)
                            sent_manifest = m_seq
                            sent_frame = -1  # push current frame immediately after manifest
                        if f_seq != sent_frame or (now - sent_at) >= 0.4:
                            self.request.sendall(f_bytes)
                            sent_frame = f_seq
                            sent_at = now
                        time.sleep(0.012)
                except OSError:
                    return

        self._server = _ReusableTCPServer((self.host, self.port), Handler)
        self.port = int(self._server.server_address[1])
        self._server_thread = threading.Thread(target=self._server.serve_forever, name="vr-bridge-tcp", daemon=True)
        self._poll_thread = threading.Thread(target=self._poll_loop, name="vr-bridge-poll", daemon=True)
        self._server_thread.start()
        self._poll_thread.start()
        log.info("VR pose bridge listening on tcp://%s:%d", self.host, self.port)
        return self

    def stop(self) -> None:
        self._stop.set()
        if self._server is not None:
            self._server.shutdown()
            self._server.server_close()
            self._server = None
        if self._poll_thread is not None:
            self._poll_thread.join(timeout=3.0)
            self._poll_thread = None

    def _clear_sim(self, phase: str = "idle", detail: str = "Waiting for a HITCH simulation session...") -> None:
        self._loaded_sim_dir = None
        self._session_id = ""
        self._model = None
        self._data = None
        self._ring = None
        self._dynamic_bodies = []
        self._last_sim_frame = -1
        standby = _encode({"type": "standby", "status": {"phase": phase, "detail": detail}})
        with self._lock:
            changed = self._manifest_bytes is not None or self._frame_bytes != standby
            self._manifest_bytes = None
            self._frame_bytes = standby
            if changed:
                self._frame_seq += 1

    def _read_session_record(self, sim_dir: Path) -> dict:
        ses_dir = _session_dir_of(sim_dir)
        if ses_dir is None:
            return {}
        path = ses_dir / "session.json"
        try:
            mtime = path.stat().st_mtime
        except OSError:
            return {}
        if mtime != self._last_session_mtime:
            self._cached_session = _read_json_quiet(path)
            self._last_session_mtime = mtime
        return self._cached_session

    def _load_sim(self, sim_dir: Path, meta: dict) -> bool:
        xml_path = sim_dir / "scene.xml"
        ring_path = sim_dir / "camera_frames.npy"
        if not xml_path.is_file() or not ring_path.is_file():
            return False
        try:
            ring = FrameRing(ring_path)
            sample = ring.latest()
            model = mujoco.MjModel.from_xml_path(str(xml_path))
            data = mujoco.MjData(model)
            data.qpos[:] = sample["qpos"]
            data.qvel[:] = sample["qvel"]
            data.time = float(sample["time"])
            mujoco.mj_forward(model, data)
        except Exception:
            return False

        ses_dir = _session_dir_of(sim_dir)
        session_id = ses_dir.name if ses_dir is not None else sim_dir.name
        manifest, dynamic_bodies = build_manifest(model, data, sim_dir, session_id, meta)

        torso_id: int | None = None
        ego_cam_id: int | None = None
        ego_movable = False
        try:
            torso_id = int(model.body("torso_link").id)
        except KeyError:
            torso_id = None
        try:
            ego_cam = model.camera("ego")
            ego_cam_id = int(ego_cam.id)
            ego_link = model.body(int(ego_cam.bodyid[0])).name
            ego_movable = ego_link == "torso_link"
        except KeyError:
            ego_cam_id = None

        self._loaded_sim_dir = sim_dir
        self._session_id = session_id
        self._model = model
        self._data = data
        self._ring = ring
        self._dynamic_bodies = dynamic_bodies
        self._torso_id = torso_id
        self._ego_cam_id = ego_cam_id
        self._ego_movable = ego_movable
        self._last_sim_frame = -1
        self._last_session_mtime = -1.0

        manifest_bytes = _encode(manifest)
        with self._lock:
            self._manifest_bytes = manifest_bytes
            self._manifest_seq += 1
        log.info(
            "VR bridge attached to %s (%s seed=%s, %d visual geoms, %d dynamic bodies)",
            session_id,
            manifest["scene"],
            manifest["seed"],
            len(manifest["geoms"]),
            len(dynamic_bodies),
        )
        return True

    def _poll_loop(self) -> None:
        next_scan = 0.0
        while not self._stop.is_set():
            tick_start = time.monotonic()
            meta = self.provider() if self.provider is not None else {}

            target_sim_dir: Path | None = None
            if self.provider is not None:
                raw_dir = meta.get("sim_dir")
                target_sim_dir = Path(raw_dir).resolve() if raw_dir else None
            elif self.fixed_sim_dir is not None:
                target_sim_dir = self.fixed_sim_dir
            elif tick_start >= next_scan:
                target_sim_dir = find_latest_sim_dir(self.watch_root)
                next_scan = tick_start + 0.5
            else:
                target_sim_dir = self._loaded_sim_dir

            # Detect closed standalone session so Unity cleanly shows standby until the next session starts
            if target_sim_dir is not None and self.provider is None and self.fixed_sim_dir is None:
                rec = self._read_session_record(target_sim_dir)
                if rec.get("closed"):
                    target_sim_dir = None

            if target_sim_dir is None:
                if self._loaded_sim_dir is not None or self.provider is not None:
                    self._clear_sim(
                        phase=str(meta.get("phase") or "idle"),
                        detail=str(meta.get("detail") or "Waiting for a HITCH simulation session..."),
                    )
                self._stop.wait(0.25)
                continue

            if target_sim_dir != self._loaded_sim_dir:
                if not self._load_sim(target_sim_dir, meta):
                    self._stop.wait(0.2)
                    continue

            assert self._model is not None and self._data is not None and self._ring is not None
            try:
                sample = self._ring.latest()
            except ValueError:
                self._stop.wait(self.interval)
                continue

            frame_idx = int(sample["frame"])
            if frame_idx != self._last_sim_frame:
                self._data.qpos[:] = sample["qpos"]
                self._data.qvel[:] = sample["qvel"]
                self._data.time = float(sample["time"])
                mujoco.mj_forward(self._model, self._data)
                self._last_sim_frame = frame_idx

            if self.provider is not None and "eye_yaw" in meta and "eye_pitch" in meta:
                eye_yaw, eye_pitch = float(meta["eye_yaw"]), float(meta["eye_pitch"])
            else:
                rec = self._read_session_record(target_sim_dir)
                parsed_eye = Eye.from_json(rec.get("eye"))
                eye_yaw, eye_pitch = float(parsed_eye.yaw_deg), float(parsed_eye.pitch_deg)

            poses = {
                name: _round_list(np.r_[self._data.xpos[bid], self._data.xquat[bid]], 5)
                for bid, name in self._dynamic_bodies
            }
            ego = compute_ego_pose(
                self._model, self._data, self._torso_id, self._ego_cam_id, self._ego_movable, eye_yaw, eye_pitch
            )

            status = {
                "phase": str(meta.get("phase") or "running"),
                "detail": str(meta.get("detail") or ""),
                "turn": int(meta.get("turn") or 0),
                "skills": list(meta.get("skills") or []),
                "instruction": str(meta.get("instruction") or ""),
                "instruction_template": str(meta.get("instruction_template") or ""),
                "gaze_target_body": str(meta.get("gaze_target_body") or ""),
                "gaze_target_label": str(meta.get("gaze_target_label") or ""),
            }
            packet = _encode(
                {
                    "type": "frame",
                    "session_id": self._session_id,
                    "frame": frame_idx,
                    "sim_time": round(float(self._data.time), 3),
                    "poses": poses,
                    "ego": ego,
                    "eye": {"yaw_deg": round(eye_yaw, 2), "pitch_deg": round(eye_pitch, 2)},
                    "status": status,
                }
            )
            with self._lock:
                self._frame_bytes = packet
                self._frame_seq += 1

            elapsed = time.monotonic() - tick_start
            if elapsed < self.interval:
                self._stop.wait(self.interval - elapsed)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=18801)
    parser.add_argument("--fps", type=float, default=30.0)
    parser.add_argument("--sim-dir", type=Path, help="attach to one simulator directory (runtime/sim)")
    parser.add_argument("--watch-latest", action="store_true", help="auto-attach to the newest active session")
    parser.add_argument("--root", type=Path, help="data root (default: $WBC_DATA or server/data)")
    args = parser.parse_args()

    logs.setup("vr-bridge")
    server = VrBridgeServer(
        host=args.host,
        port=args.port,
        fps=args.fps,
        sim_dir=args.sim_dir,
        watch_root=args.root,
    ).start()
    print(json.dumps({"vr_bridge": f"tcp://{args.host}:{server.port}"}), flush=True)

    stopping = threading.Event()
    for sig in (signal.SIGTERM, signal.SIGINT, signal.SIGHUP):
        signal.signal(sig, lambda *_: stopping.set())
    try:
        while not stopping.wait(0.5):
            pass
    finally:
        server.stop()


if __name__ == "__main__":
    main()
