using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Convars;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.GameEventDefinitions;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.SchemaDefinitions;
using SwiftlyS2.Shared.SteamAPI;
using ZombiEden.CS2.SwiftlyS2.Fixes.Interface;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl
{
    /// <summary>
    /// CS2 版本更新地图兼容迁移服务：
    /// 1. 自动查询当前工坊地图更新时间（SteamGameServerUGC），按版本时间阈值决定是否启用迁移；
    /// 2. 2026-01-21 迁移：为旧图 func_door_rotating 补全 SF_DOOR_ONEWAY 标志，并修正旧版越界数字 RenderMode（4/10/越界值）；
    /// 3. 2026-04-20 迁移：地图自带武器（含 UniqueHammerID）首次装备时，对其挂接子实体执行 Z-40 偏移修正（同步修正 Toggle 位置）。
    /// 参考: ZED-CS2Fixes/src/mapmigrations.cpp
    /// </summary>
    public sealed class MapMigrationsFixService(
        ISwiftlyCore core,
        ILogger<MapMigrationsFixService> logger) : IMapMigrationsFixService
    {
        private const string Mode20260121ConVarName = "cs2f_mapmigrations_20260121";
        private const string Mode20260420ConVarName = "cs2f_mapmigrations_20260420";

        private const long Time20260121 = 1769036239;
        private const long Time20260420 = 1776725888;
        private const uint DoorSpawnFlagOneWay = 16;
        private const float WeaponChildZOffset = 40.0f;
        private const int MaxWeaponChildren = 256;

        public string ServiceName => "MapMigrationsFix";

        private IConVar<int>? _mode20260121ConVar;
        private IConVar<int>? _mode20260420ConVar;

        private int _mode20260121 = 2;
        private int _mode20260420 = 2;
        private long _mapUpdatedTime = long.MaxValue;
        private ulong _pendingWorkshopId;

        private bool _installed;
        private Guid _eventRoundPrestart;
        private Guid _eventItemEquip;

        private readonly HashSet<uint> _migratedWeaponHandles = new();

        private UGCQueryHandle_t _activeWorkshopQueryHandle = UGCQueryHandle_t.Invalid;
        private CallResult<SteamUGCQueryCompleted_t>? _activeWorkshopCallResult;
        private int _workshopQueryGeneration;

        public void Install()
        {
            if (_installed)
            {
                logger.LogWarning("{ServiceName} 已安装，跳过重复安装。", ServiceName);
                return;
            }

            try
            {
                _mode20260121ConVar = core.ConVar.CreateOrFind(
                    Mode20260121ConVarName,
                    "2026-01-21 地图迁移模式 [0=强制关闭, 1=强制开启, 2=自动按工坊更新时间判断]",
                    2,
                    0,
                    2,
                    ConvarFlags.SERVER_CAN_EXECUTE);

                _mode20260420ConVar = core.ConVar.CreateOrFind(
                    Mode20260420ConVarName,
                    "2026-04-20 地图迁移模式 [0=强制关闭, 1=强制开启, 2=自动按工坊更新时间判断]",
                    2,
                    0,
                    2,
                    ConvarFlags.SERVER_CAN_EXECUTE);

                _mode20260121 = ClampMode(_mode20260121ConVar.Value);
                _mode20260420 = ClampMode(_mode20260420ConVar.Value);

                core.Event.OnConVarValueChanged += OnConVarValueChanged;
                core.Event.OnEntitySpawned += OnEntitySpawned;
                core.Event.OnMapLoad += OnMapLoad;
                core.Event.OnMapUnload += OnMapUnload;
                core.Event.OnSteamAPIActivated += OnSteamAPIActivated;

                _eventRoundPrestart = core.GameEvent.HookPost<EventRoundPrestart>(OnRoundPrestartPost);
                _eventItemEquip = core.GameEvent.HookPost<EventItemEquip>(OnItemEquipPost);

                _installed = true;

                // 热重载时尝试立即查询当前工坊地图更新时间
                TryQueryCurrentWorkshopMap();

                logger.LogInformation(
                    "{ServiceName} 安装完成（Mode20260121={Mode20260121}, Mode20260420={Mode20260420}）",
                    ServiceName,
                    _mode20260121,
                    _mode20260420);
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
                core.Event.OnEntitySpawned -= OnEntitySpawned;
                core.Event.OnMapLoad -= OnMapLoad;
                core.Event.OnMapUnload -= OnMapUnload;
                core.Event.OnSteamAPIActivated -= OnSteamAPIActivated;

                if (_eventRoundPrestart != Guid.Empty)
                {
                    core.GameEvent.Unhook(_eventRoundPrestart);
                    _eventRoundPrestart = Guid.Empty;
                }

                if (_eventItemEquip != Guid.Empty)
                {
                    core.GameEvent.Unhook(_eventItemEquip);
                    _eventItemEquip = Guid.Empty;
                }

                ReleaseActiveWorkshopQuery();
                _migratedWeaponHandles.Clear();
                _mapUpdatedTime = long.MaxValue;
                _pendingWorkshopId = 0;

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
            if (@event.ConVarName == Mode20260121ConVarName)
            {
                if (!Extensions.TryParseConVarInt(@event.NewValue, out var mode))
                {
                    logger.LogWarning("{ServiceName} 收到无法解析的 ConVar 值 ({ConVar}): {Value}", ServiceName, @event.ConVarName, @event.NewValue);
                    return;
                }

                _mode20260121 = ClampMode(mode);
                logger.LogInformation("{ServiceName} {ConVar} 切换为 {Mode}", ServiceName, @event.ConVarName, _mode20260121);
            }
            else if (@event.ConVarName == Mode20260420ConVarName)
            {
                if (!Extensions.TryParseConVarInt(@event.NewValue, out var mode))
                {
                    logger.LogWarning("{ServiceName} 收到无法解析的 ConVar 值 ({ConVar}): {Value}", ServiceName, @event.ConVarName, @event.NewValue);
                    return;
                }

                _mode20260420 = ClampMode(mode);
                logger.LogInformation("{ServiceName} {ConVar} 切换为 {Mode}", ServiceName, @event.ConVarName, _mode20260420);
            }
        }

        private void OnMapLoad(IOnMapLoadEvent @event)
        {
            _migratedWeaponHandles.Clear();
            _mapUpdatedTime = long.MaxValue;
            TryQueryCurrentWorkshopMap();
        }

        private void OnMapUnload(IOnMapUnloadEvent @event)
        {
            ReleaseActiveWorkshopQuery();
            _migratedWeaponHandles.Clear();
            _mapUpdatedTime = long.MaxValue;
            _pendingWorkshopId = 0;
        }

        private void OnSteamAPIActivated()
        {
            if (!_installed || _pendingWorkshopId == 0)
            {
                return;
            }

            StartWorkshopQuery(_pendingWorkshopId);
        }

        private HookResult OnRoundPrestartPost(EventRoundPrestart @event)
        {
            _migratedWeaponHandles.Clear();
            return HookResult.Continue;
        }

        private void OnEntitySpawned(IOnEntitySpawnedEvent @event)
        {
            if (!_installed)
            {
                return;
            }

            var entity = @event.Entity;
            if (entity is null || !entity.IsValid)
            {
                return;
            }

            RunEntityMigrations(entity);
        }

        private HookResult OnItemEquipPost(EventItemEquip @event)
        {
            if (!_installed || !IsMigrations20260420Enabled())
            {
                return HookResult.Continue;
            }

            var pawn = @event.UserIdPawn;
            if (!pawn.Valid())
            {
                return HookResult.Continue;
            }

            var weaponServices = pawn.WeaponServices;
            if (weaponServices is null)
            {
                return HookResult.Continue;
            }

            var activeWeapon = weaponServices.ActiveWeapon.Value;
            if (activeWeapon is not null && activeWeapon.IsValid)
            {
                TryMigrateWeapon20260420(activeWeapon);
            }

            return HookResult.Continue;
        }

        private bool IsMigrations20260121Enabled()
        {
            return _mode20260121 == 1 || (_mode20260121 == 2 && _mapUpdatedTime < Time20260121);
        }

        private bool IsMigrations20260420Enabled()
        {
            return _mode20260420 == 1 || (_mode20260420 == 2 && _mapUpdatedTime < Time20260420);
        }

        private void RunEntityMigrations(CEntityInstance entity)
        {
            if (_mode20260121 > 0)
            {
                MigrateLegacyRenderMode(entity);
            }

            if (IsMigrations20260121Enabled())
            {
                MigrateDoorRotating20260121(entity);
            }
        }

        private static void MigrateDoorRotating20260121(CEntityInstance entity)
        {
            if (!string.Equals(entity.DesignerName, "func_door_rotating", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var baseEntity = entity.As<CBaseEntity>();
            if (baseEntity is null || !baseEntity.IsValid)
            {
                return;
            }

            var spawnFlags = baseEntity.Spawnflags;
            if ((spawnFlags & DoorSpawnFlagOneWay) == 0)
            {
                baseEntity.Spawnflags = spawnFlags | DoorSpawnFlagOneWay;
                baseEntity.SpawnflagsUpdated();
            }
        }

        /// <summary>
        /// 仅迁移明显超出 CS2 新版 RenderMode_t 枚举范围（0..2）的旧数字渲染模式，
        /// 避免在无法读取 Spawn 前原始 KeyValues 的情况下误伤已按新枚举配置的模型实体。
        /// </summary>
        private static void MigrateLegacyRenderMode(CEntityInstance entity)
        {
            CBaseModelEntity? modelEntity = entity as CBaseModelEntity;
            if (modelEntity is null)
            {
                if (!IsLikelyModelEntity(entity.DesignerName))
                {
                    return;
                }

                var baseEntity = entity.As<CBaseEntity>();
                if (baseEntity is null || !baseEntity.IsValid || baseEntity.CBodyComponent?.SceneNode is null)
                {
                    return;
                }

                modelEntity = entity.As<CBaseModelEntity>();
            }

            if (modelEntity is null || !modelEntity.IsValid)
            {
                return;
            }

            var rawMode = (byte)modelEntity.RenderMode;
            if (rawMode < (byte)RenderMode_t.kRenderModeCount)
            {
                return;
            }

            if (rawMode == 4)
            {
                // 旧版 kRenderTransAlpha
                modelEntity.RenderMode = RenderMode_t.kRenderTransAlpha;
                modelEntity.RenderModeUpdated();
            }
            else if (rawMode == 10)
            {
                // 旧版 kRenderNone
                modelEntity.RenderMode = RenderMode_t.kRenderNone;
                modelEntity.RenderModeUpdated();
            }
            else
            {
                // 其他已移除的旧数字渲染模式统一回退为正常渲染
                modelEntity.RenderMode = RenderMode_t.kRenderNormal;
                modelEntity.RenderModeUpdated();
            }
        }

        private static bool IsLikelyModelEntity(string designerName)
        {
            if (string.IsNullOrEmpty(designerName))
            {
                return false;
            }

            return designerName.StartsWith("func_", StringComparison.OrdinalIgnoreCase)
                || designerName.StartsWith("prop_", StringComparison.OrdinalIgnoreCase)
                || designerName.StartsWith("trigger_", StringComparison.OrdinalIgnoreCase)
                || designerName.StartsWith("weapon_", StringComparison.OrdinalIgnoreCase)
                || designerName.StartsWith("env_sprite", StringComparison.OrdinalIgnoreCase)
                || string.Equals(designerName, "env_beam", StringComparison.OrdinalIgnoreCase)
                || string.Equals(designerName, "env_laser", StringComparison.OrdinalIgnoreCase)
                || string.Equals(designerName, "player", StringComparison.OrdinalIgnoreCase);
        }

        private void TryMigrateWeapon20260420(CBasePlayerWeapon weapon)
        {
            // 仅处理地图刷出的武器（自带 UniqueHammerID）
            if (string.IsNullOrEmpty(weapon.UniqueHammerID))
            {
                return;
            }

            var identity = weapon.Entity;
            if (identity is null)
            {
                return;
            }

            var handleRaw = identity.EntityHandle.Raw;
            if (!_migratedWeaponHandles.Add(handleRaw))
            {
                return;
            }

            var sceneNode = weapon.CBodyComponent?.SceneNode;
            if (sceneNode is null)
            {
                return;
            }

            var childNode = sceneNode.Child;
            for (int n = 0; childNode is not null && n < MaxWeaponChildren; n++)
            {
                var owner = childNode.Owner;
                childNode = childNode.NextSibling;

                if (owner is null || !owner.IsValid)
                {
                    continue;
                }

                // CGameSceneNode.Owner 返回 CEntityInstanceImpl，需通过 As<CBaseEntity>() 转换而非 is 判断
                var target = owner.As<CBaseEntity>();
                if (target is null || !target.IsValid)
                {
                    continue;
                }

                var origin = target.AbsOrigin;
                if (!origin.HasValue)
                {
                    continue;
                }

                var newOrigin = new Vector(origin.Value.X, origin.Value.Y, origin.Value.Z - WeaponChildZOffset);
                target.Teleport(newOrigin, null, null);

                if (IsToggleOffsetEntity(target.DesignerName))
                {
                    var toggle = target.As<CBaseToggle>();
                    if (toggle is not null && toggle.IsValid)
                    {
                        ref var pos1 = ref toggle.Position1;
                        pos1 = new Vector(pos1.X, pos1.Y, pos1.Z - WeaponChildZOffset);

                        ref var pos2 = ref toggle.Position2;
                        pos2 = new Vector(pos2.X, pos2.Y, pos2.Z - WeaponChildZOffset);
                    }
                }
            }
        }

        private static bool IsToggleOffsetEntity(string designerName)
        {
            return string.Equals(designerName, "func_button", StringComparison.OrdinalIgnoreCase)
                || string.Equals(designerName, "func_physical_button", StringComparison.OrdinalIgnoreCase)
                || string.Equals(designerName, "func_rot_button", StringComparison.OrdinalIgnoreCase)
                || string.Equals(designerName, "momentary_rot_button", StringComparison.OrdinalIgnoreCase)
                || string.Equals(designerName, "func_movelinear", StringComparison.OrdinalIgnoreCase)
                || string.Equals(designerName, "func_door", StringComparison.OrdinalIgnoreCase)
                || string.Equals(designerName, "func_door_rotating", StringComparison.OrdinalIgnoreCase);
        }

        private void TryQueryCurrentWorkshopMap()
        {
            ReleaseActiveWorkshopQuery();
            _pendingWorkshopId = 0;

            var workshopIdText = core.Engine.WorkshopId;
            if (string.IsNullOrWhiteSpace(workshopIdText)
                || !ulong.TryParse(workshopIdText.Trim(), out var workshopId)
                || workshopId == 0)
            {
                return;
            }

            _pendingWorkshopId = workshopId;
            StartWorkshopQuery(workshopId);
        }

        private void StartWorkshopQuery(ulong workshopId)
        {
            ReleaseActiveWorkshopQuery();
            var generation = _workshopQueryGeneration;

            try
            {
                var queryHandle = SteamGameServerUGC.CreateQueryUGCDetailsRequest([new PublishedFileId_t(workshopId)], 1);
                if (queryHandle == UGCQueryHandle_t.Invalid)
                {
                    logger.LogDebug("{ServiceName} 暂无法发起工坊地图 {WorkshopId} 查询（SteamUGC 未就绪），等待 SteamAPI 激活后重试。", ServiceName, workshopId);
                    return;
                }

                SteamGameServerUGC.SetAllowCachedResponse(queryHandle, 0);
                var apiCall = SteamGameServerUGC.SendQueryUGCRequest(queryHandle);
                if (apiCall == SteamAPICall_t.Invalid)
                {
                    SteamGameServerUGC.ReleaseQueryUGCRequest(queryHandle);
                    logger.LogWarning("{ServiceName} 发送工坊地图 {WorkshopId} 查询请求失败。", ServiceName, workshopId);
                    return;
                }

                _activeWorkshopQueryHandle = queryHandle;
                _activeWorkshopCallResult = CallResult<SteamUGCQueryCompleted_t>.Create(
                    apiCall.m_SteamAPICall,
                    (completed, ioFailure) => OnWorkshopQueryCompleted(generation, workshopId, queryHandle, completed, ioFailure));
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "{ServiceName} 查询工坊地图 {WorkshopId} 更新时间失败。", ServiceName, workshopId);
            }
        }

        private void OnWorkshopQueryCompleted(
            int generation,
            ulong workshopId,
            UGCQueryHandle_t queryHandle,
            SteamUGCQueryCompleted_t completed,
            bool ioFailure)
        {
            if (!_installed || generation != _workshopQueryGeneration || _activeWorkshopQueryHandle != queryHandle)
            {
                return;
            }

            long? updatedTime = null;

            try
            {
                if (!ioFailure
                    && completed.m_eResult == EResult.k_EResultOK
                    && completed.m_unNumResultsReturned >= 1
                    && SteamGameServerUGC.GetQueryUGCResult(completed.m_handle, 0, out var details)
                    && details.m_eResult == EResult.k_EResultOK)
                {
                    updatedTime = details.m_rtimeUpdated;
                }
                else
                {
                    logger.LogWarning("{ServiceName} 获取工坊地图 {WorkshopId} 更新时间失败（IOFailure={IoFailure}, Result={Result}）。", ServiceName, workshopId, ioFailure, completed.m_eResult);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "{ServiceName} 解析工坊地图 {WorkshopId} 查询结果时异常。", ServiceName, workshopId);
            }
            finally
            {
                if (_activeWorkshopQueryHandle == queryHandle)
                {
                    try
                    {
                        if (queryHandle != UGCQueryHandle_t.Invalid)
                        {
                            SteamGameServerUGC.ReleaseQueryUGCRequest(queryHandle);
                        }
                    }
                    catch
                    {
                    }

                    _activeWorkshopQueryHandle = UGCQueryHandle_t.Invalid;
                    _activeWorkshopCallResult?.Dispose();
                    _activeWorkshopCallResult = null;
                }
            }

            if (!updatedTime.HasValue)
            {
                return;
            }

            var resolvedTime = updatedTime.Value;
            core.Scheduler.NextTick(() =>
            {
                if (!_installed || generation != _workshopQueryGeneration)
                {
                    return;
                }

                _pendingWorkshopId = 0;
                ApplyMapUpdatedTime(resolvedTime);
            });
        }

        private void ApplyMapUpdatedTime(long mapUpdatedTime)
        {
            _mapUpdatedTime = mapUpdatedTime;
            logger.LogInformation(
                "{ServiceName} 工坊地图更新时间已解析: {UpdatedTime}（20260121={M1}, 20260420={M2}）",
                ServiceName,
                mapUpdatedTime,
                IsMigrations20260121Enabled(),
                IsMigrations20260420Enabled());

            // 回调可能晚于实体出生，补跑一次当前地图已有实体的迁移
            if (_mode20260121 > 0)
            {
                foreach (var modelEntity in core.EntitySystem.GetAllEntitiesByClass<CBaseModelEntity>())
                {
                    if (modelEntity is not null && modelEntity.IsValid)
                    {
                        MigrateLegacyRenderMode(modelEntity);
                    }
                }
            }

            if (IsMigrations20260121Enabled())
            {
                foreach (var door in core.EntitySystem.GetAllEntitiesByDesignerName<CBaseEntity>("func_door_rotating"))
                {
                    if (door is not null && door.IsValid)
                    {
                        MigrateDoorRotating20260121(door);
                    }
                }
            }
        }

        private void ReleaseActiveWorkshopQuery()
        {
            _workshopQueryGeneration++;

            if (_activeWorkshopCallResult is not null)
            {
                try
                {
                    _activeWorkshopCallResult.Dispose();
                }
                catch
                {
                }

                _activeWorkshopCallResult = null;
            }

            if (_activeWorkshopQueryHandle != UGCQueryHandle_t.Invalid)
            {
                try
                {
                    SteamGameServerUGC.ReleaseQueryUGCRequest(_activeWorkshopQueryHandle);
                }
                catch
                {
                }

                _activeWorkshopQueryHandle = UGCQueryHandle_t.Invalid;
            }
        }

        private static int ClampMode(int value)
        {
            return Math.Clamp(value, 0, 2);
        }
    }
}
