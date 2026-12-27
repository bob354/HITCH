[CmdletBinding()]
param(
    [ValidatePattern('\A[A-Za-z0-9_][A-Za-z0-9_@.:-]*\z')]
    [string]$SshHost = '3090-2',

    [ValidatePattern('\A/[A-Za-z0-9_./-]+\z')]
    [string]$RemoteRoot = '/home/anhtuan/vr_robotics/HITCH',

    [ValidateRange(1, 65535)]
    [int]$LocalPort = 18800,

    [ValidateRange(1, 65535)]
    [int]$RemotePort = 18800,

    [ValidateRange(0, 2147483647)]
    [int]$Seed = 0,

    [switch]$Attach
)

$ErrorActionPreference = 'Stop'
$forward = "127.0.0.1:${LocalPort}:127.0.0.1:${RemotePort}"
$sshOptions = @('-o', 'ExitOnForwardFailure=yes', '-o', 'ServerAliveInterval=15', '-o', 'ServerAliveCountMax=3', '-L', $forward)

Write-Host "Unity URL: http://127.0.0.1:$LocalPort"
if ($Attach) {
    Write-Host "Forwarding the existing HITCH session on ${SshHost}:${RemotePort}. Press Ctrl+C to close the tunnel."
    & ssh @sshOptions -N $SshHost
} else {
    $remoteCommand = "cd '$RemoteRoot/server' && exec env WBC_HAND=dex3 ./scripts/run -m wbc.session.host --connect 'sim://tabletop_pick?seed=$Seed' --port $RemotePort"
    Write-Host "Starting HITCH on $SshHost. Wait for the session ID. Press Ctrl+C to stop the simulation and tunnel."
    & ssh @sshOptions -tt $SshHost $remoteCommand
}
if ($LASTEXITCODE -ne 0) {
    throw "SSH or the HITCH session ended with exit code $LASTEXITCODE."
}
