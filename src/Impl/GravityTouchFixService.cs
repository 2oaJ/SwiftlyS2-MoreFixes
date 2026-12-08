using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.GameHooks;
using SwiftlyS2.Shared.Memory;
using SwiftlyS2.Shared.SchemaDefinitions;
using ZombiEden.CS2.SwiftlyS2.Fixes.Interface;
using static ZombiEden.CS2.SwiftlyS2.Fixes.Extensions;
using static ZombiEden.CS2.SwiftlyS2.Fixes.Sdk.GameTypes;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl;

/// <summary>
/// 重力触发修复（参考 CS2Fixes: CTriggerGravityHandler）。
/// </summary>
public unsafe sealed class GravityTouchFixService(
    ISwiftlyCore core,
    ILogger<GravityTouchFixService> logger) : IGameFixService
{
    private delegate void CTriggerGravity_GravityTouchDelegate(nint pEntity, nint pOther);
    private delegate void CTriggerGravity_PrecacheDelegate(nint pEntity, CEntityPrecacheContext* pContext);
    private delegate void CBaseEntity_SetGravityScaleDelegate(nint pEntity, float flGravityScale);

    private const float DefaultGravityScale = 1.0f;

    public string ServiceName => "GravityTouchFix";

    private readonly ManagedDetour<CTriggerGravity_GravityTouchDelegate> _gravityTouchDetour = new();
    private readonly ManagedDetour<CTriggerGravity_PrecacheDelegate> _precacheDetour = new();
    private readonly Dictionary<uint, float> _gravityMap = [];
    private readonly Dictionary<uint, float> _entityGravityCache = [];

    private IUnmanagedFunction<CBaseEntity_SetGravityScaleDelegate>? _setGravityScaleFunc;
    private bool _installed;
    private bool _endTouchAttached;

    public void Install()
    {
        if (_installed)
        {
            logger.LogWarning("{ServiceName} 已安装，跳过重复安装。", ServiceName);
            return;
        }

        try
        {
            ResolveSetGravityScaleFunction();

            _gravityTouchDetour.AttachBySignature(core, "CTriggerGravity::GravityTouch", original =>
                (pEntity, pOther) =>
                {
                    if (HandleGravityTouching(pEntity, pOther))
                        return;

                    original()(pEntity, pOther);
                });

            try
            {
                _precacheDetour.AttachByVTable(core, "server", "CTriggerGravity", "CBaseEntity::Precache", original =>
                    (pEntity, pContext) =>
                    {
                        original()(pEntity, pContext);
                        if (pContext != null && pContext->m_pKeyValues != 0)
                            OnPrecache(pContext->m_pKeyValues);
                    });
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "{ServiceName} Precache hook 安装失败（非致命）。", ServiceName);
            }

            core.Event.OnMapLoad += OnMapReset;
            core.Event.OnMapUnload += OnMapUnload;
            _installed = true;

            logger.LogInformation("{ServiceName} 安装完成。", ServiceName);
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
        var wasInstalled = _installed;
        _installed = false;

        try { _gravityTouchDetour.Detach(); }
        catch (Exception ex) { logger.LogError(ex, "卸载 {ServiceName} GravityTouch hook 失败。", ServiceName); }

        try { _precacheDetour.Detach(); }
        catch (Exception ex) { logger.LogError(ex, "卸载 {ServiceName} Precache hook 失败。", ServiceName); }

        DetachEndTouchHook();

        try { core.Event.OnMapLoad -= OnMapReset; } catch { }
        try { core.Event.OnMapUnload -= OnMapUnload; } catch { }

        _setGravityScaleFunc = null;
        _gravityMap.Clear();
        _entityGravityCache.Clear();

        if (wasInstalled)
            logger.LogInformation("{ServiceName} 已卸载。", ServiceName);
    }

    private void ResolveSetGravityScaleFunction()
    {
        try
        {
            var sig = core.GameData.GetSignature("CBaseEntity::SetGravityScale");
            if (sig != 0)
                _setGravityScaleFunc = core.Memory.GetUnmanagedFunctionByAddress<CBaseEntity_SetGravityScaleDelegate>(sig);

            if (_setGravityScaleFunc is null)
                logger.LogWarning("{ServiceName} 未找到 CBaseEntity::SetGravityScale 签名，将回退原版重力逻辑。", ServiceName);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{ServiceName} 初始化 SetGravityScale 失败。", ServiceName);
        }
    }

    private void AttachEndTouchHook()
    {
        if (_endTouchAttached)
            return;

        core.GameHooks.Entities.EndTouch.Post += OnEndTouchPost;
        _endTouchAttached = true;
    }

    private void DetachEndTouchHook()
    {
        if (!_endTouchAttached)
            return;

        try { core.GameHooks.Entities.EndTouch.Post -= OnEndTouchPost; }
        catch (Exception ex) { logger.LogError(ex, "卸载 {ServiceName} EndTouch hook 失败。", ServiceName); }
        finally { _endTouchAttached = false; }
    }

    private void OnMapReset(IOnMapLoadEvent @event) => ClearMapState();

    private void OnMapUnload(IOnMapUnloadEvent @event) => ClearMapState();

    private void ClearMapState()
    {
        _gravityMap.Clear();
        _entityGravityCache.Clear();
        DetachEndTouchHook();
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
        AttachEndTouchHook();
    }

    private bool HandleGravityTouching(nint pEntity, nint pOther)
    {
        if (_gravityMap.Count == 0 || _setGravityScaleFunc is null || pEntity == 0 || pOther == 0)
            return false;

        try
        {
            var entity = core.Memory.ToSchemaClass<CBaseEntity>(pEntity);
            var other = core.Memory.ToSchemaClass<CBaseEntity>(pOther);
            if (entity is null || !entity.IsValid || other is null || !other.IsValid)
                return false;

            if (!TryGetTriggerGravity(entity, out var gravity))
                return false;

            if (!string.Equals(other.DesignerName, "player", StringComparison.Ordinal))
                return false;

            var pawn = other.As<CCSPlayerPawn>();
            if (!pawn.IsPlayerAlive())
                return false;

            SetGravityScale(pawn, gravity);
            logger.LogTrace("{ServiceName} 已应用重力 {Gravity}", ServiceName, gravity);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{ServiceName} 处理 GravityTouch 异常。", ServiceName);
            return false;
        }
    }

    private void OnEndTouchPost(ref EndTouchEntityPostContext ctx)
    {
        if (_gravityMap.Count == 0 || _setGravityScaleFunc is null)
            return;

        try
        {
            var trigger = ctx.Params.Entity;
            var other = ctx.Params.OtherEntity;
            if (trigger is null || !trigger.IsValid || other is null || !other.IsValid)
                return;

            var handleRaw = trigger.Entity?.EntityHandle.Raw ?? 0u;
            if (handleRaw == 0u || (!_entityGravityCache.ContainsKey(handleRaw) &&
                !string.Equals(trigger.DesignerName, "trigger_gravity", StringComparison.Ordinal)))
            {
                return;
            }

            if (!string.Equals(other.DesignerName, "player", StringComparison.Ordinal))
                return;

            var pawn = other.As<CCSPlayerPawn>();
            if (!pawn.IsPlayerAlive())
                return;

            SetGravityScale(pawn, DefaultGravityScale);
            logger.LogTrace("{ServiceName} EndTouch 已恢复默认重力。", ServiceName);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{ServiceName} 处理 EndTouch 异常。", ServiceName);
        }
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
