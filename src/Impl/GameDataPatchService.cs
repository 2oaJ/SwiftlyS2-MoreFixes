using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl;

/// <summary>
/// GameData 补丁服务基类，通过 ConVar 动态应用与撤销补丁。
/// </summary>
public abstract class GameDataPatchService(ISwiftlyCore core, ILogger logger)
    : ToggleableGameFixServiceBase(core, logger)
{
    private bool _patchApplied;

    public abstract string PatchName { get; }
    public override string ServiceName => $"GameDataPatch:{PatchName}";
    protected override string ConVarDescription => $"启用 {PatchName} GameData 补丁。关闭会撤销已应用的补丁。";

    protected override void OnEnable()
    {
        if (_patchApplied)
            return;

        if (!Core.GameData.HasPatch(PatchName))
            throw new InvalidOperationException($"未找到 GameData 补丁 {PatchName}。");

        Core.GameData.ApplyPatch(PatchName);
        _patchApplied = true;
        Logger.LogInformation("{ServiceName} 已应用补丁 {PatchName}。", ServiceName, PatchName);
    }

    protected override void OnDisable()
    {
        if (!_patchApplied)
            return;

        if (!Core.GameData.HasPatch(PatchName))
            throw new InvalidOperationException($"未找到 GameData 补丁 {PatchName}。");

        Core.GameData.RevertPatch(PatchName);
        _patchApplied = false;
        Logger.LogInformation("{ServiceName} 已撤销补丁 {PatchName}。", ServiceName, PatchName);
    }
}

public sealed class ServerMovementUnlockPatchService(
    ISwiftlyCore core,
    ILogger<ServerMovementUnlockPatchService> logger) : GameDataPatchService(core, logger)
{
    public override string PatchName => "ServerMovementUnlock";
    protected override string ConVarName => "sw_patch_server_movement_unlock_enable";
    protected override bool DefaultEnabled => true;
}

public sealed class FixWaterFloorJumpPatchService(
    ISwiftlyCore core,
    ILogger<FixWaterFloorJumpPatchService> logger) : GameDataPatchService(core, logger)
{
    public override string PatchName => "FixWaterFloorJump";
    protected override string ConVarName => "sw_patch_fix_water_floor_jump_enable";
    protected override bool DefaultEnabled => true;
}
