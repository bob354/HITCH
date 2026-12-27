[CmdletBinding()]
param(
    [ValidatePattern('\A[A-Za-z0-9_][A-Za-z0-9_@.:-]*\z')]
    [string]$SshHost = '3090-2',

    [ValidatePattern('\A/[A-Za-z0-9_./-]+\z')]
    [string]$RemoteRoot = '/home/anhtuan/vr_robotics/HITCH',

    [ValidateSet('tabletop_pick', 'bimanual_pot', 'flat')]
    [string]$Scene = 'tabletop_pick',

    [ValidateSet('dex3', 'rubber')]
    [string]$Hand = 'dex3',

    [ValidateRange(0, 2147483647)]
    [int]$Seed = 0,

    [ValidateRange(1, 65535)]
    [int]$LocalPort = 18800,

    [ValidateRange(1, 65535)]
    [int]$RemotePort = 18800,

    [ValidateRange(1, 65535)]
    [int]$VrPort = 18801,

    [ValidateRange(1, 65535)]
    [int]$RemoteVrPort = 18801,

    [ValidateRange(1, 65535)]
    [int]$StudioPort = 18790,

    [ValidateRange(1, 65535)]
    [int]$ModelPort = 8000,

    [switch]$Studio,

    [switch]$Attach,

    [switch]$NoModel,

    [switch]$StopModel
)

$ErrorActionPreference = 'Stop'

if ($StopModel) {
    Write-Host "Stopping detached HITCH-27B vLLM server on $SshHost..."
    $stopCmd = @'
pids=$(pgrep -f '[v]llm serve' || true)
if [ -z "$pids" ]; then
  echo "HITCH-27B vLLM is not running."
  exit 0
fi
echo "Stopping vLLM PID(s): $pids"
kill -TERM $pids || true
for _ in $(seq 1 15); do
  pgrep -f '[v]llm serve' >/dev/null 2>&1 || { echo "vLLM stopped."; exit 0; }
  sleep 1
done
pkill -KILL -f '[v]llm serve' || true
echo "vLLM force-stopped."
'@
    $stopCmd.Replace("`r`n", "`n") | & ssh $SshHost "bash -s"
    if ($LASTEXITCODE -ne 0) { throw "Failed to stop vLLM (exit code $LASTEXITCODE)." }
    return
}

$sshOptions = @(
    '-o', 'ExitOnForwardFailure=yes',
    '-o', 'ServerAliveInterval=15',
    '-o', 'ServerAliveCountMax=3',
    '-L', "127.0.0.1:${VrPort}:127.0.0.1:${RemoteVrPort}"
)

if ($Studio) {
    $sshOptions += @('-L', "127.0.0.1:${StudioPort}:127.0.0.1:${StudioPort}")
    Write-Host "Web Studio URL:  http://127.0.0.1:$StudioPort"
    Write-Host "Unity VR Stream: tcp://127.0.0.1:$VrPort"

    if ($Attach) {
        Write-Host "Forwarding existing Web Studio ($StudioPort) and VR bridge ($RemoteVrPort) on $SshHost. Press Ctrl+C to close."
        & ssh @sshOptions -N $SshHost
    } else {
        $modelBootstrap = ''
        if (-not $NoModel) {
            $modelBootstrap = @'
MODEL_URL="http://127.0.0.1:__MODEL_PORT__/v1/models"
MODEL_LOG="/home/anhtuan/vr_robotics/.tmp/serve_hitch.log"
mkdir -p "$(dirname "$MODEL_LOG")"
if curl -sf --max-time 2 "$MODEL_URL" >/dev/null 2>&1; then
  echo "HITCH-27B vLLM already running on :__MODEL_PORT__ (reusing)."
else
  if pgrep -f '[v]llm serve' >/dev/null 2>&1; then
    echo "HITCH-27B vLLM is already loading; waiting for :__MODEL_PORT__..."
  else
    echo "Auto-loading HITCH-27B vLLM in background (GPUs 2-5, log: $MODEL_LOG)..."
    setsid nohup ./scripts/serve_hitch >"$MODEL_LOG" 2>&1 </dev/null &
    sleep 2
  fi
  ready=0
  for i in $(seq 1 120); do
    if curl -sf --max-time 2 "$MODEL_URL" >/dev/null 2>&1; then
      echo "HITCH-27B vLLM is ready on :__MODEL_PORT__ (stays alive after Ctrl+C)."
      ready=1
      break
    fi
    if ! pgrep -f '[v]llm serve' >/dev/null 2>&1; then
      echo "ERROR: HITCH-27B vLLM exited during startup. Last 40 lines of $MODEL_LOG:" >&2
      tail -n 40 "$MODEL_LOG" >&2 || true
      exit 1
    fi
    if (( i % 5 == 0 )); then
      echo "  still loading HITCH-27B... ($((i * 3))s)"
    fi
    sleep 3
  done
  if [ "$ready" -ne 1 ]; then
    echo "ERROR: Timed out waiting for HITCH-27B vLLM on :__MODEL_PORT__ (check $MODEL_LOG)." >&2
    exit 1
  fi
fi
'@
            $modelBootstrap = $modelBootstrap.Replace('__MODEL_PORT__', "$ModelPort").Replace("`r`n", "`n")
        }

        $remoteCommand = @"
set -euo pipefail
rm -f "`$0" 2>/dev/null || true
cd '$RemoteRoot/server'
$modelBootstrap
exec ./scripts/run scripts/realtime_studio.py --host 127.0.0.1 --port $StudioPort --vr-port $RemoteVrPort
"@
        $remoteCommand = $remoteCommand.Replace("`r`n", "`n")
        $b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($remoteCommand))
        Write-Host "Starting HITCH Real-Time Studio + VR bridge on $SshHost (vLLM persists after Ctrl+C; stop with -StopModel)."
        & ssh @sshOptions -tt $SshHost "f=/tmp/hitch_studio_`$RANDOM.sh; echo $b64 | base64 -d > `$f && exec bash `$f"
    }
} else {
    $sshOptions += @('-L', "127.0.0.1:${LocalPort}:127.0.0.1:${RemotePort}")
    Write-Host "Session HTTP URL: http://127.0.0.1:$LocalPort"
    Write-Host "Unity VR Stream:  tcp://127.0.0.1:$VrPort"

    if ($Attach) {
        Write-Host "Forwarding existing session ($RemotePort) and VR bridge ($RemoteVrPort) on $SshHost. Press Ctrl+C to close."
        & ssh @sshOptions -N $SshHost
    } else {
        $target = "sim://${Scene}?seed=${Seed}"
        $remoteCommand = "cd '$RemoteRoot/server' && { env MUJOCO_GL=disable ./scripts/run -m wbc_link_server.sensors.vr_bridge --watch-latest --port $RemoteVrPort & VR_PID=`$!; trap 'kill `$VR_PID 2>/dev/null || true' EXIT INT TERM; env WBC_HAND=$Hand ./scripts/run -m wbc.session.host --connect '$target' --port $RemotePort; }"
        Write-Host "Starting HITCH ($Scene seed=$Seed hand=$Hand) + VR bridge on $SshHost. Wait for the session ID. Press Ctrl+C to stop."
        & ssh @sshOptions -tt $SshHost $remoteCommand
    }
}

if ($LASTEXITCODE -ne 0) {
    throw "SSH or the HITCH session ended with exit code $LASTEXITCODE."
}
