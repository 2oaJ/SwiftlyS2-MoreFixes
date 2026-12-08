using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Convars;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.GameHooks;
using SwiftlyS2.Shared.ProtobufDefinitions;
using SwiftlyS2.Shared.SchemaDefinitions;
using ZombiEden.CS2.SwiftlyS2.Fixes.Interface;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl;

/// <summary>
/// Subtick 禁用服务实现（任一开关开启时才挂载 ProcessUsercmds Hook，默认零开销）。
/// </summary>
public sealed class SubtickDisableService(ISwiftlyCore core, ILogger<SubtickDisableService> logger) : IGameFixService
{
    private const string MovementConVarName = "sw_disable_subtick_movement";
    private const string ShootingConVarName = "sw_disable_subtick_shooting";

    public string ServiceName => "SubtickDisable";

    private IConVar<bool>? _disableMovementConVar;
    private IConVar<bool>? _disableShootingConVar;
    private bool _installed;
    private bool _disableMovement;
    private bool _disableShooting;
    private bool _hookAttached;

    public void Install()
    {
        if (_installed)
        {
            logger.LogWarning("{ServiceName} 已安装，跳过重复安装。", ServiceName);
            return;
        }

        try
        {
            _disableMovementConVar = core.ConVar.CreateOrFind(
                MovementConVarName, "禁用Subtick移动", false, ConvarFlags.SERVER_CAN_EXECUTE);
            _disableShootingConVar = core.ConVar.CreateOrFind(
                ShootingConVarName, "禁用Subtick射击", false, ConvarFlags.SERVER_CAN_EXECUTE);

            _disableMovement = _disableMovementConVar.Value;
            _disableShooting = _disableShootingConVar.Value;

            core.Event.OnConVarValueChanged += OnConVarValueChanged;
            SyncHook();

            _installed = true;
            logger.LogInformation(
                "{ServiceName} 安装完成 (Movement: {Movement}, Shooting: {Shooting}, Hook: {Hook})",
                ServiceName, _disableMovement, _disableShooting, _hookAttached);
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
        _disableMovement = false;
        _disableShooting = false;

        try { core.Event.OnConVarValueChanged -= OnConVarValueChanged; }
        catch (Exception ex) { logger.LogWarning(ex, "卸载 {ServiceName} 时取消 ConVar 监听失败。", ServiceName); }

        try { DetachHook(); }
        catch (Exception ex) { logger.LogError(ex, "卸载 {ServiceName} Hook 失败。", ServiceName); }

        _disableMovementConVar = null;
        _disableShootingConVar = null;

        if (wasInstalled)
            logger.LogInformation("{ServiceName} 已卸载。", ServiceName);
    }

    private void SyncHook()
    {
        if (_disableMovement || _disableShooting)
            AttachHook();
        else
            DetachHook();
    }

    private void AttachHook()
    {
        if (_hookAttached)
            return;

        core.GameHooks.Controller.ProcessUsercmds.Pre += OnClientProcessUsercmds;
        _hookAttached = true;
        logger.LogInformation("{ServiceName}: ProcessUsercmds hook 已挂载。", ServiceName);
    }

    private void DetachHook()
    {
        if (!_hookAttached)
            return;

        core.GameHooks.Controller.ProcessUsercmds.Pre -= OnClientProcessUsercmds;
        _hookAttached = false;
        logger.LogInformation("{ServiceName}: ProcessUsercmds hook 已摘除。", ServiceName);
    }

    private void OnConVarValueChanged(IOnConVarValueChanged @event)
    {
        var name = @event.ConVarName;
        bool isMovement = string.Equals(name, MovementConVarName, StringComparison.Ordinal);
        bool isShooting = !isMovement && string.Equals(name, ShootingConVarName, StringComparison.Ordinal);
        if (!isMovement && !isShooting)
            return;

        if (!Extensions.TryParseConVarBool(@event.NewValue, out var newValue))
        {
            logger.LogWarning("{ServiceName} 收到无法解析的 ConVar 值: {Name}={Value}", ServiceName, name, @event.NewValue);
            return;
        }

        if (isMovement)
        {
            if (_disableMovement == newValue)
                return;

            _disableMovement = newValue;
            logger.LogInformation("{ServiceName}: Subtick 移动禁用切换为 {Value}", ServiceName, newValue);
        }
        else
        {
            if (_disableShooting == newValue)
                return;

            _disableShooting = newValue;
            logger.LogInformation("{ServiceName}: Subtick 射击禁用切换为 {Value}", ServiceName, newValue);
        }

        SyncHook();
    }

    private void OnClientProcessUsercmds(ref ProcessUsercmdsPreContext ctx)
    {
        bool removeMovement = _disableMovement;
        bool removeShooting = _disableShooting;
        if (!removeMovement && !removeShooting)
            return;

        var usercmds = ctx.Params.Usercmds;
        int count = usercmds.Count;
        for (int i = 0; i < count; i++)
        {
            var csgoCmd = usercmds[i].CSGOUserCmd;
            if (removeMovement)
                RemoveSubtickMovement(csgoCmd);

            if (removeShooting)
                RemoveSubtickShooting(csgoCmd);
        }
    }

    private static void RemoveSubtickMovement(CSGOUserCmdPB cmd)
    {
        var moves = cmd.Base?.SubtickMoves;
        if (moves is null)
            return;

        int count = moves.Count;
        for (int i = 0; i < count; i++)
        {
            var move = moves.Get(i);
            if (move is null)
                continue;

            var button = (InputBitMask_t)move.Button;
            if (button >= InputBitMask_t.IN_DUCK && button <= InputBitMask_t.IN_MOVERIGHT && button != InputBitMask_t.IN_USE)
            {
                move.Button = 0;
                move.Pressed = false;
                move.When = 0;
                move.AnalogForwardDelta = 0f;
                move.AnalogLeftDelta = 0f;
                move.PitchDelta = 0f;
                move.YawDelta = 0f;
            }
            else
            {
                if (move.PitchDelta != 0f)
                    move.PitchDelta = 0f;

                if (move.YawDelta != 0f)
                    move.YawDelta = 0f;
            }
        }
    }

    private static void RemoveSubtickShooting(CSGOUserCmdPB cmd)
    {
        if (cmd.Attack1StartHistoryIndex != -1)
            cmd.Attack1StartHistoryIndex = -1;

        if (cmd.Attack2StartHistoryIndex != -1)
            cmd.Attack2StartHistoryIndex = -1;

        var history = cmd.InputHistory;
        if (history is not null && history.Count > 0)
            history.Clear();
    }
}
