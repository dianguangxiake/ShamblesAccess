param(
    [switch]$IncludeInterop,
    [string]$OutZip = ""
)

$ErrorActionPreference = "Stop"

$accessDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$gameRoot = Split-Path -Parent $accessDir
$stageDir = Join-Path $accessDir "_ReleaseStage"
if ([string]::IsNullOrWhiteSpace($OutZip)) {
    $OutZip = Join-Path $accessDir "ShamblesAccess_Release.zip"
}

if (Test-Path $stageDir) { Remove-Item -Recurse -Force $stageDir }
if (Test-Path $OutZip) { Remove-Item -Force $OutZip }
New-Item -ItemType Directory -Path $stageDir | Out-Null

function Copy-RelFile([string]$rel) {
    $src = Join-Path $gameRoot $rel
    if (-not (Test-Path $src)) {
        throw "Missing required file: $src"
    }
    $dst = Join-Path $stageDir $rel
    $parent = Split-Path -Parent $dst
    if (-not (Test-Path $parent)) { New-Item -ItemType Directory -Path $parent | Out-Null }
    Copy-Item -Path $src -Destination $dst -Force
}

function Copy-RelDir([string]$rel, [string[]]$excludeNames = @()) {
    $src = Join-Path $gameRoot $rel
    if (-not (Test-Path $src)) {
        throw "Missing required directory: $src"
    }
    $dst = Join-Path $stageDir $rel
    New-Item -ItemType Directory -Path $dst -Force | Out-Null
    Get-ChildItem -Path $src -Force | ForEach-Object {
        if ($excludeNames -contains $_.Name) { return }
        $target = Join-Path $dst $_.Name
        if ($_.PSIsContainer) {
            Copy-Item -Path $_.FullName -Destination $target -Recurse -Force
        } else {
            Copy-Item -Path $_.FullName -Destination $target -Force
        }
    }
}

Write-Host "[1/5] Staging root launcher, manual & Doorstop files..."
Copy-RelFile "winhttp.dll"
Copy-RelFile "doorstop_config.ini"
if (Test-Path (Join-Path $gameRoot ".doorstop_version")) {
    Copy-RelFile ".doorstop_version"
}
Copy-RelFile "启动Shambles无障碍版.bat"
Copy-RelFile "Shambles无障碍使用说明.txt"
if (Test-Path (Join-Path $gameRoot "README.md")) {
    Copy-RelFile "README.md"
}

Write-Host "[2/5] Staging BepInEx core, config, unity-libs & host plugin..."
Copy-RelDir "BepInEx\core"
Copy-RelDir "BepInEx\config"
Copy-RelDir "BepInEx\unity-libs"
Copy-RelDir "BepInEx\plugins\ShamblesAccess.Host" @("ShamblesAccess.Host.deps.json")
Copy-RelFile "BepInEx\plugins\ShamblesAccess.Host\ShamblesAccess.Host.deps.json"
if ($IncludeInterop -and (Test-Path (Join-Path $gameRoot "BepInEx\interop"))) {
    Write-Host "      Including BepInEx\interop cache..."
    Copy-RelDir "BepInEx\interop"
}

Write-Host "[3/5] Staging .NET runtime for BepInEx IL2CPP..."
Copy-RelDir "dotnet"

Write-Host "[4/5] Staging ShamblesAccess module, localizations, docs & Tolk x64 runtime..."
Copy-RelFile "ShamblesAccess\config.json"
Copy-RelFile "ShamblesAccess\rules.json"
Get-ChildItem -Path $accessDir -Filter "strings*.json" -File | ForEach-Object {
    Copy-RelFile (Join-Path "ShamblesAccess" $_.Name)
}
if (Test-Path (Join-Path $accessDir "Docs")) {
    Copy-RelDir "ShamblesAccess\Docs"
}
Copy-RelFile "ShamblesAccess\Worker\ShamblesAccess.Worker.exe"
Copy-RelFile "ShamblesAccess\Worker\ShamblesAccess.Worker.exe.config"
Copy-RelFile "ShamblesAccess\Start_Worker_Console.bat"
Copy-RelFile "ShamblesAccess\Launch_Shambles_Access.ps1"
Copy-RelFile "ShamblesAccess\Module\ShamblesAccess.Module.dll"
Copy-RelFile "ShamblesAccess\Module\ShamblesAccess.Module.deps.json"
Copy-RelDir "talk\x64\Release" @("Tolk.exp", "Tolk.lib")

Write-Host "[5/5] Creating release archive: $OutZip"
Compress-Archive -Path (Join-Path $stageDir "*") -DestinationPath $OutZip -CompressionLevel Optimal
Remove-Item -Recurse -Force $stageDir

$zipItem = Get-Item $OutZip
Write-Host ("Done! Created {0} ({1:N2} MB)" -f $zipItem.FullName, ($zipItem.Length / 1MB))

