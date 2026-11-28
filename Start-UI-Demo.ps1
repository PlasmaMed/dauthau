$ErrorActionPreference = 'Stop'
$web = Join-Path $PSScriptRoot 'Dauthau_web'
$portable = Join-Path $PSScriptRoot '.tooling/node-v22.14.0-win-x64'
$node = Join-Path $portable 'node.exe'
if (-not (Test-Path -LiteralPath $node)) { $node = (Get-Command node.exe -ErrorAction Stop).Source }
$originalPath = $env:Path
$url = 'http://127.0.0.1:5179'
$vite = Join-Path $web 'node_modules/vite/bin/vite.js'
$index = Join-Path $web 'dist-demo/index.html'
Push-Location $web
try {
    $env:Path = "$(Split-Path -Parent $node);$env:Path"
    if (-not (Test-Path -LiteralPath $vite)) {
        & npm.cmd ci --no-audit --no-fund
        if ($LASTEXITCODE -ne 0) { throw 'Cannot install the frontend dependencies.' }
    }
    & npm.cmd run build:ui-demo
    if ($LASTEXITCODE -ne 0) { throw 'Cannot build the UI demo.' }

    $existing = try { Invoke-WebRequest -Uri $url -UseBasicParsing -TimeoutSec 1 } catch { $null }
    $entry = [regex]::Match([IO.File]::ReadAllText($index), 'src="/assets/[^"]+"').Value
    if (-not $entry) { throw 'The frontend entry script was not found.' }
    if ($existing -and -not $existing.Content.Contains($entry)) { throw 'Port 5179 is already used by another server.' }

    if (-not $existing) {
        $logs = Join-Path $PSScriptRoot '.tooling/ui-demo'
        New-Item -ItemType Directory -Path $logs -Force | Out-Null
        $launch = @{
            FilePath = $node
            ArgumentList = ('"{0}" preview --host 127.0.0.1 --port 5179 --strictPort --mode ui-demo --outDir dist-demo' -f $vite)
            WorkingDirectory = $web
            WindowStyle = 'Hidden'
            RedirectStandardOutput = (Join-Path $logs 'server.log')
            RedirectStandardError = (Join-Path $logs 'server.err.log')
            PassThru = $true
        }
        $server = Start-Process @launch
        $ready = $false
        for ($i = 0; $i -lt 20 -and -not $server.HasExited; $i++) {
            try {
                $response = Invoke-WebRequest -Uri $url -UseBasicParsing -TimeoutSec 1
                if ($response.Content.Contains($entry)) { $ready = $true; break }
            } catch { Start-Sleep -Milliseconds 300 }
        }
        if (-not $ready) { throw "The demo server did not start. Check $logs\server.err.log." }
    }
    Write-Host "UI demo: $url"
} finally {
    $env:Path = $originalPath
    Pop-Location
}

