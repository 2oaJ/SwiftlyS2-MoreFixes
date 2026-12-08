using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.GameEventDefinitions;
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
        {
            logger.LogWarning("{ServiceName} 已安装，跳过重复安装。", ServiceName);
            return;
        }

        try
        {
            core.Event.OnClientSteamAuthorize += OnClientSteamAuthorize;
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

        try { core.Event.OnClientSteamAuthorize -= OnClientSteamAuthorize; }
        catch (Exception ex) { logger.LogError(ex, "卸载 {ServiceName} 失败。", ServiceName); }

        if (wasInstalled)
            logger.LogInformation("{ServiceName} 已卸载。", ServiceName);
    }

    private void OnClientSteamAuthorize(IOnClientSteamAuthorizeEvent @event)
    {
        var player = core.PlayerManager.GetPlayer(@event.PlayerId);
        if (player is null || !player.IsValid || player.IsFakeClient || player.Controller is null)
            return;

        core.GameEvent.FireToServer<EventPlayerConnect>(e =>
        {
            e.Name = player.Name;
            e.UserId = player.Slot;
            e.Bot = false;
            // CS2 会剔除 logic_eventlistener 中的 xuid/networkid，且 JS 无法无损解析 uint64，因此写入自定义字符串键
            e.Accessor.SetString("steam_id", player.UnauthorizedSteamID.ToString());
        });
    }
}
