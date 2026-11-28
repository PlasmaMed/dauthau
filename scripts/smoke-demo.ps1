param(
    [string]$BaseUrl = 'http://127.0.0.1:5080',
    [string]$Password = $env:DAUTHAU_DEMO_PASSWORD
)
$ErrorActionPreference = 'Stop'
if (-not $Password) { $Password = 'DauThau-demo-2026' }
$session = New-Object Microsoft.PowerShell.Commands.WebRequestSession
$headers = @{ 'X-DauThau-Request' = '1' }

function Invoke-Api([string]$Path, [string]$Method = 'Get', $Body) {
    $request = @{
        Uri = "$BaseUrl/api$Path"
        WebSession = $session
        Method = $Method
        Headers = $headers
        TimeoutSec = 15
    }
    if ($null -ne $Body) {
        $request.ContentType = 'application/json; charset=utf-8'
        $request.Body = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 8 -Compress))
    }
    Invoke-RestMethod @request
}

function Assert-Condition([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function Wait-ForRun([long]$After, [int]$Seconds = 100) {
    $until = [DateTime]::UtcNow.AddSeconds($Seconds)
    do {
        $history = Invoke-Api '/runs?pageSize=10'
        $run = $history.items | Where-Object { $_.id -gt $After -and $_.status -ne 'RUNNING' } | Select-Object -First 1
        if ($run) { return $run }
        Start-Sleep -Seconds 1
    } while ([DateTime]::UtcNow -lt $until)
    throw 'Timed out waiting for a completed poll.'
}

Invoke-Api '/login' 'Post' @{ username = 'admin'; password = $Password } | Out-Null
$dash = Invoke-Api '/dashboard'
Assert-Condition ($dash.sourceMode -eq 'Demo') 'Smoke test requires the demo database.'
$first = Wait-ForRun 0
Assert-Condition ($first.status -eq 'SUCCESS') "Demo poll failed: $($first.errorMessage)"
$matches = Invoke-Api '/matches'
$ids = @($matches.items | ForEach-Object { $_.tender.externalId })
Assert-Condition ($matches.total -eq 4) 'The demo must return exactly four matching packages.'
Assert-Condition ($ids -contains 'DEMO-260005' -and $ids -notcontains 'DEMO-260004') 'AND/NOT rules did not filter as expected.'
$scan = $matches.items | Where-Object { $_.tender.externalId -eq 'DEMO-260002' }
$scanHit = $scan.matches.evidence | Where-Object { $_.scope -eq 'PDF_CONTENT' -and $_.page -eq 2 -and $_.method -eq 'OCR' }
Assert-Condition ([bool]$scanHit) 'Expected OCR evidence on page 2.'
$native = $matches.items | Where-Object { $_.tender.externalId -eq 'DEMO-260003' }
$nativeHit = $native.matches.evidence | Where-Object { $_.page -eq 2 -and $_.method -eq 'TEXT' }
Assert-Condition ([bool]$nativeHit) 'Expected native PDF evidence on page 2.'

$firstMail = Invoke-Api '/notifications'
Assert-Condition ($firstMail.total -eq 4) 'Each matching package must create one notification for the demo recipient.'
if ($dash.smtpEnabled) {
    Assert-Condition (@($firstMail.items | Where-Object { $_.status -ne 'SENT' }).Count -eq 0) 'The demo notifications must be sent.'
    Assert-Condition (@($firstMail.items.digestId | Sort-Object -Unique).Count -eq 1) 'Expected one digest for the recipient.'
}

$latest = (Invoke-Api '/runs?pageSize=1').items[0]
Invoke-Api '/poll' 'Post' | Out-Null
$second = Wait-ForRun $latest.id
Assert-Condition ($second.status -eq 'SUCCESS' -and $second.newCount -eq 0 -and $second.matchedCount -eq 0) 'Repeat poll processed existing versions again.'
Assert-Condition ((Invoke-Api '/notifications').total -eq $firstMail.total) 'Repeat poll duplicated notifications.'

$config = Invoke-Api '/configuration'
$group = $config.groups[0]
$keywordId = $null
try {
    $keyword = @{
        groupId = $group.id; keywordText = "qa-$([Guid]::NewGuid().ToString('N'))"; matchMode = 'ANY_TOKEN'
        requiredKeywords = @(); excludeKeywords = @(); searchScopes = @('DESCRIPTION'); weightScore = 2; isActive = $true
    }
    $keywordId = (Invoke-Api '/configuration/keywords' 'Post' $keyword).id
    $keyword.isActive = $false
    Invoke-Api "/configuration/keywords/$keywordId" 'Put' $keyword | Out-Null
    $updated = Invoke-Api '/configuration'
    $saved = $updated.keywords | Where-Object { $_.id -eq $keywordId }
    Assert-Condition ([bool]$saved -and -not $saved.isActive -and $updated.revision -gt $config.revision) 'Keyword configuration did not refresh.'
} finally {
    if ($keywordId) { Invoke-Api "/configuration/keywords/$keywordId" 'Delete' | Out-Null }
    Invoke-Api '/logout' 'Post' | Out-Null
}
Write-Output 'PASS: demo polling, native PDF, OCR, AND/NOT, digest, deduplication and keyword CRUD.'

