# Sign the release binaries only when a real Authenticode certificate is configured.
# Required GitHub Actions secrets:
#   WINDOWS_SIGNING_CERTIFICATE_BASE64
#   WINDOWS_SIGNING_CERTIFICATE_PASSWORD (optional for a passwordless PFX)
$ErrorActionPreference = 'Stop'

$encodedCertificate = $env:WINDOWS_SIGNING_CERTIFICATE_BASE64
if ([string]::IsNullOrWhiteSpace($encodedCertificate)) {
    Write-Host 'No Authenticode certificate configured; release artifacts remain unsigned.'
    exit 0
}

$certificatePath = Join-Path $env:RUNNER_TEMP 'kittydy0-authenticode.pfx'
try {
    $certificateBytes = [Convert]::FromBase64String($encodedCertificate)
    [System.IO.File]::WriteAllBytes($certificatePath, $certificateBytes)

    $sdkRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    if (-not (Test-Path -LiteralPath $sdkRoot)) {
        throw 'Windows SDK was not found on this runner.'
    }

    $signTool = Get-ChildItem -LiteralPath $sdkRoot -Filter 'signtool.exe' -Recurse -File |
        Where-Object { $_.Directory.Name -eq 'x64' } |
        Sort-Object -Property FullName -Descending |
        Select-Object -First 1

    if ($null -eq $signTool) {
        throw 'Windows SDK SignTool (x64) was not found on this runner.'
    }

    $filesToSign = @(
        'publish\KittyDy0Launcher.exe',
        'publish\sunrise-cli.exe',
        'Output\KittyDy0Launcher-Setup-6.1.6.exe'
    )

    foreach ($file in $filesToSign) {
        if (-not (Test-Path -LiteralPath $file)) {
            throw "File to sign was not found: $file"
        }

        $signArguments = @(
            'sign', '/fd', 'SHA256',
            '/f', $certificatePath,
            '/tr', 'http://timestamp.digicert.com',
            '/td', 'SHA256'
        )

        if (-not [string]::IsNullOrEmpty($env:WINDOWS_SIGNING_CERTIFICATE_PASSWORD)) {
            $signArguments += @('/p', $env:WINDOWS_SIGNING_CERTIFICATE_PASSWORD)
        }

        $signArguments += $file
        & $signTool.FullName @signArguments
        if ($LASTEXITCODE -ne 0) {
            throw "Authenticode signing failed for $file (exit code $LASTEXITCODE)."
        }

        & $signTool.FullName verify /pa /v $file
        if ($LASTEXITCODE -ne 0) {
            throw "Authenticode verification failed for $file (exit code $LASTEXITCODE)."
        }

        Write-Host "Signed and verified: $file"
    }
}
finally {
    if (Test-Path -LiteralPath $certificatePath) {
        Remove-Item -LiteralPath $certificatePath -Force
    }
}


