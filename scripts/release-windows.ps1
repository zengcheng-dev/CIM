# Native Windows Setup with an unpacked self-contained .NET runtime. No MSI build step.
[CmdletBinding()]
param([string]$SevenZip, [switch]$AllPlatforms)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$version = ([xml](Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
$output = Join-Path $root "artifacts/windows/$version"
$stage = Join-Path $root "artifacts/staging/$version/$([Guid]::NewGuid().ToString('N'))"
$client = Join-Path $stage 'desktop'
$package = Join-Path $output "CIM-$version-win-x64-Setup.exe"
$manifest = Join-Path $output 'latest-exe.json'

function Publish-CimDirectory([string] $Project, [string] $Folder) {
    dotnet publish $Project -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -p:PublishTrimmed=false -p:DebugType=None -o $Folder
    if ($LASTEXITCODE) { throw "Publish failed for $Project" }
    foreach ($name in 'System.Private.CoreLib.dll','coreclr.dll','clrjit.dll','hostfxr.dll','hostpolicy.dll') {
        if (!(Test-Path -LiteralPath (Join-Path $Folder $name) -PathType Leaf)) { throw "Missing runtime dependency $name" }
    }
}

Push-Location -LiteralPath $root
try {
    dotnet build CIM.sln -c Release -warnaserror
    if ($LASTEXITCODE) { throw 'Build failed.' }
    dotnet run --project tests/CIM.Tests -c Release --no-build
    if ($LASTEXITCODE) { throw 'Tests failed.' }
    Publish-CimDirectory 'src/CIM.Desktop' $client
    & (Join-Path $PSScriptRoot 'build-exe.ps1') -Version $version -PublishDirectory $client -OutputDirectory $output
    if ($SevenZip) {
        & (Join-Path $PSScriptRoot 'test-setup.ps1') -Package $package -PublishDirectory $client -SevenZip $SevenZip
    }
    dotnet run --project tools/CIM.Release -c Release --no-build -- sign $package
    if ($LASTEXITCODE) { throw 'Signing failed. Use the original Windows publisher account.' }
    dotnet run --project tools/CIM.Release -c Release --no-build -- verify $package 0.0.0
    if ($LASTEXITCODE) { throw 'Feed validation failed.' }

    $assets = @($package, $manifest)
    if ($AllPlatforms) {
        python scripts/publish.py linux-x64 osx-x64 osx-arm64
        if ($LASTEXITCODE) { throw 'Linux/macOS publish failed.' }
        foreach ($suffix in 'linux-x64.tar.gz', 'osx-x64.zip', 'osx-arm64.zip') {
            $name = "CIM-$version-$suffix"
            Copy-Item -LiteralPath (Join-Path $root "artifacts/$name") -Destination $output -Force
            $assets += Join-Path $output $name
        }
    }
    $checksums = foreach ($asset in $assets) {
        $hash = (Get-FileHash -LiteralPath $asset -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $([IO.Path]::GetFileName($asset))"
    }
    $sums = Join-Path $output 'SHA256SUMS.txt'
    [IO.File]::WriteAllText($sums, ($checksums -join "`n") + "`n", [Text.UTF8Encoding]::new($false))
    Write-Output "Desktop files: $client"
    Write-Output "GitHub Release v$version"
    Write-Output $assets
    Write-Output $sums
}
finally { Pop-Location }
