# Build Unpacking on Radical (PC x64 dn2cpp) and optionally run a headless smoke test.
param(
    [string]$GameDir = $env:UNPACKING_DIR,
    [string]$RadicalDir = $env:RADICAL_ROOT,
    [string]$PythonExe = $env:RADICAL_PYTHON,
    [string[]]$Stages = @(),
    [switch]$SmokeTest,
    [int]$Frames = 300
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
    throw "Set RADICAL_ROOT or place a Radical checkout as a sibling directory."
}
if (-not $GameDir -or -not (Test-Path "$GameDir\Unpacking_Data\Managed\Assembly-CSharp.dll")) {
    throw "Set UNPACKING_DIR (or -GameDir) to your installed Unpacking folder."
}
if (-not $PythonExe) {
    $PythonExe = (Get-Command python -ErrorAction SilentlyContinue).Source
}

$toolDir = Join-Path $RadicalDir "work\.tooling"
$workDir = Join-Path $portRoot "work"
$packOut = Join-Path $workDir "pack"
$stageRoot = Join-Path $workDir "game-stage"
$stageManaged = Join-Path $stageRoot "Unpacking_Data\Managed"
$compatOut = Join-Path $workDir "compat-bin"
New-Item -ItemType Directory -Force -Path $packOut, $stageManaged, $compatOut | Out-Null

if (-not $env:RADICAL_CECIL) { $env:RADICAL_CECIL = Join-Path $toolDir "cecil010\lib\net40\Mono.Cecil.dll" }
if (-not $env:RADICAL_DOTNET) {
    $localDotnet = Join-Path $toolDir "dotnet11\dotnet.exe"
    $env:RADICAL_DOTNET = if (Test-Path $localDotnet) { $localDotnet } else { (Get-Command dotnet).Source }
}
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_NOLOGO = "1"
$env:PATH = "$toolDir\mingw64\bin;$toolDir\dotnet11;" + $env:PATH

# Build UnpackingCompat.dll against the user's Unity 2019.4 managed assemblies and stage Managed/.
$managedAbs = Join-Path $GameDir "Unpacking_Data\Managed"
Write-Host "Building UnpackingCompat.dll..."
& $env:RADICAL_DOTNET build (Join-Path $portRoot "compat\UnpackingCompat.csproj") -c Release -o $compatOut "-p:UnpackingManagedDir=$managedAbs"
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Copy-Item "$managedAbs\*.dll" $stageManaged -Force
Copy-Item (Join-Path $compatOut "UnpackingCompat.dll") $stageManaged -Force

# Copy pass source and materialize game-pack.json with SHA-256 pins of staged Managed/*.dll.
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
$packJson = $pack | ConvertTo-Json -Depth 10
[System.IO.File]::WriteAllText((Join-Path $packOut "game-pack.json"), $packJson, (New-Object System.Text.UTF8Encoding($false)))

$argsList = @(
    "-I", (Join-Path $RadicalDir "tools\recovered\build.py"),
    "--pack", $packOut,
    "--work", $workDir,
    "--backend", "dn2cpp",
    "--arch", "x64"
)
if ($Stages.Count -gt 0) {
    foreach ($s in $Stages) {
        foreach ($part in ($s -split ",")) {
            $t = $part.Trim()
            if ($t) { $argsList += $t }
        }
    }
}

Write-Host "Running Radical build.py ($($Stages -join ' '))..."
& $PythonExe @argsList
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if ($SmokeTest) {
    $radExe = Join-Path $RadicalDir "build\radical.exe"
    $gameAsm = Join-Path $workDir "recovered-build\x64-dn2cpp\GameAssembly.dll"
    $schemas = Join-Path $RadicalDir "work\typetrees"
    $env:RADICAL_WINDOW = "hidden"
    $env:RADICAL_AUDIO = "null"
    $env:RADICAL_RENDER_SHOT = "30,120,240,$Frames"
    Write-Host "Running headless Radical smoke test ($Frames frames)..."
    & $radExe --game $GameDir --game-assembly $gameAsm --work $workDir --schemas $schemas --frames $Frames
    exit $LASTEXITCODE
}
