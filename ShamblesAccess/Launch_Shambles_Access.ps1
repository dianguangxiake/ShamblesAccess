param(
    [switch]$Check,
    [switch]$Direct
)

$ErrorActionPreference = "Stop"

$accessDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$gameRoot = Split-Path -Parent $accessDir

$cfgPath = Join-Path $accessDir "config.json"
$cfg = if (Test-Path $cfgPath) { Get-Content -Path $cfgPath -Raw -Encoding UTF8 | ConvertFrom-Json } else { $null }
$workerExeRel = if ($cfg -and $cfg.WorkerExeRelPath) { [string]$cfg.WorkerExeRelPath } else { "Worker\ShamblesAccess.Worker.exe" }
$moduleRel = if ($cfg -and $cfg.ModuleRelPath) { [string]$cfg.ModuleRelPath } else { "Module\ShamblesAccess.Module.dll" }
$workerExe = Join-Path $accessDir $workerExeRel
$moduleDll = Join-Path $accessDir $moduleRel

$modVer = ""
if (Test-Path $moduleDll) {
    $pv = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($moduleDll).ProductVersion
    if (-not [string]::IsNullOrWhiteSpace($pv)) {
        $modVer = " (v$(($pv -split '\+')[0]))"
    }
}

Write-Host "=========================================="
Write-Host "  Shambles 无障碍 Mod 启动器$modVer"
Write-Host "=========================================="

$workerCsproj = Join-Path $gameRoot "ModSource\ShamblesAccess.Worker\ShamblesAccess.Worker.csproj"
if (-not (Test-Path $workerExe) -and (Test-Path $workerCsproj)) {
    Write-Host "[提示] 未检测到原生语音服务 EXE，正在自动编译..."
    & dotnet build $workerCsproj -c Release
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $workerExe)) {
        Write-Host "[错误] 语音服务编译失败，请检查 .NET SDK 与日志。" -ForegroundColor Red
        exit 1
    }
}

$moduleCsproj = Join-Path $gameRoot "ModSource\ShamblesAccess.Module\ShamblesAccess.Module.csproj"
if (-not (Test-Path $moduleDll) -and (Test-Path $moduleCsproj)) {
    Write-Host "[提示] 未检测到热重载模块 DLL，正在自动编译..."
    & dotnet build $moduleCsproj -c Release
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $moduleDll)) {
        Write-Host "[错误] 模块编译失败，请检查 .NET SDK 与日志。" -ForegroundColor Red
        exit 1
    }
}

$requiredFiles = @(
    @{ Path = (Join-Path $gameRoot "Shambles.exe"); Msg = "未在根目录找到 Shambles.exe。" },
    @{ Path = (Join-Path $gameRoot "winhttp.dll"); Msg = "缺少 Doorstop 入口 winhttp.dll。" },
    @{ Path = (Join-Path $gameRoot "doorstop_config.ini"); Msg = "缺少 doorstop_config.ini。" },
    @{ Path = (Join-Path $gameRoot "BepInEx\plugins\ShamblesAccess.Host\ShamblesAccess.Host.dll"); Msg = "缺少 BepInEx 宿主插件 BepInEx\plugins\ShamblesAccess.Host\ShamblesAccess.Host.dll。" },
    @{ Path = $workerExe; Msg = "缺少原生 Tolk 语音服务 ShamblesAccess\$workerExeRel。" },
    @{ Path = $moduleDll; Msg = "缺少无障碍模块 ShamblesAccess\$moduleRel。" },
    @{ Path = (Join-Path $accessDir "strings.json"); Msg = "缺少外部本地化文本 ShamblesAccess\strings.json。" },
    @{ Path = (Join-Path $accessDir "rules.json"); Msg = "缺少规则配置 ShamblesAccess\rules.json。" },
    @{ Path = (Join-Path $gameRoot "talk\x64\Release\Tolk.dll"); Msg = "缺少 Tolk 动态库 talk\x64\Release\Tolk.dll。" }
)

foreach ($req in $requiredFiles) {
    if (-not (Test-Path $req.Path)) {
        Write-Host "[错误] $($req.Msg)" -ForegroundColor Red
        exit 1
    }
}

$ndp = Get-ItemProperty "HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full" -ErrorAction SilentlyContinue
if ($null -ne $ndp -and $null -ne $ndp.Release -and [int]$ndp.Release -lt 461808) {
    Write-Host "[错误] 检测到当前系统 .NET Framework 版本低于 4.7.2，无法运行原生 Tolk 语音服务。" -ForegroundColor Red
    exit 1
}

$doorstopIni = Join-Path $gameRoot "doorstop_config.ini"
$doorstopContent = Get-Content -Path $doorstopIni -Raw -Encoding UTF8 -ErrorAction SilentlyContinue
if ($doorstopContent -match '(?m)^\s*enabled\s*=\s*false\b') {
    Write-Host "[警告] doorstop_config.ini 当前为 enabled = false，游戏将以原版无 Mod 状态启动。" -ForegroundColor Yellow
}

$steamApiDll = Join-Path $gameRoot "Shambles_Data\Plugins\x86_64\steam_api64.dll"
$hasEmuConfig = (Test-Path (Join-Path $gameRoot "steam_appid.txt")) -or (Test-Path (Join-Path $gameRoot "Shambles_Data\Plugins\x86_64\steam_settings"))
$isValveSigned = $false
if (-not $hasEmuConfig -and (Test-Path $steamApiDll)) {
    $sig = Get-AuthenticodeSignature -FilePath $steamApiDll -ErrorAction SilentlyContinue
    if ($null -ne $sig -and $null -ne $sig.SignerCertificate -and $sig.SignerCertificate.Subject -match 'Valve Corp') {
        $isValveSigned = $true
    }
}
$inSteamLibrary = $gameRoot -match '(?i)\\steamapps\\common\\'
$hasSteamClient = (Test-Path 'Registry::HKEY_CLASSES_ROOT\steam\Shell\Open\Command') -or (Test-Path 'HKCU:\Software\Valve\Steam')
$useSteamUriLaunch = (-not $Direct) -and $isValveSigned -and $inSteamLibrary -and $hasSteamClient
$steamAppId = if ($cfg -and $cfg.SteamAppId) { [string]$cfg.SteamAppId } else { "2963800" }

if ($Check) {
    $modeLabel = if ($useSteamUriLaunch) { "正版 Steam 库模式（通过 steam://rungameid/$steamAppId 启动）" } else { "本地直启模式（直接启动 Shambles.exe）" }
    Write-Host "[自检通过] 所有无障碍 Mod 依赖文件与原生 Tolk 语音服务均就绪（无需 Python）。"
    Write-Host "[启动模式] $modeLabel"
    exit 0
}

# Clean up any orphaned auto-launched worker processes whose parent Shambles process already exited
Get-CimInstance Win32_Process -Filter "Name='ShamblesAccess.Worker.exe' OR Name='python.exe' OR Name='pythonw.exe'" -ErrorAction SilentlyContinue | ForEach-Object {
    $cmd = [string]$_.CommandLine
    $isWorker = ($_.Name -ieq "ShamblesAccess.Worker.exe") -or ($cmd -like "*tolk_worker.py*")
    if ($isWorker -and $cmd -match "--parent-pid\s+(\d+)") {
        $parentPid = [int]$Matches[1]
        if ($parentPid -gt 0 -and -not (Get-Process -Id $parentPid -ErrorAction SilentlyContinue)) {
            Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue
        }
    }
}

$running = Get-Process -Name "Shambles" -ErrorAction SilentlyContinue
if ($null -ne $running) {
    $p = $running[0]
    Write-Host "[提示] Shambles.exe 已在运行中（PID: $($p.Id)，窗口句柄: $($p.MainWindowHandle)）。"
    Write-Host "若刚刚更新过模组源码，运行 ShamblesAccess\Build_HotReload.bat 或按 F5 即可热重载，无需重启游戏。"
    Write-Host "如果看不到游戏窗口（例如后台残留进程），请先在任务管理器结束 Shambles.exe 后再启动。"
    if (-not [Console]::IsInputRedirected) {
        Write-Host "按任意键关闭此窗口..."
        $null = $Host.UI.RawUI.ReadKey("NoEcho,IncludeKeyDown")
    }
    exit 0
}

$env:DOORSTOP_ENABLE = "TRUE"
$exePath = Join-Path $gameRoot "Shambles.exe"
if ($useSteamUriLaunch) {
    $steamUri = "steam://rungameid/$steamAppId"
    Write-Host "[启动中] 检测到正版 Steam 游戏目录，正在通过 Steam 启动 Shambles（$steamUri），并自动挂载无障碍与 Tolk 语音..."
    Start-Process -FilePath $steamUri | Out-Null
} else {
    Write-Host "[启动中] 正在启动 Shambles.exe，并由插件宿主自动拉起 Tolk 语音播报..."
    Start-Process -FilePath $exePath -WorkingDirectory $gameRoot | Out-Null
}
exit 0

