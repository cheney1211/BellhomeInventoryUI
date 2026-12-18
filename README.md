# BellhomeInventoryUI

A Hollow Knight: Silksong BepInEx 5 mod that lets you open the Bellhome **Collection View Board** from anywhere using a configurable shortcut key, without traveling back to Bellhome (`Belltown_Room_Spare`).

## Features
- **Open Anywhere**: After unlocking Bellhome and opening the Collection View Board in Bellhome once, press `F1` (configurable) in any gameplay scene—including while resting on a bench—to open the vanilla Bellhome Collection View Board.
- **Progression-Aware Sections**: Displays unlocked sections (Materium, Relics, Psalm Cylinders, Mementos, and Reelbugs) in sync with your story progression, always refreshed from your latest save data.
- **Remote Memento Deposit**: Newly acquired Mementos are automatically deposited with the vanilla unlock animation when opening the portable board (configurable).
- **Zero Side Effects**: Silently extracts the vanilla UI in the background without altering BGM, lighting, camera bounds, or save/respawn state.
- **Native Controls**: Supports keyboard and controller navigation/scrolling; press the game's Cancel button to close.

## Installation
**Requirement**: [BepInExPack_Silksong](https://thunderstore.io/c/hollow-knight-silksong/p/silksong_modding/BepInExPack_Silksong/) (BepInEx 5).

### Option 1: Mod Manager (Recommended — r2modman / Gale)
- Install directly from Thunderstore, **or**
- Download `cheney1211-BellhomeInventoryUI-<version>.zip` from GitHub Releases and use **Import local mod** in r2modman / Gale.

### Option 2: Manual Installation / Vortex / Nexus Mods
1. Make sure `BepInExPack_Silksong` is installed in your Hollow Knight: Silksong game folder.
2. Download `BellhomeInventoryUI-<version>-manual.zip` and extract it directly into your game root folder (or install via Vortex) so that `BellhomeInventoryUI.dll` is placed at:
   `Hollow Knight Silksong/BepInEx/plugins/BellhomeInventoryUI/BellhomeInventoryUI.dll`

## Configuration
After launching the game once with the mod installed, edit `BepInEx/config/io.github.cheney1211.bellhomeinventoryui.cfg`:

| Section | Key | Default | Description |
| :--- | :--- | :--- | :--- |
| `Controls` | `ToggleCollectionBoard` | `F1` | Shortcut key to open the Collection View Board (use the game's Cancel key to close). |
| `Gameplay` | `RequireBellhomeUnlock` | `true` | Require unlocking Bellhome and opening the Collection View Board in Bellhome at least once before portable access is enabled. |
| `Gameplay` | `AllowRemoteMementoDeposit` | `true` | Automatically deposit newly acquired Mementos when opening the portable board. |
| `Gameplay` | `AlwaysShowAllSections` | `false` | Show all Bellhome collection sections even before unlocking their desk furnishings in Bellhome. |

---

# 钟居便携收集板 (BellhomeInventoryUI)

无需返回钟居（`Belltown_Room_Spare`），在任意场景（含坐椅子时）按快捷键即可打开原版钟居收集界面。

## 功能特性
- **随时随地打开**：解锁钟居并在钟居内首次打开收集界面后，在任意局内场景（含坐椅子时）按 `F1`（可配置）即可打开原版钟居收集板，按游戏原生「取消」键关闭。
- **随剧情同步解锁分区**：按原版剧情进度同步显示已解锁分区（物质库、古董、音筒、忆痕、水生虫），每次打开自动从最新存档数据刷新。
- **随身存入新忆痕**：携带新获得的忆痕打开收集板时，会自动触发原版存入演出并计入钟居陈列（可在配置中关闭）。
- **无感后台提取**：首次打开时静默提取原版收集板，不切换当前场景音乐、光照、镜头或存档位置。

## 安装方式
**前置依赖**：需先安装 [BepInExPack_Silksong](https://thunderstore.io/c/hollow-knight-silksong/p/silksong_modding/BepInExPack_Silksong/)（BepInEx 5）。

### 方式一：Mod 管理器（推荐：r2modman / Gale）
- 在管理器中直接从 Thunderstore 搜索安装；或
- 在 GitHub Releases 下载 `cheney1211-BellhomeInventoryUI-<版本号>.zip`，在管理器中选择「导入本地 Mod（Import local mod）」。

### 方式二：手动安装 / Vortex / Nexus Mods
1. 确认游戏根目录已安装 `BepInExPack_Silksong`。
2. 下载 `BellhomeInventoryUI-<版本号>-manual.zip`，直接解压到游戏根目录（或通过 Vortex 安装），确保最终路径为：
   `Hollow Knight Silksong\BepInEx\plugins\BellhomeInventoryUI\BellhomeInventoryUI.dll`
