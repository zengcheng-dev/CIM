# Compile a native installer. NSIS is a build-time tool only and stays under artifacts.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidatePattern('^\d+\.\d+\.\d+$')] [string]$Version,
    [Parameter(Mandatory)] [string]$PublishDirectory,
    [Parameter(Mandatory)] [string]$OutputDirectory,
    [switch]$FastPreview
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
$entries = @(Get-ChildItem -LiteralPath $source -Recurse -Force | Sort-Object FullName)
$files = @($entries | Where-Object { !$_.PSIsContainer })
$folders = @($entries | Where-Object PSIsContainer)
foreach ($item in $entries) {
    $relative = $item.FullName.Substring($source.Length+1)
    $allowed = if ($item.PSIsContainer) {
        $relative -in 'licenses','licenses\TurboJPEG' -or
        $relative -match '^libvlc(\\win-x64(\\plugins(\\[a-z0-9_]+)?)?)?$'
    } else {
        $relative -in 'licenses\TurboJPEG\LICENSE','licenses\TurboJPEG\THIRD-PARTY-NOTICES.md',
            'licenses\FFmpeg-GPL-3.0.txt','licenses\FFmpeg.txt','licenses\FFmpeg.AutoGen.txt','licenses\FFmpeg-LGPL-3.0.txt',
            'licenses\SharpGenTools.txt','licenses\Vortice.Windows.txt','licenses\Vortice.Mathematics.txt' -or
        $relative -match '^[a-zA-Z0-9._-]+\.(dll|json|exe)$' -or
        $relative -match '^libvlc\\(LGPL-2\.1|VideoLAN)\.txt$' -or
        $relative -match '^libvlc\\win-x64\\(libvlc(core)?|plugins\\[a-z0-9_]+\\lib[a-z0-9_-]+_plugin)\.dll$'
    }
    if (!$allowed -or $item.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        throw "Review unexpected publish entry before shipping: $relative"
    }
}
foreach ($item in 'CIM.Desktop.dll','CIM.Desktop.runtimeconfig.json','CIM.Desktop.deps.json',
    'CIM.Core.dll','CIM.Infrastructure.dll','System.Private.CoreLib.dll','coreclr.dll','clrjit.dll','hostfxr.dll',
    'Avalonia.Win32.dll','libSkiaSharp.dll','libHarfBuzzSharp.dll','NAudio.WinMM.dll','e_sqlite3.dll',
    'SharpGen.Runtime.dll','SharpGen.Runtime.COM.dll','Vortice.Direct3D11.dll','Vortice.DirectX.dll',
    'Vortice.DXGI.dll','Vortice.Mathematics.dll','SharpGenTools.txt','Vortice.Windows.txt','Vortice.Mathematics.txt',
    'FFmpeg.AutoGen.dll','avcodec-62.dll','avutil-60.dll','swscale-9.dll','swresample-6.dll',
    'FFmpeg.AutoGen.txt','FFmpeg-LGPL-3.0.txt','FFmpeg-GPL-3.0.txt','FFmpeg.txt',
    'turbojpeg.dll','LibVLCSharp.dll','libvlc.dll','libvlccore.dll','libmp4_plugin.dll','libavcodec_plugin.dll',
    'libvmem_plugin.dll','libaccess_imem_plugin.dll','LGPL-2.1.txt','VideoLAN.txt') {
    if ($item -notin $files.Name) { throw "Missing client dependency: $item" }
}
# Compile the same exact file list into both programs. Never delete a wildcard on uninstall.
$enc = [Text.UTF8Encoding]::new($true)
$install = @()
$uninstall = @()
$last = ''
foreach ($item in $files) {
    $relative = $item.FullName.Substring($source.Length+1)
    $folder = $item.DirectoryName.Substring($source.Length)
    if ($last -ne $folder) {
        $install += 'SetOutPath "$INSTDIR' + $folder + '"'
        $last = $folder
    }
    $install += 'File "' + $item.FullName + '"'
    $uninstall += 'IfFileExists "$INSTDIR\' + $relative + '" 0 +2'
    $uninstall += 'Delete "$INSTDIR\' + $relative + '"'
}
$install += 'SetOutPath "$INSTDIR"'
# Installed DLL directories could be replaced by junctions. Never follow them when elevated.
$guards = foreach ($dir in $folders) {
    '!insertmacro CheckFolder "' + $dir.FullName.Substring($source.Length+1) + '"'
}
[IO.File]::WriteAllLines((Join-Path $assets 'CheckFolders.nsh'), [string[]]$guards, $enc)
$clean = foreach ($dir in ($folders | Sort-Object FullName -Descending)) {
    'RMDir "$INSTDIR\' + $dir.FullName.Substring($source.Length+1) + '"'
}
[IO.File]::WriteAllLines((Join-Path $assets 'RemoveFolders.nsh'), [string[]]$clean, $enc)
[IO.File]::WriteAllLines((Join-Path $assets 'InstallFiles.nsh'), [string[]]$install, $enc)
[IO.File]::WriteAllLines((Join-Path $assets 'UninstallFiles.nsh'), [string[]]$uninstall, $enc)
$installedKB = [math]::Ceiling(($files | Measure-Object -Property Length -Sum).Sum / 1024) + 256
$package = Join-Path $output "CIM-$Version-win-x64-Setup.exe"
& (Join-Path $root 'packaging/windows/InstallerAssets.ps1') -Logo (Join-Path $root 'src/CIM.Desktop/Images/CIM.png') -Output $assets
$arguments = @('/V3','/WX','/INPUTCHARSET','UTF8',"/DVersion=$Version","/DInstalledKB=$installedKB",
    "/DOutput=$package","/DAssets=$assets","/DLogo=$root\src\CIM.Desktop\Images\CIM.ico",
    "/DLicenseFile=$root\LICENSE",(Join-Path $root 'packaging/windows/CIM.nsi'))
if ($FastPreview) { $arguments = @('/DFastPreview') + $arguments }
& $compiler @arguments
if ($LASTEXITCODE -ne 0) { throw 'NSIS compilation failed.' }
if ((Get-Item -LiteralPath $package).VersionInfo.FileVersion -ne "$Version.0") { throw 'Setup version mismatch.' }
Write-Output "Created $package ($($files.Count) program files)"
