# Builds a local test APK by default. Official APKs require the original Windows signing account.
[CmdletBinding()]
param(
    [string] $AndroidSdk = $env:ANDROID_HOME,
    [string] $JavaSdk = $env:JAVA_HOME,
    [string] $BuildRoot,
    [switch] $Official,
    [ValidatePattern('^\d+\.\d+\.\d+$')][string] $Version
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
if (!$Version) { $Version = ([xml](Get-Content -LiteralPath (Join-Path $repo 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version }
if (!$AndroidSdk -or !$JavaSdk) { throw 'Set ANDROID_HOME and JAVA_HOME before building.' }
$env:JAVA_HOME = (Resolve-Path -LiteralPath $JavaSdk).Path
$tools = Join-Path $AndroidSdk 'build-tools/37.0.0'
if (!$BuildRoot) { $BuildRoot = Join-Path $repo 'artifacts/android/build' }
$out = Join-Path $repo "artifacts/android/$version"
$app = 'io.github.procheng.cim'
if ($Official) {
    $app = 'io.github.zengchengdev.cim'
    $out = Join-Path $out 'official'
    $keyDir = Join-Path $env:LOCALAPPDATA 'CIM/ReleaseKeys'
    $key = (Resolve-Path -LiteralPath (Join-Path $keyDir 'android-v1.p12')).Path
    $pass = Get-Content -LiteralPath (Join-Path $keyDir 'android-v1.dpapi') -Raw | ConvertTo-SecureString
}
$package = Join-Path $out "CIM-$version-android.apk"
$staging = Join-Path $BuildRoot "local-$([Guid]::NewGuid().ToString('N'))"
Push-Location -LiteralPath $repo
try {
    $parameters = @('src/CIM.Android/CIM.Android.csproj', '-c', 'Release', "-p:Version=$Version",
        "-p:AndroidSdkDirectory=$AndroidSdk", "-p:JavaSdkDirectory=$JavaSdk",
        '--artifacts-path', $BuildRoot, '-o', $staging, '-m:2', '-warnaserror:XA0141')
    if ($Official) { $parameters += '-p:CimOfficial=true' }
    dotnet publish @parameters
    if ($LASTEXITCODE) { throw 'Failed to build Android.' }
    $signed = (Resolve-Path -LiteralPath (Join-Path $staging "$app-Signed.apk")).Path
    if ($Official) {
        # Sign only after the build, so neither MSBuild nor its logs receive the key password.
        $release = Join-Path $staging 'official.apk'
        try {
            $env:CIM_ANDROID_STOREPASS = [Net.NetworkCredential]::new('', $pass).Password
            & (Join-Path $tools 'apksigner') sign --ks $key --ks-key-alias cim --ks-pass env:CIM_ANDROID_STOREPASS --out $release $signed
            if ($LASTEXITCODE) { throw 'Failed to sign the official APK.' }
        } finally {
            $env:CIM_ANDROID_STOREPASS = $null
            $pass.Dispose()
        }
        $signed = $release
    }
    & (Join-Path $PSScriptRoot 'verify-android.ps1') -Package $signed -AndroidSdk $AndroidSdk -Official:$Official -Version $Version
    New-Item -ItemType Directory -Force -Path $out | Out-Null
    Copy-Item -LiteralPath $signed -Destination $package -Force
    $hash = (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $(Split-Path -Leaf $package)" | Set-Content -LiteralPath (Join-Path $out 'SHA256SUMS.txt') -Encoding ascii
    Write-Output "Verified Android APK $package"
}
finally { Pop-Location }
