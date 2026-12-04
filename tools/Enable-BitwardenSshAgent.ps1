$ErrorActionPreference = 'Stop'

$winget = Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps\winget.exe'
$powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
if (-not (Test-Path $winget)) { throw 'winget was not found. Install App Installer from the Microsoft Store.' }

Write-Host 'Ruck SSH: use Bitwarden for SSH keys' -ForegroundColor Cyan

& $winget list --id Bitwarden.Bitwarden --exact --accept-source-agreements | Out-Null
if ($LASTEXITCODE -ne 0) {
    Write-Host 'Installing Bitwarden desktop...'
    & $winget install --id Bitwarden.Bitwarden --exact --silent --accept-package-agreements --accept-source-agreements
    if ($LASTEXITCODE -ne 0) { throw 'winget could not install Bitwarden.' }
} else {
    Write-Host 'Bitwarden desktop is already installed.'
}

$agent = Get-Service ssh-agent -ErrorAction SilentlyContinue
if ($agent -and ($agent.Status -ne 'Stopped' -or $agent.StartType -ne 'Disabled')) {
    Write-Host 'Turning off the Windows OpenSSH agent (admin prompt)...'
    $fix = 'Stop-Service ssh-agent -ErrorAction SilentlyContinue; Set-Service ssh-agent -StartupType Disabled'
    Start-Process $powershell -Verb RunAs -Wait -ArgumentList '-NoProfile', '-Command', $fix
    $agent = Get-Service ssh-agent
    if ($agent.StartType -ne 'Disabled') { throw 'The Windows OpenSSH agent is still enabled.' }
}
Write-Host 'Windows OpenSSH agent is off.'

Write-Host ''
Write-Host 'Last step, in the Bitwarden app:' -ForegroundColor Cyan
Write-Host '  1. Log in (self-hosted Vaultwarden: choose your server on the login screen).'
Write-Host '  2. Settings > turn on "Enable SSH agent".'
Write-Host '  3. Add your keys as SSH key items (New > SSH key, or import an existing key).'
Write-Host '  4. If Bitwarden was already open, quit it fully (tray icon > Quit) and reopen it so it takes over the agent pipe.'
Write-Host ''
Write-Host 'In Ruck, leave a host''s key empty and ssh will use the keys in Bitwarden.'
