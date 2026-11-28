[CmdletBinding()]
param([switch]$Microsoft365Test)

$ErrorActionPreference = 'Stop'
$tools = Join-Path $PSScriptRoot '.tooling'
$state = Join-Path $tools 'local-demo'
$demoApi = Join-Path $PSScriptRoot 'dauthau_api/bin/Release/net8.0'
$api = $demoApi
$web = Join-Path $PSScriptRoot 'Dauthau_web/dist'
$pgBin = Join-Path $tools 'postgres/pgsql/bin'
$pgData = Join-Path $state 'pgdata'
$postgres = Join-Path $pgBin 'postgres.exe'
$dotnet = Join-Path $tools 'dotnet/dotnet.exe'
$poppler = Join-Path $tools 'poppler/poppler-25.07.0/Library/bin'
$ocr = Join-Path $tools 'ocr/bin'
$nodeDir = Join-Path $tools 'node-v22.14.0-win-x64'
$node = Join-Path $nodeDir 'node.exe'
$mailbox = Join-Path $PSScriptRoot 'scripts/demo-mailbox'
$appPort = 5080
$apiName = 'api'
$dbName = 'dauthau_demo'
$testRecipient = 'it2@plasma.vn'
if ($Microsoft365Test) {
    $api = Join-Path $tools 'm365-mail-test'
    $appPort = 5081
    $apiName = 'm365-mail-test'
    $dbName = 'dauthau_m365_mail_test'
    $profile = Join-Path $PSScriptRoot 'dauthau_api/appsettings.Microsoft365.json'
    $office = (Get-Content -LiteralPath $profile -Raw -Encoding UTF8 | ConvertFrom-Json).Smtp
    $tenantId = [guid]::Empty
    $clientId = [guid]::Empty
    if ($office.Host -ne 'smtp.office365.com' -or $office.Port -ne 587 -or
        $office.AuthMode -ne 'Microsoft365' -or $office.Security -ne 'StartTls' -or
        $office.From -ne $testRecipient -or
        -not [guid]::TryParse($office.Microsoft365.TenantId, [ref]$tenantId) -or
        -not [guid]::TryParse($office.Microsoft365.ClientId, [ref]$clientId)) {
        throw "The Microsoft 365 test needs a valid SMTP profile for $testRecipient."
    }
}
$appUrl = "http://127.0.0.1:$appPort"

function Test-LocalPort([int]$Port) {
    $client = New-Object Net.Sockets.TcpClient
    try {
        $connection = $client.ConnectAsync([Net.IPAddress]::Loopback, $Port)
        return $connection.Wait(200) -and $client.Connected
    } catch { return $false }
    finally { $client.Dispose() }
}

function Test-ServiceProcess([string]$Name, [string]$Executable) {
    $record = Join-Path $state "$Name.pid"
    if (-not (Test-Path -LiteralPath $record -PathType Leaf)) { return $false }
    $processId = 0
    if (-not [int]::TryParse((Get-Content -LiteralPath $record -Raw).Trim(), [ref]$processId)) { return $false }
    $process = Get-Process -Id $processId -ErrorAction SilentlyContinue
    return ($null -ne $process -and $process.Path -eq (Resolve-Path -LiteralPath $Executable).Path)
}

function Start-LocalService([string]$Name, [string]$Executable, [string]$Arguments, [string]$Directory, [int[]]$Ports) {
    if (-not (Test-ServiceProcess $Name $Executable)) {
        foreach ($port in $Ports) {
            if (Test-LocalPort $port) { throw "Port $port is already in use. Close the application using it and rerun Start-Demo.ps1." }
        }
        $start = @{
            FilePath = $Executable
            ArgumentList = $Arguments
            WorkingDirectory = $Directory
            WindowStyle = 'Hidden'
            RedirectStandardOutput = (Join-Path $state "$Name.out.log")
            RedirectStandardError = (Join-Path $state "$Name.err.log")
            PassThru = $true
        }
        $process = Start-Process @start
        Set-Content -LiteralPath (Join-Path $state "$Name.pid") -Value $process.Id -Encoding Ascii
    }
    $deadline = [DateTime]::UtcNow.AddSeconds(45)
    do {
        $ready = $true
        foreach ($port in $Ports) {
            if (-not (Test-LocalPort $port)) { $ready = $false; break }
        }
        if ($ready) { return }
        if (-not (Test-ServiceProcess $Name $Executable)) { break }
        Start-Sleep -Milliseconds 250
    } while ([DateTime]::UtcNow -lt $deadline)
    $errorLog = Join-Path $state "$Name.err.log"
    if ((Test-Path -LiteralPath $errorLog) -and (Select-String -LiteralPath $errorLog -Pattern 'Application Control policy|0x800711C7' -Quiet)) {
        throw "Windows Application Control blocked $Name. See $errorLog and the Windows notes in README.md."
    }
    throw "$Name did not start. See $errorLog and $state\$Name.out.log."
}

function Set-TemporaryEnvironment($Values, [scriptblock]$Action) {
    $old = @{}
    try {
        foreach ($key in $Values.Keys) {
            $old[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
            [Environment]::SetEnvironmentVariable($key, $Values[$key], 'Process')
        }
        & $Action
    } finally {
        foreach ($key in $old.Keys) {
            [Environment]::SetEnvironmentVariable($key, $old[$key], 'Process')
        }
    }
}

$required = @($postgres, $dotnet, $node, (Join-Path $poppler 'pdftotext.exe'),
    (Join-Path $poppler 'pdftoppm.exe'), (Join-Path $ocr 'tesseract.exe'),
    (Join-Path $ocr 'tessdata/vie.traineddata'), (Join-Path $ocr 'tessdata/eng.traineddata'),
    (Join-Path $demoApi 'DauThau.Api.dll'), (Join-Path $web 'index.html'))
foreach ($file in $required) {
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { throw "Missing demo file: $file. See README.md." }
}

New-Item -ItemType Directory -Path $state -Force | Out-Null
$startLock = [IO.File]::Open((Join-Path $state 'startup.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
try {
    if (-not $Microsoft365Test -and (-not (Test-Path -LiteralPath (Join-Path $mailbox 'node_modules/smtp-server/package.json')) -or
        -not (Test-Path -LiteralPath (Join-Path $mailbox 'node_modules/mailparser/package.json')))) {
        Set-TemporaryEnvironment @{ Path = "$nodeDir;$env:Path" } {
            Push-Location $mailbox
            try {
                & (Join-Path $nodeDir 'npm.cmd') ci --no-audit --no-fund
                if ($LASTEXITCODE -ne 0) { throw 'Could not install the demo mailbox dependency.' }
            } finally { Pop-Location }
        }
    }
    $passwordPath = Join-Path $state 'postgres.key'
    if (-not (Test-Path -LiteralPath $passwordPath -PathType Leaf)) {
        if (Test-Path -LiteralPath (Join-Path $pgData 'PG_VERSION')) { throw "Missing database key: $passwordPath" }
        Set-Content -LiteralPath $passwordPath -Value ([Guid]::NewGuid().ToString('N')) -Encoding Ascii
    }
    $dbPassword = (Get-Content -LiteralPath $passwordPath -Raw).Trim()
    if (-not (Test-Path -LiteralPath (Join-Path $pgData 'PG_VERSION'))) {
        & (Join-Path $pgBin 'initdb.exe') -D $pgData -U dauthau -A scram-sha-256 "--pwfile=$passwordPath" --locale=C --encoding=UTF8
        if ($LASTEXITCODE -ne 0) { throw 'Could not initialize the demo PostgreSQL database.' }
    }
    Start-LocalService 'postgres' $postgres ('-D "{0}" -h 127.0.0.1 -p 55432' -f $pgData) $state @(55432)
    $tries = 0
    do {
        & (Join-Path $pgBin 'pg_isready.exe') -q -h 127.0.0.1 -p 55432 -U dauthau -d postgres -t 2
        if ($LASTEXITCODE -eq 0) { break }
        Start-Sleep -Milliseconds 250
        $tries++
    } while ($tries -lt 20)
    if ($LASTEXITCODE -ne 0) { throw "PostgreSQL is not accepting connections. See $state\postgres.err.log." }

    Set-TemporaryEnvironment @{ PGPASSWORD = $dbPassword } {
        $dbExists = & (Join-Path $pgBin 'psql.exe') -X -h 127.0.0.1 -p 55432 -U dauthau -d postgres -w -Atc "SELECT 1 FROM pg_database WHERE datname='$dbName'"
        if ($LASTEXITCODE -ne 0) { throw 'Could not connect to the demo PostgreSQL database.' }
        if ($dbExists -ne '1') {
            & (Join-Path $pgBin 'createdb.exe') -h 127.0.0.1 -p 55432 -U dauthau -w $dbName
            if ($LASTEXITCODE -ne 0) { throw 'Could not create the demo PostgreSQL database.' }
        }
    }

    if (-not $Microsoft365Test) {
        $mailboxArgs = '"{0}" "{1}"' -f (Join-Path $mailbox 'server.cjs'), (Join-Path $state 'messages')
        Start-LocalService 'mailbox' $node $mailboxArgs $state @(8025, 51025)
    }

    $apiRunning = Test-ServiceProcess $apiName $dotnet
    if (-not $apiRunning) {
        if ($Microsoft365Test) {
            New-Item -ItemType Directory -Path $api -Force | Out-Null
            Copy-Item -Path (Join-Path $demoApi '*') -Destination $api -Recurse -Force
            $seedPath = Join-Path $api 'Database/demo.sql'
            $seed = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'dauthau_api/Database/demo.sql') -Raw -Encoding UTF8
            $seed = $seed.Replace("'phongthau@example.test'", "'$testRecipient'")
            $seed += @'

DO $mail_test$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint WHERE conname = 'm365_test_recipient' AND conrelid = 'recipients'::regclass
    ) THEN
        ALTER TABLE recipients ADD CONSTRAINT m365_test_recipient CHECK (email = 'it2@plasma.vn' OR NOT is_active);
    END IF;
END
$mail_test$;
'@
            [IO.File]::WriteAllText($seedPath, $seed, [Text.UTF8Encoding]::new($false))
            Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'dauthau_api/Demo/feed.json') -Destination (Join-Path $api 'Demo/feed.json') -Force
        }
        $www = Join-Path $api 'wwwroot'
        New-Item -ItemType Directory -Path $www -Force | Out-Null
        Copy-Item -Path (Join-Path $web '*') -Destination $www -Recurse -Force
    }
    $adminPassword = 'DauThau-demo-2026'
    if ($env:DAUTHAU_DEMO_PASSWORD) { $adminPassword = $env:DAUTHAU_DEMO_PASSWORD }
    $apiEnvironment = @{
        ConnectionStrings__Postgres = "Host=127.0.0.1;Port=55432;Database=$dbName;Username=dauthau;Password=$dbPassword;SSL Mode=Disable"
        Admin__Username = 'admin'
        Admin__Password = $adminPassword
        Admin__KeyDirectory = (Join-Path $state "$apiName-keys")
        Source__Mode = 'Demo'
        Polling__Enabled = 'true'
        Smtp__Host = '127.0.0.1'
        Smtp__Port = '51025'
        Smtp__StartTls = 'false'
        Smtp__Security = 'None'
        Smtp__AuthMode = 'None'
        Smtp__AppBaseUrl = $appUrl
        Smtp__From = 'dauthau@example.test'
        Smtp__Username = $null
        Smtp__Password = $null
        Smtp__Microsoft365__ClientSecret = $null
        TESSDATA_PREFIX = (Join-Path $ocr 'tessdata')
        Path = "$poppler;$ocr;$env:Path"
    }
    if (-not $Microsoft365Test) { $apiEnvironment.Admin__KeyDirectory = Join-Path $state 'keys' }
    if ($Microsoft365Test -and -not $apiRunning) {
        $apiEnvironment.Smtp__Host = $office.Host
        $apiEnvironment.Smtp__Port = [string]$office.Port
        $apiEnvironment.Smtp__StartTls = 'true'
        $apiEnvironment.Smtp__Security = $office.Security
        $apiEnvironment.Smtp__AuthMode = $office.AuthMode
        $apiEnvironment.Smtp__From = $office.From
        $apiEnvironment.Smtp__Microsoft365__TenantId = $office.Microsoft365.TenantId
        $apiEnvironment.Smtp__Microsoft365__ClientId = $office.Microsoft365.ClientId
        $apiEnvironment.Smtp__Microsoft365__ClientSecret = $env:Smtp__Microsoft365__ClientSecret
        if ([string]::IsNullOrWhiteSpace($env:Smtp__Microsoft365__ClientSecret)) {
            $secret = Read-Host 'Paste the Entra client secret Value' -AsSecureString
            try {
                if ($secret.Length -eq 0) { throw 'The client secret was empty.' }
                $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secret)
                try { $apiEnvironment.Smtp__Microsoft365__ClientSecret = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer) }
                finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer) }
            } finally { $secret.Dispose() }
        }
    }
    try {
        Set-TemporaryEnvironment $apiEnvironment {
            Start-LocalService $apiName $dotnet "DauThau.Api.dll --urls $appUrl" $api @($appPort)
        }
    } finally {
        $apiEnvironment.Remove('Smtp__Microsoft365__ClientSecret')
    }

    $health = Invoke-RestMethod -Uri "$appUrl/health" -TimeoutSec 5
    if ($health.status -ne 'up') { throw 'The demo API did not pass its health check.' }
    if ($Microsoft365Test) {
        Write-Host "Microsoft 365 demo (recipient: $testRecipient): $appUrl"
        Write-Host "Notification history: $appUrl/#notifications"
    } else {
        Write-Host "Demo: $appUrl"
        Write-Host 'Test mailbox: http://127.0.0.1:8025'
    }
    Write-Host 'User: admin | Default password: DauThau-demo-2026'
} finally {
    $startLock.Dispose()
}

