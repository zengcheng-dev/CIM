# Compile a native installer. NSIS is a build-time tool only and stays under artifacts.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidatePattern('^\d+\.\d+\.\d+$')] [string]$Version,
    [Parameter(Mandatory)] [string]$PublishDirectory,
    [Parameter(Mandatory)] [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$source = (Get-Item -LiteralPath $PublishDirectory).FullName
$output = (New-Item -ItemType Directory -Path $OutputDirectory -Force).FullName
$tools = Join-Path $root 'artifacts/tools'
$assets = Join-Path $root "artifacts/staging/$Version/nsis"
New-Item -ItemType Directory -Path $tools,$assets -Force | Out-Null
$archive = Join-Path $tools 'nsis313-dist.zip'
$hash = 'BA63DFFC4410EE89193E1CB5A41989991BD77C61068DA17E3156D136B7B0B3D8'
if (!(Test-Path -LiteralPath $archive) -or (Get-FileHash -LiteralPath $archive).Hash -ne $hash) {
    $url = 'https://downloads.sourceforge.net/project/nsis/NSIS%203/3.13/nsis-3.13.zip'
    Invoke-WebRequest -UseBasicParsing -Uri $url -OutFile $archive -TimeoutSec 90
    if ((Get-Item -LiteralPath $archive).Length -lt 500000) {
        $page = Get-Content -LiteralPath $archive -Raw
        $link = [Net.WebUtility]::HtmlDecode([regex]::Match($page, 'data-release-url="([^"]+)"').Groups[1].Value)
        if ($link.StartsWith($url + '?', [StringComparison]::Ordinal)) {
            Invoke-WebRequest -UseBasicParsing -Uri $link -UserAgent 'curl/8.10' -OutFile $archive -TimeoutSec 90
        }
    }
}
if ((Get-FileHash -LiteralPath $archive).Hash -ne $hash) { throw 'NSIS 3.13 archive integrity check failed.' }
Expand-Archive -LiteralPath $archive -DestinationPath $tools -Force
$compiler = Join-Path $tools 'nsis-3.13/makensis.exe'
$exe = Get-Item -LiteralPath (Join-Path $source 'CIM.Desktop.exe')
if ($exe.VersionInfo.FileVersion -ne "$Version.0") { throw 'Installer and program version differ.' }
$files = @(Get-ChildItem -LiteralPath $source -Force | Sort-Object Name)
foreach ($item in $files) {
    if ($item.PSIsContainer -or $item.Name -notmatch '^[a-zA-Z0-9._-]+\.(dll|json|exe)$' -or
        $item.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        throw "Review unexpected publish entry before shipping: $($item.Name)"
    }
}
foreach ($item in 'CIM.Desktop.dll','CIM.Desktop.runtimeconfig.json','CIM.Desktop.deps.json',
    'CIM.Core.dll','CIM.Infrastructure.dll','System.Private.CoreLib.dll','coreclr.dll','clrjit.dll','hostfxr.dll',
    'Avalonia.Win32.dll','libSkiaSharp.dll','libHarfBuzzSharp.dll','NAudio.WinMM.dll','e_sqlite3.dll') {
    if ($item -notin $files.Name) { throw "Missing client dependency: $item" }
}
# Compile the same exact file list into both programs. Never delete a wildcard on uninstall.
$enc = [Text.UTF8Encoding]::new($true)
$install = foreach ($item in $files) { 'File "' + $item.FullName + '"' }
$uninstall = foreach ($item in $files) {
    'IfFileExists "$INSTDIR\' + $item.Name + '" 0 +2'
    'Delete "$INSTDIR\' + $item.Name + '"'
}
[IO.File]::WriteAllLines((Join-Path $assets 'InstallFiles.nsh'), [string[]]$install, $enc)
[IO.File]::WriteAllLines((Join-Path $assets 'UninstallFiles.nsh'), [string[]]$uninstall, $enc)
$installedKB = [math]::Ceiling(($files | Measure-Object -Property Length -Sum).Sum / 1024) + 256
$package = Join-Path $output "CIM-$Version-win-x64-Setup.exe"
& (Join-Path $root 'packaging/windows/InstallerAssets.ps1') -Logo (Join-Path $root 'src/CIM.Desktop/Images/CIM.png') -Output $assets
$arguments = @('/V3','/WX','/INPUTCHARSET','UTF8',"/DVersion=$Version","/DInstalledKB=$installedKB",
    "/DOutput=$package","/DAssets=$assets","/DLogo=$root\src\CIM.Desktop\Images\CIM.ico",
    "/DLicenseFile=$root\LICENSE",(Join-Path $root 'packaging/windows/CIM.nsi'))
& $compiler @arguments
if ($LASTEXITCODE -ne 0) { throw 'NSIS compilation failed.' }
if ((Get-Item -LiteralPath $package).VersionInfo.FileVersion -ne "$Version.0") { throw 'Setup version mismatch.' }
Write-Output "Created $package ($($files.Count) program files)"
