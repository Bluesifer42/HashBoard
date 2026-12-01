<#
  publish.ps1 - rebuild HashBoard and install it into .\app (HashBoard.exe + hb.exe).

    .\publish.ps1            run the tests, build, install, start it again if it was running
    .\publish.ps1 -NoStart   same, but leave it closed

  It builds into a staging folder first, so a failed build never touches the installed copy. Only then is
  HashBoard asked to close (its files are locked while it runs), any hb.exe still running from .\app is stopped
  (e.g. an agent's "hb agent wait", which also locks the files), the new files are copied in, and HashBoard is
  reopened if it was open to begin with. While the files are swapped, .\app\.updating exists: an agent that starts
  its wait again waits for that file to go first.
#>
param([switch]$NoStart)
$ErrorActionPreference = 'Stop'
$root   = $PSScriptRoot
$app    = Join-Path $root 'app'
$exe    = Join-Path $app 'HashBoard.exe'
$hb     = Join-Path $app 'hb.exe'
$stage  = Join-Path $root 'obj\publish-stage'
$marker = Join-Path $app '.updating'

Write-Host 'Running tests...' -ForegroundColor Cyan
dotnet run --project (Join-Path $root 'tests\HashBoard.Tests') -c Release --nologo | Select-Object -Last 1
if ($LASTEXITCODE -ne 0) { throw 'Tests failed - nothing was installed.' }

Write-Host 'Building...' -ForegroundColor Cyan
if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
dotnet publish (Join-Path $root 'src\HashBoard') -c Release -o $stage --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'Build failed - nothing was installed.' }
dotnet publish (Join-Path $root 'src\hb') -c Release -o $stage --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'Build failed - nothing was installed.' }

# Only the copy installed in .\app matters here; a test copy elsewhere is left alone.
$running = @(Get-Process HashBoard -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe })
[IO.File]::WriteAllText($marker, "HashBoard is being updated. Started $(Get-Date -Format s).")
try {
    if ($running.Count -gt 0) {
        Write-Host 'Closing the running HashBoard...' -ForegroundColor Cyan
        if (Test-Path $hb) { & $hb quit | Out-Null }
        foreach ($p in $running) { if (-not $p.WaitForExit(15000)) { throw "HashBoard (PID $($p.Id)) did not close. Quit it from its tray icon and run this again." } }
    }
    $listeners = @(Get-Process hb -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $hb })
    if ($listeners.Count -gt 0) {
        Write-Host "Stopping $($listeners.Count) hb.exe still running from app (an agent's wait; it starts again after the update)..." -ForegroundColor Cyan
        foreach ($p in $listeners) { Stop-Process -Id $p.Id -Force; [void]$p.WaitForExit(5000) }
    }
    Copy-Item -Path (Join-Path $stage '*') -Destination $app -Recurse -Force
    Write-Host "Installed to $app" -ForegroundColor Green
}
finally {
    Remove-Item $marker -ErrorAction SilentlyContinue
    if ($running.Count -gt 0 -and -not $NoStart) {
        # --restore: back exactly as it was (window open where it was, on the same page - or in the tray). Started
        # through hb, which asks the Windows desktop to start it: it is then the user's own program, saving to the real
        # AppData (not a packaged app's private copy, when an agent in the Claude app ran this script), and whatever
        # ran this script can't take it down later. If that fails, HashBoard hands itself over to the desktop.
        & $hb __launch --restore | Out-Null
        if ($LASTEXITCODE -ne 0) { Start-Process $exe -ArgumentList '--restore' }
        Write-Host 'HashBoard restarted as it was (window or tray).' -ForegroundColor Green
    }
}
