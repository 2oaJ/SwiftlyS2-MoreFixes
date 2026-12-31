using SwiftlyS2.Shared;
using SwiftlyS2.Shared.SchemaDefinitions;
using System.Runtime.InteropServices;
using System.Text;
using static ZombiEden.CS2.SwiftlyS2.Fixes.Sdk.GameTypes;

namespace ZombiEden.CS2.SwiftlyS2.Fixes;

/// <summary>
/// 共享的 <c>CBaseEntity::Precache</c> 虚表 Hook 委托类型，
/// 防止多个服务挂载共享基类 Precache 地址的实体类时触发 SwiftlyS2 同地址异委托类型冲突。
/// </summary>
internal unsafe delegate void CBaseEntityPrecacheDelegate(nint pEntity, CEntityPrecacheContext* pContext);

/// <summary>
/// 共享的 <c>CBaseEntity::EndTouch</c> 虚表 Hook 委托类型，
/// 防止多个服务挂载共享 <c>CBaseTrigger::EndTouch</c> 地址的触发器类时触发 SwiftlyS2 同地址异委托类型冲突。
/// </summary>
internal delegate void CBaseEntityEndTouchDelegate(nint pEntity, nint pOther);

public static class GameFunctions
{
    private const string GameResourceServiceServerInterface = "GameResourceServiceServerV001";

    private delegate nint CGameEntitySystem__FindEntityByName_t(
        nint pEntitySystem,
        nint pStartEntity,
        nint pszName,
        nint pSearchingEntity,
        nint pActivator,
        nint pCaller,
        nint pFilter);

    private delegate nint CBaseEntity__SetGroundEntity_t(nint pEntity, nint pTargetEntity, nint pUnkEntity);
    private delegate void CBaseEntity__SetGravityScale_t(nint pEntity, float flGravityScale);

    private static ISwiftlyCore? _core;
    private static nint _pEntitySystem;
    private static CGameEntitySystem__FindEntityByName_t? _fnFindEntityByName;
    private static CBaseEntity__SetGroundEntity_t? _fnSetGroundEntity;
    private static CBaseEntity__SetGravityScale_t? _fnSetGravityScale;

    public static bool HasSetGravityScale => _fnSetGravityScale is not null;

    public static unsafe void Setup(ISwiftlyCore core)
    {
        _core = core;
        _fnFindEntityByName = Marshal.GetDelegateForFunctionPointer<CGameEntitySystem__FindEntityByName_t>(
            core.GameData.GetSignature("CGameEntitySystem_FindEntityByName"));
        _fnSetGroundEntity = Marshal.GetDelegateForFunctionPointer<CBaseEntity__SetGroundEntity_t>(
            core.GameData.GetSignature("CBaseEntity::SetGroundEntity"));

        _fnSetGravityScale = null;
        try
        {
            var setGravityScaleSig = core.GameData.GetSignature("CBaseEntity::SetGravityScale");
            if (setGravityScaleSig != 0)
            {
                _fnSetGravityScale = Marshal.GetDelegateForFunctionPointer<CBaseEntity__SetGravityScale_t>(setGravityScaleSig);
            }
        }
        catch
        {
            _fnSetGravityScale = null;
        }

        var offset = core.GameData.GetOffset("GameEntitySystem");
        var pGameResourceService = core.Memory.GetInterfaceByName(GameResourceServiceServerInterface)!.Value;
        _pEntitySystem = *(nint*)(pGameResourceService + offset);
    }

    public static void Reset()
    {
        _core = null;
        _pEntitySystem = 0;
        _fnFindEntityByName = null;
        _fnSetGroundEntity = null;
        _fnSetGravityScale = null;
    }

    public static unsafe CBaseEntity? UTIL_FindEntityByName(
        CEntityInstance? startEntity,
        string szName,
        CEntityInstance? searchingEntity = null,
        CEntityInstance? activator = null,
        CEntityInstance? caller = null,
        nint pFilter = 0)
    {
        if (string.IsNullOrEmpty(szName))
            return null;

        nint startAddr = startEntity?.Address ?? 0;
        nint searchAddr = searchingEntity?.Address ?? 0;
        nint actAddr = activator?.Address ?? 0;
        nint callerAddr = caller?.Address ?? 0;

        nint res;
        int maxBytes = Encoding.UTF8.GetMaxByteCount(szName.Length) + 1;
        if (maxBytes <= 256)
        {
            Span<byte> buf = stackalloc byte[256];
            int written = Encoding.UTF8.GetBytes(szName, buf);
            buf[written] = 0;
            fixed (byte* pName = buf)
            {
                res = _fnFindEntityByName!(_pEntitySystem, startAddr, (nint)pName, searchAddr, actAddr, callerAddr, pFilter);
            }
        }
        else
        {
            nint pszName = Marshal.StringToCoTaskMemUTF8(szName);
            try
            {
                res = _fnFindEntityByName!(_pEntitySystem, startAddr, pszName, searchAddr, actAddr, callerAddr, pFilter);
            }
            finally
            {
                Marshal.FreeCoTaskMem(pszName);
            }
        }

        return res != 0 ? _core!.EntitySystem.GetEntityByAddress(res)?.As<CBaseEntity>() : null;
    }

    public static void SetGroundEntity(this CBaseEntity ent, CBaseEntity? target) =>
        _fnSetGroundEntity!(ent.Address, target?.Address ?? 0, 0);

    /// <summary>
    /// 调用原生 <c>CBaseEntity::SetGravityScale</c> 并同步 Schema 字段；
    /// 先调用原生函数，避免预先写入相同值导致原生函数早退跳过内部物理/预测同步。
    /// </summary>
    public static void SetGravityScale(CBaseEntity entity, float gravityScale)
    {
        if (!entity.IsValid)
            return;

        _fnSetGravityScale?.Invoke(entity.Address, gravityScale);

        if (entity.GravityScale != gravityScale)
        {
            entity.GravityScale = gravityScale;
            entity.GravityScaleUpdated();
        }

        if (entity.ActualGravityScale != gravityScale)
            entity.ActualGravityScale = gravityScale;
    }
}
