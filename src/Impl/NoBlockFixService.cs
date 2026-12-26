using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Convars;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.GameEventDefinitions;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.SchemaDefinitions;
using ZombiEden.CS2.SwiftlyS2.Fixes.Interface;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl
{
    /// <summary>
    /// 玩家无碰撞（NoBlock）与复活速度清零修复服务：
    /// 1. 复刻 ZED-CS2Fixes `cs2f_noblock_enable`：玩家出生及切队（感染）后下一帧将活体 Pawn 设为 COLLISION_GROUP_DEBRIS，
    ///    同步更新 CollisionAttribute 并调用 CollisionRulesChanged()，保证 CT-CT、T-T、CT-T 彼此完全无碰撞；
    /// 2. 复刻 ZED-CS2Fixes `player_spawn` 下一帧清零 `m_vecAbsVelocity`，修复 CS2 复活继承异常速度（Anubis airlines）问题。
    /// 参考: ZED-CS2Fixes/src/events.cpp (cs2f_noblock_enable, GAME_EVENT_F(player_spawn))
    /// </summary>
    public sealed class NoBlockFixService(
        ISwiftlyCore core,
        ILogger<NoBlockFixService> logger) : INoBlockFixService
    {
        private const string NoBlockConVarName = "cs2f_noblock_enable";
        private const string SpawnVelResetConVarName = "sw_spawn_velocity_reset_enable";

        public string ServiceName => "NoBlockFix";

        private IConVar<bool>? _noblockConVar;
        private IConVar<bool>? _spawnVelResetConVar;

        private bool _noblockEnabled;
        private bool _spawnVelResetEnabled = true;
        private bool _installed;

        private Guid _eventPlayerSpawn;
        private Guid _eventPlayerTeam;

        public void Install()
        {
            if (_installed)
            {
                logger.LogWarning("{ServiceName} 已安装，跳过重复安装。", ServiceName);
                return;
            }

            try
            {
                _noblockConVar = core.ConVar.CreateOrFind(
                    NoBlockConVarName,
                    "启用玩家全员无碰撞（NoBlock，将活体玩家设为 COLLISION_GROUP_DEBRIS）",
                    false,
                    ConvarFlags.SERVER_CAN_EXECUTE);

                _spawnVelResetConVar = core.ConVar.CreateOrFind(
                    SpawnVelResetConVarName,
                    "玩家复活下一帧清零 AbsVelocity，防止 CS2 复活继承异常速度",
                    true,
                    ConvarFlags.SERVER_CAN_EXECUTE);

                _noblockEnabled = _noblockConVar.Value;
                _spawnVelResetEnabled = _spawnVelResetConVar.Value;

                core.Event.OnConVarValueChanged += OnConVarValueChanged;
                _eventPlayerSpawn = core.GameEvent.HookPost<EventPlayerSpawn>(OnPlayerSpawnPost);
                _eventPlayerTeam = core.GameEvent.HookPost<EventPlayerTeam>(OnPlayerTeamPost);

                if (_noblockEnabled)
                {
                    ApplyNoBlockToAllAlivePlayers(true);
                }

                _installed = true;
                logger.LogInformation(
                    "{ServiceName} 安装完成（NoBlock={NoBlock}, SpawnVelReset={SpawnVelReset}）",
                    ServiceName,
                    _noblockEnabled,
                    _spawnVelResetEnabled);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "安装 {ServiceName} 失败。", ServiceName);
                Uninstall();
                throw;
            }
        }

        public void Uninstall()
        {
            try
            {
                core.Event.OnConVarValueChanged -= OnConVarValueChanged;

                if (_eventPlayerSpawn != Guid.Empty)
                {
                    core.GameEvent.Unhook(_eventPlayerSpawn);
                    _eventPlayerSpawn = Guid.Empty;
                }

                if (_eventPlayerTeam != Guid.Empty)
                {
                    core.GameEvent.Unhook(_eventPlayerTeam);
                    _eventPlayerTeam = Guid.Empty;
                }

                if (!_installed)
                {
                    return;
                }

                _installed = false;
                logger.LogInformation("{ServiceName} 已卸载。", ServiceName);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "卸载 {ServiceName} 失败。", ServiceName);
            }
        }

        private void OnConVarValueChanged(IOnConVarValueChanged @event)
        {
            if (@event.ConVarName == NoBlockConVarName)
            {
                if (!Extensions.TryParseConVarBool(@event.NewValue, out var newValue))
                {
                    logger.LogWarning("{ServiceName} 收到无法解析的 ConVar 值 ({ConVar}): {Value}", ServiceName, @event.ConVarName, @event.NewValue);
                    return;
                }

                if (_noblockEnabled == newValue)
                {
                    return;
                }

                _noblockEnabled = newValue;
                ApplyNoBlockToAllAlivePlayers(_noblockEnabled);
                logger.LogInformation("{ServiceName} {ConVar} 切换为 {Value}", ServiceName, NoBlockConVarName, _noblockEnabled);
            }
            else if (@event.ConVarName == SpawnVelResetConVarName)
            {
                if (!Extensions.TryParseConVarBool(@event.NewValue, out var newValue))
                {
                    logger.LogWarning("{ServiceName} 收到无法解析的 ConVar 值 ({ConVar}): {Value}", ServiceName, @event.ConVarName, @event.NewValue);
                    return;
                }

                _spawnVelResetEnabled = newValue;
            }
        }

        private HookResult OnPlayerSpawnPost(EventPlayerSpawn @event)
        {
            if (!_installed || (!_noblockEnabled && !_spawnVelResetEnabled))
            {
                return HookResult.Continue;
            }

            var controller = @event.UserIdController;
            var identity = controller?.Entity;
            if (identity is null)
            {
                return HookResult.Continue;
            }

            var hController = new CHandle<CCSPlayerController>(identity.EntityHandle.Raw);
            core.Scheduler.NextTick(() =>
            {
                if (!_installed)
                {
                    return;
                }

                var ctrl = hController.Value;
                if (ctrl is null || !ctrl.IsValid)
                {
                    return;
                }

                var pawn = ctrl.PlayerPawn.Value;
                if (!pawn.Valid() || !pawn.IsPlayerAlive())
                {
                    return;
                }

                if (_spawnVelResetEnabled)
                {
                    pawn.AbsVelocity = Vector.Zero;
                }

                if (_noblockEnabled)
                {
                    SetPawnCollisionGroup(pawn, CollisionGroup.Debris);
                }
            });

            return HookResult.Continue;
        }

        private HookResult OnPlayerTeamPost(EventPlayerTeam @event)
        {
            if (!_installed || !_noblockEnabled)
            {
                return HookResult.Continue;
            }

            var controller = @event.UserIdController;
            var identity = controller?.Entity;
            if (identity is null)
            {
                return HookResult.Continue;
            }

            var hController = new CHandle<CCSPlayerController>(identity.EntityHandle.Raw);
            core.Scheduler.NextTick(() =>
            {
                if (!_installed || !_noblockEnabled)
                {
                    return;
                }

                var ctrl = hController.Value;
                if (ctrl is null || !ctrl.IsValid)
                {
                    return;
                }

                var pawn = ctrl.PlayerPawn.Value;
                if (!pawn.Valid() || !pawn.IsPlayerAlive())
                {
                    return;
                }

                // 仅纠正被引擎重置为默认 Player（或属性未同步）的碰撞组，避免覆盖 Dance 的 Dissolving
                var col = pawn.Collision;
                if (col is not null && (col.CollisionGroup == (byte)CollisionGroup.Player
                    || (col.CollisionGroup == (byte)CollisionGroup.Debris && col.CollisionAttribute.CollisionGroup != (byte)CollisionGroup.Debris)))
                {
                    SetPawnCollisionGroup(pawn, CollisionGroup.Debris);
                }
            });

            return HookResult.Continue;
        }

        private void ApplyNoBlockToAllAlivePlayers(bool enable)
        {
            foreach (var player in core.PlayerManager.GetAllValidPlayers())
            {
                var pawn = player.PlayerPawn;
                if (!pawn.Valid() || !pawn.IsPlayerAlive())
                {
                    continue;
                }

                var col = pawn.Collision;
                if (col is null)
                {
                    continue;
                }

                if (enable)
                {
                    if (col.CollisionGroup == (byte)CollisionGroup.Player
                        || (col.CollisionGroup == (byte)CollisionGroup.Debris && col.CollisionAttribute.CollisionGroup != (byte)CollisionGroup.Debris))
                    {
                        SetPawnCollisionGroup(pawn, CollisionGroup.Debris);
                    }
                }
                else
                {
                    if (col.CollisionGroup == (byte)CollisionGroup.Debris)
                    {
                        SetPawnCollisionGroup(pawn, CollisionGroup.Player);
                    }
                }
            }
        }

        private static void SetPawnCollisionGroup(CCSPlayerPawn pawn, CollisionGroup group)
        {
            var col = pawn.Collision;
            if (col is null)
            {
                return;
            }

            var rawGroup = (byte)group;
            if (col.CollisionGroup == rawGroup && col.CollisionAttribute.CollisionGroup == rawGroup)
            {
                return;
            }

            col.CollisionGroup = rawGroup;
            col.CollisionGroupUpdated();
            col.CollisionAttribute.CollisionGroup = rawGroup;
            col.CollisionAttribute.CollisionGroupUpdated();
            pawn.CollisionRulesChanged();
        }
    }
}
