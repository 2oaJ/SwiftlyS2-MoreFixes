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

    public void Install()
    {
        if (_installed)
            return;

        var sig = core.GameData.GetSignature("CBaseEntity::SetGravityScale");
        if (sig == 0)
            throw new InvalidOperationException("未找到 CBaseEntity::SetGravityScale 签名。");

        _setGravityScaleFunc = core.Memory.GetUnmanagedFunctionByAddress<CBaseEntity_SetGravityScaleDelegate>(sig)
            ?? throw new InvalidOperationException("无法创建 CBaseEntity::SetGravityScale 调用句柄。");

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

        core.Event.OnMapUnload += OnMapUnload;
        core.GameHooks.Entities.EndTouch.Post += OnEndTouchPost;
        _installed = true;

        logger.LogInformation("{ServiceName} 安装完成。", ServiceName);
    }

    public void Uninstall()
    {
        var wasInstalled = _installed;
        _installed = false;

        _gravityTouchDetour.Detach();
        _precacheDetour.Detach();
        core.GameHooks.Entities.EndTouch.Post -= OnEndTouchPost;
        core.Event.OnMapUnload -= OnMapUnload;

        _setGravityScaleFunc = null;
        _gravityMap.Clear();
        _entityGravityCache.Clear();

        if (wasInstalled)
            logger.LogInformation("{ServiceName} 已卸载。", ServiceName);
    }

    private void OnMapUnload(IOnMapUnloadEvent @event)
    {
        _gravityMap.Clear();
        _entityGravityCache.Clear();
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
        // 先调用原生函数，避免预先写入相同值导致原生函数早退跳过内部同步
        _setGravityScaleFunc!.Call(entity.Address, gravityScale);

        if (entity.GravityScale != gravityScale)
        {
            entity.GravityScale = gravityScale;
            entity.GravityScaleUpdated();
        }

        if (entity.ActualGravityScale != gravityScale)
            entity.ActualGravityScale = gravityScale;
    }
}
