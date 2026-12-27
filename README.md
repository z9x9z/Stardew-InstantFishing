# 自动钓鱼（InstantFishing）

一个用于《星露谷物语》1.6+ 的 SMAPI Mod：**只需抛竿一次**，之后自动咬钩、瞬间完美钓鱼并跳过钓鱼小游戏；上鱼后鱼漂自动回到最初落水的位置继续下一轮，连续钓鱼不被打断。

上鱼结果通过不暂停游戏的 HUD 提示显示，让你知道钓到了什么，同时不会打断连续钓鱼。

## 功能特性

- **一次抛竿，自动连钓**：抛竿落水后自动循环，不再需要反复抛竿与操作小游戏。
- **瞬间咬钩**：默认跳过等待鱼咬钩的时间（可关闭，恢复原版随机等待）。
- **瞬间完美结算**：跳过钓鱼小游戏，按原版规则以完美收竿结算；完美钓鱼的品质提升与原版一致（银星 → 金星，金星 / 铱星 → 铱星）。基础品质仍由钓鱼等级、离岸距离、鱼饵与优质浮标等原版因素决定。
- **自动回到原位置继续**：上鱼后鱼漂回到最初落水的格子自动继续抛投。
- **上鱼提示**：左下角 HUD 显示鱼的图标、名称、尺寸、品质，以及「新图鉴 / 新纪录」标记；多条一起上钩时显示数量。提示来自不暂停游戏的 HUD 队列，不打断钓鱼动作。
- **随时停止**：移动（方向键 / 手柄摇杆）、打开菜单、切换工具时自动停止；体力不足或背包已满时也会停止。
- **GMCM 配置菜单**：安装 Generic Mod Config Menu 后可在游戏内直接调整设置。

## 保留的原版规则

- 保留原版鱼种、大小、品质、经验、图鉴、任务、鱼饵与鱼钩消耗、体力消耗。
- 垃圾、海藻、鱼塘产物也会立即结算；鱼塘产物的原版结算规则同样保留。

## 已知限制

- **不会自动结算宝箱**：钓到宝箱时会跳过开箱流程（不弹出宝箱窗口）。
- **仅单人游戏生效**：多人游戏自动保持原版钓鱼流程，避免与主机 / 其他玩家不同步。

## 更新日志

### v1.0.1

- 修复自动钓鱼漏掉原版「完美钓鱼」品质提升的问题：此前直接结算绕过了 `FishingRod.doPullFishFromWater` 中的品质升级逻辑，导致完美收竿时银星/金星鱼没有提升为金星/铱星。现按原版规则补上（银星 → 金星，金星 / 铱星 → 铱星，普通品质保持普通），经验值仍按原版以提升前品质计算。

## 环境要求

- Stardew Valley 1.6 及以上
- [SMAPI](https://smapi.io/) 4.0.0 及以上
- [Generic Mod Config Menu](https://www.nexusmods.com/stardewvalley/mods/5098)（可选，用于游戏内配置界面）

## 安装

1. 安装 SMAPI（以及可选的 Generic Mod Config Menu）。
2. 直接下载仓库根目录的 [`InstantFishing-v1.0.1.zip`](InstantFishing-v1.0.1.zip)，或从 [Releases](../../releases) 下载最新版本的 `InstantFishing-vX.Y.Z.zip`。
3. 解压后把 `InstantFishing` 文件夹放入 `Stardew Valley/Mods/`（仓库根目录本身也包含可直接加载的 `InstantFishing.dll` 和 `manifest.json`）。
4. 通过 SMAPI 启动游戏。

## 使用

抛竿入水后自动开始循环；想停止时移动角色、打开菜单或切换工具即可。

安装 Generic Mod Config Menu 后，可在 **选项 → 通用 Mod 配置菜单 → 自动钓鱼** 中调整：

| 设置项 | 说明 | 默认值 |
| --- | --- | --- |
| 启用自动钓鱼 | 总开关 | 开启 |
| 立即咬钩 | 抛竿后立即进入咬钩状态，不等待随机时间 | 开启 |
| 上鱼后自动继续 | 关闭后每次只自动钓一条 | 开启 |
| 显示上鱼提示 | 上鱼时在左下角显示鱼名、尺寸与品质 | 开启 |

## 配置文件

首次启动会在 Mod 文件夹生成 `config.json`：

```json
{
  "Enabled": true,
  "InstantBite": true,
  "AutoRecast": true,
  "ShowCatchNotification": true
}
```

## 实现说明

- 通过 Harmony 拦截 `FishingRod.tickUpdate` / `FishingRod.doPullFishFromWater` 等钓鱼流程，在咬钩瞬间按原版规则直接结算整条鱼；
- 使用 `TemporaryAnimatedSprite.endFunction` 在过渡动画结束后将鱼漂恢复到原落水点并继续下一轮；
- 上鱼提示通过 `Game1.addHUDMessage` 的 HUD 队列显示，不暂停游戏。

## 从源码编译

```bash
dotnet build -c Release
```

需要 .NET 6+ SDK 与 `Pathoschild.Stardew.ModBuildConfig`；ModBuildConfig 会自动查找本机游戏目录，也可使用 `-p:GamePath="..."` 指定。

## 许可

[MIT](LICENSE)
