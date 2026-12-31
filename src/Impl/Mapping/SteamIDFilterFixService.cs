using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Convars;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.GameEventDefinitions;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.Players;
using SwiftlyS2.Shared.SchemaDefinitions;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl.Mapping;

/// <summary>
/// 为玩家 Pawn 与 Controller 添加 UnauthorizedSteamID 属性，供地图 filter 使用；
/// 同时提供 cs2f_map_steamids_enable 兼容 ConVar 供工坊地图脚本探测 SteamID 模式。
/// </summary>
public sealed class SteamIDFilterFixService(ISwiftlyCore core, ILogger<SteamIDFilterFixService> logger)
    : ToggleableGameFixServiceBase(core, logger)
{
    private const string CompatConVarName = "cs2f_map_steamids_enable";

    private Guid? _eventPlayerSpawnId;
    private IConVar<int>? _compatConVar;
    private bool _syncingCompatConVar;

    public override string ServiceName => "SteamIDFilterFix";
    protected override string ConVarName => "sw_map_steamids_enable";
    protected override string ConVarDescription => "启用 steamid 过滤";
    protected override bool DefaultEnabled => true;

    protected override void OnInstall()
    {
        _compatConVar = Core.ConVar.CreateOrFind(
            CompatConVarName,
            "兼容 CS2Fixes：向地图脚本声明已启用 SteamID（与 sw_map_steamids_enable 同步，0/1）",
            DefaultEnabled ? 1 : 0,
            ConvarFlags.SERVER_CAN_EXECUTE);
        Core.Event.OnConVarValueChanged += OnCompatConVarValueChanged;
    }

    protected override void OnUninstall()
    {
        Core.Event.OnConVarValueChanged -= OnCompatConVarValueChanged;
        _compatConVar = null;
    }

    protected override void OnEnable()
    {
        SyncCompatConVar(true);
        Core.Event.OnClientSteamAuthorize += OnClientSteamAuthorize;
        _eventPlayerSpawnId = Core.GameEvent.HookPost<EventPlayerSpawn>(OnPlayerSpawnPost);
    }

    protected override void OnDisable()
    {
        SyncCompatConVar(false);
        Core.Event.OnClientSteamAuthorize -= OnClientSteamAuthorize;

        if (_eventPlayerSpawnId.HasValue)
        {
            Core.GameEvent.Unhook(_eventPlayerSpawnId.Value);
            _eventPlayerSpawnId = null;
        }
    }

    private void SyncCompatConVar(bool enabled)
    {
        var target = enabled ? 1 : 0;
        if (_compatConVar is null || _syncingCompatConVar || _compatConVar.Value == target)
            return;

        _syncingCompatConVar = true;
        try
        {
            _compatConVar.Value = target;
        }
        finally
        {
            _syncingCompatConVar = false;
        }
    }

    private void OnCompatConVarValueChanged(IOnConVarValueChanged @event)
    {
        if (!Installed || _syncingCompatConVar || EnableConVar is null)
            return;

        if (!string.Equals(@event.ConVarName, CompatConVarName, StringComparison.Ordinal))
            return;

        if (!Extensions.TryParseConVarBool(@event.NewValue, out var newValue))
        {
            Logger.LogWarning("{ServiceName} 收到无法解析的兼容 ConVar 值 ({ConVar}): {Value}", ServiceName, CompatConVarName, @event.NewValue);
            return;
        }

        if (EnableConVar.Value == newValue)
            return;

        _syncingCompatConVar = true;
        try
        {
            EnableConVar.Value = newValue;
            SetEnabledState(newValue);
        }
        finally
        {
            _syncingCompatConVar = false;
        }
    }

    private HookResult OnPlayerSpawnPost(EventPlayerSpawn @event)
    {
        var entity = @event.UserIdController?.Entity;
        if (entity is null)
            return HookResult.Continue;

        var hController = new CHandle<CCSPlayerController>(entity.EntityHandle.Raw);
        Core.Scheduler.NextTick(() =>
        {
            if (!Installed || !Enabled)
                return;

            var controller = hController.Value;
            if (controller is null || !controller.IsValid)
                return;

            SetSteamIdAttribute(controller.ToPlayer());
        });

        return HookResult.Continue;
    }

    private void OnClientSteamAuthorize(IOnClientSteamAuthorizeEvent @event)
    {
        SetSteamIdAttribute(Core.PlayerManager.GetPlayer(@event.PlayerId));
    }

    private void SetSteamIdAttribute(IPlayer? player)
    {
        if (player is null || player.IsFakeClient)
            return;

        var sessionId = player.SessionId;
        if (sessionId == 0 || !Core.PlayerManager.IsSessionIdValid(sessionId))
            return;

        CCSPlayerController? controller;
        try
        {
            controller = player.Controller;
        }
        catch
        {
            return;
        }

        if (controller is null || !controller.IsValid)
            return;

        var steamId = player.UnauthorizedSteamID.ToString();
        controller.AcceptInput("AddAttribute", steamId);

        var pawn = controller.PlayerPawn.Value;
        if (pawn.Valid())
            pawn.AcceptInput("AddAttribute", steamId);
    }
}
