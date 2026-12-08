using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.SchemaDefinitions;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl;

/// <summary>
/// 修复未父级化的 beam/laser 实体在生成时进入无限循环的问题。
/// </summary>
public unsafe sealed class BeamFixService(ISwiftlyCore core, ILogger<BeamFixService> logger)
    : ToggleableGameFixServiceBase(core, logger)
{
    private delegate void SetBeamPositionDelegate(nint beam, Vector* position);

    private readonly ManagedDetour<SetBeamPositionDelegate> _originDetour = new();
    private readonly ManagedDetour<SetBeamPositionDelegate> _endPosDetour = new();

    public override string ServiceName => "BeamFix";
    protected override string ConVarName => "sw_beam_fix_enable";
    protected override string ConVarDescription => "启用未父级化 beam/laser 无限循环修复";
    protected override bool DefaultEnabled => true;

    protected override void OnEnable()
    {
        try
        {
            _originDetour.AttachBySignature(Core, "SetBeamOrigin", next => (beam, position) =>
            {
                if (!TryGetUnparentedBeam(beam, position, out var cBeam))
                {
                    next()(beam, position);
                    return;
                }

                cBeam.Teleport(*position, null, null);
            });

            _endPosDetour.AttachBySignature(Core, "SetBeamEndPos", next => (beam, position) =>
            {
                if (!TryGetUnparentedBeam(beam, position, out var cBeam))
                {
                    next()(beam, position);
                    return;
                }

                cBeam.EndPos = *position;
                cBeam.EndPosUpdated();
            });
        }
        catch
        {
            OnDisable();
            throw;
        }
    }

    protected override void OnDisable()
    {
        try { _originDetour.Detach(); }
        catch (Exception ex) { Logger.LogError(ex, "卸载 {ServiceName} SetBeamOrigin hook 失败。", ServiceName); }

        try { _endPosDetour.Detach(); }
        catch (Exception ex) { Logger.LogError(ex, "卸载 {ServiceName} SetBeamEndPos hook 失败。", ServiceName); }
    }

    private bool TryGetUnparentedBeam(nint beam, Vector* position, out CBeam cBeam)
    {
        cBeam = null!;
        if (beam == 0 || position == null)
            return false;

        var entity = Core.Memory.ToSchemaClass<CBeam>(beam);
        if (entity is null || !entity.IsValid || entity.CBodyComponent?.SceneNode?.Parent is not null)
            return false;

        cBeam = entity;
        return true;
    }
}
