using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.Memory;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.SchemaDefinitions;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl;

/// <summary>
/// TriggerPush 触摸修复实现（开启 cs2f_use_old_push 时生效，关闭时摘除 Hook 零开销）。
/// </summary>
public sealed class TriggerPushTouchFixService(ISwiftlyCore core, ILogger<TriggerPushTouchFixService> logger)
    : ToggleableGameFixServiceBase(core, logger)
{
    private delegate void TriggerPushTouchDelegate(nint push, nint other);
    private delegate bool PassesTriggerFiltersDelegate(nint trigger, nint entity);

    private const int SolidFlagNotSolid = 0x0004;

    private readonly ManagedDetour<TriggerPushTouchDelegate> _touchDetour = new();
    private IUnmanagedFunction<PassesTriggerFiltersDelegate>? _passesTriggerFilters;

    public override string ServiceName => "TriggerPushTouchFix";
    protected override string ConVarName => "cs2f_use_old_push";
    protected override string ConVarDescription => "使用csgo push";

    protected override void OnInstall()
    {
        Core.Event.OnMapUnload += OnMapUnload;
    }

    protected override void OnUninstall()
    {
        Core.Event.OnMapUnload -= OnMapUnload;
    }

    protected override void OnEnable()
    {
        var vtable = Core.Memory.GetVTableAddress("server", "CBaseTrigger");
        var offset = Core.GameData.GetOffset("CBaseTrigger::PassesTriggerFilters");
        if (!vtable.HasValue || vtable.Value == 0 || offset < 0)
            throw new InvalidOperationException("无法解析 CBaseTrigger::PassesTriggerFilters。");

        _passesTriggerFilters = Core.Memory.GetUnmanagedFunctionByVTable<PassesTriggerFiltersDelegate>(vtable.Value, offset)
            ?? throw new InvalidOperationException("无法创建 CBaseTrigger::PassesTriggerFilters 调用句柄。");

        try
        {
            _touchDetour.AttachBySignature(Core, "TriggerPush_Touch", next => (push, other) =>
            {
                if (push == 0 || other == 0)
                {
                    next()(push, other);
                    return;
                }

                var pushEntity = Core.Memory.ToSchemaClass<CTriggerPush>(push);
                var otherEntity = Core.Memory.ToSchemaClass<CBaseEntity>(other);
                if (pushEntity is null || !pushEntity.IsValid || otherEntity is null || !otherEntity.IsValid)
                {
                    next()(push, other);
                    return;
                }

                ProcessTriggerPushTouch(pushEntity, otherEntity, next);
            });
        }
        catch
        {
            _passesTriggerFilters = null;
            throw;
        }
    }

    protected override void OnDisable()
    {
        try
        {
            _touchDetour.Detach();
        }
        finally
        {
            _passesTriggerFilters = null;
        }
    }

    private void OnMapUnload(IOnMapUnloadEvent @event)
    {
        if (EnableConVar is not null)
            EnableConVar.Value = EnableConVar.DefaultValue;

        SetEnabledState(false);
    }

    private void ProcessTriggerPushTouch(CTriggerPush push, CBaseEntity other, Func<TriggerPushTouchDelegate> next)
    {
        bool isPushOnce = (push.Spawnflags & 0x80) != 0;
        if (isPushOnce || push.TriggerOnStartTouch)
        {
            next()(push.Address, other.Address);
            return;
        }

        var moveType = other.ActualMoveType;
        if (moveType == MoveType_t.MOVETYPE_VPHYSICS)
        {
            next()(push.Address, other.Address);
            return;
        }

        if (moveType is MoveType_t.MOVETYPE_NONE or MoveType_t.MOVETYPE_PUSH or MoveType_t.MOVETYPE_NOCLIP)
            return;

        var collision = other.Collision;
        if (collision is null || collision.SolidType == SolidType_t.SOLID_NONE || (collision.SolidFlags & SolidFlagNotSolid) != 0)
            return;

        if (_passesTriggerFilters is null || !_passesTriggerFilters.Call(push.Address, other.Address))
            return;

        var otherNode = other.CBodyComponent?.SceneNode;
        var pushNode = push.CBodyComponent?.SceneNode;
        if (otherNode is null || otherNode.Parent is not null || pushNode is null)
            return;

        var matTransform = pushNode.EntityToWorldTransform();
        VectorRotate(push.PushDirEntitySpace, matTransform, out var vecAbsDir);
        var vecPush = vecAbsDir * push.Speed;

        var flags = (Flags_t)other.Flags;
        if ((flags & Flags_t.FL_BASEVELOCITY) != 0)
            vecPush += other.BaseVelocity;

        if (vecPush.Z > 0f && (flags & Flags_t.FL_ONGROUND) != 0)
        {
            other.SetGroundEntity(null);
            var origin = other.AbsOrigin;
            if (origin.HasValue)
            {
                var pos = origin.Value;
                other.Teleport(new Vector(pos.X, pos.Y, pos.Z + 1.0f), null, null);
            }
        }

        other.BaseVelocity = vecPush;
        other.BaseVelocityUpdated();
        other.Flags = (uint)(flags | Flags_t.FL_BASEVELOCITY);
        other.FlagsUpdated();
    }

    private static void VectorRotate(in Vector inVec, in matrix3x4_t matrix, out Vector outVec)
    {
        outVec = new Vector
        {
            X = inVec.X * matrix[0, 0] + inVec.Y * matrix[0, 1] + inVec.Z * matrix[0, 2],
            Y = inVec.X * matrix[1, 0] + inVec.Y * matrix[1, 1] + inVec.Z * matrix[1, 2],
            Z = inVec.X * matrix[2, 0] + inVec.Y * matrix[2, 1] + inVec.Z * matrix[2, 2]
        };
    }
}
