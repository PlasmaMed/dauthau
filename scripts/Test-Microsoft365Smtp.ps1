[CmdletBinding()]
param([switch]$SendTest)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$profile = Join-Path $root 'dauthau_api/appsettings.Microsoft365.json'
$smtp = (Get-Content -LiteralPath $profile -Raw -Encoding UTF8 | ConvertFrom-Json).Smtp
$tenantId = [guid]::Empty
$clientId = [guid]::Empty
if ($smtp.Host -ne 'smtp.office365.com' -or $smtp.Port -ne 587 -or
    $smtp.AuthMode -ne 'Microsoft365' -or $smtp.Security -ne 'StartTls' -or
    -not [guid]::TryParse($smtp.Microsoft365.TenantId, [ref]$tenantId) -or
    -not [guid]::TryParse($smtp.Microsoft365.ClientId, [ref]$clientId)) {
    throw 'Invalid Microsoft 365 SMTP configuration.'
}
$sender = [Net.Mail.MailAddress]::new($smtp.From).Address
$recipient = 'it2@plasma.vn'
$payload = @{
    client_id = $clientId.ToString()
    grant_type = 'client_credentials'
    scope = 'https://outlook.office365.com/.default'
    client_secret = $env:Smtp__Microsoft365__ClientSecret
}
if ([string]::IsNullOrWhiteSpace($payload.client_secret)) {
    $secret = Read-Host 'Paste the Entra client secret Value' -AsSecureString
    try {
        if ($secret.Length -eq 0) { throw 'The client secret was empty.' }
        $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secret)
        try { $payload.client_secret = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer) }
        finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer) }
    } finally { $secret.Dispose() }
}
try {
    $request = @{
        Uri = "https://login.microsoftonline.com/$tenantId/oauth2/v2.0/token"
        Method = 'Post'
        ContentType = 'application/x-www-form-urlencoded'
        Body = $payload
        MaximumRedirection = 0
        TimeoutSec = 20
    }
    $token = Invoke-RestMethod @request
} catch {
    if ($_.Exception.Response) {
        throw "Microsoft Entra rejected the token request (HTTP $([int]$_.Exception.Response.StatusCode))."
    }
    throw
} finally {
    $payload.Remove('client_secret')
}
$testFile = $null
try {
    if ($token.access_token -cnotmatch '^[A-Za-z0-9._~+/=-]+$') { throw 'Microsoft Entra did not return a valid access token.' }
    $curlConfig = 'oauth2-bearer = "{0}"' -f $token.access_token
    $curlArgs = @('--disable', '--config', '-', '--silent', '--show-error', '--max-time', '20', '--ssl-reqd',
        '--user', ($sender + ':'), '--login-options', 'AUTH=XOAUTH2', 'smtp://smtp.office365.com:587/')
    if ($SendTest) {
        $testFile = [IO.Path]::GetTempFileName()
        $subject = '[TEST] DauThau Microsoft 365 ' + [DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss') + ' UTC'
        $lines = @(
            "From: <$sender>"
            "To: <$recipient>"
            "Subject: $subject"
            ('Date: ' + [DateTime]::UtcNow.ToString('r'))
            ('Message-ID: <' + [guid]::NewGuid().ToString('N') + '@' + $sender.Split('@')[-1] + '>')
            'MIME-Version: 1.0'
            'Content-Type: text/plain; charset=us-ascii'
            ''
            'Microsoft 365 SMTP OAuth2 delivery check for the DauThau application.'
            ''
        )
        [IO.File]::WriteAllText($testFile, ($lines -join ([string][char]13 + [char]10)), [Text.Encoding]::ASCII)
        $curlArgs += @('--mail-from', $sender, '--mail-rcpt', $recipient, '--upload-file', $testFile)
    } else {
        $curlArgs += @('--request', 'NOOP')
    }
    $curlConfig | & curl.exe @curlArgs
    if ($LASTEXITCODE -ne 0) { throw "SMTP OAuth2 check failed (curl exit code $LASTEXITCODE)." }
    if ($SendTest) {
        Write-Host "Microsoft 365 accepted one test email to $recipient."
        Write-Host "Subject: $subject"
    } else {
        Write-Host "SMTP OAuth2 authentication succeeded for $sender. No email was sent."
    }
} finally {
    if ($testFile) { Remove-Item -LiteralPath $testFile -ErrorAction SilentlyContinue }
    Remove-Variable -Name curlConfig, token -ErrorAction SilentlyContinue
}

