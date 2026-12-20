param([Parameter(Mandatory)][string]$Android,[Parameter(Mandatory)][string]$Out)
$ErrorActionPreference="Stop"
$a=(Resolve-Path $Android).Path
$jdk=(Get-ChildItem "$a\jdk-17*" -Directory|Select-Object -First 1).FullName
$bt="$a\android-15"
$jar="$a\android-35\android.jar"
$srv="$PSScriptRoot\server"
$dst=New-Item -ItemType Directory -Force $Out
$build="$a\build-$(Get-Random)"
$gen="$build\gen"
$cls="$build\classes"
New-Item -ItemType Directory -Force "$gen\com\genymobile\scrcpy",$cls | Out-Null
'package com.genymobile.scrcpy; public final class BuildConfig {public static final boolean DEBUG=false;public static final String VERSION_NAME="3.3.3";}' | Set-Content "$gen\com\genymobile\scrcpy\BuildConfig.java" -Encoding ascii
Push-Location "$srv\aidl"
try {
foreach ($aidl in @('android/content/IOnPrimaryClipChangedListener.aidl','android/view/IDisplayWindowListener.aidl')){
    & "$bt\aidl.exe" "-o$gen" "-I$srv\aidl" "-p$a\android-35\framework.aidl" (Join-Path "$srv\aidl" $aidl)
    if($LASTEXITCODE){throw 'aidl'}
}
} finally {Pop-Location}
Get-ChildItem "$srv\java",$gen -Filter *.java -Recurse | ForEach-Object {'"'+$_.FullName.Replace('\','/')+'"'} | Set-Content "$build\files" -Encoding utf8
& "$jdk\bin\javac.exe" -encoding UTF-8 -source 8 -target 8 -bootclasspath $jar -cp "$bt\core-lambda-stubs.jar;$gen" -d $cls "@$build\files"
if($LASTEXITCODE){throw 'javac'}
& "$jdk\bin\jar.exe" cf "$build\compiled.jar" -C $cls .
& "$jdk\bin\java.exe" -cp "$bt\lib\d8.jar" com.android.tools.r8.D8 --release --min-api 29 --lib $jar --output "$build\server.zip" "$build\compiled.jar"
if($LASTEXITCODE){throw 'd8'}
Copy-Item "$build\server.zip" (Join-Path $dst 'scrcpy-server')
Get-FileHash (Join-Path $dst 'scrcpy-server')
