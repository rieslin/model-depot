# Stop Model Depot. Called by Stop.cmd.
#
#   -Quiet   no dialog
#
# The server is asked to stop, which lets it finish what it is writing. Fingerprints already computed are kept;
# a file that was half-way through is simply done again next time. If the server does not stop within 30 seconds
# its process is ended.
param([switch]$Quiet)

. (Join-Path $PSScriptRoot 'common.ps1')
$Silent = [bool]$Quiet

# The Windows app (desktop\app\ModelDepot.exe) keeps an icon in the notification area; stopping Model Depot closes it
# too. "--quit" makes the running window end without touching the server; with none running it ends at once. (Not with
# "--offscreen": without "--data" that switch gives the run a temporary data folder of its own, so the signal would not
# reach the window that runs.)
$windowExe = Join-Path (Split-Path $PSScriptRoot -Parent) 'desktop\app\ModelDepot.exe'
if (Test-Path -LiteralPath $windowExe) {
    try { Start-Process -FilePath $windowExe -ArgumentList '--quit' -WindowStyle Hidden -Wait } catch { }
}

$info = Read-JsonFile $ServerInfo
$url = Get-RunningUrl
if (-not $url) {
    Show-Message (T 'not_running')
    exit 0
}

try { Invoke-Local ($url + '/api/admin/shutdown') 'POST' 10000 | Out-Null } catch { }

$proc = $null
if ($info -and $info.pid) { $proc = Get-Process -Id ([int]$info.pid) -ErrorAction SilentlyContinue }
if ($proc -and $proc.ProcessName -like 'python*') {
    if (-not $proc.WaitForExit(30000)) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
} else {
    for ($i = 0; $i -lt 60; $i++) {
        Start-Sleep -Milliseconds 500
        if (-not (Get-RunningUrl)) { break }
    }
}
Show-Message (T 'stopped')
exit 0
