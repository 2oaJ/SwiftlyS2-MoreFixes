using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Natives;
using System.Runtime.InteropServices;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl;

/// <summary>
/// 修复 AG2 后玩家被 Teleport 后模型异常和视角显示异常的问题。
/// </summary>
public unsafe sealed class TeleportBorkenFixService(ISwiftlyCore core, ILogger<TeleportBorkenFixService> logger)
    : ToggleableGameFixServiceBase(core, logger)
{
    private delegate void CCSPlayerPawn_TeleportDelegate(nint pawn, Vector* position, QAngle* angles, Vector* velocity);
    private delegate void CBasePlayerPawn__SnapViewAngles_t(nint pPlayerPawn, QAngle* ang);

    private readonly ManagedDetour<CCSPlayerPawn_TeleportDelegate> _teleportDetour = new();
    private CBasePlayerPawn__SnapViewAngles_t? _snapViewAngles;

    public override string ServiceName => "TeleportBorkenFix";
    protected override string ConVarName => "sw_teleport_borken_fix_enable";
    protected override string ConVarDescription => "启用玩家 Teleport 角度修复";
    protected override bool DefaultEnabled => true;

    protected override void OnEnable()
    {
        // 先解析并绑定 SnapViewAngles，成功后再挂 Teleport detour，避免空委托调用窗口
        var sig = Core.GameData.GetSignature("CBasePlayerPawn::SnapViewAngles");
        if (sig == 0)
            throw new InvalidOperationException("未找到签名 CBasePlayerPawn::SnapViewAngles。");

        var snap = Marshal.GetDelegateForFunctionPointer<CBasePlayerPawn__SnapViewAngles_t>(sig);
        _snapViewAngles = snap;

        try
        {
            _teleportDetour.AttachByVTable(Core, "server", "CCSPlayerPawn", "CCSPlayerPawn::Teleport", original =>
                (pawn, position, angles, velocity) =>
                {
                    if (angles != null)
                    {
                        snap(pawn, angles);
                        angles = null;
                    }

                    original()(pawn, position, angles, velocity);
                });
        }
        catch
        {
            _snapViewAngles = null;
            throw;
        }
    }

    protected override void OnDisable()
    {
        try
        {
            _teleportDetour.Detach();
        }
        finally
        {
            _snapViewAngles = null;
        }
    }
}
