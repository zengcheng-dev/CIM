[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Package,
    [string] $AndroidSdk = $env:ANDROID_HOME,
    [switch] $Official,
    [ValidatePattern('^\d+\.\d+\.\d+$')][string] $Version
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
if (!$Version) { $Version = ([xml](Get-Content -LiteralPath (Join-Path $repo 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version }
$code = ([xml](Get-Content -LiteralPath (Join-Path $repo 'src/CIM.Android/CIM.Android.csproj') -Raw)).Project.PropertyGroup.ApplicationVersion
$tools = Join-Path $AndroidSdk 'build-tools/37.0.0'
$app = if ($Official) { 'io.github.zengchengdev.cim' } else { 'io.github.procheng.cim' }
$certs = & (Join-Path $tools 'apksigner') verify --print-certs $Package
if ($LASTEXITCODE) { throw 'APK signature verification failed.' }
if ($Official) {
    $expected = '4845ff3b1c98872171f83d7b1483599c71cef19313f9ad12ff124e85acb512af'
    $signers = @($certs -match 'certificate SHA-256 digest:')
    if (!$signers.Count -or ($signers -notmatch "^(?:V[0-9.]+ Signer:|Signer #1) certificate SHA-256 digest: $expected$")) {
        throw 'The APK does not have the original Android release signature.'
    }
}
$info = & (Join-Path $tools 'aapt2') dump badging $Package
$identity = "package: name='$app' versionCode='$code' versionName='$version'"
if ($LASTEXITCODE -or !($info -match ('^' + [regex]::Escape($identity))) -or
    !($info -match '^launchable-activity:') -or !($info -match "^native-code: .*'arm64-v8a'") -or
    !($info -match "^native-code: .*'x86_64'") -or ($info -match 'application-debuggable')) {
    throw 'Unexpected package identity, flags, launch activity or CPU support.'
}
$xml = & (Join-Path $tools 'aapt2') dump xmltree $Package --file AndroidManifest.xml
if ($LASTEXITCODE -or !($xml -match ('android:authorities.*"' + [regex]::Escape("$app.files") + '"'))) {
    throw 'File provider authority does not match the Android application ID.'
}
$permissions = & (Join-Path $tools 'aapt2') dump permissions $Package
if ($LASTEXITCODE -or
    !($permissions -match "name='android.permission.POST_NOTIFICATIONS'") -or
    !($permissions -match "name='android.permission.REQUEST_INSTALL_PACKAGES'") -or
    !($permissions -match "name='android.permission.WRITE_EXTERNAL_STORAGE' maxSdkVersion='28'") -or
    ($permissions -match "name='android.permission.MANAGE_EXTERNAL_STORAGE'")) {
    throw 'Unexpected download permissions in merged Android manifest.'
}
$activities = ($xml -join "`n") -split '(?m)^\s*E: activity '
$viewer = @($activities | Where-Object { $_ -match '\.DownloadActivity"' })
if ($viewer.Count -ne 1 -or $viewer[0] -notmatch '(?m)android:exported\([^)]+\)=false') {
    throw 'The notification viewer must be a private activity.'
}
Write-Output "Verified signature, provider, permissions, download activity, ABIs and release flags for $app $version ($code)."
