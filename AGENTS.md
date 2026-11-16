# Shambles 无障碍 Mod 项目上下文与工作契约

> 本文件位于项目根目录，每次在此工作区开新对话都会自动生效。

## 1. 开工第一步（强制先读增量账本）
- 开始读源码、全仓搜索或反汇编之前，**先读取 `f:\game\Shambles\REVERSE_NOTES.txt`**（控制篇幅、单次可读）。
- 直接复用账本中已验证的架构、核心源码行号地图、`GameAssembly.dll` 原生偏移、构建/自检命令与待测项，避免重复全仓盲扫。

## 2. 项目速览
- **目标程序**：*Shambles*（Unity `2022.3.62`，IL2CPP x64：`GameAssembly.dll` + `Shambles_Data\il2cpp_data\Metadata\global-metadata.dat`）。
- **Mod 架构**：`BepInEx` + `.doorstop_version` + `winhttp.dll` -> 宿主 `ModSource\ShamblesAccess.Host` -> 热更模块 `ModSource\ShamblesAccess.Module`（输出 `ShamblesAccess\Module\ShamblesAccess.Module.dll`，游戏内按 `F5` 热加载）+ 语音通道 `ShamblesAccess\tolk_worker.py`（Tolk x64）。

## 3. 硬性红线
1. **严禁从终端启动游戏**：绝对不要执行 `Shambles.exe`（由用户自行运行或通过启动器实测）。
2. **UI 文案集中管理**：所有面向用户的朗读文本必须放入 `ShamblesAccess\strings.json`（UTF-8），代码通过 `GameLocale.Msg` / `FmtMsg` / `Nav` / `FmtNav` 读取，严禁硬编码中文或英文 UI 文案。
3. **Windows 编码安全**：读写 `.cs` / `.json` / `.ps1` / `.bat` / `.txt` 保持正确编码（UTF-8；`.bat` 注意编码兼容与括号规则），严禁损坏配置文件。
4. **保持发布包纯净**：`ShamblesAccess\Export_Release_Package.ps1` 采用白名单打包，切勿将 `AGENTS.md` 或 `REVERSE_NOTES.txt` 加入发布列表。

## 4. 高频构建、打包与自检命令
- **热更新编译**：`cmd /c "f:\game\Shambles\ShamblesAccess\Build_HotReload.bat"`
- **导出发布包**：`cmd /c "f:\game\Shambles\ShamblesAccess\Export_Release_Package.bat"`
- **启动前自检**：`cmd /c "f:\game\Shambles\启动Shambles无障碍版.bat --check"`

## 5. 收尾规则（增量更新账本）
- 每次完成实质逆向定位、代码修改或实测排查后，回复前同步刷新 `REVERSE_NOTES.txt` 的 `[1] 快速接续索引`（如行号变化、最新状态/待测勾子），并在 `[2] 增量逆向与改动日志` 末尾**只增不改**地追加一条精简结论（只写文件路径/符号+行号/偏移/验证结果，禁止贴大段代码或反汇编）。

