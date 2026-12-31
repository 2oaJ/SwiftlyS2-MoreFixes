using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Convars;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.Players;
using SwiftlyS2.Shared.SchemaDefinitions;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl;

/// <summary>
/// 社交禁言标志清除服务（默认关闭，开启时才挂载 Tick 与进服监听）：
/// 当 sv_mute_players_with_social_penalties 为 0 时，引擎仍可能保留 m_bHasCommunicationAbuseMute
/// 或通信封禁计时器写入的 m_uiCommunicationMuteFlags (0x5)，导致客户端屏蔽语音。
/// 本服务在 ConVar 开启时定期及玩家进服时清除上述标志。
/// </summary>
public sealed class SocialMuteClearFixService(
    ISwiftlyCore core,
    ILogger<SocialMuteClearFixService> logger)
    : ToggleableGameFixServiceBase(core, logger)
{
    private const string SocialPenaltyConVarName = "sv_mute_players_with_social_penalties";
    private const uint CommunicationMuteFlagsMask = 0x5u;
    private const int TickIntervalMask = 0b1111; // 每 16 tick（约 0.25 秒）巡检一次，降低 64 人服热路径开销

    public override string ServiceName => "SocialMuteClearFix";
    protected override string ConVarName => "sw_clear_social_mute_enable";
    protected override string ConVarDescription => "启用社交禁言标志清除（清除 m_bHasCommunicationAbuseMute 与 m_uiCommunicationMuteFlags）";

    private IConVar<bool>? _socialPenaltyConVar;
    private bool _muteWithSocialPenalties;
    private int _tickCounter;

    protected override void OnEnable()
    {
        _socialPenaltyConVar = Core.ConVar.Find<bool>(SocialPenaltyConVarName);
        _muteWithSocialPenalties = _socialPenaltyConVar?.Value ?? false;
        _tickCounter = 0;

        Core.Event.OnConVarValueChanged += OnSocialPenaltyConVarChanged;
        Core.Event.OnTick += OnTick;
        Core.Event.OnClientPutInServer += OnClientPutInServer;
    }

    protected override void OnDisable()
    {
        Core.Event.OnConVarValueChanged -= OnSocialPenaltyConVarChanged;
        Core.Event.OnTick -= OnTick;
        Core.Event.OnClientPutInServer -= OnClientPutInServer;

        _socialPenaltyConVar = null;
        _muteWithSocialPenalties = false;
        _tickCounter = 0;
    }

    private void OnSocialPenaltyConVarChanged(IOnConVarValueChanged @event)
    {
        if (!string.Equals(@event.ConVarName, SocialPenaltyConVarName, StringComparison.Ordinal))
            return;

        if (Extensions.TryParseConVarBool(@event.NewValue, out var newValue))
            _muteWithSocialPenalties = newValue;
    }

    private void OnClientPutInServer(IOnClientPutInServerEvent @event)
    {
        if (_muteWithSocialPenalties)
            return;

        if (TryGetRealPlayerController(Core.PlayerManager.GetPlayer(@event.PlayerId), out var controller))
            ClearPlayerSocialMuteFlags(controller);
    }

    private void OnTick()
    {
        if (_muteWithSocialPenalties)
            return;

        if ((_tickCounter++ & TickIntervalMask) != 0)
            return;

        foreach (var player in Core.PlayerManager.GetAllPlayers())
        {
            if (TryGetRealPlayerController(player, out var controller))
                ClearPlayerSocialMuteFlags(controller);
        }
    }

    private bool TryGetRealPlayerController(IPlayer? player, out CCSPlayerController controller)
    {
        controller = null!;
        if (player is null || player.IsFakeClient)
            return false;

        var sessionId = player.SessionId;
        if (sessionId == 0 || !Core.PlayerManager.IsSessionIdValid(sessionId))
            return false;

        try
        {
            var ctrl = player.Controller;
            if (ctrl is null || !ctrl.IsValid)
                return false;

            controller = ctrl;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void ClearPlayerSocialMuteFlags(CCSPlayerController controller)
    {
        if (controller.HasCommunicationAbuseMute)
        {
            controller.HasCommunicationAbuseMute = false;
            controller.HasCommunicationAbuseMuteUpdated();
        }

        var flags = controller.UiCommunicationMuteFlags;
        if ((flags & CommunicationMuteFlagsMask) != 0)
        {
            controller.UiCommunicationMuteFlags = flags & ~CommunicationMuteFlagsMask;
            controller.UiCommunicationMuteFlagsUpdated();
        }
    }
}
