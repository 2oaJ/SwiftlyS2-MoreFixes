using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Convars;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.GameHooks;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.SchemaDefinitions;
using ZombiEden.CS2.SwiftlyS2.Fixes.Interface;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl
{
    /// <summary>
    /// 通用伤害修复服务：
    /// 1. 免疫来自 prop_physics* 的 DMG_CRUSH 物理挤压伤害；
    /// 2. 修复门/移动平台/阻挡物伤害错误归因到 activator 玩家的问题；
    /// 3. 可选阻止燃烧瓶/手雷对投掷者自身造成伤害。
    /// 参考: ZED-CS2Fixes/src/detours.cpp (Detour_CBaseEntity_TakeDamageOld)
    /// </summary>
    public sealed class DamageFixService(
        ISwiftlyCore core,
        ILogger<DamageFixService> logger) : IDamageFixService
    {
        private const string BlockPropCrushConVarName = "cs2f_block_prop_crush_dmg";
        private const string FixBlockDamageConVarName = "cs2f_fix_block_dmg";
        private const string BlockMolotovSelfConVarName = "cs2f_block_molotov_self_dmg";
        private const string BlockAllDamageConVarName = "cs2f_block_all_dmg";

        public string ServiceName => "DamageFix";

        private IConVar<bool>? _blockPropCrushConVar;
        private IConVar<bool>? _fixBlockDamageConVar;
        private IConVar<bool>? _blockMolotovSelfConVar;
        private IConVar<bool>? _blockAllDamageConVar;

        private bool _blockPropCrush;
        private bool _fixBlockDamage;
        private bool _blockMolotovSelf;
        private bool _blockAllDamage;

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
                _blockPropCrushConVar = core.ConVar.CreateOrFind(
                    BlockPropCrushConVarName,
                    "免疫来自 prop_physics* 实体的 DMG_CRUSH 物理挤压伤害",
                    true,
                    ConvarFlags.SERVER_CAN_EXECUTE);

                _fixBlockDamageConVar = core.ConVar.CreateOrFind(
                    FixBlockDamageConVarName,
                    "修复门/移动平台等阻挡物对玩家造成伤害时错误归因到 activator 的问题",
                    false,
                    ConvarFlags.SERVER_CAN_EXECUTE);

                _blockMolotovSelfConVar = core.ConVar.CreateOrFind(
                    BlockMolotovSelfConVarName,
                    "阻止燃烧瓶/手雷对投掷者自身造成伤害",
                    false,
                    ConvarFlags.SERVER_CAN_EXECUTE);

                _blockAllDamageConVar = core.ConVar.CreateOrFind(
                    BlockAllDamageConVarName,
                    "阻止玩家受到的一切伤害",
                    false,
                    ConvarFlags.SERVER_CAN_EXECUTE);

                _blockPropCrush = _blockPropCrushConVar.Value;
                _fixBlockDamage = _fixBlockDamageConVar.Value;
                _blockMolotovSelf = _blockMolotovSelfConVar.Value;
                _blockAllDamage = _blockAllDamageConVar.Value;

                core.Event.OnConVarValueChanged += OnConVarValueChanged;
                SyncHookAttachment();

                _installed = true;
                logger.LogInformation(
                    "{ServiceName} 安装完成（PropCrush={PropCrush}, FixBlock={FixBlock}, BlockMolotovSelf={MolotovSelf}, BlockAll={BlockAll}, HookAttached={HookAttached}）",
                    ServiceName,
                    _blockPropCrush,
                    _fixBlockDamage,
                    _blockMolotovSelf,
                    _blockAllDamage,
                    _hookAttached);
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
            var name = @event.ConVarName;
            if (name == BlockPropCrushConVarName)
            {
                if (!Extensions.TryParseConVarBool(@event.NewValue, out var value))
                {
                    logger.LogWarning("{ServiceName} 收到无法解析的 ConVar 值 ({ConVar}): {Value}", ServiceName, name, @event.NewValue);
                    return;
                }

                if (_blockPropCrush != value)
                {
                    _blockPropCrush = value;
                    logger.LogInformation("{ServiceName} {ConVar} 切换为 {Value}", ServiceName, name, value);
                }
            }
            else if (name == FixBlockDamageConVarName)
            {
                if (!Extensions.TryParseConVarBool(@event.NewValue, out var value))
                {
                    logger.LogWarning("{ServiceName} 收到无法解析的 ConVar 值 ({ConVar}): {Value}", ServiceName, name, @event.NewValue);
                    return;
                }

                if (_fixBlockDamage != value)
                {
                    _fixBlockDamage = value;
                    logger.LogInformation("{ServiceName} {ConVar} 切换为 {Value}", ServiceName, name, value);
                }
            }
            else if (name == BlockMolotovSelfConVarName)
            {
                if (!Extensions.TryParseConVarBool(@event.NewValue, out var value))
                {
                    logger.LogWarning("{ServiceName} 收到无法解析的 ConVar 值 ({ConVar}): {Value}", ServiceName, name, @event.NewValue);
                    return;
                }

                if (_blockMolotovSelf != value)
                {
                    _blockMolotovSelf = value;
                    logger.LogInformation("{ServiceName} {ConVar} 切换为 {Value}", ServiceName, name, value);
                }
            }
            else if (name == BlockAllDamageConVarName)
            {
                if (!Extensions.TryParseConVarBool(@event.NewValue, out var value))
                {
                    logger.LogWarning("{ServiceName} 收到无法解析的 ConVar 值 ({ConVar}): {Value}", ServiceName, name, @event.NewValue);
                    return;
                }

                if (_blockAllDamage != value)
                {
                    _blockAllDamage = value;
                    logger.LogInformation("{ServiceName} {ConVar} 切换为 {Value}", ServiceName, name, value);
                }
            }
            else
            {
                return;
            }

            SyncHookAttachment();
        }

        private void SyncHookAttachment()
        {
            if (_blockPropCrush || _fixBlockDamage || _blockMolotovSelf || _blockAllDamage)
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

            core.GameHooks.Entities.TakeDamage.Pre += OnEntityTakeDamagePre;
            _hookAttached = true;
        }

        private void DetachHook()
        {
            if (!_hookAttached)
            {
                return;
            }

            core.GameHooks.Entities.TakeDamage.Pre -= OnEntityTakeDamagePre;
            _hookAttached = false;
        }

        private void OnEntityTakeDamagePre(ref TakeDamageEntityPreContext ctx)
        {
            var victim = ctx.Params.Entity;
            if (victim is null || !victim.IsValid)
            {
                return;
            }

            ref var info = ref ctx.Params.Info;

            // 1. 地图物理道具 prop_physics* 的 DMG_CRUSH 挤压伤害免疫
            if (_blockPropCrush && (info.DamageType & DamageTypes_t.DMG_CRUSH) != 0)
            {
                if (IsPropPhysics(info.Inflictor.Value) || IsPropPhysics(info.Attacker.Value))
                {
                    ctx.SetHookResult(HookResult.Stop);
                    return;
                }
            }

            // 后续仅作用于玩家 Pawn（CS2 中玩家 Pawn 的 DesignerName 为 "player"）
            if (!_fixBlockDamage && !_blockMolotovSelf && !_blockAllDamage)
            {
                return;
            }

            if (!string.Equals(victim.DesignerName, "player", StringComparison.Ordinal))
            {
                return;
            }

            if (_blockAllDamage)
            {
                ctx.SetHookResult(HookResult.Stop);
                return;
            }

            var victimIdentity = victim.Entity;
            if (victimIdentity is null)
            {
                return;
            }

            var victimHandleRaw = victimIdentity.EntityHandle.Raw;
            var inflictor = info.Inflictor.Value;
            var inflictorClass = inflictor is not null && inflictor.IsValid ? inflictor.DesignerName : string.Empty;

            // 2. 修复 Armory 更新后门/移动平台阻挡伤害将 activator 错判为玩家攻击者的问题
            if (_fixBlockDamage
                && info.AttackerInfo.IsPawn != 0
                && info.DamageType != DamageTypes_t.DMG_BULLET
                && info.Attacker.Raw != victimHandleRaw
                && IsBlockDamageInflictor(inflictorClass))
            {
                info.AttackerInfo.IsPawn = 0;
                info.AttackerInfo.IsWorld = 1;
                info.Attacker = info.Inflictor;
                info.AttackerInfo.AttackerPawn = CHandle<CCSPlayerPawn>.Invalid;
                info.AttackerInfo.AttackerPlayerSlot = -1;
                return;
            }

            // 3. 阻止燃烧瓶/手雷对投掷者自身造成伤害
            if (_blockMolotovSelf
                && info.Attacker.Raw == victimHandleRaw
                && (inflictorClass.StartsWith("inferno", StringComparison.OrdinalIgnoreCase)
                    || inflictorClass.StartsWith("hegrenade", StringComparison.OrdinalIgnoreCase)))
            {
                ctx.SetHookResult(HookResult.Stop);
            }
        }

        private static bool IsPropPhysics(CEntityInstance? entity)
        {
            return entity is not null
                && entity.IsValid
                && entity.DesignerName.StartsWith("prop_physics", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsBlockDamageInflictor(string designerName)
        {
            return string.Equals(designerName, "func_movelinear", StringComparison.OrdinalIgnoreCase)
                || string.Equals(designerName, "func_mover", StringComparison.OrdinalIgnoreCase)
                || string.Equals(designerName, "func_door", StringComparison.OrdinalIgnoreCase)
                || string.Equals(designerName, "func_door_rotating", StringComparison.OrdinalIgnoreCase)
                || string.Equals(designerName, "func_rotating", StringComparison.OrdinalIgnoreCase)
                || string.Equals(designerName, "point_hurt", StringComparison.OrdinalIgnoreCase);
        }
    }
}
