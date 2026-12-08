using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.GameEventDefinitions;
using SwiftlyS2.Shared.GameHooks;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.SchemaDefinitions;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl.Mapping;

/// <summary>
/// point_viewcontrol 修复服务（实例级生命周期隔离，仅存在活跃受控玩家时挂载 OnWorldUpdate）。
/// </summary>
public sealed class PointViewControlFixService(ISwiftlyCore core, ILogger<PointViewControlFixService> logger)
    : ToggleableGameFixServiceBase(core, logger)
{
    private const int SpawnFlagFrozen = 1 << 5;
    private const int SpawnFlagFov = 1 << 6;
    private const int SpawnFlagDisarm = 1 << 7;
    private const uint InvalidFov = 0xFFFFFFFF;
    private const uint ResetFov = 0xFFFFFFFE;

    private sealed class ViewControlState(string name)
    {
        public string Name { get; } = name;
        public List<CHandle<CCSPlayerPawn>> Players { get; } = [];
        public string? TargetCameraName { get; set; }
        public CHandle<CBaseEntity> TargetCameraHandle { get; set; } = CHandle<CBaseEntity>.Invalid;
    }

    private readonly Dictionary<uint, ViewControlState> _repository = [];
    private readonly List<uint> _scratchRemoveKeys = [];
    private readonly List<CHandle<CCSPlayerPawn>> _scratchRemovePawns = [];

    private Guid? _roundPrestartId;
    private bool _entitySpawnedAttached;
    private bool _mapUnloadAttached;
    private bool _acceptInputAttached;
    private bool _worldUpdateAttached;
    private int _activePlayerCount;

    public override string ServiceName => "PointViewControlFix";
    protected override string ConVarName => "sw_pointviewcontrolfix_enable";
    protected override string ConVarDescription => "启用 point_viewcontrol 修复";
    protected override bool DefaultEnabled => true;

    protected override void OnEnable()
    {
        try
        {
            if (!_entitySpawnedAttached)
            {
                Core.Event.OnEntitySpawned += OnEntitySpawned;
                _entitySpawnedAttached = true;
            }

            if (!_mapUnloadAttached)
            {
                Core.Event.OnMapUnload += OnMapUnload;
                _mapUnloadAttached = true;
            }

            if (!_acceptInputAttached)
            {
                Core.GameHooks.Entities.AcceptInput.Pre += OnEntityIdentityAcceptInput;
                _acceptInputAttached = true;
            }

            if (!_roundPrestartId.HasValue)
                _roundPrestartId = Core.GameEvent.HookPost<EventRoundPrestart>(OnRoundPrestartPost);
        }
        catch
        {
            OnDisable();
            throw;
        }
    }

    protected override void OnDisable()
    {
        Shutdown();

        if (_entitySpawnedAttached)
        {
            Core.Event.OnEntitySpawned -= OnEntitySpawned;
            _entitySpawnedAttached = false;
        }

        if (_mapUnloadAttached)
        {
            Core.Event.OnMapUnload -= OnMapUnload;
            _mapUnloadAttached = false;
        }

        if (_acceptInputAttached)
        {
            Core.GameHooks.Entities.AcceptInput.Pre -= OnEntityIdentityAcceptInput;
            _acceptInputAttached = false;
        }

        if (_roundPrestartId.HasValue)
        {
            var id = _roundPrestartId.Value;
            _roundPrestartId = null;
            Core.GameEvent.Unhook(id);
        }
    }

    private void SyncWorldUpdateHook()
    {
        if (_activePlayerCount > 0 && !_worldUpdateAttached)
        {
            Core.Event.OnWorldUpdate += OnWorldUpdate;
            _worldUpdateAttached = true;
        }
        else if (_activePlayerCount <= 0 && _worldUpdateAttached)
        {
            Core.Event.OnWorldUpdate -= OnWorldUpdate;
            _worldUpdateAttached = false;
        }
    }

    private void OnEntitySpawned(IOnEntitySpawnedEvent @event)
    {
        TryRegisterViewControl(@event.Entity, out _);
    }

    private void OnEntityIdentityAcceptInput(ref AcceptInputEntityPreContext ctx)
    {
        var inputName = ctx.Params.InputName;
        int action = inputName switch
        {
            _ when string.Equals(inputName, "EnableCamera", StringComparison.OrdinalIgnoreCase) => 1,
            _ when string.Equals(inputName, "DisableCamera", StringComparison.OrdinalIgnoreCase) => 2,
            _ when string.Equals(inputName, "EnableCameraAll", StringComparison.OrdinalIgnoreCase) => 3,
            _ when string.Equals(inputName, "DisableCameraAll", StringComparison.OrdinalIgnoreCase) => 4,
            _ => 0
        };

        if (action == 0)
            return;

        var entity = ctx.Params.EntityInstance;
        var identity = entity?.Entity;
        if (identity is null)
            return;

        var key = identity.EntityHandle.Raw;
        if (!_repository.TryGetValue(key, out var repoVc) && !TryRegisterViewControl(entity, out repoVc))
            return;

        bool handled = action switch
        {
            1 => OnEnableCamera(key, repoVc, ctx.Params.Activator),
            2 => OnDisableCamera(repoVc, ctx.Params.Activator),
            3 => OnEnableCameraAll(key, repoVc),
            4 => OnDisableCameraAll(repoVc),
            _ => false
        };

        if (handled)
            ctx.SetHookResult(HookResult.Stop);
    }

    private bool TryRegisterViewControl(CEntityInstance? entity, out ViewControlState state)
    {
        state = null!;
        if (!TryAsPointViewControlRelay(entity, out var relay))
            return false;

        var identity = relay.Entity;
        if (identity is null)
            return false;

        var target = relay.Target;
        if (string.IsNullOrEmpty(target) || target.Length < 2)
        {
            Logger.LogWarning("PointViewControl {Name} 缺少有效的目标摄像头实体。", identity.Name);
            return false;
        }

        state = new ViewControlState(identity.Name);
        _repository[identity.EntityHandle.Raw] = state;
        return true;
    }

    private void OnMapUnload(IOnMapUnloadEvent @event) => Shutdown();

    private HookResult OnRoundPrestartPost(EventRoundPrestart @event)
    {
        Shutdown();
        return HookResult.Continue;
    }

    private bool OnEnableCamera(uint key, ViewControlState repoVc, CEntityInstance? activator)
    {
        if (activator is not CCSPlayerPawn pawn || !pawn.IsPlayerAlive() || pawn.Entity is null)
            return false;

        var controller = pawn.Controller.Value;
        if (controller is null)
            return false;

        if (controller.IsBot() || controller.IsHLTV)
        {
            Logger.LogWarning("PointViewControl {VcName} 拒绝为 Bot/HLTV 启用: {PlayerName}", repoVc.Name, controller.PlayerName);
            return false;
        }

        var hPawn = new CHandle<CCSPlayerPawn>(pawn.Entity.EntityHandle.Raw);
        bool freezePeriod = IsFreezePeriod();

        foreach (var (vk, vc) in _repository)
        {
            int index = vc.Players.IndexOf(hPawn);
            if (index == -1)
                continue;

            if (vk == key)
            {
                Logger.LogWarning("PointViewControl {VcName} 对玩家 {PlayerName} 重复启用。", vc.Name, controller.PlayerName);
                return false;
            }

            vc.Players.RemoveAt(index);
            _activePlayerCount = Math.Max(0, _activePlayerCount - 1);
            UpdatePlayerState(pawn, CHandle<CBaseEntity>.Invalid, false, freezePeriod, ResetFov);
            break;
        }

        repoVc.Players.Add(hPawn);
        _activePlayerCount++;
        SyncWorldUpdateHook();
        return true;
    }

    private bool OnDisableCamera(ViewControlState repoVc, CEntityInstance? activator)
    {
        if (activator is not CCSPlayerPawn pawn || !pawn.IsPlayerAlive() || pawn.Entity is null)
            return false;

        var controller = pawn.Controller.Value;
        if (controller is null)
            return false;

        if (controller.IsBot() || controller.IsHLTV)
        {
            Logger.LogWarning("PointViewControl {VcName} 拒绝为 Bot/HLTV 停用: {PlayerName}", repoVc.Name, controller.PlayerName);
            return false;
        }

        var hPawn = new CHandle<CCSPlayerPawn>(pawn.Entity.EntityHandle.Raw);
        UpdatePlayerState(pawn, CHandle<CBaseEntity>.Invalid, false, IsFreezePeriod(), ResetFov);

        if (!repoVc.Players.Remove(hPawn))
            return false;

        _activePlayerCount = Math.Max(0, _activePlayerCount - 1);
        SyncWorldUpdateHook();
        return true;
    }

    private bool OnEnableCameraAll(uint key, ViewControlState repoVc)
    {
        bool freezePeriod = IsFreezePeriod();

        foreach (var player in Core.PlayerManager.GetAllValidPlayers())
        {
            var controller = player.Controller;
            if (controller is null || controller.IsBot() || controller.IsHLTV)
                continue;

            var hPawn = controller.PlayerPawn;
            var pawn = hPawn.Value;
            if (!pawn.IsPlayerAlive())
                continue;

            foreach (var (vk, vc) in _repository)
            {
                int index = vc.Players.IndexOf(hPawn);
                if (index == -1)
                    continue;

                vc.Players.RemoveAt(index);
                _activePlayerCount = Math.Max(0, _activePlayerCount - 1);

                if (vk != key)
                    UpdatePlayerState(pawn, CHandle<CBaseEntity>.Invalid, false, freezePeriod, ResetFov);
            }

            repoVc.Players.Add(hPawn);
            _activePlayerCount++;
        }

        SyncWorldUpdateHook();
        return true;
    }

    private bool OnDisableCameraAll(ViewControlState repoVc)
    {
        if (repoVc.Players.Count == 0)
            return true;

        bool freezePeriod = IsFreezePeriod();
        ReleasePlayers(repoVc.Players, freezePeriod);
        SyncWorldUpdateHook();
        return true;
    }

    private void OnWorldUpdate()
    {
        if (_repository.Count == 0 || _activePlayerCount <= 0)
        {
            SyncWorldUpdateHook();
            return;
        }

        bool freezePeriod = IsFreezePeriod();
        _scratchRemoveKeys.Clear();

        foreach (var (key, vc) in _repository)
        {
            var entity = new CHandle<CEntityInstance>(key).Value;
            if (entity is null || !entity.IsValid)
            {
                ReleasePlayers(vc.Players, freezePeriod);
                _scratchRemoveKeys.Add(key);
                continue;
            }

            if (vc.Players.Count == 0)
                continue;

            var relay = entity.As<CLogicRelay>();
            if (relay is null || !relay.IsValid)
            {
                ReleasePlayers(vc.Players, freezePeriod);
                _scratchRemoveKeys.Add(key);
                continue;
            }

            var targetHandle = ResolveTargetCameraHandle(relay, vc);
            if (!targetHandle.IsValid)
            {
                ReleasePlayers(vc.Players, freezePeriod);
                continue;
            }

            uint spawnFlags = relay.Spawnflags;
            bool frozen = (spawnFlags & SpawnFlagFrozen) != 0;
            uint fov = (spawnFlags & SpawnFlagFov) != 0 ? uint.Clamp((uint)relay.Health, 16, 179) : InvalidFov;
            bool disarm = (spawnFlags & SpawnFlagDisarm) != 0;

            _scratchRemovePawns.Clear();
            for (int i = 0; i < vc.Players.Count; i++)
            {
                var hPawn = vc.Players[i];
                var pawn = hPawn.Value;
                if (!pawn.Valid())
                {
                    _scratchRemovePawns.Add(hPawn);
                    continue;
                }

                if (!pawn.IsPlayerAlive())
                {
                    UpdatePlayerState(pawn, CHandle<CBaseEntity>.Invalid, false, freezePeriod, ResetFov);
                    _scratchRemovePawns.Add(hPawn);
                    continue;
                }

                UpdatePlayerState(pawn, targetHandle, frozen, freezePeriod, fov, disarm);
            }

            for (int i = 0; i < _scratchRemovePawns.Count; i++)
            {
                if (vc.Players.Remove(_scratchRemovePawns[i]))
                    _activePlayerCount = Math.Max(0, _activePlayerCount - 1);
            }

            _scratchRemovePawns.Clear();
        }

        for (int i = 0; i < _scratchRemoveKeys.Count; i++)
            _repository.Remove(_scratchRemoveKeys[i]);

        _scratchRemoveKeys.Clear();
        SyncWorldUpdateHook();
    }

    private CHandle<CBaseEntity> ResolveTargetCameraHandle(CLogicRelay relay, ViewControlState vc)
    {
        var targetName = relay.Target;
        if (string.IsNullOrEmpty(targetName))
        {
            vc.TargetCameraName = null;
            vc.TargetCameraHandle = CHandle<CBaseEntity>.Invalid;
            return CHandle<CBaseEntity>.Invalid;
        }

        if (vc.TargetCameraHandle.IsValid &&
            !targetName.Contains('*') &&
            string.Equals(vc.TargetCameraName, targetName, StringComparison.OrdinalIgnoreCase))
        {
            var cached = vc.TargetCameraHandle.Value;
            if (cached is not null &&
                cached.IsValid &&
                cached.Collision is not null &&
                string.Equals(cached.Entity?.Name, targetName, StringComparison.OrdinalIgnoreCase))
            {
                return vc.TargetCameraHandle;
            }
        }

        var target = GameFunctions.UTIL_FindEntityByName(null, targetName);
        if (target is null || !target.IsValid || target.Collision is null || target.Entity is null)
        {
            vc.TargetCameraName = targetName;
            vc.TargetCameraHandle = CHandle<CBaseEntity>.Invalid;
            return CHandle<CBaseEntity>.Invalid;
        }

        var handle = new CHandle<CBaseEntity>(target.Entity.EntityHandle.Raw);
        vc.TargetCameraName = targetName;
        vc.TargetCameraHandle = handle;
        return handle;
    }

    private void ReleasePlayers(List<CHandle<CCSPlayerPawn>> players, bool freezePeriod)
    {
        if (players.Count == 0)
            return;

        for (int i = 0; i < players.Count; i++)
        {
            var pawn = players[i].Value;
            if (pawn.Valid())
                UpdatePlayerState(pawn, CHandle<CBaseEntity>.Invalid, false, freezePeriod, ResetFov);
        }

        _activePlayerCount = Math.Max(0, _activePlayerCount - players.Count);
        players.Clear();
    }

    private void Shutdown()
    {
        if (_repository.Count > 0)
        {
            bool freezePeriod = IsFreezePeriod();
            foreach (var vc in _repository.Values)
                ReleasePlayers(vc.Players, freezePeriod);

            _repository.Clear();
        }

        _activePlayerCount = 0;
        _scratchRemoveKeys.Clear();
        _scratchRemovePawns.Clear();
        SyncWorldUpdateHook();
    }

    private bool IsFreezePeriod() =>
        Core.EntitySystem.GetGameRules()?.FreezePeriod == true;

    private static bool TryAsPointViewControlRelay(CEntityInstance? entity, out CLogicRelay relay)
    {
        relay = null!;
        if (entity is null || !entity.IsValid)
            return false;

        if (!string.Equals(entity.DesignerName, "logic_relay", StringComparison.OrdinalIgnoreCase))
            return false;

        var privateVScripts = entity.PrivateVScripts;
        if (string.IsNullOrWhiteSpace(privateVScripts) ||
            !privateVScripts.Contains("point_viewcontrol", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var resolved = entity.As<CLogicRelay>();
        if (resolved is null || !resolved.IsValid)
            return false;

        relay = resolved;
        return true;
    }

    private static void UpdatePlayerState(
        CCSPlayerPawn pawn,
        CHandle<CBaseEntity> target,
        bool frozen,
        bool freezePeriod,
        uint fov = InvalidFov,
        bool disarm = false)
    {
        var cameraService = pawn.CameraServices;
        if (cameraService is not null)
        {
            cameraService.ViewEntity = target;
            cameraService.ZoomOwner = CHandle<CBaseEntity>.Invalid;

            if (fov != InvalidFov)
            {
                var controller = pawn.Controller.Value;
                if (controller is not null)
                    cameraService.FOV = fov == ResetFov ? controller.DesiredFOV : fov;
            }
        }

        if (disarm)
            pawn.WeaponServices?.ActiveWeapon.Value?.Disarm();

        if (freezePeriod)
            frozen = true;

        uint currentFlags = pawn.Flags;
        uint updatedFlags = frozen
            ? currentFlags | (uint)Flags_t.FL_FROZEN
            : currentFlags & ~(uint)Flags_t.FL_FROZEN;

        if (updatedFlags != currentFlags)
        {
            pawn.Flags = updatedFlags;
            pawn.FlagsUpdated();
        }
    }
}
