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
/// game_ui 修复服务（仅在有活跃 game_ui 跟踪状态时挂载 OnWorldUpdate）。
/// </summary>
public sealed class GameUIFixService(ISwiftlyCore core, ILogger<GameUIFixService> logger)
    : ToggleableGameFixServiceBase(core, logger)
{
    private const uint SpawnFlagFreezePlayer = 0x0020;
    private const uint SpawnFlagJumpDeactivate = 0x0100;
    private const uint EntityFlagAtControls = 1 << 6;

    private const ulong ButtonAttack = 0x1;
    private const ulong ButtonJump = 0x2;
    private const ulong ButtonDuck = 0x4;
    private const ulong ButtonForward = 0x8;
    private const ulong ButtonBack = 0x10;
    private const ulong ButtonUse = 0x20;
    private const ulong ButtonMoveLeft = 0x200;
    private const ulong ButtonMoveRight = 0x400;
    private const ulong ButtonAttack2 = 0x800;
    private const ulong ButtonSpeed = 0x10000;

    private sealed class GameUIRuntimeState
    {
        public required CHandle<CBaseEntity> EntityHandle { get; init; }
        public required CHandle<CCSPlayerPawn> PawnHandle { get; init; }
        public required int PlayerId { get; init; }
        public required ulong ButtonSnapshot { get; set; }
        public required bool FreezeApplied { get; init; }
        public int DeactivatePendingPolls { get; set; }
    }

    private readonly Dictionary<uint, GameUIRuntimeState> _trackedGameUis = [];
    private readonly List<uint> _scratchKeys = [];

    private Guid? _roundPrestartId;
    private bool _mapUnloadAttached;
    private bool _disconnectedAttached;
    private bool _acceptInputAttached;
    private bool _worldUpdateAttached;
    private int _worldUpdateCounter;

    public override string ServiceName => "GameUIFix";
    protected override string ConVarName => "sw_gameuifix_enable";
    protected override string ConVarDescription => "启用 game_ui 修复";

    protected override void OnEnable()
    {
        try
        {
            if (!_mapUnloadAttached)
            {
                Core.Event.OnMapUnload += OnMapUnload;
                _mapUnloadAttached = true;
            }

            if (!_disconnectedAttached)
            {
                Core.Event.OnClientDisconnected += OnClientDisconnected;
                _disconnectedAttached = true;
            }

            if (!_acceptInputAttached)
            {
                Core.GameHooks.Entities.AcceptInput.Pre += OnEntityIdentityAcceptInputHook;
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
        DetachWorldUpdate();
        ClearAllTrackedStates();

        if (_mapUnloadAttached)
        {
            Core.Event.OnMapUnload -= OnMapUnload;
            _mapUnloadAttached = false;
        }

        if (_disconnectedAttached)
        {
            Core.Event.OnClientDisconnected -= OnClientDisconnected;
            _disconnectedAttached = false;
        }

        if (_acceptInputAttached)
        {
            Core.GameHooks.Entities.AcceptInput.Pre -= OnEntityIdentityAcceptInputHook;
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
        if (_trackedGameUis.Count > 0 && !_worldUpdateAttached)
        {
            Core.Event.OnWorldUpdate += OnWorldUpdate;
            _worldUpdateAttached = true;
            _worldUpdateCounter = 0;
        }
        else if (_trackedGameUis.Count == 0 && _worldUpdateAttached)
        {
            DetachWorldUpdate();
        }
    }

    private void DetachWorldUpdate()
    {
        if (!_worldUpdateAttached)
            return;

        Core.Event.OnWorldUpdate -= OnWorldUpdate;
        _worldUpdateAttached = false;
        _worldUpdateCounter = 0;
    }

    private void OnEntityIdentityAcceptInputHook(ref AcceptInputEntityPreContext ctx)
    {
        try
        {
            var inputName = ctx.Params.InputName;
            bool isActivate = string.Equals(inputName, "Activate", StringComparison.OrdinalIgnoreCase);
            bool isDeactivate = !isActivate && string.Equals(inputName, "Deactivate", StringComparison.OrdinalIgnoreCase);
            if (!isActivate && !isDeactivate)
                return;

            var entityInstance = ctx.Params.EntityInstance;
            if (!IsGameUiEntity(entityInstance))
                return;

            if (isActivate)
            {
                if (TryHandleActivate(entityInstance, ctx.Params.Activator))
                    ctx.SetHookResult(HookResult.Stop);
            }
            else if (TryHandleDeactivate(entityInstance))
            {
                ctx.SetHookResult(HookResult.Stop);
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "{ServiceName} 处理 AcceptInput Hook 时发生异常。", ServiceName);
        }
    }

    private void OnWorldUpdate()
    {
        if (_trackedGameUis.Count == 0)
        {
            DetachWorldUpdate();
            return;
        }

        if ((++_worldUpdateCounter & 0b11) != 0)
            return;

        ProcessTrackedGameUis();
    }

    private void OnMapUnload(IOnMapUnloadEvent @event) => ClearAllTrackedStates();

    private HookResult OnRoundPrestartPost(EventRoundPrestart @event)
    {
        ClearAllTrackedStates();
        return HookResult.Continue;
    }

    private void OnClientDisconnected(IOnClientDisconnectedEvent @event) =>
        ClearTrackedStatesByPlayerId(@event.PlayerId);

    private bool TryHandleActivate(CEntityInstance entityInstance, CEntityInstance? activator)
    {
        if (!TryResolveActivatorPawn(activator, out var pawn) || !pawn.IsPlayerAlive())
            return false;

        var controller = pawn.Controller.Value;
        if (controller is null || !controller.IsValid)
            return false;

        int playerId = (int)(controller.Index - 1);
        if (!TryReadButtonSnapshot(pawn, out var buttons, out _))
            return false;

        var baseEntity = entityInstance.As<CBaseEntity>();
        if (baseEntity is null || !baseEntity.IsValid)
            return false;

        var entityHandle = Core.EntitySystem.GetRefEHandle(baseEntity);
        var pawnHandle = Core.EntitySystem.GetRefEHandle(pawn);
        if (!entityHandle.IsValid || !pawnHandle.IsValid)
            return false;

        var entityKey = entityHandle.Raw;
        ReleaseTrackedState(entityKey, sendPlayerOff: true, entityOverride: baseEntity);
        ReleaseTrackedStatesForPlayer(playerId, exceptEntityKey: entityKey);

        bool shouldFreeze = (baseEntity.Spawnflags & SpawnFlagFreezePlayer) != 0;
        if (shouldFreeze)
        {
            pawn.Flags |= EntityFlagAtControls;
            pawn.FlagsUpdated();
        }

        QueueEntityInput(entityHandle, "InValue", Core.EntitySystem.GetRefEHandle((CBaseEntity)pawn), "PlayerOn");

        _trackedGameUis[entityKey] = new GameUIRuntimeState
        {
            EntityHandle = entityHandle,
            PawnHandle = pawnHandle,
            PlayerId = playerId,
            ButtonSnapshot = buttons & ~ButtonUse,
            FreezeApplied = shouldFreeze
        };

        SyncWorldUpdateHook();
        return true;
    }

    private bool TryHandleDeactivate(CEntityInstance entityInstance)
    {
        var baseEntity = entityInstance.As<CBaseEntity>();
        if (baseEntity is null || !baseEntity.IsValid)
            return false;

        var entityKey = Core.EntitySystem.GetRefEHandle(baseEntity).Raw;
        if (!_trackedGameUis.ContainsKey(entityKey))
            return false;

        ReleaseTrackedState(entityKey, sendPlayerOff: true, entityOverride: baseEntity);
        return true;
    }

    private void ProcessTrackedGameUis()
    {
        _scratchKeys.Clear();

        foreach (var (entityKey, state) in _trackedGameUis)
        {
            var entity = state.EntityHandle.Value;
            if (entity is null || !IsGameUiEntity(entity))
            {
                _scratchKeys.Add(entityKey);
                continue;
            }

            if (state.DeactivatePendingPolls > 0)
            {
                // 若延迟 Deactivate 未被消费，超过 2 次轮询后兜底释放，避免永久卡死
                if (++state.DeactivatePendingPolls > 2)
                    _scratchKeys.Add(entityKey);
                continue;
            }

            var pawn = state.PawnHandle.Value;
            if (!pawn.Valid())
            {
                QueueDeactivate(state, CHandle<CBaseEntity>.Invalid);
                continue;
            }

            if (!pawn.IsPlayerAlive() || !TryReadButtonSnapshot(pawn, out var buttons0, out var buttons2))
            {
                QueueDeactivate(state, Core.EntitySystem.GetRefEHandle((CBaseEntity)pawn));
                continue;
            }

            if ((entity.Spawnflags & SpawnFlagJumpDeactivate) != 0 &&
                ((buttons0 & ButtonJump) != 0 || (buttons2 & ButtonJump) != 0))
            {
                QueueDeactivate(state, Core.EntitySystem.GetRefEHandle((CBaseEntity)pawn));
                continue;
            }

            DispatchButtonTransitions(entity, pawn, state.ButtonSnapshot, buttons0);
            state.ButtonSnapshot = buttons0;
        }

        for (int i = 0; i < _scratchKeys.Count; i++)
            ReleaseTrackedState(_scratchKeys[i], sendPlayerOff: false);

        _scratchKeys.Clear();
    }

    private void QueueDeactivate(GameUIRuntimeState state, CHandle<CBaseEntity> activatorHandle)
    {
        if (state.DeactivatePendingPolls > 0)
            return;

        state.DeactivatePendingPolls = 1;
        QueueEntityInput(state.EntityHandle, "Deactivate", activatorHandle);
    }

    private static void DispatchButtonTransitions(CBaseEntity entity, CCSPlayerPawn pawn, ulong previous, ulong current)
    {
        ulong changed = previous ^ current;
        if (changed == 0)
            return;

        DispatchButtonTransition(entity, pawn, changed, previous, ButtonForward, "PressedForward", "UnpressedForward");
        DispatchButtonTransition(entity, pawn, changed, previous, ButtonMoveLeft, "PressedMoveLeft", "UnpressedMoveLeft");
        DispatchButtonTransition(entity, pawn, changed, previous, ButtonBack, "PressedBack", "UnpressedBack");
        DispatchButtonTransition(entity, pawn, changed, previous, ButtonMoveRight, "PressedMoveRight", "UnpressedMoveRight");
        DispatchButtonTransition(entity, pawn, changed, previous, ButtonAttack, "PressedAttack", "UnpressedAttack");
        DispatchButtonTransition(entity, pawn, changed, previous, ButtonAttack2, "PressedAttack2", "UnpressedAttack2");
        DispatchButtonTransition(entity, pawn, changed, previous, ButtonSpeed, "PressedSpeed", "UnpressedSpeed");
        DispatchButtonTransition(entity, pawn, changed, previous, ButtonDuck, "PressedDuck", "UnpressedDuck");
    }

    private static void DispatchButtonTransition(
        CBaseEntity entity,
        CCSPlayerPawn pawn,
        ulong changed,
        ulong previous,
        ulong button,
        string pressedValue,
        string unpressedValue)
    {
        if ((changed & button) == 0)
            return;

        entity.AcceptInput("InValue", (previous & button) != 0 ? unpressedValue : pressedValue, pawn, entity, 0);
    }

    private static bool TryResolveActivatorPawn(CEntityInstance? activator, out CCSPlayerPawn pawn)
    {
        pawn = null!;
        if (activator is null || !activator.IsValid || !string.Equals(activator.DesignerName, "player", StringComparison.Ordinal))
            return false;

        var resolved = activator.As<CCSPlayerPawn>();
        if (!resolved.Valid())
            return false;

        pawn = resolved;
        return true;
    }

    private static bool IsGameUiEntity(CEntityInstance? entityInstance)
    {
        if (entityInstance is null || !entityInstance.IsValid)
            return false;

        var designerName = entityInstance.DesignerName;
        if (string.Equals(designerName, "game_ui", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!string.Equals(designerName, "logic_case", StringComparison.OrdinalIgnoreCase))
            return false;

        var privateVScripts = entityInstance.PrivateVScripts;
        return !string.IsNullOrWhiteSpace(privateVScripts)
            && privateVScripts.Contains("game_ui", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryReadButtonSnapshot(CCSPlayerPawn pawn, out ulong buttons0, out ulong buttons2)
    {
        var buttonStates = pawn.MovementServices?.Buttons?.ButtonStates;
        if (buttonStates is null)
        {
            buttons0 = 0;
            buttons2 = 0;
            return false;
        }

        buttons0 = buttonStates[0];
        buttons2 = buttonStates[2];
        return true;
    }

    private static void TryRestorePlayerFlags(CCSPlayerPawn? pawn, bool clearAtControls)
    {
        if (!clearAtControls || !pawn.Valid())
            return;

        if ((pawn.Flags & EntityFlagAtControls) == 0)
            return;

        pawn.Flags &= ~EntityFlagAtControls;
        pawn.FlagsUpdated();
    }

    private void ClearTrackedStatesByPlayerId(int playerId)
    {
        if (_trackedGameUis.Count == 0)
            return;

        _scratchKeys.Clear();
        foreach (var (key, state) in _trackedGameUis)
        {
            if (state.PlayerId == playerId)
                _scratchKeys.Add(key);
        }

        for (int i = 0; i < _scratchKeys.Count; i++)
            ReleaseTrackedState(_scratchKeys[i], sendPlayerOff: false);

        _scratchKeys.Clear();
    }

    private void ReleaseTrackedStatesForPlayer(int playerId, uint exceptEntityKey)
    {
        if (_trackedGameUis.Count == 0)
            return;

        _scratchKeys.Clear();
        foreach (var (key, state) in _trackedGameUis)
        {
            if (state.PlayerId == playerId && key != exceptEntityKey)
                _scratchKeys.Add(key);
        }

        for (int i = 0; i < _scratchKeys.Count; i++)
            ReleaseTrackedState(_scratchKeys[i], sendPlayerOff: true);

        _scratchKeys.Clear();
    }

    private void ClearAllTrackedStates()
    {
        if (_trackedGameUis.Count == 0)
        {
            DetachWorldUpdate();
            return;
        }

        foreach (var state in _trackedGameUis.Values)
            TryRestorePlayerFlags(state.PawnHandle.Value, state.FreezeApplied);

        _trackedGameUis.Clear();
        _scratchKeys.Clear();
        DetachWorldUpdate();
    }

    private void ReleaseTrackedState(uint entityKey, bool sendPlayerOff, CBaseEntity? entityOverride = null)
    {
        if (!_trackedGameUis.Remove(entityKey, out var state))
            return;

        var entity = entityOverride ?? state.EntityHandle.Value;
        var pawn = state.PawnHandle.Value;
        if (pawn.Valid())
        {
            TryRestorePlayerFlags(pawn, state.FreezeApplied);

            if (sendPlayerOff && entity is not null && entity.IsValid)
            {
                QueueEntityInput(
                    state.EntityHandle,
                    "InValue",
                    Core.EntitySystem.GetRefEHandle((CBaseEntity)pawn),
                    "PlayerOff");
            }
        }

        SyncWorldUpdateHook();
    }

    private void QueueEntityInput(
        CHandle<CBaseEntity> entityHandle,
        string inputName,
        CHandle<CBaseEntity> activatorHandle = default,
        string value = "")
    {
        if (!entityHandle.IsValid)
            return;

        Core.Scheduler.NextTick(() =>
        {
            if (!Installed || !Enabled)
                return;

            try
            {
                var entity = entityHandle.Value;
                if (entity is null || !entity.IsValid)
                    return;

                var activator = activatorHandle.IsValid ? activatorHandle.Value : null;
                if (activator is not null && !activator.IsValid)
                    activator = null;

                entity.AcceptInput(inputName, value, activator, entity, 0);
            }
            catch (Exception ex)
            {
                Logger.LogDebug(ex, "{ServiceName} 延迟执行实体输入 {InputName} 失败。", ServiceName, inputName);
            }
        });
    }
}
