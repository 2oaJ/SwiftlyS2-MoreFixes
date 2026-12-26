using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Convars;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.Memory;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.SchemaDefinitions;
using System.Collections.Concurrent;
using ZombiEden.CS2.SwiftlyS2.Fixes.Interface;
using static ZombiEden.CS2.SwiftlyS2.Fixes.Extensions;
using static ZombiEden.CS2.SwiftlyS2.Fixes.Sdk.GameTypes;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl
{
    /// <summary>
    /// 重力触发修复
    /// 参考 CS2Fixes: CTriggerGravityHandler
    /// </summary>
    public class GravityTouchFixService(
        ISwiftlyCore core,
        ILogger<IGravityTouchFixService> logger) : IGravityTouchFixService
    {
        private delegate void CTriggerGravity_GravityTouchDelegate(nint pEntity, nint pOther);
        private unsafe delegate void CTriggerGravity_PrecacheDelegate(nint pEntity, CEntityPrecacheContext* pContext);
        private delegate void CTriggerGravity_EndTouchDelegate(nint pEntity, nint pOther);
        private delegate void CBaseEntity_SetGravityScaleDelegate(nint pEntity, float flGravityScale);

        private const string EnableConVarName = "sw_gravity_touch_fix_enable";
        private const uint ENTITY_MURMURHASH_SEED = 0x97984357;
        private const uint ENTITY_UNIQUE_INVALID = ~0u;
        private const float DEFAULT_GRAVITY_SCALE = 1.0f;

        public string ServiceName => "GravityTouchFix";

        private IConVar<bool>? _enableConVar;
        private bool _enabled = true;

        private Guid? _gravityTouchHookId;
        private Guid? _precacheHookId;
        private Guid? _endTouchHookId;

        private IUnmanagedFunction<CTriggerGravity_GravityTouchDelegate>? _gravityTouchHook;
        private IUnmanagedFunction<CTriggerGravity_PrecacheDelegate>? _precacheHook;
        private IUnmanagedFunction<CTriggerGravity_EndTouchDelegate>? _endTouchHook;
        private IUnmanagedFunction<CBaseEntity_SetGravityScaleDelegate>? _setGravityScaleFunc;

        // 存储实体 Hash -> 重力值映射（对应 C++ 的 s_gravityMap）
        private readonly ConcurrentDictionary<uint, float> _gravityMap = new();

        // 记录玩家当前处于的重叠重力区栈，避免离开单个区域时误重置仍在接触的其他重力区
        private readonly Dictionary<uint, List<(uint TriggerHandle, float Gravity)>> _playerGravityStacks = new();

        #region Install/Uninstall

        public void Install()
        {
            try
            {
                _enableConVar = core.ConVar.CreateOrFind(
                    EnableConVarName,
                    "启用 trigger_gravity 重力触发修复",
                    true,
                    ConvarFlags.SERVER_CAN_EXECUTE);
                _enabled = _enableConVar.Value;

                InitializeSetGravityScaleFunction();
                InstallGravityTouchHook();
                InstallPrecacheHook();
                InstallEndTouchHook();

                core.Event.OnConVarValueChanged += OnConVarValueChanged;
                core.Event.OnMapLoad += OnMapLoad;
                core.Event.OnMapUnload += OnMapUnload;

                logger.LogInformation("{ServiceName} installed successfully (Enabled={Enabled})", ServiceName, _enabled);
            }
            catch (Exception ex)
            {
                logger.LogError($"Failed to install {ServiceName}: {ex.Message}");
                throw;
            }
        }

        public void Uninstall()
        {
            if (_gravityTouchHookId.HasValue && _gravityTouchHook != null)
            {
                _gravityTouchHook.RemoveHook(_gravityTouchHookId.Value);
            }

            if (_precacheHookId.HasValue && _precacheHook != null)
            {
                _precacheHook.RemoveHook(_precacheHookId.Value);
            }

            if (_endTouchHookId.HasValue && _endTouchHook != null)
            {
                _endTouchHook.RemoveHook(_endTouchHookId.Value);
            }

            _gravityTouchHookId = null;
            _precacheHookId = null;
            _endTouchHookId = null;
            _gravityTouchHook = null;
            _precacheHook = null;
            _endTouchHook = null;
            _setGravityScaleFunc = null;

            core.Event.OnConVarValueChanged -= OnConVarValueChanged;
            core.Event.OnMapLoad -= OnMapLoad;
            core.Event.OnMapUnload -= OnMapUnload;

            _gravityMap.Clear();
            _playerGravityStacks.Clear();

            logger.LogInformation($"{ServiceName} uninstalled");
        }

        #endregion

        #region Hook Installation

        private void InitializeSetGravityScaleFunction()
        {
            try
            {
                var signature = core.GameData.GetSignature("CBaseEntity::SetGravityScale");
                _setGravityScaleFunc = core.Memory.GetUnmanagedFunctionByAddress<CBaseEntity_SetGravityScaleDelegate>(signature);

                if (_setGravityScaleFunc == null)
                {
                    logger.LogWarning("SetGravityScale function not found");
                }
            }
            catch (Exception ex)
            {
                logger.LogError($"Failed to initialize SetGravityScale: {ex.Message}");
            }
        }

        private void InstallGravityTouchHook()
        {
            var signature = core.GameData.GetSignature("CTriggerGravity::GravityTouch");
            _gravityTouchHook = core.Memory.GetUnmanagedFunctionByAddress<CTriggerGravity_GravityTouchDelegate>(signature);

            if (_gravityTouchHook == null)
            {
                throw new Exception("Failed to find CTriggerGravity::GravityTouch signature");
            }

            _gravityTouchHookId = _gravityTouchHook.AddHook(original =>
            {
                return (nint pEntity, nint pOther) =>
                {
                    if (HandleGravityTouching(pEntity, pOther))
                    {
                        return;
                    }
                    original()(pEntity, pOther);
                };
            });

            logger.LogDebug("GravityTouch hook installed");
        }

        private unsafe void InstallPrecacheHook()
        {
            try
            {
                // 获取 CTriggerGravity 虚表
                var vtable = core.Memory.GetVTableAddress("server", "CTriggerGravity");
                if (!vtable.HasValue)
                {
                    logger.LogWarning("Failed to find CTriggerGravity vtable, Precache hook skipped");
                    return;
                }

                // 获取 Precache 偏移
                var offset = core.GameData.GetOffset("CBaseEntity::Precache");
                if (offset == -1)
                {
                    logger.LogWarning("Failed to find CBaseEntity::Precache offset");
                    return;
                }

                // 通过虚表+偏移创建 Hook
                _precacheHook = core.Memory.GetUnmanagedFunctionByVTable<CTriggerGravity_PrecacheDelegate>(vtable.Value, offset);

                if (_precacheHook == null)
                {
                    logger.LogWarning("Failed to create Precache hook function");
                    return;
                }

                _precacheHookId = _precacheHook.AddHook(original =>
                {
                    return (pEntity, pContext) =>
                    {
                        original()(pEntity, pContext);
                        OnPrecache(pContext->m_pKeyValues);
                    };
                });

                logger.LogDebug("Precache hook installed (VTable)");
            }
            catch (Exception ex)
            {
                logger.LogWarning($"Precache hook installation failed (non-critical): {ex.Message}");
            }
        }

        private void InstallEndTouchHook()
        {
            try
            {
                // 获取 CTriggerGravity 虚表
                var vtable = core.Memory.GetVTableAddress("server", "CTriggerGravity");
                if (!vtable.HasValue)
                {
                    logger.LogWarning("Failed to find CTriggerGravity vtable, EndTouch hook skipped");
                    return;
                }

                // 获取 EndTouch 偏移
                var offset = core.GameData.GetOffset("CBaseEntity::EndTouch");
                if (offset == -1)
                {
                    logger.LogWarning("Failed to find CBaseEntity::EndTouch offset");
                    return;
                }

                // 通过虚表+偏移创建 Hook
                _endTouchHook = core.Memory.GetUnmanagedFunctionByVTable<CTriggerGravity_EndTouchDelegate>(vtable.Value, offset);

                if (_endTouchHook == null)
                {
                    logger.LogWarning("Failed to create EndTouch hook function");
                    return;
                }

                _endTouchHookId = _endTouchHook.AddHook(original =>
                {
                    return (nint pEntity, nint pOther) =>
                    {
                        original()(pEntity, pOther);
                        OnEndTouch(pEntity, pOther);
                    };
                });

                logger.LogDebug("EndTouch hook installed (VTable)");
            }
            catch (Exception ex)
            {
                logger.LogWarning($"EndTouch hook installation failed (non-critical): {ex.Message}");
            }
        }

        #endregion

        #region Hook Callbacks

        private void OnConVarValueChanged(IOnConVarValueChanged @event)
        {
            if (_enableConVar is null || @event.ConVarName != _enableConVar.Name)
            {
                return;
            }

            if (!TryParseConVarBool(@event.NewValue, out var newValue))
            {
                logger.LogWarning("{ServiceName} 收到无法解析的 ConVar 值: {Value}", ServiceName, @event.NewValue);
                return;
            }

            if (_enabled == newValue)
            {
                return;
            }

            _enabled = newValue;
            if (!_enabled)
            {
                _playerGravityStacks.Clear();
            }

            logger.LogInformation("{ServiceName} 开关切换为 {Enabled}", ServiceName, _enabled);
        }

        private void OnMapLoad(IOnMapLoadEvent @event)
        {
            _gravityMap.Clear();
            _playerGravityStacks.Clear();
        }

        private void OnMapUnload(IOnMapUnloadEvent @event)
        {
            _gravityMap.Clear();
            _playerGravityStacks.Clear();
        }

        /// <summary>
        /// Hook_CTriggerGravityPrecache
        /// </summary>
        private void OnPrecache(nint pEntityKV)
        {
            var hammerUniqueId = NativeCEntityKeyValues__GetString(pEntityKV, "hammerUniqueId");
            if (string.IsNullOrEmpty(hammerUniqueId))
            {
                return;
            }

            var classname = NativeCEntityKeyValues__GetString(pEntityKV, "classname");
            if (string.IsNullOrEmpty(classname) || !classname.Equals("trigger_gravity"))
            {
                return;
            }

            var hEntity = MurmurHash2.HashStringLowercase(hammerUniqueId, ENTITY_MURMURHASH_SEED);
            var flGravity = NativeCEntityKeyValues__GetFloat(pEntityKV, "gravity");
            _gravityMap[hEntity] = flGravity;
        }

        /// <summary>
        /// CTriggerGravityHandler::GravityTouching
        /// </summary>
        private bool HandleGravityTouching(nint pEntity, nint pOther)
        {
            if (!_enabled)
            {
                return false;
            }

            try
            {
                var entity = core.Memory.ToSchemaClass<CBaseEntity>(pEntity);
                var other = core.Memory.ToSchemaClass<CBaseEntity>(pOther);
                if (entity is null || !entity.IsValid || other is null || !other.IsValid)
                    return false;

                var entityId = GetEntityUnique(entity);
                if (entityId == ENTITY_UNIQUE_INVALID)
                    return false;

                if (!_gravityMap.TryGetValue(entityId, out var gravity))
                    return false;

                if (other.DesignerName != "player")
                    return false;
                var pawn = other.As<CCSPlayerPawn>();
                if (!pawn.Valid() || !pawn.IsPlayerAlive())
                    return false;

                var pawnHandle = pawn.Entity?.EntityHandle.Raw ?? 0u;
                var triggerHandle = entity.Entity?.EntityHandle.Raw ?? 0u;
                if (pawnHandle != 0u && triggerHandle != 0u)
                {
                    PushOrUpdatePlayerGravity(pawnHandle, triggerHandle, gravity);
                }

                SetGravityScale(pawn, gravity);

                logger.LogTrace($"Applied gravity {gravity} to pawn");
                return true;
            }
            catch (Exception ex)
            {
                logger.LogError($"Error in HandleGravityTouching: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// CTriggerGravityHandler::OnEndTouch
        /// </summary>
        private void OnEndTouch(nint pEntity, nint pOther)
        {
            if (!_enabled)
            {
                return;
            }

            try
            {
                var trigger = core.Memory.ToSchemaClass<CBaseEntity>(pEntity);
                var other = core.Memory.ToSchemaClass<CBaseEntity>(pOther);
                if (trigger is null || !trigger.IsValid || other is null || !other.IsValid)
                    return;

                // 只处理玩家
                if (other.DesignerName != "player" || trigger.DesignerName != "trigger_gravity")
                    return;
                var pawn = other.As<CCSPlayerPawn>();
                if (!pawn.Valid() || !pawn.IsPlayerAlive())
                    return;

                var targetGravity = DEFAULT_GRAVITY_SCALE;
                var pawnHandle = pawn.Entity?.EntityHandle.Raw ?? 0u;
                var triggerHandle = trigger.Entity?.EntityHandle.Raw ?? 0u;
                if (pawnHandle != 0u && triggerHandle != 0u)
                {
                    targetGravity = PopPlayerGravity(pawnHandle, triggerHandle);
                }

                // 若仍处于其他重叠重力区则恢复对应重力，否则恢复默认重力
                SetGravityScale(pawn, targetGravity);

                logger.LogTrace("Restored gravity {Gravity} on EndTouch", targetGravity);
            }
            catch (Exception ex)
            {
                logger.LogError($"Error in OnEndTouch: {ex.Message}");
            }
        }

        private void PushOrUpdatePlayerGravity(uint pawnHandle, uint triggerHandle, float gravity)
        {
            if (!_playerGravityStacks.TryGetValue(pawnHandle, out var stack))
            {
                stack = new List<(uint, float)>(2);
                _playerGravityStacks[pawnHandle] = stack;
            }

            for (int i = stack.Count - 1; i >= 0; i--)
            {
                if (stack[i].TriggerHandle == triggerHandle)
                {
                    stack.RemoveAt(i);
                    break;
                }
            }

            stack.Add((triggerHandle, gravity));
        }

        private float PopPlayerGravity(uint pawnHandle, uint triggerHandle)
        {
            if (!_playerGravityStacks.TryGetValue(pawnHandle, out var stack))
            {
                return DEFAULT_GRAVITY_SCALE;
            }

            for (int i = stack.Count - 1; i >= 0; i--)
            {
                var item = stack[i];
                var hTrigger = new CHandle<CBaseEntity>(item.TriggerHandle);
                if (item.TriggerHandle == triggerHandle || !hTrigger.IsValid || hTrigger.Value is null)
                {
                    stack.RemoveAt(i);
                }
            }

            if (stack.Count == 0)
            {
                _playerGravityStacks.Remove(pawnHandle);
                return DEFAULT_GRAVITY_SCALE;
            }

            return stack[^1].Gravity;
        }

        #endregion

        #region Helper Methods

        private void SetGravityScale(CBaseEntity pEntity, float flGravityScale)
        {
            try
            {
                if (_setGravityScaleFunc == null || pEntity == null || !pEntity.IsValid)
                    return;
                pEntity.GravityScale = flGravityScale;
                pEntity.GravityScaleUpdated();
                pEntity.ActualGravityScale = flGravityScale;
                _setGravityScaleFunc.Call(pEntity.Address, flGravityScale);
            }
            catch (Exception ex)
            {
                logger.LogError($"Error in SetGravityScale: {ex.Message}");
            }
        }

        private uint GetEntityUnique(CBaseEntity entity)
        {
            try
            {
                string uniqueHammerID = entity.UniqueHammerID;
                if (string.IsNullOrEmpty(uniqueHammerID))
                    return ENTITY_UNIQUE_INVALID;

                return MurmurHash2.HashStringLowercase(uniqueHammerID, ENTITY_MURMURHASH_SEED);
            }
            catch (Exception ex)
            {
                logger.LogError($"Error in GetEntityUnique: {ex.Message}");
                return ENTITY_UNIQUE_INVALID;
            }
        }

        #endregion

        #region Public API

        public void SetEntityGravity(uint entityId, float gravity)
        {
            _gravityMap[entityId] = gravity;
            logger.LogInformation($"Manually set gravity {gravity} for entity ID 0x{entityId:X}");
        }

        public void RemoveEntityGravity(uint entityId)
        {
            if (_gravityMap.TryRemove(entityId, out var removedGravity))
            {
                logger.LogInformation($"Removed gravity {removedGravity} for entity ID 0x{entityId:X}");
            }
        }

        public float? GetEntityGravity(uint entityId)
        {
            return _gravityMap.TryGetValue(entityId, out var gravity) ? gravity : null;
        }

        public void ClearAllGravity()
        {
            var count = _gravityMap.Count;
            _gravityMap.Clear();
            logger.LogInformation($"Cleared {count} gravity entries");
        }

        #endregion
    }
}
