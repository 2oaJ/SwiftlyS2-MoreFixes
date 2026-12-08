using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.GameEventDefinitions;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.Players;
using SwiftlyS2.Shared.SchemaDefinitions;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl.Mapping;

/// <summary>
/// 为玩家 Pawn 与 Controller 添加 UnauthorizedSteamID 属性，供地图 filter 使用。
/// </summary>
public sealed class SteamIDFilterFixService(ISwiftlyCore core, ILogger<SteamIDFilterFixService> logger)
    : ToggleableGameFixServiceBase(core, logger)
{
    private Guid? _eventPlayerSpawnId;
    private bool _authorizeAttached;

    public override string ServiceName => "SteamIDFilterFix";
    protected override string ConVarName => "sw_map_steamids_enable";
    protected override string ConVarDescription => "启用 steamid 过滤";
    protected override bool DefaultEnabled => true;

    protected override void OnEnable()
    {
        try
        {
            if (!_authorizeAttached)
            {
                Core.Event.OnClientSteamAuthorize += OnClientSteamAuthorize;
                _authorizeAttached = true;
            }

            if (!_eventPlayerSpawnId.HasValue)
                _eventPlayerSpawnId = Core.GameEvent.HookPost<EventPlayerSpawn>(OnPlayerSpawnPost);
        }
        catch
        {
            OnDisable();
            throw;
        }
    }

    protected override void OnDisable()
    {
        if (_authorizeAttached)
        {
            Core.Event.OnClientSteamAuthorize -= OnClientSteamAuthorize;
            _authorizeAttached = false;
        }

        if (_eventPlayerSpawnId.HasValue)
        {
            var id = _eventPlayerSpawnId.Value;
            _eventPlayerSpawnId = null;
            Core.GameEvent.Unhook(id);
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

    private static void SetSteamIdAttribute(IPlayer? player)
    {
        if (player is null || !player.IsValid || player.IsFakeClient)
            return;

        var controller = player.Controller;
        if (controller is null || !controller.IsValid)
            return;

        var pawn = controller.PlayerPawn.Value;
        if (!pawn.Valid())
            return;

        var steamId = player.UnauthorizedSteamID.ToString();
        pawn.AcceptInput("AddAttribute", steamId);
        controller.AcceptInput("AddAttribute", steamId);
    }
}
