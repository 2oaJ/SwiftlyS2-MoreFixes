using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.ProtobufDefinitions;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl;

/// <summary>
/// 拦截 CUserMsg_ParticleManager，规避 AG2 更新后武器粒子消息导致的客户端卡顿/闪退问题。
/// </summary>
public sealed class BlockParticleMsgsFixService(ISwiftlyCore core, ILogger<BlockParticleMsgsFixService> logger)
    : ToggleableGameFixServiceBase(core, logger)
{
    private Guid? _hookId;

    public override string ServiceName => "BlockParticleMsgsFix";
    protected override string ConVarName => "sw_block_particle_msgs_enable";
    protected override string ConVarDescription => "拦截 CUserMsg_ParticleManager 消息以缓解客户端卡顿/闪退，实验性功能";

    protected override void OnEnable()
    {
        if (!_hookId.HasValue)
            _hookId = Core.NetMessage.HookServerMessage<CUserMsg_ParticleManager>(static _ => HookResult.Stop);
    }

    protected override void OnDisable()
    {
        if (!_hookId.HasValue)
            return;

        var id = _hookId.Value;
        _hookId = null;
        Core.NetMessage.Unhook(id);
    }
}
