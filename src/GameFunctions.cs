using SwiftlyS2.Shared;
using SwiftlyS2.Shared.SchemaDefinitions;
using System.Runtime.InteropServices;
using System.Text;

namespace ZombiEden.CS2.SwiftlyS2.Fixes;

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

    private static ISwiftlyCore? _core;
    private static nint _pEntitySystem;
    private static CGameEntitySystem__FindEntityByName_t? _fnFindEntityByName;
    private static CBaseEntity__SetGroundEntity_t? _fnSetGroundEntity;

    public static unsafe void Setup(ISwiftlyCore core)
    {
        _core = core;
        _fnFindEntityByName = Marshal.GetDelegateForFunctionPointer<CGameEntitySystem__FindEntityByName_t>(
            core.GameData.GetSignature("CGameEntitySystem_FindEntityByName"));
        _fnSetGroundEntity = Marshal.GetDelegateForFunctionPointer<CBaseEntity__SetGroundEntity_t>(
            core.GameData.GetSignature("CBaseEntity::SetGroundEntity"));

        var offset = core.GameData.GetOffset("GameEntitySystem");
        var pGameResourceService = core.Memory.GetInterfaceByName(GameResourceServiceServerInterface)!.Value;
        _pEntitySystem = *(nint*)(pGameResourceService + offset);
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
}
