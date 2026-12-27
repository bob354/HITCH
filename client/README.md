# HITCH Unity client

The Linux machine runs the HITCH session and MuJoCo. The local Unity project reads the session's status and head-camera snapshots over the SSH forward at `http://127.0.0.1:18800`.

## Start a simulation

Run this in PowerShell from the HITCH repository root. The default SSH host is `3090-2`, with HITCH installed at `/home/anhtuan/vr_robotics/HITCH`. The remote checkout must be able to run `server/scripts/run`.

```powershell
.\client\Tools\Start-Hitch.ps1
```

Wait for the session ID. Leave that terminal open and run this in another terminal:

```powershell
curl.exe --fail http://127.0.0.1:18800/health
```

The response includes the same session ID. Open `client/` in Unity `6000.3.10f1`, open `Assets/Scenes/HitchSession.unity`, and press **Play**. The viewer shows one snapshot at startup. **Refresh snapshot** fetches the current status and captures another image.

Stop the simulation and tunnel with Ctrl+C in the launcher terminal.

## Attach to an existing session

Use the port printed when the remote session started. For a session on remote port `18801`, run:

```powershell
.\client\Tools\Start-Hitch.ps1 -Attach -RemotePort 18801
```

Use `-SshHost` to select a different SSH destination. Use `-RemoteRoot` to launch from a different checkout. If you pass `-LocalPort`, set **Session Url** on the scene's **HITCH Session** object to the matching localhost URL. In attach mode, stopping the launcher closes the tunnel and the remote session continues running.
