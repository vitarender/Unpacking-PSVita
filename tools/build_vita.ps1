# Build Unpacking PS Vita VPK (UNPK00001) on Windows using Radical + VitaSDK.
param(
    [string]$GameDir = $env:UNPACKING_DIR,
    [string]$RadicalDir = $env:RADICAL_ROOT,
    [string]$PythonExe = $env:RADICAL_PYTHON,
    [string]$LlvmToolsDir = $env:RADICAL_LLVM_TOOLS,
    [int]$Jobs = 6,
    [switch]$SkipTranspile
)

$ErrorActionPreference = "Stop"
$portRoot = Split-Path -Parent $PSScriptRoot
if (-not $RadicalDir) {
    foreach ($parent in @((Split-Path -Parent $portRoot), (Split-Path -Parent (Split-Path -Parent $portRoot)))) {
        $cand = Join-Path $parent "radical"
        if (Test-Path "$cand\tools\recovered\build.py") { $RadicalDir = $cand; break }
    }
}
if (-not $RadicalDir -or -not (Test-Path "$RadicalDir\tools\recovered\build.py")) {
    throw "Set RADICAL_ROOT (or -RadicalDir) to your Radical checkout."
}
if (-not $GameDir -or -not (Test-Path "$GameDir\Unpacking_Data\Managed\Assembly-CSharp.dll")) {
    throw "Set UNPACKING_DIR (or -GameDir) to your installed Unpacking folder."
}
if (-not $PythonExe) {
    $pyCmd = Get-Command python -ErrorAction SilentlyContinue
    if ($pyCmd) { $PythonExe = $pyCmd.Source }
}
if (-not $PythonExe) { throw "Python 3 not found on PATH; set RADICAL_PYTHON or pass -PythonExe." }

$toolDir = Join-Path $RadicalDir "work\.tooling"
$workDir = Join-Path $portRoot "work"
$packOut = Join-Path $workDir "pack"
$vitaSdk = if ($env:VITASDK -and (Test-Path "$($env:VITASDK)\bin\arm-vita-eabi-g++.exe")) { $env:VITASDK } else { Join-Path $toolDir "vitasdk" }
$zigExe = Join-Path $toolDir "zig\zig.exe"
$cmakeCmd = Get-Command cmake -ErrorAction SilentlyContinue
$ninjaCmd = Get-Command ninja -ErrorAction SilentlyContinue
$cmakeExe = if ($env:CMAKE_EXE) { $env:CMAKE_EXE } elseif ($cmakeCmd) { $cmakeCmd.Source } else { "" }
$ninjaExe = if ($env:NINJA_EXE) { $env:NINJA_EXE } elseif ($ninjaCmd) { $ninjaCmd.Source } else { "" }

if (-not $cmakeExe -or -not (Test-Path $cmakeExe)) { throw "CMake not found on PATH; install CMake >= 3.16 or set CMAKE_EXE." }
if (-not $ninjaExe -or -not (Test-Path $ninjaExe)) { throw "Ninja not found on PATH; install Ninja or set NINJA_EXE." }
if (-not (Test-Path "$vitaSdk\bin\arm-vita-eabi-g++.exe")) { throw "Hard-float VitaSDK not found at $vitaSdk" }
if (-not (Test-Path "$workDir\cg\cg-programs.txt")) { throw "Run extract_shaders.py + translate_shaders.py first to build work/cg/cg-programs.txt" }

# 1. Build UnpackingCompat.dll, materialize game-pack.json with SHA-256 pins, and run ARMv7 dn2cpp link/il2cpp/package.
if (-not $SkipTranspile) {
    $stageRoot = Join-Path $workDir "game-stage"
    $stageManaged = Join-Path $stageRoot "Unpacking_Data\Managed"
    $compatOut = Join-Path $workDir "compat-bin"
    New-Item -ItemType Directory -Force -Path $packOut, $stageManaged, $compatOut | Out-Null

    if (-not $env:RADICAL_CECIL) { $env:RADICAL_CECIL = Join-Path $toolDir "cecil010\lib\net40\Mono.Cecil.dll" }
    if (-not $env:RADICAL_DOTNET) {
        $localDotnet = Join-Path $toolDir "dotnet11\dotnet.exe"
        $env:RADICAL_DOTNET = if (Test-Path $localDotnet) { $localDotnet } else { (Get-Command dotnet).Source }
    }
    $env:RADICAL_DN2CPP_UNPINNED = "1"
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
    $env:DOTNET_NOLOGO = "1"
    $env:PATH = "$toolDir\mingw64\bin;$toolDir\dotnet11;" + $env:PATH

    $managedAbs = Join-Path $GameDir "Unpacking_Data\Managed"
    Write-Host "=== Step 1a: Building UnpackingCompat.dll ==="
    & $env:RADICAL_DOTNET build (Join-Path $portRoot "compat\UnpackingCompat.csproj") -c Release -o $compatOut "-p:UnpackingManagedDir=$managedAbs"
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    Copy-Item "$managedAbs\*.dll" $stageManaged -Force
    Copy-Item (Join-Path $compatOut "UnpackingCompat.dll") $stageManaged -Force

    Copy-Item (Join-Path $portRoot "pack\UnpackingPlatformPass.cs") (Join-Path $packOut "UnpackingPlatformPass.cs") -Force
    $pack = Get-Content (Join-Path $portRoot "pack\game-pack.template.json") -Raw | ConvertFrom-Json
    $managedRel = $pack.game.managed_dir
    $files = [ordered]@{}
    foreach ($dll in (Get-ChildItem $stageManaged -Filter "*.dll" | Sort-Object Name)) {
        $hash = (Get-FileHash -Path $dll.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        $files["$managedRel/$($dll.Name)"] = $hash
    }
    $pack.game | Add-Member -NotePropertyName "install" -NotePropertyValue $stageRoot -Force
    $pack.game | Add-Member -NotePropertyName "builds" -NotePropertyValue @([ordered]@{ name = "local-mono"; files = $files }) -Force
    [System.IO.File]::WriteAllText((Join-Path $packOut "game-pack.json"), ($pack | ConvertTo-Json -Depth 10), (New-Object System.Text.UTF8Encoding($false)))

    Write-Host "=== Step 1b: Generating ARMv7 dn2cpp package ==="
    & $PythonExe -I (Join-Path $RadicalDir "tools\recovered\build.py") --pack $packOut --work $workDir --backend dn2cpp --arch armv7 recover repair link il2cpp package
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

$pkgDir = Join-Path $workDir "recovered-build\armv7-dn2cpp"
if (-not (Test-Path "$pkgDir\radical-game.txt")) { throw "ARMv7 package missing at $pkgDir" }

# 2. Configure Radical Vita build (space-free path).
$buildDir = Join-Path $workDir "build-vita"
$env:VITASDK = ($vitaSdk -replace "\\", "/")
$env:PATH = "$vitaSdk\bin;" + (Split-Path $ninjaExe) + ";" + $env:PATH
if ($LlvmToolsDir) {
    $vitaInc = Join-Path $LlvmToolsDir "radical\vita-include"
    if (Test-Path $vitaInc) {
        $env:CPLUS_INCLUDE_PATH = ($vitaInc -replace "\\", "/")
        $env:C_INCLUDE_PATH = ($vitaInc -replace "\\", "/")
    }
}

$liveAreaDir = Join-Path $portRoot "sce_sys"
$liveAreaArg = if (Test-Path "$liveAreaDir\icon0.png") { "-DRADICAL_VITA_LIVEAREA_DIR=$($liveAreaDir -replace '\\','/')" } else { "-DRADICAL_VITA_LIVEAREA_DIR=" }

Write-Host "=== Step 2: Configuring Radical PS Vita build ==="
& $cmakeExe -S $RadicalDir -B $buildDir -G Ninja `
    "-DCMAKE_TOOLCHAIN_FILE=$($vitaSdk -replace '\\','/')/share/vita.toolchain.cmake" `
    "-DCMAKE_MAKE_PROGRAM=$($ninjaExe -replace '\\','/')" `
    "-DCMAKE_BUILD_TYPE=Release" `
    "-DPython3_EXECUTABLE=$($PythonExe -replace '\\','/')" `
    "-DRADICAL_VITA_GAME=$($pkgDir -replace '\\','/')" `
    $liveAreaArg `
    "-DRADICAL_AOT_BACKEND=dn2cpp" `
    "-DDN2CPP_ROOT=$(($RadicalDir + '\work\dn2cpp') -replace '\\','/')" `
    "-DRADICAL_VITA_HEAP_MB=192" `
    "-DRADICAL_DN2CPP_OPT=-O2" `
    "-DRADICAL_VITA_LTO=OFF" `
    "-DRADICAL_VITA_TEST_CONTROLS=OFF" `
    "-DRADICAL_GC_INCREMENTAL=ON" `
    "-DRADICAL_GC_TIME_SLICE_MS=3" `
    "-DRADICAL_MIN_THREAD_STACK_KB=256"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# 3. Optional Zig Clang + LLD wrapper if provided via -LlvmToolsDir / RADICAL_LLVM_TOOLS.
if ($LlvmToolsDir -and (Test-Path $zigExe) -and (Test-Path (Join-Path $LlvmToolsDir "llvm.py"))) {
    Write-Host "=== Step 3: Patching build.ninja for Zig Clang + LLD ==="
    & $PythonExe -c "import sys; from pathlib import Path; sys.path.insert(0, r'$LlvmToolsDir'); import llvm; why = llvm.use(Path(r'$zigExe'), Path(r'$buildDir'), Path(r'$vitaSdk\bin\arm-vita-eabi-g++.exe'), r'$PythonExe'); print('llvm.use:', why or 'OK (Clang + LLD active)')"
    if ($LASTEXITCODE -ne 0) { Write-Warning "llvm.use failed; falling back to VitaSDK GCC" }
}

Write-Host "=== Step 4: Building radical_vita_game.vpk (-j$Jobs) ==="
& $ninjaExe -C $buildDir -j $Jobs radical_vita_game.vpk
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$vpk = Join-Path $buildDir "radical_vita_game.vpk"
Copy-Item $vpk (Join-Path $workDir "Unpacking-UNPK00001.vpk") -Force
Get-Item (Join-Path $workDir "Unpacking-UNPK00001.vpk") | Select-Object FullName, Length
