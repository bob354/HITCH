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

    [switch]$Studio,

    [switch]$Attach
)

$ErrorActionPreference = 'Stop'

$sshOptions = @(
    '-o', 'ExitOnForwardFailure=yes',
    '-o', 'ServerAliveInterval=15',
    '-o', 'ServerAliveCountMax=3',
    '-L', "127.0.0.1:${VrPort}:127.0.0.1:${RemoteVrPort}"
)

if ($Studio) {
    $sshOptions += @('-L', "127.0.0.1:${StudioPort}:127.0.0.1:${StudioPort}")
    Write-Host "Web Studio URL: http://127.0.0.1:$StudioPort"
    Write-Host "Unity VR Stream: tcp://127.0.0.1:$VrPort"

    if ($Attach) {
        Write-Host "Forwarding existing Web Studio ($StudioPort) and VR bridge ($RemoteVrPort) on $SshHost. Press Ctrl+C to close."
        & ssh @sshOptions -N $SshHost
    } else {
        $remoteCommand = "cd '$RemoteRoot/server' && exec ./scripts/run scripts/realtime_studio.py --host 127.0.0.1 --port $StudioPort --vr-port $RemoteVrPort"
        Write-Host "Starting HITCH Real-Time Studio + VR bridge on $SshHost. Press Ctrl+C to stop."
        & ssh @sshOptions -tt $SshHost $remoteCommand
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
