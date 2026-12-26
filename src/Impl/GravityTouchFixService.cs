using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.GameHooks;
using SwiftlyS2.Shared.Memory;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.SchemaDefinitions;
using static ZombiEden.CS2.SwiftlyS2.Fixes.Extensions;
using static ZombiEden.CS2.SwiftlyS2.Fixes.Sdk.GameTypes;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl;

/// <summary>
/// 重力触发修复（参考 CS2Fixes: CTriggerGravityHandler）。
/// 支持 ConVar 动态开关与重叠重力区栈恢复。
/// </summary>
public unsafe sealed class GravityTouchFixService(
    ISwiftlyCore core,
    ILogger<GravityTouchFixService> logger)
    : ToggleableGameFixServiceBase(core, logger)
{
    private delegate void CTriggerGravity_GravityTouchDelegate(nint pEntity, nint pOther);
    private delegate void CTriggerGravity_PrecacheDelegate(nint pEntity, CEntityPrecacheContext* pContext);
    private delegate void CBaseEntity_SetGravityScaleDelegate(nint pEntity, float flGravityScale);

    private const float DefaultGravityScale = 1.0f;

    public override string ServiceName => "GravityTouchFix";
    protected override string ConVarName => "sw_gravity_touch_fix_enable";
    protected override string ConVarDescription => "启用 trigger_gravity 重力触发修复";
    protected override bool DefaultEnabled => true;

    private readonly ManagedDetour<CTriggerGravity_GravityTouchDelegate> _gravityTouchDetour = new();
    private readonly ManagedDetour<CTriggerGravity_PrecacheDelegate> _precacheDetour = new();
    private readonly Dictionary<uint, float> _gravityMap = [];
    private readonly Dictionary<uint, float> _entityGravityCache = [];

    // 记录玩家当前处于的重叠重力区栈，避免离开单个区域时误重置仍在接触的其他重力区
    private readonly Dictionary<uint, List<(uint TriggerHandle, float Gravity)>> _playerGravityStacks = [];

    private IUnmanagedFunction<CBaseEntity_SetGravityScaleDelegate>? _setGravityScaleFunc;

    protected override void OnInstall()
    {
        var sig = Core.GameData.GetSignature("CBaseEntity::SetGravityScale");
        if (sig == 0)
            throw new InvalidOperationException("未找到 CBaseEntity::SetGravityScale 签名。");

        _setGravityScaleFunc = Core.Memory.GetUnmanagedFunctionByAddress<CBaseEntity_SetGravityScaleDelegate>(sig)
            ?? throw new InvalidOperationException("无法创建 CBaseEntity::SetGravityScale 调用句柄。");

        // Precache 在地图加载时持续采集重力配置，避免运行中关闭再开启 ConVar 丢失当前地图重力表
        try
        {
            _precacheDetour.AttachByVTable(Core, "server", "CTriggerGravity", "CBaseEntity::Precache", original =>
                (pEntity, pContext) =>
                {
                    original()(pEntity, pContext);
                    if (pContext != null && pContext->m_pKeyValues != 0)
                        OnPrecache(pContext->m_pKeyValues);
                });
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "{ServiceName} Precache hook 安装失败（非致命）。", ServiceName);
        }

        Core.Event.OnMapLoad += OnMapLoad;
        Core.Event.OnMapUnload += OnMapUnload;
    }

    protected override void OnEnable()
    {
        _gravityTouchDetour.AttachBySignature(Core, "CTriggerGravity::GravityTouch", original =>
            (pEntity, pOther) =>
            {
                if (HandleGravityTouching(pEntity, pOther))
                    return;

                original()(pEntity, pOther);
            });

        Core.GameHooks.Entities.EndTouch.Post += OnEndTouchPost;
    }

    protected override void OnDisable()
    {
        _gravityTouchDetour.Detach();
        Core.GameHooks.Entities.EndTouch.Post -= OnEndTouchPost;
        _playerGravityStacks.Clear();
    }

    protected override void OnUninstall()
    {
        _precacheDetour.Detach();
        Core.Event.OnMapLoad -= OnMapLoad;
        Core.Event.OnMapUnload -= OnMapUnload;

        _setGravityScaleFunc = null;
        _gravityMap.Clear();
        _entityGravityCache.Clear();
        _playerGravityStacks.Clear();
    }

    private void OnMapLoad(IOnMapLoadEvent @event)
    {
        _entityGravityCache.Clear();
        _playerGravityStacks.Clear();
    }

    private void OnMapUnload(IOnMapUnloadEvent @event)
    {
        _gravityMap.Clear();
        _entityGravityCache.Clear();
        _playerGravityStacks.Clear();
    }

    private void OnPrecache(nint pEntityKv)
    {
        var hammerUniqueId = NativeCEntityKeyValues__GetString(pEntityKv, "hammerUniqueId");
        if (string.IsNullOrEmpty(hammerUniqueId))
            return;

        var classname = NativeCEntityKeyValues__GetString(pEntityKv, "classname");
        if (!string.Equals(classname, "trigger_gravity", StringComparison.Ordinal))
            return;

        var hash = HashHammerUniqueId(hammerUniqueId);
        if (hash == EntityUniqueInvalid)
            return;

        _gravityMap[hash] = NativeCEntityKeyValues__GetFloat(pEntityKv, "gravity");
    }

    private bool HandleGravityTouching(nint pEntity, nint pOther)
    {
        if (_gravityMap.Count == 0 || pEntity == 0 || pOther == 0)
            return false;

        try
        {
            var entity = Core.Memory.ToSchemaClass<CBaseEntity>(pEntity);
            var other = Core.Memory.ToSchemaClass<CBaseEntity>(pOther);
            if (entity is null || !entity.IsValid || other is null || !other.IsValid)
                return false;

            if (!TryGetTriggerGravity(entity, out var gravity))
                return false;

            if (!string.Equals(other.DesignerName, "player", StringComparison.Ordinal))
                return false;

            var pawn = other.As<CCSPlayerPawn>();
            if (!pawn.IsPlayerAlive())
                return false;

            var pawnHandle = pawn.Entity?.EntityHandle.Raw ?? 0u;
            var triggerHandle = entity.Entity?.EntityHandle.Raw ?? 0u;
            if (pawnHandle != 0u && triggerHandle != 0u)
                PushOrUpdatePlayerGravity(pawnHandle, triggerHandle, gravity);

            SetGravityScale(pawn, gravity);
            Logger.LogTrace("{ServiceName} 已应用重力 {Gravity}", ServiceName, gravity);
            return true;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "{ServiceName} 处理 GravityTouch 异常。", ServiceName);
            return false;
        }
    }

    private void OnEndTouchPost(ref EndTouchEntityPostContext ctx)
    {
        try
        {
            var trigger = ctx.Params.Entity;
            var other = ctx.Params.OtherEntity;
            if (trigger is null || !trigger.IsValid || other is null || !other.IsValid)
                return;

            if (!string.Equals(trigger.DesignerName, "trigger_gravity", StringComparison.Ordinal) ||
                !string.Equals(other.DesignerName, "player", StringComparison.Ordinal))
            {
                return;
            }

            var pawn = other.As<CCSPlayerPawn>();
            if (!pawn.IsPlayerAlive())
                return;

            var targetGravity = DefaultGravityScale;
            var pawnHandle = pawn.Entity?.EntityHandle.Raw ?? 0u;
            var triggerHandle = trigger.Entity?.EntityHandle.Raw ?? 0u;
            if (pawnHandle != 0u && triggerHandle != 0u)
                targetGravity = PopPlayerGravity(pawnHandle, triggerHandle);

            // 若仍处于其他重叠重力区则恢复对应重力，否则恢复默认重力
            SetGravityScale(pawn, targetGravity);
            Logger.LogTrace("{ServiceName} EndTouch 已恢复重力 {Gravity}。", ServiceName, targetGravity);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "{ServiceName} 处理 EndTouch 异常。", ServiceName);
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
            return DefaultGravityScale;

        for (int i = stack.Count - 1; i >= 0; i--)
        {
            var item = stack[i];
            var hTrigger = new CHandle<CBaseEntity>(item.TriggerHandle);
            if (item.TriggerHandle == triggerHandle || !hTrigger.IsValid || hTrigger.Value is null)
                stack.RemoveAt(i);
        }

        if (stack.Count == 0)
        {
            _playerGravityStacks.Remove(pawnHandle);
            return DefaultGravityScale;
        }

        return stack[^1].Gravity;
    }

    private bool TryGetTriggerGravity(CBaseEntity entity, out float gravity)
    {
        var handleRaw = entity.Entity?.EntityHandle.Raw ?? 0u;
        if (handleRaw != 0u && _entityGravityCache.TryGetValue(handleRaw, out gravity))
            return true;

        var hash = entity.GetEntityUniqueHash();
        if (hash == EntityUniqueInvalid || !_gravityMap.TryGetValue(hash, out gravity))
        {
            gravity = 0f;
            return false;
        }

        if (handleRaw != 0u)
            _entityGravityCache[handleRaw] = gravity;

        return true;
    }

    private void SetGravityScale(CBaseEntity entity, float gravityScale)
    {
        if (_setGravityScaleFunc is null || !entity.IsValid)
            return;

        // 先调用原生函数，避免预先写入相同值导致原生函数早退跳过内部同步
        _setGravityScaleFunc.Call(entity.Address, gravityScale);

        if (entity.GravityScale != gravityScale)
        {
            entity.GravityScale = gravityScale;
            entity.GravityScaleUpdated();
        }

        if (entity.ActualGravityScale != gravityScale)
            entity.ActualGravityScale = gravityScale;
    }
}
