# Native Windows Setup with an unpacked self-contained .NET runtime. No MSI build step.
[CmdletBinding()]
param([string]$SevenZip, [switch]$IncludeLinux)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$version = ([xml](Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
$destination = Join-Path $root "artifacts/windows/$version"
$stage = Join-Path $root "artifacts/staging/$version/$([Guid]::NewGuid().ToString('N'))"
$client = Join-Path $stage 'desktop'
# NSIS creates an empty file before compression. Build and verify away from the last working package.
$output = Join-Path $stage 'packages'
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
    dotnet run --project tests/CIM.Mobile.Tests -c Release --no-build
    if ($LASTEXITCODE) { throw 'Mobile regression tests failed.' }
    if ($env:CIM_TEST_VIDEO) {
        dotnet run --project tests/CIM.Tests -c Release --no-build -- --native-video $env:CIM_TEST_VIDEO
        if ($LASTEXITCODE) { throw 'Windows native video tests failed.' }
    }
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
    if ($IncludeLinux) {
        python scripts/publish.py linux-x64
        if ($LASTEXITCODE) { throw 'Linux publish failed.' }
        $name = "CIM-$version-linux-x64.tar.gz"
        Copy-Item -LiteralPath (Join-Path $root "artifacts/$name") -Destination $output -Force
        $assets += Join-Path $output $name
        python scripts/build-deb.py --output-dir $output
        if ($LASTEXITCODE) { throw 'Debian package or verification failed.' }
        $assets += Join-Path $output "CIM-$version-linux-x64.deb"
    }
    $checksums = foreach ($asset in $assets) {
        $hash = (Get-FileHash -LiteralPath $asset -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $([IO.Path]::GetFileName($asset))"
    }
    $sums = Join-Path $output 'SHA256SUMS.txt'
    [IO.File]::WriteAllText($sums, ($checksums -join "`n") + "`n", [Text.UTF8Encoding]::new($false))
    New-Item -ItemType Directory -Force -Path $destination | Out-Null
    foreach ($asset in ($assets + $sums)) {
        $path = Join-Path $destination (Split-Path -Leaf $asset)
        if (Test-Path -LiteralPath $path) {
            [IO.File]::Replace($asset, $path, (Join-Path $output ("old-" + (Split-Path -Leaf $asset))))
        } else {
            Move-Item -LiteralPath $asset -Destination $path
        }
        Write-Output $path
    }
    Write-Output "Desktop files: $client"
    Write-Output "Local v$version packages verified. No upload performed."
}
finally { Pop-Location }
