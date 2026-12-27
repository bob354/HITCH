"""Render a side-by-side split-screen MP4 video (1st-person ego camera + 3rd-person whole-body camera)
from a completed HITCH simulation episode directory."""

from __future__ import annotations

import argparse
import json
import math
import subprocess
from pathlib import Path
from urllib.parse import urlparse

import mujoco
import numpy as np
from PIL import Image, ImageDraw, ImageFont
from scipy.spatial.transform import Rotation

from types import SimpleNamespace
from wbc.robot import eye as head


PANEL_W, PANEL_H = 640, 400
TOP_H, BOT_H = 44, 36
CANVAS_W = PANEL_W * 2
CANVAS_H = TOP_H + PANEL_H + BOT_H


def find_session_dir(repo_root: Path, episode_json: dict) -> Path:
    """Locate the matching data/sessions/ses-* directory for an episode."""
    ses_url = episode_json.get("session", "")
    started = float(episode_json.get("started", 0.0))
    sessions_root = repo_root / "data" / "sessions"
    best_match = None
    best_dt = 1e9
    for sdir in sorted(sessions_root.glob("ses-*")):
        sfile = sdir / "session.json"
        if not sfile.exists():
            continue
        rec = json.loads(sfile.read_text())
        if ses_url and rec.get("url") == ses_url:
            dt = abs(sfile.stat().st_mtime - float(episode_json.get("ended", started)))
            if dt < best_dt:
                best_dt = dt
                best_match = sdir
    if best_match is not None:
        return best_match
    # Fallback by closest creation time
    for sdir in sorted(sessions_root.glob("ses-*")):
        dt = abs(sdir.stat().st_mtime - float(episode_json.get("ended", started)))
        if dt < best_dt:
            best_dt = dt
            best_match = sdir
    if best_match is None:
        raise FileNotFoundError("Could not locate session directory for episode")
    return best_match


def load_physics_trajectory(sim_dir: Path) -> tuple[np.ndarray, np.ndarray]:
    """Load concatenated (time, qpos) arrays across all physics_NNNN.npz chunks."""
    chunks = sorted(sim_dir.glob("physics_*.npz"))
    if not chunks:
        raise FileNotFoundError(f"No physics_*.npz chunks found in {sim_dir}")
    times, qposes = [], []
    for c in chunks:
        z = np.load(c, allow_pickle=False)
        times.append(z["time"])
        qposes.append(z["qpos"])
    return np.concatenate(times, axis=0), np.concatenate(qposes, axis=0)


def extract_events(ep_dir: Path, ses_dir: Path) -> tuple[list[dict], list[dict]]:
    """Extract observation eye keyframes and perceive point overlays."""
    obs_events = []
    obs_root = ses_dir / "observations"
    obs_frame_map = {}
    if obs_root.exists():
        def obs_num(p: Path) -> int:
            try:
                return int(p.name.split("-")[1])
            except Exception:
                return 0

        for odir in sorted(obs_root.glob("obs-*"), key=obs_num):
            ofile = odir / "observation.json"
            if not ofile.exists():
                continue
            rec = json.loads(ofile.read_text())
            cframe = int(rec.get("camera_frame", 0))
            eye_cfg = rec.get("eye") or {"yaw_deg": 0.0, "pitch_deg": 45.0}
            obs_events.append(
                {
                    "id": odir.name,
                    "frame": cframe,
                    "yaw_deg": float(eye_cfg.get("yaw_deg", 0.0)),
                    "pitch_deg": float(eye_cfg.get("pitch_deg", 45.0)),
                }
            )
            obs_frame_map[odir.name] = cframe

    # Parse perceive tool calls and turn actions from messages.jsonl
    perceive_events = []
    msg_file = ep_dir / "messages.jsonl"
    current_obs_id = "obs-1"
    turn_idx = 0
    if msg_file.exists():
        for line in msg_file.read_text().splitlines():
            if not line.strip():
                continue
            row = json.loads(line)
            role = row.get("role")
            text = str(row.get("text") or "")
            if "Observation obs-" in text:
                for tok in text.split():
                    if tok.startswith("obs-"):
                        current_obs_id = tok.rstrip(".:,;")
                        break
            if role == "assistant":
                turn_idx += 1
                for tc in row.get("tool_calls") or []:
                    name = tc.get("name")
                    try:
                        args = json.loads(tc.get("arguments") or "{}")
                    except Exception:
                        args = {}
                    if name == "perceive" and "points" in args:
                        perceive_events.append(
                            {
                                "frame": obs_frame_map.get(current_obs_id, 0),
                                "obs_id": current_obs_id,
                                "turn": turn_idx,
                                "points": args["points"],
                            }
                        )
    return obs_events, perceive_events


def interp_eye(frame_idx: float, obs_events: list[dict]) -> tuple[float, float]:
    """Interpolate head-camera (yaw_deg, pitch_deg) smoothly right before each observation."""
    if not obs_events:
        return 0.0, 45.0
    prev_yaw, prev_pitch = obs_events[0]["yaw_deg"], obs_events[0]["pitch_deg"]
    for ev in obs_events:
        f = float(ev["frame"])
        target_yaw, target_pitch = ev["yaw_deg"], ev["pitch_deg"]
        if frame_idx <= f:
            # Smoothly pan/tilt over the last 15 physics frames (~0.3s) leading into the observation
            trans_start = f - 15.0
            if frame_idx <= trans_start:
                return prev_yaw, prev_pitch
            alpha = (frame_idx - trans_start) / 15.0
            alpha = alpha * alpha * (3.0 - 2.0 * alpha)
            return (
                prev_yaw + alpha * (target_yaw - prev_yaw),
                prev_pitch + alpha * (target_pitch - prev_pitch),
            )
        prev_yaw, prev_pitch = target_yaw, target_pitch
    return prev_yaw, prev_pitch


def wrap_angle_deg(a: float) -> float:
    return (a + 180.0) % 360.0 - 180.0


def set_ego_camera(model: mujoco.MjModel, cam_id: int, fixed_pose: tuple[np.ndarray, np.ndarray], movable: bool, yaw_deg: float, pitch_deg: float) -> None:
    """Apply head mount orientation to the ego camera in MuJoCo model."""
    if not movable:
        model.cam_pos[cam_id], model.cam_quat[cam_id] = fixed_pose
        return
    setting = SimpleNamespace(yaw_deg=yaw_deg, pitch_deg=pitch_deg)
    position, rotation = head.mujoco_in_torso(setting)
    model.cam_pos[cam_id] = position
    model.cam_quat[cam_id] = Rotation.from_matrix(rotation).as_quat(scalar_first=True)


def draw_perceive_overlay(img_pil: Image.Image, points: list[list[float]]) -> None:
    """Draw numbered green crosshairs on the 1st-person panel matching normalized 0..1000 coordinates."""
    draw = ImageDraw.Draw(img_pil)
    for idx, pt in enumerate(points, start=1):
        if len(pt) < 2:
            continue
        px = int(round(float(pt[0]) / 1000.0 * (PANEL_W - 1)))
        py = int(round(float(pt[1]) / 1000.0 * (PANEL_H - 1)))
        r = 6
        draw.ellipse((px - r - 2, py - r - 2, px + r + 2, py + r + 2), fill=(0, 0, 0))
        draw.ellipse((px - r, py - r, px + r, py + r), fill=(80, 255, 170), outline=(10, 40, 25), width=2)
        label = str(idx)
        draw.text((px + 9, py - 9), label, fill=(0, 0, 0))
        draw.text((px + 8, py - 10), label, fill=(140, 255, 200))


def render_episode(repo_root: Path, ep_dir: Path, out_mp4: Path, fps: int = 30) -> None:
    ep_json = json.loads((ep_dir / "episode.json").read_text())
    ses_dir = find_session_dir(repo_root, ep_json)
    sim_dir = ses_dir / "runtime" / "sim"
    xml_path = sim_dir / "scene.xml"

    times, qposes = load_physics_trajectory(sim_dir)
    obs_events, perceive_events = extract_events(ep_dir, ses_dir)

    model = mujoco.MjModel.from_xml_path(str(xml_path))
    data = mujoco.MjData(model)
    model.vis.global_.offwidth = PANEL_W
    model.vis.global_.offheight = PANEL_H
    model.vis.quality.offsamples = 4
    model.vis.map.znear = 0.005 / model.stat.extent

    # Hide collision debug geoms (alpha < 0.99 or *_collision / *_contact / *_pad) so visuals stay crisp
    wall_ids = []
    furniture_centers = []
    for gid in range(model.ngeom):
        gname = mujoco.mj_id2name(model, mujoco.mjtObj.mjOBJ_GEOM, gid) or ""
        if gname.startswith("room_wall_"):
            wall_ids.append(gid)
        if gname in ("source_support_0", "destination_support_0"):
            furniture_centers.append(gid)

    ego_cam = model.camera("ego")
    ego_cam_id = ego_cam.id
    ego_link = model.body(int(ego_cam.bodyid[0])).name
    ego_movable = ego_link == "torso_link"
    ego_fixed_pose = (ego_cam.pos.copy(), ego_cam.quat.copy())
    pelvis_id = model.body("pelvis").id

    renderer = mujoco.Renderer(model, height=PANEL_H, width=PANEL_W)
    scene_option = mujoco.MjvOption()
    # Only render visual geom groups (0, 1, 2), hiding collision hulls in group 3+
    scene_option.geomgroup[:] = [1, 1, 1, 0, 0, 0]

    # Build monotonic timeline at target FPS, skipping paused duplicate timestamps
    dt = 1.0 / float(fps)
    unique_mask = np.r_[True, np.diff(times) > 1e-6]
    u_indices = np.nonzero(unique_mask)[0]
    u_times = times[u_indices]

    t_end = float(u_times[-1])
    sample_times = np.arange(0.0, max(t_end, dt) + 1e-6, dt)
    sample_pos = np.searchsorted(u_times, sample_times, side="left")
    sample_pos = np.clip(sample_pos, 0, len(u_indices) - 1)
    frame_indices = u_indices[sample_pos]

    # Map perceive holds (insert 0.55s = 16 frames hold when perceive fires on an observation)
    perceive_by_frame: dict[int, list[dict]] = {}
    for pev in perceive_events:
        # Snap to nearest sampled physics frame
        nearest = int(frame_indices[int(np.argmin(np.abs(frame_indices - pev["frame"])))])
        perceive_by_frame.setdefault(nearest, []).append(pev)

    # Smooth 3rd-person camera state
    ext_cam = mujoco.MjvCamera()
    ext_cam.type = mujoco.mjtCamera.mjCAMERA_FREE
    ext_cam.distance = 2.65
    ext_cam.elevation = -23.0
    smooth_lookat = None
    smooth_azimuth = None

    check = ep_json.get("check") or {}
    instruction = check.get("instruction") or ep_json.get("task", "tabletop_pick")
    seed_str = urlparse(ep_json.get("target", "")).query
    is_success = bool(check.get("success", ep_json.get("stop", {}).get("success", False)))
    status_badge = "CHECK: SUCCESS" if is_success else "CHECK: FAILED"
    badge_color = (22, 163, 74) if is_success else (220, 38, 38)

    out_mp4.parent.mkdir(parents=True, exist_ok=True)
    ffmpeg_cmd = [
        "ffmpeg",
        "-y",
        "-f",
        "rawvideo",
        "-vcodec",
        "rawvideo",
        "-s",
        f"{CANVAS_W}x{CANVAS_H}",
        "-pix_fmt",
        "rgb24",
        "-r",
        str(fps),
        "-i",
        "-",
        "-an",
        "-vcodec",
        "libx264",
        "-pix_fmt",
        "yuv420p",
        "-preset",
        "fast",
        "-crf",
        "20",
        "-movflags",
        "+faststart",
        str(out_mp4),
    ]
    proc = subprocess.Popen(ffmpeg_cmd, stdin=subprocess.PIPE, stderr=subprocess.PIPE)
    font = ImageFont.load_default()

    saved_wall_alphas = {wid: float(model.geom_rgba[wid, 3]) for wid in wall_ids}
    seen_perceive_frames = set()

    def render_dual_frame(fidx: int, sim_t: float, perceive_pts: list[list[float]] | None = None, turn_hint: int | None = None) -> bytes:
        nonlocal smooth_lookat, smooth_azimuth
        data.qpos[:] = qposes[fidx]
        data.time = sim_t
        mujoco.mj_forward(model, data)

        # 1) Render 1st-person head camera with all walls opaque
        for wid, alpha in saved_wall_alphas.items():
            model.geom_rgba[wid, 3] = alpha
        yaw_deg, pitch_deg = interp_eye(float(fidx), obs_events)
        set_ego_camera(model, ego_cam_id, ego_fixed_pose, ego_movable, yaw_deg, pitch_deg)
        renderer.update_scene(data, camera="ego", scene_option=scene_option)
        rgb_ego = renderer.render().copy()

        # 2) Update smooth 3rd-person camera tracking pelvis + furniture context
        pelvis_pos = data.body(pelvis_id).xpos.copy()
        pelvis_mat = data.body(pelvis_id).xmat.reshape(3, 3)
        forward = pelvis_mat[:, 0]
        heading_deg = float(np.degrees(np.arctan2(forward[1], forward[0])))
        target_azimuth = heading_deg + 180.0 - 38.0

        if furniture_centers:
            f_xy = np.mean([data.geom_xpos[gid][:2] for gid in furniture_centers], axis=0)
            # Blend pelvis with nearby furniture so robot and workspace both stay in frame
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

        if smooth_lookat is None:
            smooth_lookat = target_lookat
            smooth_azimuth = target_azimuth
        else:
            smooth_lookat = 0.90 * smooth_lookat + 0.10 * target_lookat
            diff = wrap_angle_deg(target_azimuth - smooth_azimuth)
            smooth_azimuth = smooth_azimuth + 0.045 * diff

        ext_cam.lookat[:] = smooth_lookat
        ext_cam.azimuth = smooth_azimuth

        # Cutaway any room wall positioned between the 3rd-person camera and lookat
        az_rad = math.radians(ext_cam.azimuth)
        el_rad = math.radians(ext_cam.elevation)
        # In MuJoCo MjvCamera, azimuth is the viewing ray direction; camera sits opposite along -ray
        ray_dir = np.array([math.cos(el_rad) * math.cos(az_rad), math.cos(el_rad) * math.sin(az_rad), math.sin(el_rad)])
        cam_pos = smooth_lookat - ext_cam.distance * ray_dir
        to_cam = cam_pos[:2] - smooth_lookat[:2]
        for wid in wall_ids:
            w_vec = data.geom_xpos[wid][:2] - smooth_lookat[:2]
            # Hide wall if it lies on the camera side of the scene
            if float(np.dot(w_vec, to_cam)) > 0.25 * float(np.linalg.norm(w_vec)) * float(np.linalg.norm(to_cam) + 1e-6):
                model.geom_rgba[wid, 3] = 0.0
            else:
                model.geom_rgba[wid, 3] = saved_wall_alphas[wid]

        renderer.update_scene(data, camera=ext_cam, scene_option=scene_option)
        rgb_3rd = renderer.render().copy()

        # 3) Compose side-by-side split-screen frame
        canvas = Image.new("RGB", (CANVAS_W, CANVAS_H), (15, 23, 42))
        ego_pil = Image.fromarray(rgb_ego)
        if perceive_pts:
            draw_perceive_overlay(ego_pil, perceive_pts)
        third_pil = Image.fromarray(rgb_3rd)

        canvas.paste(ego_pil, (0, TOP_H))
        canvas.paste(third_pil, (PANEL_W, TOP_H))

        draw = ImageDraw.Draw(canvas)
        # Center vertical divider
        draw.line([(PANEL_W, 0), (PANEL_W, TOP_H + PANEL_H)], fill=(71, 85, 105), width=3)
        draw.line([(0, TOP_H - 1), (CANVAS_W, TOP_H - 1)], fill=(51, 65, 85), width=1)
        draw.line([(0, TOP_H + PANEL_H), (CANVAS_W, TOP_H + PANEL_H)], fill=(51, 65, 85), width=1)

        # Top headers
        ego_title = f"1ST-PERSON VIEW (G1 HEAD CAM)  |  yaw={yaw_deg:+.0f} deg, pitch={pitch_deg:.0f} deg"
        if perceive_pts:
            ego_title += f"  [PERCEIVE x{len(perceive_pts)}]"
        draw.text((14, 15), ego_title, fill=(125, 211, 252) if perceive_pts else (241, 245, 249), font=font)

        third_title = f"3RD-PERSON VIEW (WHOLE-BODY)   |  sim t={sim_t:5.1f}s  |  {seed_str}"
        draw.text((PANEL_W + 14, 15), third_title, fill=(241, 245, 249), font=font)

        # Status badge top-right
        bx0 = CANVAS_W - 145
        draw.rectangle([bx0, 9, CANVAS_W - 12, 34], fill=badge_color)
        draw.text((bx0 + 12, 16), status_badge, fill=(255, 255, 255), font=font)

        # Bottom task instruction bar
        short_inst = instruction if len(instruction) <= 135 else instruction[:132] + "..."
        draw.text((14, TOP_H + PANEL_H + 11), f"Task: {short_inst}", fill=(203, 213, 225), font=font)

        return canvas.tobytes()

    try:
        # Hold initial frame briefly (0.4s)
        first_bytes = render_dual_frame(int(frame_indices[0]), float(times[frame_indices[0]]))
        for _ in range(int(0.4 * fps)):
            proc.stdin.write(first_bytes)

        for fidx in frame_indices:
            f_int = int(fidx)
            sim_t = float(times[f_int])
            if f_int in perceive_by_frame and f_int not in seen_perceive_frames:
                seen_perceive_frames.add(f_int)
                for pev in perceive_by_frame[f_int]:
                    p_bytes = render_dual_frame(f_int, sim_t, perceive_pts=pev["points"], turn_hint=pev["turn"])
                    for _ in range(int(0.55 * fps)):
                        proc.stdin.write(p_bytes)
            frame_bytes = render_dual_frame(f_int, sim_t)
            proc.stdin.write(frame_bytes)

        # Hold final frame for 1.0s so viewer clearly sees the end outcome
        last_bytes = render_dual_frame(int(frame_indices[-1]), float(times[frame_indices[-1]]))
        for _ in range(fps):
            proc.stdin.write(last_bytes)
    finally:
        renderer.close()
        if proc.stdin:
            proc.stdin.close()
        stderr_out = proc.stderr.read().decode("utf-8", errors="replace") if proc.stderr else ""
        ret = proc.wait()
        if ret != 0:
            raise RuntimeError(f"ffmpeg exited with {ret}:\n{stderr_out}")


def main() -> None:
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("--episode", type=Path, required=True, help="Episode directory under data/episodes/")
    p.add_argument("--output", type=Path, required=True, help="Output MP4 path")
    p.add_argument("--fps", type=int, default=30)
    args = p.parse_args()
    repo_root = Path(__file__).resolve().parents[1]
    render_episode(repo_root, args.episode.resolve(), args.output.resolve(), fps=args.fps)
    print(f"Rendered split-screen video: {args.output} ({args.output.stat().st_size / 1024:.1f} KiB)")


if __name__ == "__main__":
    main()
