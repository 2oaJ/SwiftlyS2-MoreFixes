using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.EntitySystem;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.GameHooks;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.SchemaDefinitions;
using ZombiEden.CS2.SwiftlyS2.Fixes.Interface;
using ZombiEden.CS2.SwiftlyS2.Fixes.Sdk;
using static ZombiEden.CS2.SwiftlyS2.Fixes.Extensions;
using static ZombiEden.CS2.SwiftlyS2.Fixes.Sdk.GameTypes;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl;

/// <summary>
/// 武器剥离修复实现（处理 game_player_equip Precache item_* 过滤与 StripFirst / OnlyStripSame）。
/// </summary>
public unsafe sealed class StripFixService(ISwiftlyCore core, ILogger<StripFixService> logger) : IGameFixService
{
    private delegate void CGamePlayerEquip__Precache_t(nint self, CEntityPrecacheContext* pContext);
    private delegate void CGamePlayerEquip__Use_t(nint self, InputData_t* inputData);

    private const int MaxEquipmentsSize = 32;

    private static readonly string[] WeaponKeys = CreateWeaponKeys();

    public string ServiceName => "StripFix";

    private readonly ManagedDetour<CGamePlayerEquip__Precache_t> _precacheDetour = new();
    private readonly ManagedDetour<CGamePlayerEquip__Use_t> _useDetour = new();
    private readonly Dictionary<uint, HashSet<gear_slot_t>> _playerEquipDict = [];
    private readonly string?[] _precacheValuesScratch = new string?[MaxEquipmentsSize];
    private readonly List<CBasePlayerWeapon> _removeWeaponsScratch = [];

    private bool _installed;

    private static string[] CreateWeaponKeys()
    {
        var keys = new string[MaxEquipmentsSize];
        for (int i = 0; i < MaxEquipmentsSize; i++)
            keys[i] = $"weapon{i}";
        return keys;
    }

    public void Install()
    {
        if (_installed)
        {
            logger.LogWarning("{ServiceName} 已安装，跳过重复安装。", ServiceName);
            return;
        }

        try
        {
            _precacheDetour.AttachByVTable(core, "server", "CGamePlayerEquip", "CBaseEntity::Precache", original =>
                (self, pContext) =>
                {
                    if (pContext == null || pContext->m_pKeyValues == 0)
                    {
                        original()(self, pContext);
                        return;
                    }

                    if (!TryFilterPrecache(pContext->m_pKeyValues, out var filteredKv))
                    {
                        original()(self, pContext);
                        return;
                    }

                    using (filteredKv)
                    {
                        CEntityPrecacheContext context = *pContext;
                        context.m_pKeyValues = filteredKv.Address;
                        original()(self, &context);
                    }
                });

            _useDetour.AttachByVTable(core, "server", "CGamePlayerEquip", "CBaseEntity::Use", original =>
                (self, pInput) =>
                {
                    if (self != 0 && pInput != null && pInput->pActivator != 0)
                    {
                        var equipEntity = core.Memory.ToSchemaClass<CGamePlayerEquip>(self);
                        if (equipEntity is not null && equipEntity.IsValid)
                            HandleUse(equipEntity, pInput->pActivator);
                    }

                    original()(self, pInput);
                });

            core.Event.OnMapLoad += OnMapLoad;
            core.Event.OnMapUnload += OnMapUnload;
            core.GameHooks.Entities.AcceptInput.Pre += OnEntityIdentityAcceptInput;
            _installed = true;

            logger.LogInformation("{ServiceName} 安装完成。", ServiceName);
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

        try { _precacheDetour.Detach(); }
        catch (Exception ex) { logger.LogError(ex, "卸载 {ServiceName} Precache hook 失败。", ServiceName); }

        try { _useDetour.Detach(); }
        catch (Exception ex) { logger.LogError(ex, "卸载 {ServiceName} Use hook 失败。", ServiceName); }

        try { core.Event.OnMapLoad -= OnMapLoad; } catch { }
        try { core.Event.OnMapUnload -= OnMapUnload; } catch { }
        try { core.GameHooks.Entities.AcceptInput.Pre -= OnEntityIdentityAcceptInput; } catch { }

        _playerEquipDict.Clear();
        _removeWeaponsScratch.Clear();
        Array.Clear(_precacheValuesScratch);

        if (wasInstalled)
            logger.LogInformation("{ServiceName} 已卸载。", ServiceName);
    }

    private void OnMapLoad(IOnMapLoadEvent @event) => _playerEquipDict.Clear();

    private void OnMapUnload(IOnMapUnloadEvent @event) => _playerEquipDict.Clear();

    private bool TryFilterPrecache(nint pEntityKv, out CEntityKeyValues filteredKv)
    {
        var hammerUniqueId = NativeCEntityKeyValues__GetString(pEntityKv, "hammerUniqueId");
        HashSet<gear_slot_t>? weapons = null;
        bool filtered = false;

        Array.Clear(_precacheValuesScratch);

        for (int i = 0; i < MaxEquipmentsSize; i++)
        {
            var val = NativeCEntityKeyValues__GetString(pEntityKv, WeaponKeys[i]);
            if (string.IsNullOrEmpty(val))
                continue;

            // 2026-10-22 CS2 更新后 Precache item_* 会导致服务端崩溃，需要过滤
            if (val.StartsWith("item_", StringComparison.OrdinalIgnoreCase))
            {
                filtered = true;
            }
            else
            {
                _precacheValuesScratch[i] = val;
            }

            if (ItemHelper.WeaponGearSlotDict.TryGetValue(val, out var slot))
            {
                weapons ??= [];
                weapons.Add(slot);
            }
        }

        if (weapons is not null && !string.IsNullOrEmpty(hammerUniqueId))
        {
            var hash = HashHammerUniqueId(hammerUniqueId);
            if (hash != EntityUniqueInvalid)
                _playerEquipDict[hash] = weapons;
        }

        if (!filtered)
        {
            filteredKv = null!;
            return false;
        }

        // 仅在检测到 item_* 时按需分配原生 CEntityKeyValues
        filteredKv = new CEntityKeyValues();
        for (int i = 0; i < MaxEquipmentsSize; i++)
        {
            var val = _precacheValuesScratch[i];
            if (val is not null)
                filteredKv.SetString(WeaponKeys[i], val);
        }

        return true;
    }

    private void HandleUse(CGamePlayerEquip entity, nint pActivator)
    {
        var caller = core.EntitySystem.GetEntityByAddress(pActivator);
        if (caller is CCSPlayerPawn pawn && pawn.Valid())
            ApplyStripFlags(pawn, entity);
    }

    private void OnEntityIdentityAcceptInput(ref AcceptInputEntityPreContext ctx)
    {
        if (ctx.Params.EntityInstance is not CGamePlayerEquip equip)
            return;

        var inputName = ctx.Params.InputName;
        if (string.Equals(inputName, "TriggerForAllPlayers", StringComparison.OrdinalIgnoreCase))
        {
            HandleTriggerForAllPlayers(equip);
        }
        else if (string.Equals(inputName, "TriggerForActivatedPlayer", StringComparison.OrdinalIgnoreCase))
        {
            if (!HandleTriggerForActivatedPlayer(equip, ctx.Params.Activator?.Address, ctx.Params.VariantValue))
                ctx.SetHookResult(HookResult.Stop);
        }
    }

    private void HandleTriggerForAllPlayers(CGamePlayerEquip entity)
    {
        uint flags = entity.Spawnflags;
        bool stripFirst = (flags & SF_PLAYEREQUIP_STRIPFIRST) != 0;
        bool stripSame = !stripFirst && (flags & SF_PLAYEREQUIP_ONLYSTRIPSAME) != 0;
        if (!stripFirst && !stripSame)
            return;

        HashSet<gear_slot_t>? stripSet = null;
        if (stripSame)
        {
            var entityId = entity.GetEntityUniqueHash();
            if (!_playerEquipDict.TryGetValue(entityId, out stripSet) || stripSet.Count == 0)
                return;
        }

        foreach (var player in core.PlayerManager.GetAllValidPlayers())
        {
            var pawn = player.PlayerPawn;
            if (!pawn.IsPlayerAlive())
                continue;

            if (stripFirst)
                StripAllWeapons(pawn);
            else
                StripWeaponsBySlots(pawn, stripSet!);
        }
    }

    private bool HandleTriggerForActivatedPlayer(
        CGamePlayerEquip entity,
        nint? pActivator,
        in CVariant<CVariantDefaultAllocator> value)
    {
        if (!pActivator.HasValue || pActivator.Value == 0)
            return true;

        var caller = core.EntitySystem.GetEntityByAddress(pActivator.Value);
        if (caller is not CCSPlayerPawn pawn || !pawn.Valid())
            return true;

        ApplyStripFlags(pawn, entity);

        var itemServices = pawn.ItemServices;
        if (itemServices is null)
            return true;

        if (value.TryGetString(out var weaponName) && !string.IsNullOrEmpty(weaponName) && weaponName != "(null)")
        {
            itemServices.GiveItem(weaponName);
            return false;
        }

        return true;
    }

    private void ApplyStripFlags(CCSPlayerPawn pawn, CGamePlayerEquip entity)
    {
        uint flags = entity.Spawnflags;
        if ((flags & SF_PLAYEREQUIP_STRIPFIRST) != 0)
        {
            StripAllWeapons(pawn);
        }
        else if ((flags & SF_PLAYEREQUIP_ONLYSTRIPSAME) != 0)
        {
            var entityId = entity.GetEntityUniqueHash();
            if (_playerEquipDict.TryGetValue(entityId, out var stripSet) && stripSet.Count > 0)
                StripWeaponsBySlots(pawn, stripSet);
        }
    }

    private static void StripAllWeapons(CCSPlayerPawn pawn) =>
        pawn.ItemServices?.RemoveItems();

    private void StripWeaponsBySlots(CCSPlayerPawn pawn, HashSet<gear_slot_t> stripSet)
    {
        var weaponService = pawn.WeaponServices;
        if (weaponService is null)
            return;

        _removeWeaponsScratch.Clear();
        foreach (var hWeapon in weaponService.MyWeapons)
        {
            var weapon = hWeapon.Value?.As<CCSWeaponBase>();
            var vData = weapon?.WeaponBaseVData;
            if (weapon is not null && vData is not null && stripSet.Contains(vData.GearSlot))
                _removeWeaponsScratch.Add(weapon);
        }

        for (int i = 0; i < _removeWeaponsScratch.Count; i++)
        {
            var item = _removeWeaponsScratch[i];
            weaponService.DropWeapon(item);
            item.Despawn();
        }

        _removeWeaponsScratch.Clear();
    }
}
