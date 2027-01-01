<div align="center">
  <img src="https://pan.samyyc.dev/s/VYmMXE" />
  <h2><strong>MoreFixes</strong></h2>
  <h3>用于替代CS2Fixes提供的修复功能</h3>
</div>

<p align="center">
  <img src="https://img.shields.io/badge/build-passing-brightgreen" alt="Build Status">
  <img src="https://img.shields.io/github/downloads/2oaJ/SwiftlyS2-MoreFixes/total" alt="Downloads">
  <img src="https://img.shields.io/github/stars/2oaJ/SwiftlyS2-MoreFixes?style=flat&logo=github" alt="Stars">
  <img src="https://img.shields.io/github/license/2oaJ/SwiftlyS2-MoreFixes" alt="License">
</p>

## 🌐 语言

- [English](README.md)

## 🎯 功能特性

- 实现了 [CS2Fixes Custom Mapping Features](https://github.com/Source2ZE/CS2Fixes/wiki/Custom-Mapping-Features) 的部分功能。
- GameData Patch 支持通过 ConVar 动态应用与撤销。

### 📊 功能对比表

| 功能分类                        | 功能名称                        | 状态 | 说明                                                            |
| ------------------------------- | ------------------------------- | :--: | --------------------------------------------------------------- |
| **GameData Patches**      | ServerMovementUnlock            |  ✅  |                                                                 |
|                                 | FixWaterFloorJump               |  ✅  |                                                                 |
| **Push Fix**              | TriggerPushFix                  |  ✅  |                                                                 |
| **trigger_gravity Fix**   | Precache Hook                   |  ✅  |                                                                 |
|                                 | GravityTouch Hook               |  ✅  |                                                                 |
|                                 | EndTouch Hook                   |  ✅  |                                                                 |
| **game_player_equip**     | Strip First Fix                 |  ✅  |                                                                 |
|                                 | TriggerForActivatedPlayer Fix   |  ✅  |                                                                 |
|                                 | TriggerForAllPlayer Fix         |  ✅  |                                                                 |
|                                 | Only Strip Same Weapon Type Fix |  ✅  |                                                                 |
| **KeyValue Input**        | IgniteLifetime Input            |  ❌  |                                                                 |
|                                 | AddScore                        |  ❌  | 不考虑移植                                                      |
|                                 | SetMessage                      |  ❌  | 不考虑移植                                                      |
|                                 | SetModel                        |  ❌  | 不考虑移植                                                      |
| **Entity Implementation** | game_ui                         |  ✅  | 需要测试                                                        |
|                                 | TeleportBorkenFix               |  ✅  | 修复 AG2 后玩家被 Teleport 后模型异常和视角显示异常的问题       |
|                                 | point_viewcontrol               |  ✅  |                                                                 |
|                                 | BeamFix                         |  ✅  | 修复未父级化 beam/laser 实体生成时进入无限循环的问题             |
| **Filtering**             | Steam ID Filtering              |  ✅  |                                                                 |
| **Network Message Fix**   | BlockParticleMsgsFix            |  ✅  | 拦截 `CUserMsg_ParticleManager` 以缓解客户端卡顿/闪退，实验性 |
| **Physics Sim Fix**       | ShufflePlayerPhysicsSimFix      |  ✅  | 模拟 CSGO 风格的随机实体碰撞                                    |
| **subtick service**       | subtick movement disable        |  ✅  |                                                                 |
|                                 | subtick shooting disable        |  ✅  |                                                                 |
| **Optional Gameplay Fixes** | SocialMuteClearFix              |  ✅  | 清除社交禁言标志，默认关闭                                      |
| **Performance Fixes**       | FieldPathCacheFix               |  ✅  | 原生无锁双缓存（`FieldPathLookup` / `FieldPathFindOrAdd`），仅 Windows |
|                             | SteamBanRefreshFix              |  ✅  | 内联跳过 `CheckSteamBan` 定期同步阻塞（Windows `jg→jmp` / Linux `jle→6×NOP`） |

- KeyValueFix 请使用专为 SwiftlyS2 移植的 [CS2-CustomIO-For-SW2](https://github.com/himenekocn/CS2-CustomIO-For-SW2)。

## ⚙️ ConVars

| ConVar                                     | 描述                                                                    | 默认值    | 权限               |
| ------------------------------------------ | ----------------------------------------------------------------------- | --------- | ------------------ |
| `sw_patch_server_movement_unlock_enable` | 启用 `ServerMovementUnlock` GameData 补丁（关闭会撤销已应用的补丁）   | `true`  | SERVER_CAN_EXECUTE |
| `sw_patch_fix_water_floor_jump_enable`   | 启用 `FixWaterFloorJump` GameData 补丁（关闭会撤销已应用的补丁）      | `true`  | SERVER_CAN_EXECUTE |
| `sw_gravity_touch_fix_enable`            | 启用 `trigger_gravity` 重力触发修复                                     | `true`  | SERVER_CAN_EXECUTE |
| `cs2f_use_old_push`                      | 是否使用 CSGO 风格的旧推动机制（换图自动重置为 `false`）                | `false` | SERVER_CAN_EXECUTE |
| `sw_gameuifix_enable`                    | 启用 `game_ui` 代理实体修复                                           | `false` | SERVER_CAN_EXECUTE |
| `sw_pointviewcontrolfix_enable`          | 启用 `point_viewcontrol` 代理实体修复                                 | `true`  | SERVER_CAN_EXECUTE |
| `sw_block_particle_msgs_enable`          | 拦截 `CUserMsg_ParticleManager` 消息以缓解客户端卡顿/闪退，实验性功能 | `false` | SERVER_CAN_EXECUTE |
| `sw_beam_fix_enable`                    | 启用未父级化 beam/laser 无限循环修复                                  | `true`  | SERVER_CAN_EXECUTE |
| `sw_teleport_borken_fix_enable`          | 启用玩家 Teleport 角度修复                                              | `true`  | SERVER_CAN_EXECUTE |
| `sw_shuffle_player_physics_sim`          | 启用模拟 CSGO 风格的随机实体碰撞                                        | `false` | SERVER_CAN_EXECUTE |
| `sw_disable_subtick_movement`            | 禁用Subtick移动                                                         | `false` | SERVER_CAN_EXECUTE |
| `sw_disable_subtick_shooting`            | 禁用Subtick射击                                                         | `false` | SERVER_CAN_EXECUTE |
| `sw_map_steamids_enable`                 | 启用 steamid 过滤（兼容别名 `cs2f_map_steamids_enable`）                | `true`  | SERVER_CAN_EXECUTE |
| `sw_mathcounterfix_enable`               | 启用 math_counter 浮点传值修复                                           | `true`  | SERVER_CAN_EXECUTE |
| `sw_clear_social_mute_enable`            | 启用社交禁言标志清除                                                    | `false` | SERVER_CAN_EXECUTE |
| `sw_fieldpath_cache_enable`              | 启用原生无锁 `FieldPathLookup` / `FieldPathFindOrAdd` 缓存（仅 Windows）| `true`  | SERVER_CAN_EXECUTE |
| `sw_patch_skip_steam_ban_refresh_enable` | 跳过 `CheckSteamBan` 定期同步刷新 `steamclient` 阻塞（Windows/Linux）   | `true`  | SERVER_CAN_EXECUTE |

## 🛡️ 要求

- **SwiftlyS2**：[SwiftlyS2](https://github.com/swiftly-solution/swiftlys2)（建议 `v1.6.1` 或更高版本，对应 `.NET 10` x64 运行时）
- **服务端平台**：CS2 专用服务器（Windows x64 / Linux x64）
  - `FieldPathCacheFix` 依赖原生库 `resources/native/zed_fixes_native.dll`，仅支持 Windows x64。
  - `SteamBanRefreshFix` 及其他修复支持 Windows / Linux。
- **从源码构建（可选）**：[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)（`x64`）；Windows 下自动编译原生库需要 CMake 与支持 C++23 的 MSVC 工具链（如需跳过原生构建，可传入 `-p:SkipNativeBuild=true`）。

## 🔧 安装

1. 从 [Releases](https://github.com/2oaJ/SwiftlyS2-MoreFixes/releases) 下载最新发行版压缩包；或从源码执行 `dotnet build ZombiEden.CS2.SwiftlyS2.Fixes.csproj -c Release`，在 `bin/Release/net10.0/` 获取构建产物。
2. 将产物解压或复制到 `game/csgo/addons/swiftlys2/plugins/ZombiEden.CS2.SwiftlyS2.Fixes/`，确保完整保留 `resources/` 目录。
3. 最终目录结构应如下：

```text
game/csgo/addons/swiftlys2/plugins/ZombiEden.CS2.SwiftlyS2.Fixes/
├── ZombiEden.CS2.SwiftlyS2.Fixes.dll
├── ZombiEden.CS2.SwiftlyS2.Fixes.deps.json
└── resources/
    ├── gamedata/
    │   ├── offsets.jsonc
    │   ├── patches.jsonc
    │   └── signatures.jsonc
    └── native/
        └── zed_fixes_native.dll   # 仅 Windows 需要（FieldPathCacheFix）
```

4. 启动或重启服务器加载插件；热更新替换文件后，也可在服务端控制台执行 `sw plugins reload ZombiEden.CS2.SwiftlyS2.Fixes` 重新加载。
5. 使用 `sw plugins list` 确认插件处于已加载状态。

## ✅ 稳定性验证

在 **40+ 人的服务器** 上进行了充分测试。

### 测试地图：

- workshopid:3473359782(mg_kirbys_brawl)
- workshopid:3469210194(mg_16_battles)
- workshopid:3293887607(mg_dobaba_t)
- workshopid:3327928867(mg_fiery_t)

## 🙏 致谢

感谢以下项目的启发和参考：

- [CS2Fixes](https://github.com/Source2ZE/CS2Fixes) - 参考了其代码实现和 [Custom Mapping Features](https://github.com/Source2ZE/CS2Fixes/wiki/Custom-Mapping-Features) 的功能设计
- [SwiftlyS2](https://github.com/swiftly-solution/swiftlys2) - 插件框架和开发工具

## 👥 作者

- **ZombiEden Team**
- **DEEP4R**
- 网站：https://zombieden.cn
