using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.GameEventDefinitions;
using SwiftlyS2.Shared.Players;
using SwiftlyS2.Shared.SteamAPI;
using ZombiEden.CS2.SwiftlyS2.Fixes.Interface;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl.Mapping;

/// <summary>
/// 玩家 Steam 授权后向服务端派发带自定义 steam_id 字段的 player_connect 事件供地图脚本监听。
/// </summary>
public sealed class ScriptListenerService(ISwiftlyCore core, ILogger<ScriptListenerService> logger) : IGameFixService
{
    public string ServiceName => "ScriptListener";

    private bool _installed;

    public void Install()
    {
        if (_installed)
            return;

        core.Event.OnClientSteamAuthorize += OnClientSteamAuthorize;
        _installed = true;
        logger.LogInformation("{ServiceName} 安装完成。", ServiceName);
    }

    public void Uninstall()
    {
        var wasInstalled = _installed;
        _installed = false;

        core.Event.OnClientSteamAuthorize -= OnClientSteamAuthorize;

        if (wasInstalled)
            logger.LogInformation("{ServiceName} 已卸载。", ServiceName);
    }

    private void OnClientSteamAuthorize(IOnClientSteamAuthorizeEvent @event)
    {
        var player = core.PlayerManager.GetPlayer(@event.PlayerId);
        if (player is null || player.IsFakeClient)
            return;

        var sessionId = player.SessionId;
        if (sessionId == 0 || !core.PlayerManager.IsSessionIdValid(sessionId))
            return;

        var steamId = player.SteamID;
        if (!new CSteamID(steamId).IsValid())
            return;

        if (!HasValidController(player))
            return;

        core.GameEvent.FireToServer<EventPlayerConnect>(e =>
        {
            e.Name = player.Name;
            e.UserId = player.Slot;
            e.Bot = false;
            // CS2 会剔除 logic_eventlistener 中的 xuid/networkid，且 JS 无法无损解析 uint64，因此写入自定义字符串键
            e.Accessor.SetString("steam_id", steamId.ToString());
        });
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
