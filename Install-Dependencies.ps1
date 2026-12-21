param(
 [Parameter(Mandatory=$true)][string]$PlatformTools,
 [string]$FfmpegZip
)
$ErrorActionPreference='Stop'
$root=$PSScriptRoot
if(!(Test-Path -LiteralPath (Join-Path $root 'admirroring.exe') -PathType Leaf) -or !(Test-Path -LiteralPath (Join-Path $root 'runtime\scrcpy-server') -PathType Leaf)){throw 'Run this script in the extracted admirroring release directory.'}
$source=(Resolve-Path -LiteralPath $PlatformTools).Path
$hashes=@{
 'avcodec-63.dll'='B2BCB70AAA370D4524C7EA72F408F56E391052963F7922C4F6F7700C8479D72A'
 'avutil-61.dll'='9AF5C1C1CA0D9D34787E4F7CC8621EE69B1BEB6299F0BFD7B13DD304C2CFB7BC'
 'swresample-7.dll'='B2A7A377C3FD29A3D861B3FBC62E5830AD7EE362F9164A61731F901BADF5E71A'
 'swscale-10.dll'='930C9C1AC989915338DE3345C065AC7A55778F60285FD635E29AC3316572CD2F'
}
$archiveHash='6D316108CAD180910F33CD6439A7EB7BAF00E15B296DC663A7BB1D96D990AFC6'
$uri='https://github.com/dsw1357/ADmirroring/releases/download/v0.2.1/ffmpeg-v0.2.1-win-x64-lgpl-shared.zip'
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
 $needFfmpeg = [bool]$FfmpegZip -or (@($hashes.Keys | Where-Object {!(Test-Path -LiteralPath (Join-Path $root $_) -PathType Leaf)}).Count -gt 0)
 if($needFfmpeg){
 if(!$FfmpegZip){$FfmpegZip=Join-Path $temp 'ffmpeg.zip'; Write-Host 'Recovering pinned LGPL FFmpeg archive from the same release'; Invoke-WebRequest -Uri $uri -OutFile $FfmpegZip}
 else {$FfmpegZip=(Resolve-Path -LiteralPath $FfmpegZip).Path}
 if((Get-FileHash -LiteralPath $FfmpegZip -Algorithm SHA256).Hash -ne $archiveHash){throw 'FFmpeg archive SHA-256 mismatch.'}
 Read-SelectedZip $FfmpegZip $ff {param($e) ($e.FullName -match '(^|/)bin/[^/]+$') -and $hashes.ContainsKey($e.Name)}
 foreach($name in $hashes.Keys){
   $file=Join-Path $ff $name
   if(!(Test-Path -LiteralPath $file -PathType Leaf) -or (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $hashes[$name]){throw "FFmpeg DLL verification failed: $name"}
 }
 }
 foreach($f in (Get-ChildItem -LiteralPath $adb -File)){Copy-Item -LiteralPath $f.FullName -Destination (Join-Path $root 'runtime') -Force}
 foreach($f in (Get-ChildItem -LiteralPath $ff -File)){Copy-Item -LiteralPath $f.FullName -Destination $root -Force}
 Write-Host 'Dependencies installed. The included modified scrcpy-server was not changed.'
} finally {
 $base=[IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\')+'\'
 $resolved=[IO.Path]::GetFullPath($temp)
 if($resolved.StartsWith($base,[StringComparison]::OrdinalIgnoreCase) -and (Split-Path -Leaf $resolved) -like 'admirroring-deps-*' -and (Test-Path -LiteralPath $resolved)){Remove-Item -LiteralPath $resolved -Recurse -Force}
}