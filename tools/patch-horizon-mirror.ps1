param([string]$SourceDir = "sunrise-src")
$ErrorActionPreference = "Stop"
$cargoPath = Join-Path $SourceDir "Cargo.toml"
$buildsPath = Join-Path $SourceDir "src/builds.rs"
if (-not (Test-Path $cargoPath) -or -not (Test-Path $buildsPath)) { throw "Không tìm thấy mã nguồn Sunrise CLI trong $SourceDir." }

$cargo = Get-Content $cargoPath -Raw
if ($cargo -notmatch '(?m)^base64\s*=') {
    if (-not $cargo.Contains('sha2 = "0.11"')) { throw "Không tìm thấy dependency sha2." }
    $nl = [Environment]::NewLine
    $cargo = $cargo.Replace('sha2 = "0.11"', 'sha2 = "0.11"' + $nl + 'base64 = "0.22"' + $nl + 'ed25519-dalek = "2"')
    Set-Content -Path $cargoPath -Value $cargo -NoNewline -Encoding utf8
}

$source = Get-Content $buildsPath -Raw
if ($source -notmatch '(?m)^use base64::') {
    $importMarker = 'use sha2::{Digest, Sha256};'
    if (-not $source.Contains($importMarker)) { throw "Không tìm thấy import sha2." }
    $nl = [Environment]::NewLine
    $imports = $importMarker + $nl + 'use base64::{engine::general_purpose::STANDARD as BASE64, Engine as _};' + $nl + 'use ed25519_dalek::{Signature, Verifier, VerifyingKey};'
    $source = $source.Replace($importMarker, $imports)
}

$helperMarker = '/// The published builds that can run here, newest first.'
$helper = @'
// Official Horizon mirror fallback while GitHub hides horizon-rust/horizon.
// This Nightly is accepted only after its version-bound Ed25519 signature and
// the SHA-256 of the Windows archive both verify.
fn fetch_horizon_mirror_build(data: &Path, asset_name: &str) -> Result<Vec<RemoteBuild>> {
    const MIRROR: &str = "https://dl.playhorizon.dev/nightly";
    const TAG: &str = "nightly-2026-11-22-f1bb66f";
    // Public Horizon release key from horizon-release-sign/release-keys.txt.
    const RELEASE_KEY: &str = "MU4oiIQcCxkZvbwSjjXs7SySCuM6ywRQ3nGaJYZG0gw=";

    if asset_name != "horizon-windows-x64.zip" {
        return Err(format!("Horizon mirror has no supported archive for {asset_name}"));
    }

    let client = http_client()?;
    let sums_response = client.get(format!("{MIRROR}/SHA256SUMS")).send()
        .map_err(|e| format!("could not reach Horizon mirror checksum list: {e}"))?;
    if !sums_response.status().is_success() {
        return Err(format!("Horizon mirror answered {} for SHA256SUMS", sums_response.status()));
    }
    let sums = sums_response.bytes().map_err(|e| format!("could not read Horizon checksum list: {e}"))?;

    let signature_response = client.get(format!("{MIRROR}/SHA256SUMS.v2.sig")).send()
        .map_err(|e| format!("could not reach Horizon checksum signature: {e}"))?;
    if !signature_response.status().is_success() {
        return Err(format!("Horizon mirror answered {} for SHA256SUMS.v2.sig", signature_response.status()));
    }
    let signature_text = signature_response.text()
        .map_err(|e| format!("could not read Horizon checksum signature: {e}"))?;

    let public_bytes = BASE64.decode(RELEASE_KEY)
        .map_err(|e| format!("invalid built-in Horizon release public key: {e}"))?;
    let public_key_bytes: [u8; 32] = public_bytes.try_into()
        .map_err(|_| "Horizon release public key has the wrong length".to_string())?;
    let public_key = VerifyingKey::from_bytes(&public_key_bytes)
        .map_err(|e| format!("invalid Horizon release public key: {e}"))?;

    // A Nightly v2 signature is bound to its immutable dated build tag.
    let mut signed_message = format!("horizon release {TAG}\n").into_bytes();
    signed_message.extend_from_slice(&sums);
    let signature_valid = signature_text.lines().any(|line| {
        let Ok(bytes) = BASE64.decode(line.trim()) else { return false; };
        let Ok(signature) = Signature::from_slice(&bytes) else { return false; };
        public_key.verify(&signed_message, &signature).is_ok()
    });
    if !signature_valid {
        return Err("Horizon's SHA256SUMS.v2.sig did not verify with the pinned release key; refusing the download".to_string());
    }

    let sums_text = String::from_utf8(sums.to_vec())
        .map_err(|e| format!("Horizon checksum list is not UTF-8: {e}"))?;
    let expected_sha256 = sums_text.lines().find_map(|line| {
        let mut fields = line.split_whitespace();
        let digest = fields.next()?;
        let name = fields.next()?.trim_start_matches('*');
        (name == asset_name).then(|| digest.to_ascii_lowercase())
    }).ok_or_else(|| format!("{asset_name} is not listed in Horizon's signed SHA256SUMS"))?;

    if expected_sha256.len() != 64 || !expected_sha256.chars().all(|ch| ch.is_ascii_hexdigit()) {
        return Err(format!("Horizon published an invalid SHA-256 for {asset_name}"));
    }

    let asset_url = format!("{MIRROR}/{asset_name}");
    let size = client.head(&asset_url).send().ok()
        .filter(|response| response.status().is_success())
        .and_then(|response| response.content_length())
        .unwrap_or(0);

    let builds = vec![RemoteBuild {
        tag: TAG.to_string(),
        label: "Nightly 2026-11-22 · f1bb66f".to_string(),
        prerelease: true,
        published_at: "2026-11-22T21:01:00Z".to_string(),
        asset_name: asset_name.to_string(),
        asset_url,
        size,
        sha256: Some(expected_sha256),
        page_url: "https://playhorizon.dev/releases".to_string(),
    }];

    let _ = paths::ensure_dir(data);
    if let Ok(text) = serde_json::to_string(&Cache {
        fetched_at: crate::now_secs(),
        builds: builds.clone(),
    }) {
        let _ = std::fs::write(cache_file(data), text);
    }
    Ok(builds)
}

'@
if ($source -notmatch 'fn fetch_horizon_mirror_build') {
    if (-not $source.Contains($helperMarker)) { throw "Không tìm thấy vị trí chèn bộ tải Horizon mirror." }
    $source = $source.Replace($helperMarker, $helper + $helperMarker)
}

$oldErrorBlock = @'
    if !response.status().is_success() {
        let status = response.status();
        let hint = if status.as_u16() == 403 || status.as_u16() == 429 {
            " (GitHub's rate limit; try again in a few minutes)"
        } else {
            ""
        };
        return Err(format!("GitHub answered {status}{hint}"));
    }
'@
$newErrorBlock = @'
    if !response.status().is_success() {
        let status = response.status();
        if status.as_u16() == 404 {
            return fetch_horizon_mirror_build(data, asset_name);
        }
        let hint = if status.as_u16() == 403 || status.as_u16() == 429 {
            " (GitHub's rate limit; try again in a few minutes)"
        } else {
            ""
        };
        return Err(format!("GitHub answered {status}{hint}"));
    }
'@
if ($source -notmatch 'return fetch_horizon_mirror_build\(data, asset_name\)') {
    if (-not $source.Contains($oldErrorBlock)) { throw "Không tìm thấy nhánh xử lý HTTP 404 trong src/builds.rs." }
    $source = $source.Replace($oldErrorBlock, $newErrorBlock)
}
Set-Content -Path $buildsPath -Value $source -NoNewline -Encoding utf8
Write-Host "Đã bật fallback Horizon mirror có xác minh chữ ký Ed25519 + SHA-256."
