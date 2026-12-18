# BellhomeInventoryUI

A Hollow Knight: Silksong BepInEx 5 mod that lets you open the Bellhome **Collection View Board** from anywhere using a configurable shortcut key, without traveling back to Bellhome (`Belltown_Room_Spare`).

## Features
- **Open Anywhere**: Press `F1` (configurable) in any gameplay scene—including while resting on a bench—to open the vanilla Bellhome Collection View Board.
- **Full Vanilla Sections**: Displays Materium, Relics, Psalm Cylinders, Mementos, and Reelbugs, always refreshed from your latest save data.
- **Remote Memento Deposit**: Newly acquired Mementos are automatically deposited with the vanilla unlock animation when opening the portable board (configurable).
- **Zero Side Effects**: Silently extracts the vanilla UI in the background without altering BGM, lighting, camera bounds, or save/respawn state.
- **Native Controls**: Supports keyboard and controller navigation/scrolling; press the game's Cancel button to close.

## Configuration
After launching the game once with the mod installed, edit `BepInEx/config/io.github.cheney1211.bellhomeinventoryui.cfg`:

| Section | Key | Default | Description |
| :--- | :--- | :--- | :--- |
| `Controls` | `ToggleCollectionBoard` | `F1` | Shortcut key to open the Collection View Board (use the game's Cancel key to close). |
| `Gameplay` | `AllowRemoteMementoDeposit` | `true` | Automatically deposit newly acquired Mementos when opening the portable board. |
| `Gameplay` | `AlwaysShowAllSections` | `false` | Show all Bellhome collection sections even before unlocking their desk furnishings in Bellhome. |

---

# 钟居便携收集板 (BellhomeInventoryUI)

无需返回钟居（`Belltown_Room_Spare`），在任意场景（含坐椅子时）按快捷键即可打开原版钟居收集界面。

## 功能特性
- **随时随地打开**：在任意局内场景按 `F1`（可配置）即可打开原版钟居收集板，按游戏原生「取消」键关闭。
- **完整原版分区**：同步显示物质库、古董、音筒、忆痕、水生虫全部分区，每次打开自动从最新存档数据刷新。
- **随身存入新忆痕**：携带新获得的忆痕打开收集板时，会自动触发原版存入演出并计入钟居陈列（可在配置中关闭）。
- **无感后台提取**：首次打开时静默提取原版收集板，不切换当前场景音乐、光照、镜头或存档位置。
