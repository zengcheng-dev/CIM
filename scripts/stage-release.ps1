# Combine verified packages from separate SDKs without ever including test APKs or signing material.
[CmdletBinding()]
param([string] $AndroidSdk = $env:ANDROID_HOME)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$version = ([xml](Get-Content -LiteralPath (Join-Path $repo 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
$desktop = Join-Path $repo "artifacts/windows/$version"
$mobile = Join-Path $repo "artifacts/android/$version/official"
$out = Join-Path $repo "artifacts/release/$version"
$setup = "CIM-$version-win-x64-Setup.exe"
$deb = "CIM-$version-linux-x64.deb"
$apk = "CIM-$version-android.apk"
$names = @($setup, $deb, "CIM-$version-linux-x64.tar.gz", $apk, 'latest-exe.json')
$tool = Join-Path $repo 'tools/CIM.Release'

if (Test-Path -LiteralPath $out) { throw "Existing release bundle at $out. Keep it separate before rebuilding." }
$stage = New-Item -ItemType Directory -Path (Join-Path $repo "artifacts/release/staging-$([Guid]::NewGuid().ToString('N'))")
$lines = foreach ($name in $names) {
    $dir = if ($name -eq $apk) { $mobile } else { $desktop }
    $path = Join-Path $stage.FullName $name
    Copy-Item -LiteralPath (Join-Path $dir $name) -Destination $path
    $line = (Get-FileHash -Algorithm SHA256 -LiteralPath $path).Hash.ToLowerInvariant() + "  $name"
    if ($line -cnotin (Get-Content -LiteralPath (Join-Path $dir 'SHA256SUMS.txt'))) {
        throw "Package changed since build: $name"
    }
    $line
}
& (Join-Path $PSScriptRoot 'verify-android.ps1') -Package (Join-Path $stage.FullName $apk) -AndroidSdk $AndroidSdk -Official
dotnet run --project $tool -c Release --no-build -- verify (Join-Path $stage.FullName $setup) 0.0.0
if ($LASTEXITCODE) { throw 'Windows release verification failed.' }
foreach ($name in $deb, $apk) {
    $path = Join-Path $stage.FullName $name
    dotnet run --project $tool -c Release --no-build -- sign $path
    if ($LASTEXITCODE) { throw "Manifest signing failed: $name" }
    dotnet run --project $tool -c Release --no-build -- verify $path 0.0.0
    if ($LASTEXITCODE) { throw "Release verification failed: $name" }
    $manifest = if ($name -eq $apk) { 'latest-apk.json' } else { 'latest-deb.json' }
    $hash = (Get-FileHash -LiteralPath (Join-Path $stage.FullName $manifest) -Algorithm SHA256).Hash.ToLowerInvariant()
    $lines += "$hash  $manifest"
}
[IO.File]::WriteAllText((Join-Path $stage.FullName 'SHA256SUMS.txt'), ($lines -join "`n") + "`n", [Text.Encoding]::ASCII)
[IO.Directory]::Move($stage.FullName, $out)
Write-Output "Verified release bundle: $out"
