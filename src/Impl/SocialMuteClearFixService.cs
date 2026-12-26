using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Convars;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.SchemaDefinitions;
using ZombiEden.CS2.SwiftlyS2.Fixes.Interface;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl
{
    /// <summary>
    /// 社交禁言标志清除服务：
    /// 当 sv_mute_players_with_social_penalties 为 0 时，引擎仍可能保留 m_bHasCommunicationAbuseMute
    /// 或通信封禁计时器写入的 m_uiCommunicationMuteFlags (0x5)，导致客户端屏蔽语音。
    /// 本服务在 ConVar 开启时定期及玩家进服时清除上述标志。
    /// 参考: ZED-CS2Fixes/src/cs2fixes.cpp (Hook_GameFramePost)
    /// </summary>
    public sealed class SocialMuteClearFixService(
        ISwiftlyCore core,
        ILogger<SocialMuteClearFixService> logger) : ISocialMuteClearFixService
    {
        private const string EnableConVarName = "sw_clear_social_mute_enable";
        private const string SocialPenaltyConVarName = "sv_mute_players_with_social_penalties";
        private const uint CommunicationMuteFlagsMask = 0x5u;
        private const int TickIntervalMask = 0b1111; // 每 16 tick（约 0.25 秒）巡检一次，降低 64 人服热路径开销

        public string ServiceName => "SocialMuteClearFix";

        private IConVar<bool>? _enableConVar;
        private IConVar<bool>? _socialPenaltyConVar;

        private bool _enabled;
        private bool _muteWithSocialPenalties;
        private bool _installed;
        private bool _hooksAttached;
        private int _tickCounter;

        public void Install()
        {
            if (_installed)
            {
                logger.LogWarning("{ServiceName} 已安装，跳过重复安装。", ServiceName);
                return;
            }

            try
            {
                _enableConVar = core.ConVar.CreateOrFind(
                    EnableConVarName,
                    "启用社交禁言标志清除（清除 m_bHasCommunicationAbuseMute 与 m_uiCommunicationMuteFlags）",
                    true,
                    ConvarFlags.SERVER_CAN_EXECUTE);

                _socialPenaltyConVar = core.ConVar.Find<bool>(SocialPenaltyConVarName);
                _enabled = _enableConVar.Value;
                _muteWithSocialPenalties = _socialPenaltyConVar?.Value ?? false;

                core.Event.OnConVarValueChanged += OnConVarValueChanged;
                SyncHooks();

                _installed = true;
                logger.LogInformation(
                    "{ServiceName} 安装完成（Enabled={Enabled}, SocialPenalties={SocialPenalties}）",
                    ServiceName,
                    _enabled,
                    _muteWithSocialPenalties);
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
            try
            {
                core.Event.OnConVarValueChanged -= OnConVarValueChanged;
                DetachHooks();

                if (!_installed)
                {
                    return;
                }

                _installed = false;
                logger.LogInformation("{ServiceName} 已卸载。", ServiceName);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "卸载 {ServiceName} 失败。", ServiceName);
            }
        }

        private void OnConVarValueChanged(IOnConVarValueChanged @event)
        {
            if (@event.ConVarName == EnableConVarName)
            {
                if (!Extensions.TryParseConVarBool(@event.NewValue, out var newValue))
                {
                    logger.LogWarning("{ServiceName} 收到无法解析的 ConVar 值 ({ConVar}): {Value}", ServiceName, @event.ConVarName, @event.NewValue);
                    return;
                }

                if (_enabled == newValue)
                {
                    return;
                }

                _enabled = newValue;
                SyncHooks();
                logger.LogInformation("{ServiceName} 开关切换为 {Enabled}", ServiceName, _enabled);
            }
            else if (@event.ConVarName == SocialPenaltyConVarName)
            {
                if (!Extensions.TryParseConVarBool(@event.NewValue, out var newValue))
                {
                    return;
                }

                _muteWithSocialPenalties = newValue;
            }
        }

        private void SyncHooks()
        {
            if (_enabled)
            {
                AttachHooks();
            }
            else
            {
                DetachHooks();
            }
        }

        private void AttachHooks()
        {
            if (_hooksAttached)
            {
                return;
            }

            core.Event.OnTick += OnTick;
            core.Event.OnClientPutInServer += OnClientPutInServer;
            _hooksAttached = true;
        }

        private void DetachHooks()
        {
            if (!_hooksAttached)
            {
                return;
            }

            core.Event.OnTick -= OnTick;
            core.Event.OnClientPutInServer -= OnClientPutInServer;
            _hooksAttached = false;
            _tickCounter = 0;
        }

        private void OnClientPutInServer(IOnClientPutInServerEvent @event)
        {
            if (!_enabled || _muteWithSocialPenalties)
            {
                return;
            }

            var player = core.PlayerManager.GetPlayer(@event.PlayerId);
            if (player is null || !player.IsValid || player.IsFakeClient)
            {
                return;
            }

            var controller = player.Controller;
            if (controller is not null && controller.IsValid)
            {
                ClearPlayerSocialMuteFlags(controller);
            }
        }

        private void OnTick()
        {
            if (!_enabled || _muteWithSocialPenalties)
            {
                return;
            }

            if ((_tickCounter++ & TickIntervalMask) != 0)
            {
                return;
            }

            foreach (var player in core.PlayerManager.GetAllValidPlayers())
            {
                if (player.IsFakeClient)
                {
                    continue;
                }

                var controller = player.Controller;
                if (controller is null || !controller.IsValid)
                {
                    continue;
                }

                ClearPlayerSocialMuteFlags(controller);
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
}
