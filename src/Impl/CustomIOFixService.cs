using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Convars;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.GameHooks;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.SchemaDefinitions;
using System.Globalization;
using ZombiEden.CS2.SwiftlyS2.Fixes.Interface;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl
{
    /// <summary>
    /// 地图 CustomIO 兼容服务：
    /// 复刻 ZED-CS2Fixes `Detour_CEntityIdentity_AcceptInput` 与 `customio.cpp` 中常见地图实体输入：
    /// - KeyValue / KeyValues（origin / angles / absvelocity / basevelocity / health / max_health / movetype / gravity /
    ///   timescale / friction / speed / runspeed / damage / damagetype / damageradius / force / entitytemplate / filtername / target）
    /// - SetModel（CBaseModelEntity）
    /// - AddScore（玩家 Pawn）
    /// - SetMessage（env_hudhint）
    /// </summary>
    public sealed class CustomIOFixService(
        ISwiftlyCore core,
        ILogger<CustomIOFixService> logger) : ICustomIOFixService
    {
        private const string EnableConVarName = "sw_customio_enable";

        public string ServiceName => "CustomIOFix";

        private IConVar<bool>? _enableConVar;
        private bool _enabled = true;
        private bool _installed;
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
                _enableConVar = core.ConVar.CreateOrFind(
                    EnableConVarName,
                    "启用地图 CustomIO 输入兼容（KeyValue/SetModel/AddScore/SetMessage）",
                    true,
                    ConvarFlags.SERVER_CAN_EXECUTE);

                _enabled = _enableConVar.Value;
                core.Event.OnConVarValueChanged += OnConVarValueChanged;
                SyncHook();

                _installed = true;
                logger.LogInformation("{ServiceName} 安装完成（Enabled={Enabled}）", ServiceName, _enabled);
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
                DetachHook();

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
            if (@event.ConVarName != EnableConVarName)
            {
                return;
            }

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
            SyncHook();
            logger.LogInformation("{ServiceName} 开关切换为 {Enabled}", ServiceName, _enabled);
        }

        private void SyncHook()
        {
            if (_enabled)
            {
                AttachHook();
            }
            else
            {
                DetachHook();
            }
        }

        private void AttachHook()
        {
            if (_hookAttached)
            {
                return;
            }

            core.GameHooks.Entities.AcceptInput.Pre += OnEntityIdentityAcceptInput;
            _hookAttached = true;
        }

        private void DetachHook()
        {
            if (!_hookAttached)
            {
                return;
            }

            core.GameHooks.Entities.AcceptInput.Pre -= OnEntityIdentityAcceptInput;
            _hookAttached = false;
        }

        private void OnEntityIdentityAcceptInput(ref AcceptInputEntityPreContext ctx)
        {
            if (!_enabled)
            {
                return;
            }

            var entityInstance = ctx.Params.EntityInstance;
            if (entityInstance is null || !entityInstance.IsValid)
            {
                return;
            }

            var inputName = ctx.Params.InputName;
            if (string.IsNullOrEmpty(inputName))
            {
                return;
            }

            if (inputName.StartsWith("KeyValue", StringComparison.OrdinalIgnoreCase))
            {
                if (TryReadVariantString(ref ctx.Params, out var kvText) && !string.IsNullOrWhiteSpace(kvText))
                {
                    var baseEntity = entityInstance.As<CBaseEntity>();
                    if (baseEntity is not null && baseEntity.IsValid && TryHandleKeyValue(baseEntity, kvText))
                    {
                        ctx.SetHookResult(HookResult.Stop);
                    }
                }
                return;
            }

            if (string.Equals(inputName, "SetModel", StringComparison.OrdinalIgnoreCase))
            {
                var modelEntity = entityInstance.As<CBaseModelEntity>();
                if (modelEntity is not null && modelEntity.IsValid)
                {
                    if (TryReadVariantString(ref ctx.Params, out var modelPath) && !string.IsNullOrWhiteSpace(modelPath))
                    {
                        modelEntity.SetModel(modelPath);
                    }
                    ctx.SetHookResult(HookResult.Stop);
                }
                return;
            }

            if (inputName.StartsWith("AddScore", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(entityInstance.DesignerName, "player", StringComparison.Ordinal))
                {
                    var pawn = entityInstance.As<CCSPlayerPawn>();
                    var controller = pawn?.OriginalController.Value;
                    if (controller is not null && controller.IsValid && TryReadVariantInt(ref ctx.Params, out var delta))
                    {
                        controller.Score += delta;
                        controller.ScoreUpdated();
                        ctx.SetHookResult(HookResult.Stop);
                    }
                }
                return;
            }

            if (string.Equals(inputName, "SetMessage", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(entityInstance.DesignerName, "env_hudhint", StringComparison.OrdinalIgnoreCase))
                {
                    var hudHint = entityInstance.As<CEnvHudHint>();
                    if (hudHint is not null && hudHint.IsValid)
                    {
                        if (TryReadVariantString(ref ctx.Params, out var msg) && msg is not null)
                        {
                            hudHint.Message = msg;
                        }
                        ctx.SetHookResult(HookResult.Stop);
                    }
                }
            }
        }

        private bool TryHandleKeyValue(CBaseEntity entity, string rawText)
        {
            var parts = rawText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
            {
                return false;
            }

            var key = parts[0];

            if (string.Equals(key, "origin", StringComparison.OrdinalIgnoreCase) && parts.Length >= 4)
            {
                if (TryParseFloat(parts[1], out var x) && TryParseFloat(parts[2], out var y) && TryParseFloat(parts[3], out var z))
                {
                    var origin = new Vector(
                        Math.Clamp(x, -16384f, 16384f),
                        Math.Clamp(y, -16384f, 16384f),
                        Math.Clamp(z, -16384f, 16384f));
                    entity.Teleport(origin, null, null);
                    return true;
                }
                return false;
            }

            if (string.Equals(key, "angles", StringComparison.OrdinalIgnoreCase) && parts.Length >= 4)
            {
                if (TryParseFloat(parts[1], out var p) && TryParseFloat(parts[2], out var y) && TryParseFloat(parts[3], out var r))
                {
                    var angles = new QAngle(
                        Math.Clamp(p, -360f, 360f),
                        Math.Clamp(y, -360f, 360f),
                        Math.Clamp(r, -360f, 360f));
                    entity.Teleport(null, angles, null);
                    return true;
                }
                return false;
            }

            if (string.Equals(key, "absvelocity", StringComparison.OrdinalIgnoreCase) && parts.Length >= 4)
            {
                if (TryParseFloat(parts[1], out var x) && TryParseFloat(parts[2], out var y) && TryParseFloat(parts[3], out var z))
                {
                    var vel = new Vector(
                        Math.Clamp(x, -4096f, 4096f),
                        Math.Clamp(y, -4096f, 4096f),
                        Math.Clamp(z, -4096f, 4096f));
                    entity.Teleport(null, null, vel);
                    return true;
                }
                return false;
            }

            if (string.Equals(key, "basevelocity", StringComparison.OrdinalIgnoreCase) && parts.Length >= 4)
            {
                if (TryParseFloat(parts[1], out var x) && TryParseFloat(parts[2], out var y) && TryParseFloat(parts[3], out var z))
                {
                    entity.BaseVelocity = new Vector(
                        Math.Clamp(x, -4096f, 4096f),
                        Math.Clamp(y, -4096f, 4096f),
                        Math.Clamp(z, -4096f, 4096f));
                    entity.BaseVelocityUpdated();
                    return true;
                }
                return false;
            }

            if (string.Equals(key, "max_health", StringComparison.OrdinalIgnoreCase) && TryParseInt(parts[1], out var maxHp))
            {
                entity.MaxHealth = Math.Max(0, maxHp);
                entity.MaxHealthUpdated();
                return true;
            }

            if (string.Equals(key, "health", StringComparison.OrdinalIgnoreCase) && TryParseInt(parts[1], out var hp))
            {
                entity.Health = Math.Max(0, hp);
                entity.HealthUpdated();
                return true;
            }

            if (string.Equals(key, "movetype", StringComparison.OrdinalIgnoreCase) && TryParseInt(parts[1], out var moveTypeInt))
            {
                var clamped = Math.Clamp(moveTypeInt, (int)MoveType_t.MOVETYPE_NONE, (int)MoveType_t.MOVETYPE_LAST);
                var moveType = (MoveType_t)clamped;
                entity.MoveType = moveType;
                entity.ActualMoveType = moveType;
                entity.MoveTypeUpdated();
                return true;
            }

            if (string.Equals(key, "gravity", StringComparison.OrdinalIgnoreCase) && TryParseFloat(parts[1], out var gravity))
            {
                entity.GravityScale = gravity;
                entity.GravityScaleUpdated();
                entity.ActualGravityScale = gravity;
                return true;
            }

            if (string.Equals(key, "timescale", StringComparison.OrdinalIgnoreCase) && TryParseFloat(parts[1], out var timeScale))
            {
                entity.TimeScale = timeScale;
                entity.TimeScaleUpdated();
                return true;
            }

            if (string.Equals(key, "friction", StringComparison.OrdinalIgnoreCase) && TryParseFloat(parts[1], out var friction))
            {
                entity.Friction = friction;
                entity.FrictionUpdated();
                return true;
            }

            if (string.Equals(key, "speed", StringComparison.OrdinalIgnoreCase) && TryParseFloat(parts[1], out var speedMod))
            {
                if (!string.Equals(entity.DesignerName, "player", StringComparison.Ordinal))
                {
                    return false;
                }

                var pawn = entity.As<CCSPlayerPawn>();
                var controller = pawn?.OriginalController.Value;
                if (controller is null || !controller.IsValid)
                {
                    return false;
                }

                int slot = (int)(controller.Index - 1);
                if (slot >= 0 && slot < 64)
                {
                    core.Engine.ExecuteCommand($"znf_set_speedmod {slot} {speedMod.ToString(CultureInfo.InvariantCulture)}");
                    return true;
                }
                return false;
            }

            if (string.Equals(key, "runspeed", StringComparison.OrdinalIgnoreCase) && TryParseFloat(parts[1], out var runSpeed))
            {
                if (!string.Equals(entity.DesignerName, "player", StringComparison.Ordinal))
                {
                    return false;
                }

                var pawn = entity.As<CCSPlayerPawn>();
                if (pawn is not null && pawn.IsValid)
                {
                    pawn.VelocityModifier = runSpeed;
                    pawn.VelocityModifierUpdated();
                    return true;
                }
                return false;
            }

            if (string.Equals(key, "damage", StringComparison.OrdinalIgnoreCase) && TryParseInt(parts[1], out var damage))
            {
                if (string.Equals(entity.DesignerName, "point_hurt", StringComparison.OrdinalIgnoreCase))
                {
                    var hurt = entity.As<CPointHurt>();
                    if (hurt is not null && hurt.IsValid)
                    {
                        hurt.Damage = Math.Max(0, damage);
                        return true;
                    }
                }
                return false;
            }

            if (string.Equals(key, "damagetype", StringComparison.OrdinalIgnoreCase) && TryParseInt(parts[1], out var dmgType))
            {
                if (string.Equals(entity.DesignerName, "point_hurt", StringComparison.OrdinalIgnoreCase))
                {
                    var hurt = entity.As<CPointHurt>();
                    if (hurt is not null && hurt.IsValid)
                    {
                        hurt.BitsDamageType = (DamageTypes_t)Math.Max(0, dmgType);
                        return true;
                    }
                }
                return false;
            }

            if (string.Equals(key, "damageradius", StringComparison.OrdinalIgnoreCase) && TryParseFloat(parts[1], out var radius))
            {
                if (string.Equals(entity.DesignerName, "point_hurt", StringComparison.OrdinalIgnoreCase))
                {
                    var hurt = entity.As<CPointHurt>();
                    if (hurt is not null && hurt.IsValid)
                    {
                        hurt.Radius = radius;
                        return true;
                    }
                }
                return false;
            }

            if (string.Equals(key, "force", StringComparison.OrdinalIgnoreCase) && TryParseFloat(parts[1], out var force))
            {
                if (string.Equals(entity.DesignerName, "phys_thruster", StringComparison.OrdinalIgnoreCase))
                {
                    var thruster = entity.As<CPhysThruster>();
                    if (thruster is not null && thruster.IsValid)
                    {
                        thruster.Force = force;
                        return true;
                    }
                }
                return false;
            }

            if (string.Equals(key, "entitytemplate", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(entity.DesignerName, "env_entity_maker", StringComparison.OrdinalIgnoreCase))
                {
                    var maker = entity.As<CEnvEntityMaker>();
                    if (maker is not null && maker.IsValid)
                    {
                        maker.Template = parts[1];
                        return true;
                    }
                }
                return false;
            }

            if (string.Equals(key, "target", StringComparison.OrdinalIgnoreCase))
            {
                var targetEnt = GameFunctions.UTIL_FindEntityByName(null, parts[1]);
                if (targetEnt is not null && targetEnt.IsValid && targetEnt.Entity is not null)
                {
                    entity.Target = targetEnt.Entity.Name;
                    return true;
                }
                return false;
            }

            if (string.Equals(key, "filtername", StringComparison.OrdinalIgnoreCase))
            {
                if (entity.DesignerName.StartsWith("trigger_", StringComparison.OrdinalIgnoreCase))
                {
                    var filterEnt = GameFunctions.UTIL_FindEntityByName(null, parts[1]);
                    if (filterEnt is not null && filterEnt.IsValid
                        && filterEnt.DesignerName.StartsWith("filter_", StringComparison.OrdinalIgnoreCase)
                        && filterEnt.Entity is not null)
                    {
                        var trigger = entity.As<CBaseTrigger>();
                        var filter = filterEnt.As<CBaseFilter>();
                        if (trigger is not null && trigger.IsValid && filter is not null && filter.IsValid)
                        {
                            trigger.FilterName = filterEnt.Entity.Name;
                            trigger.Filter = core.EntitySystem.GetRefEHandle(filter);
                            return true;
                        }
                    }
                }
                return false;
            }

            return false;
        }

        private static bool TryReadVariantString(ref AcceptInputEntityParams hookParams, out string? value)
        {
            try
            {
                ref var variant = ref hookParams.VariantValue;
                if (variant.TryGetString(out value))
                {
                    return true;
                }
            }
            catch (InvalidOperationException)
            {
            }

            value = null;
            return false;
        }

        private static bool TryReadVariantInt(ref AcceptInputEntityParams hookParams, out int value)
        {
            try
            {
                ref var variant = ref hookParams.VariantValue;
                if (variant.TryGetInt32(out value))
                {
                    return true;
                }

                if (variant.TryGetFloat(out var fl))
                {
                    value = (int)fl;
                    return true;
                }

                if (variant.TryGetString(out var str) && !string.IsNullOrWhiteSpace(str))
                {
                    if (TryParseInt(str, out value))
                    {
                        return true;
                    }

                    if (TryParseFloat(str, out var parsedFloat))
                    {
                        value = (int)parsedFloat;
                        return true;
                    }
                }
            }
            catch (InvalidOperationException)
            {
            }

            value = 0;
            return false;
        }

        private static bool TryParseFloat(string text, out float value)
        {
            return float.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out value);
        }

        private static bool TryParseInt(string text, out int value)
        {
            return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }
    }
}
