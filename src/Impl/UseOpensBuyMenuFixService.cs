using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Convars;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.Memory;
using SwiftlyS2.Shared.SchemaDefinitions;
using ZombiEden.CS2.SwiftlyS2.Fixes.Interface;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl;

/// <summary>
/// 挂钩 <c>CCSPlayer_UseServices::CheckPlayerUse</c>，在服务端内存临时将 <c>CCSPlayerPawn.InBuyZone</c> 置为 <c>false</c>
/// （绝不调用 <c>InBuyZoneUpdated()</c>），并在 <c>finally</c> 中恢复，从而 100% 屏蔽客户端
/// <c>cl_use_opens_buy_menu=1</c> 按 E 打开购买菜单，同时完整保留按 E 开门/按钮/EntWatch 与按 B 开商店/军火菜单。
/// </summary>
public sealed class UseOpensBuyMenuFixService(
    ISwiftlyCore core,
    ILogger<UseOpensBuyMenuFixService> logger) : IUseOpensBuyMenuFixService
{
    private const string EnableConVarName = "cs2f_block_use_buymenu";
    private const string SignatureName = "CCSPlayer_UseServices::CheckPlayerUse";

    private delegate void CCSPlayer_UseServices__CheckPlayerUse_t(nint pUseServices);

    private IConVar<bool>? _enableConVar;
    private IUnmanagedFunction<CCSPlayer_UseServices__CheckPlayerUse_t>? _hook;
    private Guid? _hookId;
    private bool _enabled;
    private bool _installed;

    public string ServiceName => "UseOpensBuyMenuFix";

    public void Install()
    {
        if (_installed)
        {
            logger.LogWarning("{ServiceName} 已安装，跳过重复安装。", ServiceName);
            return;
        }

        _enableConVar = core.ConVar.CreateOrFind(
            EnableConVarName,
            "拦截玩家按 E (+use) 触发原版购买菜单（屏蔽 cl_use_opens_buy_menu=1）",
            true,
            ConvarFlags.SERVER_CAN_EXECUTE);

        _enabled = _enableConVar.Value;
        core.Event.OnConVarValueChanged += OnConVarValueChanged;

        if (!OperatingSystem.IsWindows())
        {
            _installed = true;
            logger.LogInformation("{ServiceName} 非 Windows 环境，跳过 CheckPlayerUse 原生钩子。", ServiceName);
            return;
        }

        nint sig = core.GameData.GetSignature(SignatureName);
        if (sig == 0)
        {
            _installed = true;
            logger.LogWarning("{ServiceName} 未找到签名 {SignatureName}，已优雅降级。", ServiceName, SignatureName);
            return;
        }

        _hook = core.Memory.GetUnmanagedFunctionByAddress<CCSPlayer_UseServices__CheckPlayerUse_t>(sig);
        _hookId = _hook.AddHook(next => pUseServices =>
        {
            var trampoline = next();
            if (!_enabled || pUseServices == 0)
            {
                trampoline(pUseServices);
                return;
            }

            var useServices = core.Memory.ToSchemaClass<CCSPlayer_UseServices>(pUseServices);
            var pawn = useServices?.Pawn;
            if (pawn is { IsValid: true } && (pawn.Flags & (uint)Flags_t.FL_BOT) == 0)
            {
                var csPawn = pawn.As<CCSPlayerPawn>();
                if (csPawn is { IsValid: true } && csPawn.InBuyZone)
                {
                    // 仅在服务端内存临时置 false（绝不调 InBuyZoneUpdated()！），防止 CheckPlayerUse 在
                    // cl_use_opens_buy_menu=1 下发送 buymenu\n；放行原函数以保留按 E 交互，finally 恢复 true。
                    csPawn.InBuyZone = false;
                    try
                    {
                        trampoline(pUseServices);
                    }
                    finally
                    {
                        csPawn.InBuyZone = true;
                    }
                    return;
                }
            }

            trampoline(pUseServices);
        });

        _installed = true;
        logger.LogInformation(
            "{ServiceName} 安装完成（{ConVar}={Enabled}, addr=0x{Addr:X}）。",
            ServiceName,
            EnableConVarName,
            _enabled,
            sig);
    }

    public void Uninstall()
    {
        if (!_installed)
        {
            return;
        }

        try
        {
            core.Event.OnConVarValueChanged -= OnConVarValueChanged;
            if (_hookId.HasValue && _hook is not null)
            {
                _hook.RemoveHook(_hookId.Value);
            }

            _hookId = null;
            _hook = null;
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
        if (_enableConVar is null || @event.ConVarName != _enableConVar.Name)
        {
            return;
        }

        if (!Extensions.TryParseConVarBool(@event.NewValue, out var newValue))
        {
            logger.LogWarning("{ServiceName} 收到无法解析的 ConVar 值: {Value}", ServiceName, @event.NewValue);
            return;
        }

        if (_enabled == newValue)
        {
            return;
        }

        _enabled = newValue;
        logger.LogInformation("{ServiceName} 开关切换为 {Enabled}", ServiceName, _enabled);
    }
}
