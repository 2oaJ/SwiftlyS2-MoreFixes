using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.GameEventDefinitions;
using SwiftlyS2.Shared.Players;
using SwiftlyS2.Shared.SteamAPI;
using ZombiEden.CS2.SwiftlyS2.Fixes.Interface;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl.Mapping;

/// <summary>
/// 玩家 Steam 授权、入服或切图后向服务端派发带自定义 steam_id 字段的 player_connect 事件供地图脚本监听。
/// </summary>
public sealed class ScriptListenerService(ISwiftlyCore core, ILogger<ScriptListenerService> logger) : IGameFixService
{
    public string ServiceName => "ScriptListener";

    private bool _installed;
    private CancellationTokenSource? _mapLoadDispatchCts;

    public void Install()
    {
        if (_installed)
            return;

        core.Event.OnClientSteamAuthorize += OnClientSteamAuthorize;
        core.Event.OnClientPutInServer += OnClientPutInServer;
        core.Event.OnMapLoad += OnMapLoad;
        core.Event.OnMapUnload += OnMapUnload;
        _installed = true;
        logger.LogInformation("{ServiceName} 安装完成。", ServiceName);
    }

    public void Uninstall()
    {
        var wasInstalled = _installed;
        _installed = false;

        CancelPendingMapDispatch();
        core.Event.OnClientSteamAuthorize -= OnClientSteamAuthorize;
        core.Event.OnClientPutInServer -= OnClientPutInServer;
        core.Event.OnMapLoad -= OnMapLoad;
        core.Event.OnMapUnload -= OnMapUnload;

        if (wasInstalled)
            logger.LogInformation("{ServiceName} 已卸载。", ServiceName);
    }

    private void OnClientSteamAuthorize(IOnClientSteamAuthorizeEvent @event)
    {
        if (!_installed)
            return;

        var player = core.PlayerManager.GetPlayer(@event.PlayerId);
        if (player is null || player.IsFakeClient)
            return;

        var sessionId = player.SessionId;
        if (sessionId == 0 || !core.PlayerManager.IsSessionIdValid(sessionId))
            return;

        if (!TryFirePlayerConnect(player))
        {
            // 早期 Steam 授权阶段 Controller 可能尚未就绪，延至下一帧补发一次
            core.Scheduler.NextWorldUpdate(() =>
            {
                if (!_installed)
                    return;

                var livePlayer = core.PlayerManager.GetPlayerFromSessionId(sessionId);
                if (livePlayer is not null && !livePlayer.IsFakeClient)
                    TryFirePlayerConnect(livePlayer);
            });
        }
    }

    private void OnClientPutInServer(IOnClientPutInServerEvent @event)
    {
        if (!_installed || @event.Kind != ClientKind.Player)
            return;

        var player = core.PlayerManager.GetPlayer(@event.PlayerId);
        if (player is null || player.IsFakeClient)
            return;

        var sessionId = player.SessionId;
        if (sessionId == 0 || !core.PlayerManager.IsSessionIdValid(sessionId))
            return;

        core.Scheduler.NextWorldUpdate(() =>
        {
            if (!_installed)
                return;

            var livePlayer = core.PlayerManager.GetPlayerFromSessionId(sessionId);
            if (livePlayer is not null && !livePlayer.IsFakeClient)
                TryFirePlayerConnect(livePlayer);
        });
    }

    private void OnMapLoad(IOnMapLoadEvent @event)
    {
        if (!_installed)
            return;

        CancelPendingMapDispatch();
        // 切图后延迟补发，确保地图 point_script 已绑定并启用 logic_eventlistener
        _mapLoadDispatchCts = core.Scheduler.DelayBySeconds(1.5f, () =>
        {
            if (!_installed)
                return;

            foreach (var player in core.PlayerManager.GetAllPlayers())
            {
                if (player is null || player.IsFakeClient)
                    continue;

                TryFirePlayerConnect(player);
            }
        });
    }

    private void OnMapUnload(IOnMapUnloadEvent @event)
    {
        CancelPendingMapDispatch();
    }

    private void CancelPendingMapDispatch()
    {
        var cts = _mapLoadDispatchCts;
        _mapLoadDispatchCts = null;
        if (cts is null)
            return;

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private bool TryFirePlayerConnect(IPlayer player)
    {
        var sessionId = player.SessionId;
        if (sessionId == 0 || !core.PlayerManager.IsSessionIdValid(sessionId))
            return false;

        var steamId = player.SteamID;
        if (!new CSteamID(steamId).IsValid())
            return false;

        if (!HasValidController(player))
            return false;

        core.GameEvent.FireToServer<EventPlayerConnect>(e =>
        {
            e.Name = player.Name;
            e.UserId = player.Slot;
            e.Bot = false;
            // CS2 会剔除 logic_eventlistener 中的 xuid/networkid，且 JS 无法无损解析 uint64，因此写入自定义字符串键
            e.Accessor.SetString("steam_id", steamId.ToString());
        });

        return true;
    }

    private static bool HasValidController(IPlayer player)
    {
        try
        {
            var controller = player.Controller;
            return controller is not null && controller.IsValid;
        }
        catch
        {
            return false;
        }
    }
}
