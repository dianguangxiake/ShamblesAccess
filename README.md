# ShamblesAccess — Accessibility Mod for *Shambles: Sons of Apocalypse*

**ShamblesAccess** is an open-source screen-reader accessibility mod (BepInEx 6 IL2CPP + 64-bit Tolk) for ***Shambles: Sons of Apocalypse*** (*《废土之歌》*), developed by **EXLIX** and published by **GRAVITY**.

- **Steam Store**: https://store.steampowered.com/app/2289630/Shambles_Sons_of_Apocalypse/

## About *Shambles: Sons of Apocalypse*

*Shambles: Sons of Apocalypse* (released June 26, 2025) is a post-apocalyptic text-driven narrative RPG mixed with roguelike deckbuilding and character progression. Five hundred years after catastrophe drove humanity underground, you emerge from a bunker to explore ruined wastelands and newly risen civilizations, make branching story choices, build combat decks, unlock passive/active skill trees and gear, and shape one of many possible endings.

## Mod Features

- **Direct Screen-Reader Speech**: Powered by 64-bit Tolk (`ShamblesAccess.Worker.exe` + `Tolk.dll` + NVDA/JAWS/SAPI/Windows Narrator support) with configurable text rules (`ShamblesAccess/rules.json`).
- **Full Keyboard Focus Navigation**:
  - `Up` / `Down`, `Tab` / `Shift+Tab`, `Home` / `End`, `PageUp` / `PageDown`, `Left` / `Right` (sliders & deck switching), `Enter` / `Space`, and `Esc`.
- **Smart Zone Filtering (`F`) & Quick Jump (`U`)**:
  - Cleanly isolates controls in Creation, Maintenance, Shops, Card Removal, Exploration, Achievement Shop, DLC Shop, Collection, and Area Selection.
- **Battle Shortcuts**:
  - `D` (Deck), `G` (Graveyard), `I` (Character Info), `K` (Active Skill + targeting), `E` (Enemy Intents), `T` (End Turn), `O` (Settings), `V` (Hand-Only vs. Full Battlefield view).
- **Accessible Minigames & Overlays**:
  - Full screen-reader feedback and keyboard control for Lockpicking, Bunker Keypad (`0-9`), Evidence Deduction, Herb Mixing, Gold Donation, Cutscene skipping, and Event Hints.
- **Live Language Synchronization (5 Game Languages)**:
  - Automatically detects and follows the game's active language setting (`zh_CN`, `zh_TW`, `en_US`, `ja_JP`, `ko_KR`), including live switching in the in-game Options menu.

## Supported Languages & Multi-Language Manuals

ShamblesAccess includes complete localizations (`ShamblesAccess/strings*.json`) and user manuals (`ShamblesAccess/Docs/Manual_<lang>.txt`) matching every language officially supported by the game:

| Language | Code | Strings File | User Manual |
|---|---|---|---|
| Simplified Chinese | `zh_CN` | `ShamblesAccess/strings.json` | `ShamblesAccess/Docs/Manual_zh_CN.txt` (and `Shambles无障碍使用说明.txt`) |
| Traditional Chinese | `zh_TW` | `ShamblesAccess/strings.zh_TW.json` | `ShamblesAccess/Docs/Manual_zh_TW.txt` |
| English | `en_US` | `ShamblesAccess/strings.en_US.json` | `ShamblesAccess/Docs/Manual_en_US.txt` |
| Japanese | `ja_JP` | `ShamblesAccess/strings.ja_JP.json` | `ShamblesAccess/Docs/Manual_ja_JP.txt` |
| Korean | `ko_KR` | `ShamblesAccess/strings.ko_KR.json` | `ShamblesAccess/Docs/Manual_ko_KR.txt` |

## Installation

1. Download the release archive (`ShamblesAccess_Release.zip` from GitHub Releases, or package locally using `ShamblesAccess/Export_Release_Package.bat`).
2. Extract it into your *Shambles: Sons of Apocalypse* installation folder (alongside `Shambles.exe`).
3. Launch using `启动Shambles无障碍版.bat` (auto-detects Steam launch via `steam://rungameid/2289630` or `--direct` launch).
   - Verify dependencies beforehand with: `启动Shambles无障碍版.bat --check`.

## Project Layout & Building from Source

```
ModSource/
  ShamblesAccess.Contracts/   # Shared host/module contracts (IModHost, IHotModModule)
  ShamblesAccess.Host/        # BepInEx IL2CPP host plugin + hot-reload + IPC bridge
  ShamblesAccess.Module/      # Accessibility navigation, Harmony hooks, localization & handlers
  ShamblesAccess.Worker/      # Out-of-process x64 Tolk speech worker (net48 / win-x64)
ShamblesAccess/
  strings*.json               # External localized speech strings (zh_CN, zh_TW, en_US, ja_JP, ko_KR)
  Docs/Manual_*.txt           # Multi-language user manuals
  config.json / rules.json    # Bridge settings & text cleanup rules
  Build_HotReload.bat         # Release build of ShamblesAccess.Module (hot-reloads with F5)
  Export_Release_Package.bat  # Builds standalone ShamblesAccess_Release.zip
```

### Build Commands (Windows / .NET SDK)

- Build / hot-reload module: `ShamblesAccess\Build_HotReload.bat`
- Export standalone release zip: `ShamblesAccess\Export_Release_Package.bat` (requires BepInEx/runtime/Tolk binaries in the game folder)

> **Note**: Proprietary game assemblies (`BepInEx/interop/`, `Shambles_Data/`, etc.) and third-party runtime binaries are excluded from version control. Place the source/config inside a legitimate *Shambles* + BepInEx 6 IL2CPP installation to build or package.
