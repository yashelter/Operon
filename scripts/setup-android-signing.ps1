<#
.SYNOPSIS
    Generates a permanent Android release signing keystore outside the repository
    and uploads (or prints) the 4 GitHub Actions secrets so Android APK updates
    install cleanly over previous versions without signature conflicts.
#>
[CmdletBinding()]
param(
    [string]$Repo = "yashelter/Operon",
    [string]$KeystorePath = "$env:USERPROFILE\.operon\operon-release.keystore",
    [string]$KeyAlias = "operon"
)

$ErrorActionPreference = "Stop"

# Find keytool
$keytool = Get-Command keytool -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source
if (-not $keytool) {
    $keytool = Get-ChildItem "C:\Program Files\Microsoft\jdk*\bin\keytool.exe",
                             "C:\Program Files\Java\*\bin\keytool.exe",
                             "C:\Program Files\Android\Android Studio\jbr\bin\keytool.exe" `
               -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $keytool) {
    throw "keytool.exe not found. Install JDK or Android Studio."
}

$dir = Split-Path -Parent $KeystorePath
New-Item -ItemType Directory -Force -Path $dir | Out-Null

$passFile = "$KeystorePath.pass.txt"
if (Test-Path $KeystorePath) {
    Write-Host "Using existing keystore: $KeystorePath" -ForegroundColor Cyan
    if (-not (Test-Path $passFile)) {
        $Password = Read-Host "Enter keystore password"
    } else {
        $Password = (Get-Content $passFile -Raw).Trim()
    }
} else {
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    $bytes = New-Object byte[] 24
    $rng.GetBytes($bytes)
    $Password = [Convert]::ToBase64String($bytes) -replace '[^a-zA-Z0-9]', ''
    $Password = $Password.Substring(0, 20)

    Write-Host "Generating permanent RSA-2048 keystore at $KeystorePath ..." -ForegroundColor Cyan
    & $keytool -genkeypair -v `
        -keystore $KeystorePath `
        -alias $KeyAlias `
        -keyalg RSA -keysize 2048 -validity 10000 `
        -storepass $Password -keypass $Password `
        -dname "CN=Operon, O=Operon, C=US"

    if ($LASTEXITCODE -ne 0) { throw "keytool failed." }
    Set-Content -Path $passFile -Value $Password -NoNewline
    Write-Host "Keystore saved! Keep a backup of $KeystorePath and $passFile (never commit them to git)." -ForegroundColor Green
}

$b64 = [Convert]::ToBase64String([System.IO.File]::ReadAllBytes($KeystorePath))

# Try automatic upload via GitHub CLI if logged in
$gh = Get-Command gh -ErrorAction SilentlyContinue
if ($gh) {
    $null = & gh auth status 2>&1
    if ($LASTEXITCODE -eq 0) {
        Write-Host "Uploading 4 Android signing secrets to GitHub repo '$Repo'..." -ForegroundColor Cyan
        $b64      | & gh secret set ANDROID_KEYSTORE_BASE64 --repo $Repo
        $Password | & gh secret set ANDROID_KEYSTORE_PASS   --repo $Repo
        $KeyAlias | & gh secret set ANDROID_KEY_ALIAS       --repo $Repo
        $Password | & gh secret set ANDROID_KEY_PASS        --repo $Repo
        Write-Host "Done! All future releases will be signed with the same key and update without conflicts." -ForegroundColor Green
        exit 0
    }
}

Write-Host ""
Write-Host "GitHub CLI is not logged in. Either run 'gh auth login' and re-run this script," -ForegroundColor Yellow
Write-Host "OR add these 4 secrets manually at https://github.com/$Repo/settings/secrets/actions :" -ForegroundColor Yellow
Write-Host ""
Write-Host "  ANDROID_KEY_ALIAS        = $KeyAlias"
Write-Host "  ANDROID_KEYSTORE_PASS    = $Password"
Write-Host "  ANDROID_KEY_PASS         = $Password"
Write-Host "  ANDROID_KEYSTORE_BASE64  = (copied to clipboard!)"
Set-Clipboard -Value $b64
