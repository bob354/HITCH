# HITCH Unity VR Client

Unity `6000.3.10f1` OpenXR PC VR + desktop viewer for HITCH simulations running on `3090-2` (`/home/anhtuan/vr_robotics/HITCH/server`).

- **Dynamic per-seed scenes (`Assets/Scenes/HitchVR.unity`):** Reconstructs any active HITCH `(scene, seed)` (`tabletop_pick`, `bimanual_pot`, `flat`) in 3D at 1:1 scale from the read-only VR pose bridge (`tcp://127.0.0.1:18801`). Switching seeds automatically rebuilds the room, furniture, objects, and G1 + Dex3-1/rubber hands.
- **Movable robot ego view:** Floating WorldSpace window (VR) / draggable Picture-in-Picture panel (desktop) fed at 30–60 Hz by a local `640×400` (`64°` VFOV) ego camera matching HITCH's D455 mount pose.

## Quick Start

### Option A — Watch HITCH-27B live (Web Studio + VR together)

Run from the HITCH repository root in PowerShell:

```powershell
.\client\Tools\Start-Hitch.ps1 -Studio
```

This auto-loads HITCH-27B vLLM (`serve_hitch`, GPUs `2–5`) detached in the background if it isn't already running, waits until `:8000` is ready (~1 min on first launch, instant reuse on subsequent runs), then forwards Web Studio (`http://127.0.0.1:18790`) and the Unity VR pose stream (`tcp://127.0.0.1:18801`). Open `client/` in Unity `6000.3.10f1`, open `Assets/Scenes/HitchVR.unity`, press **Play**, then pick any scene/seed in Web Studio and click **Run Live**.

- `Ctrl+C` stops Web Studio and closes the tunnel while keeping HITCH-27B loaded on `3090-2` for instant restarts.
- Free GPUs `2–5` when done: `.\client\Tools\Start-Hitch.ps1 -StopModel`
- Skip vLLM auto-load: `.\client\Tools\Start-Hitch.ps1 -Studio -NoModel`

### Option B — Standalone simulation session

```powershell
.\client\Tools\Start-Hitch.ps1 -Scene tabletop_pick -Seed 0
# or bimanual cooking pot:
.\client\Tools\Start-Hitch.ps1 -Scene bimanual_pot -Seed 0
```

This starts `wbc.session.host` (`http://127.0.0.1:18800`) and `vr_bridge` (`tcp://127.0.0.1:18801`) together and stops both cleanly on `Ctrl+C`.

### Attach to an existing remote session

```powershell
.\client\Tools\Start-Hitch.ps1 -Attach -RemotePort 18800 -RemoteVrPort 18801
# or attach to an already-running Web Studio:
.\client\Tools\Start-Hitch.ps1 -Studio -Attach
```

## Controls

### VR Mode (press `F8` or launch with `-hitchVR` — Left Controller Only Required)

| Input | Action |
| --- | --- |
| **Left Thumbstick** | Move horizontally relative to headset heading (slides along walls/furniture) |
| **Left Aim + Hold Left Grip** *(on ego window)* | Grab and reposition the floating robot ego window in 3D space (release to pin) |
| **Left Thumbstick Y** *(while holding ego window)* | Adjust window distance (`0.35 m – 4.5 m`) |
| **Left Thumbstick Click** or **Y** | Recall the ego window in front of your current view |
| **X** | Show / hide the ego window |
| **Left Trigger** | Show / hide the stereo status HUD |
| **`F8`** | Toggle OpenXR VR on / off |

*(If the right controller is also held, right grip + right thumbstick Y can grab and distance-adjust the ego window as well.)*

### Desktop Mode

| Input | Action |
| --- | --- |
| **WASD** | Move horizontally |
| **Hold Right Mouse + Move** | Look around |
| **Left-Drag Ego Window** | Reposition the Picture-in-Picture ego monitor |
| **`V`** | Show / hide ego window |
| **`R`** | Reset viewpoint to the scene's default vantage point |
| **`H`** | Show / hide status bar |
| **`F8`** | Toggle OpenXR VR |

## Rebuilding Baked Assets

If G1 meshes or household textures in `server/assets/` change, run **HITCH → Build VR Assets & Scene** in Unity Editor (or batchmode `-executeMethod HitchAssetBuilder.BuildAll`).
