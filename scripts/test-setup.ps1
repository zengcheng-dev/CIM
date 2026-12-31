# Test the actual EXE without starting the wizard or writing to any installed program.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$Package,
    [Parameter(Mandatory)] [string]$PublishDirectory,
    [Parameter(Mandatory)] [string]$SevenZip
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$setup = Get-Item -LiteralPath $Package
$launcher = Get-Item -LiteralPath (Join-Path $PublishDirectory 'CIM.Desktop.exe')
if ($setup.VersionInfo.FileVersion -ne $launcher.VersionInfo.FileVersion) { throw 'Installer version differs from the app.' }

function Assert-ExecutionLevel([string]$File, [string]$Level) {
    $stream = [IO.File]::OpenRead($File)
    try {
        $buffer = [byte[]]::new(512KB)
        $length = $stream.Read($buffer, 0, $buffer.Length)
        $prefix = [Text.Encoding]::ASCII.GetString($buffer, 0, $length)
        if (!$prefix.StartsWith('MZ') -or $prefix -notmatch "requestedExecutionLevel[^>]+$Level") {
            throw "Missing execution level $Level in $File"
        }
    }
    finally { $stream.Dispose() }
}

Assert-ExecutionLevel $setup.FullName 'requireAdministrator'
$extracted = Join-Path $root "artifacts/preview/setup-$([Guid]::NewGuid().ToString('N'))"
& $SevenZip x '-sccUTF-8' '-tNsis' "-o$extracted" $setup.FullName
if ($LASTEXITCODE) { throw 'Could not extract the NSIS installer for verification.' }
$uninstaller = Join-Path $extracted 'Uninstall.exe'
Assert-ExecutionLevel $uninstaller 'requireAdministrator'
# libjpeg-turbo 3.2.2, upstream vc-x64 release, bin/turbojpeg.dll.
if ((Get-FileHash -LiteralPath (Join-Path $extracted 'turbojpeg.dll')).Hash -ne '37ABADC03671F400B2B53EB8B9C3284B3354FACF158169731EF19DAA9EBDBC06') {
    throw 'Unexpected screen codec'
}
foreach ($notice in 'LICENSE','THIRD-PARTY-NOTICES.md') {
    if (!(Test-Path -LiteralPath (Join-Path $extracted "licenses/TurboJPEG/$notice") -PathType Leaf)) { throw 'Missing TurboJPEG notices' }
}
Assert-ExecutionLevel (Join-Path $extracted 'CIM.Desktop.exe') 'asInvoker'
$entries = @(Get-ChildItem -LiteralPath $PublishDirectory -File -Recurse)
$prefix = (Get-Item -LiteralPath $PublishDirectory).FullName
foreach ($file in $entries) {
    $relative = $file.FullName.Substring($prefix.Length+1)
    $installed = Get-FileHash -LiteralPath (Join-Path $extracted $relative)
    if ($installed.Hash -ne (Get-FileHash -LiteralPath $file.FullName).Hash) { throw "Wrong content for $($file.Name)." }
}
# 7-Zip also extracts NSIS's private wizard resources. These never go into INSTDIR.
$wizard = @('$PLUGINSDIR\modern-header.bmp','$PLUGINSDIR\modern-wizard.bmp',
            '$PLUGINSDIR\nsDialogs.dll','$PLUGINSDIR\System.dll')
$payload = @(Get-ChildItem -LiteralPath $extracted -File -Recurse | Where-Object {
    $_.FullName.Substring($extracted.Length+1) -notin $wizard
})
if ($payload.Count -ne $entries.Count + 2) {
    throw 'Expected only program files, LICENSE.txt and the uninstaller.'
}
$runtime = Get-Content -LiteralPath (Join-Path $extracted 'CIM.Desktop.runtimeconfig.json') -Raw | ConvertFrom-Json
$target = ([xml](Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Raw)).Project.PropertyGroup.TargetFramework
$core = $runtime.runtimeOptions.includedFrameworks | Where-Object name -eq 'Microsoft.NETCore.App'
if ($runtime.runtimeOptions.tfm -ne $target -or !$core -or ('net' + ([version]$core.version).ToString(2)) -ne $target) {
    throw "Expected self-contained $target runtime."
}
Write-Output "Runtime verified: $target / Microsoft.NETCore.App $($core.version)"
Write-Output "Verified $($entries.Count) published files, runtime, Setup and Uninstall. Output: $extracted"
