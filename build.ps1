param([string]$Toolchain=(Join-Path $PSScriptRoot '..\toolchain'),[string]$Out=(Join-Path $PSScriptRoot '..\run'),[string]$Runtime="",[switch]$UiOnly,[switch]$NativeOnly,[switch]$Checks,[switch]$SelfContained,[string]$Ffmpeg="")
$ErrorActionPreference='Stop'
$t=(Resolve-Path $Toolchain).Path
$llvm=(Get-ChildItem "$t\llvm-*" -Directory | Select-Object -First 1).FullName
$ff=if($Ffmpeg){(Resolve-Path $Ffmpeg).Path}else{(Get-ChildItem "$t\ffmpeg-*" -Directory | Select-Object -First 1).FullName}
$env:PATH="$llvm\bin;$t\cargo\bin;$env:PATH"
if(Test-Path "$t\rustup"){$env:RUSTUP_HOME="$t\rustup";$env:CARGO_HOME="$t\cargo"}
$env:DOTNET_CLI_HOME="$t\dotnet"; $env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
$env:DOTNET_NOLOGO="1"
New-Item -Type Directory -Force $Out | Out-Null
$Out=(Resolve-Path $Out).Path
if ($Runtime){
    New-Item -Type Directory -Force "$Out\runtime" | Out-Null
    foreach ($lib in 'adb.exe','AdbWinApi.dll','AdbWinUsbApi.dll','scrcpy-server'){Copy-Item -LiteralPath (Join-Path $Runtime $lib) "$Out\runtime"}
}
if(!$UiOnly){
    Copy-Item "$ff\bin\avcodec-*.dll","$ff\bin\avutil-*.dll","$ff\bin\swresample-*.dll","$ff\bin\swscale-*.dll" $Out
    & x86_64-w64-mingw32-clang++.exe -O2 -std=c++17 -shared -static -o "$Out\video.dll" "$PSScriptRoot\video\video.cpp" "-I$ff\include" "-L$ff\lib" "-Wl,--out-implib,$Out\libvideo.dll.a" -lavcodec -lavutil -lswscale -ld3d11 -ldxgi -lgdi32 -luser32 -lole32 -luuid
    if($LASTEXITCODE){throw 'video'}
    foreach ($mode in @('--crate-type=cdylib','--test')){
        $bin=if($mode -eq '--test'){"$Out\flow-tests.exe"}else{"$Out\flow.dll"}
        & rustc.exe --edition=2021 --remap-path-prefix "$PSScriptRoot=/admirroring" -C linker=x86_64-w64-mingw32-gcc.exe -C link-self-contained=yes -O $mode --crate-name flow "$PSScriptRoot\engine\lib.rs" -L "$Out" -l dylib=video -o $bin
        if($LASTEXITCODE){throw 'rust'}
    }
    & "$Out\flow-tests.exe"
    if($LASTEXITCODE){throw 'tests'}
}
if(!$NativeOnly){
    $publishMode=if($SelfContained){@("-r","win-x64","--self-contained","true")}else{@("--self-contained","false")}
    dotnet publish "$PSScriptRoot\app\admirroring.csproj" --configuration Release -o "$Out" @publishMode -p:DebugType=None -p:NuGetAudit=false -p:UseSharedCompilation=false "-p:AdmirroringChecks=$Checks"
    if($LASTEXITCODE){throw 'app'}
}
