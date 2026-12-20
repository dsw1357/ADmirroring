param(
 [Parameter(Mandatory=$true)][string]$PlatformTools,
 [string]$FfmpegZip
)
$ErrorActionPreference='Stop'
$root=$PSScriptRoot
if(!(Test-Path -LiteralPath (Join-Path $root 'admirroring.exe') -PathType Leaf) -or !(Test-Path -LiteralPath (Join-Path $root 'runtime\scrcpy-server') -PathType Leaf)){throw 'Run this script in the extracted admirroring release directory.'}
$source=(Resolve-Path -LiteralPath $PlatformTools).Path
$hashes=@{
 'avcodec-63.dll'='83A42C779BE80A469D85E2EE10DBC8B5FB81DEB30EB98DCFF298B4CC998FDADB'
 'avutil-61.dll'='74A622D7CC01791B902F53FA6CCCF416A3D4F021B6BF3411A2EDBF54B8B4E1DA'
 'swresample-7.dll'='4C3249B4C81D6747CAD24E17C2EE4678CF298B27EFE69793D86C20683D0FD182'
 'swscale-10.dll'='F2038B27D427A3CF4568CC3DF76D6D6994FD8613B79084E63A80578F14714A6A'
}
$archiveHash='5249041BC48CDA53338B3B3E815F57E391597ECB215A4E87B35A4512B2BB5E3B'
$uri='https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/autobuild-2026-12-19-13-21/ffmpeg-N-130314-g0fdbea2f63-win64-lgpl-shared.zip'
$required=@('adb.exe','AdbWinApi.dll','AdbWinUsbApi.dll')
Add-Type -AssemblyName System.IO.Compression.FileSystem
$temp=Join-Path ([IO.Path]::GetTempPath()) ('admirroring-deps-'+[guid]::NewGuid())
New-Item -ItemType Directory -Path $temp | Out-Null
function Read-SelectedZip([string]$zip,[string]$dest,[scriptblock]$pick){
 $z=[IO.Compression.ZipFile]::OpenRead($zip)
 try {
   foreach($entry in $z.Entries){
     $name=$entry.Name
     if($name -and (& $pick $entry) -and $name -match '^[A-Za-z0-9_.-]+$'){
       $target=Join-Path $dest $name
       if(Test-Path -LiteralPath $target){throw "Duplicate entry $name"}
       [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,$target,$false)
     }
   }
 } finally {$z.Dispose()}
}
try {
 $adb=Join-Path $temp 'adb'; $ff=Join-Path $temp 'ff'
 New-Item -ItemType Directory -Path $adb,$ff | Out-Null
 if(Test-Path -LiteralPath $source -PathType Container){
   foreach($f in (Get-ChildItem -LiteralPath $source -File | Where-Object {$_.Name -eq 'adb.exe' -or $_.Extension -eq '.dll'})){Copy-Item -LiteralPath $f.FullName -Destination $adb}
 } else {
   Read-SelectedZip $source $adb {param($e) ($e.FullName -match '(^|/)platform-tools/[^/]+$') -and ($e.Name -eq 'adb.exe' -or $e.Name -like '*.dll')}
 }
 foreach($name in $required){if(!(Test-Path -LiteralPath (Join-Path $adb $name) -PathType Leaf)){throw "Platform-Tools missing $name. Use the official Windows ZIP or extracted directory."}}
 if(!$FfmpegZip){$FfmpegZip=Join-Path $temp 'ffmpeg.zip'; Write-Host 'Downloading pinned LGPL FFmpeg archive'; Invoke-WebRequest -Uri $uri -OutFile $FfmpegZip}
 else {$FfmpegZip=(Resolve-Path -LiteralPath $FfmpegZip).Path}
 if((Get-FileHash -LiteralPath $FfmpegZip -Algorithm SHA256).Hash -ne $archiveHash){throw 'FFmpeg archive SHA-256 mismatch.'}
 Read-SelectedZip $FfmpegZip $ff {param($e) ($e.FullName -match '(^|/)bin/[^/]+$') -and $hashes.ContainsKey($e.Name)}
 foreach($name in $hashes.Keys){
   $file=Join-Path $ff $name
   if(!(Test-Path -LiteralPath $file -PathType Leaf) -or (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $hashes[$name]){throw "FFmpeg DLL verification failed: $name"}
 }
 foreach($f in (Get-ChildItem -LiteralPath $adb -File)){Copy-Item -LiteralPath $f.FullName -Destination (Join-Path $root 'runtime') -Force}
 foreach($f in (Get-ChildItem -LiteralPath $ff -File)){Copy-Item -LiteralPath $f.FullName -Destination $root -Force}
 Write-Host 'Dependencies installed. The included modified scrcpy-server was not changed.'
} finally {
 $base=[IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')+'\'
 $resolved=[IO.Path]::GetFullPath($temp)
 if($resolved.StartsWith($base,[StringComparison]::OrdinalIgnoreCase) -and (Split-Path -Leaf $resolved) -like 'admirroring-deps-*' -and (Test-Path -LiteralPath $resolved)){Remove-Item -LiteralPath $resolved -Recurse -Force}
}