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
    private static bool _entityFinderResolved;
    private static bool _setGroundEntityResolved;

    public static void Setup(ISwiftlyCore core)
    {
        _core = core;
        ResetResolvedState();
    }

    public static void Reset()
    {
        _core = null;
        ResetResolvedState();
    }

    private static void ResetResolvedState()
    {
        _pEntitySystem = 0;
        _fnFindEntityByName = null;
        _fnSetGroundEntity = null;
        _entityFinderResolved = false;
        _setGroundEntityResolved = false;
    }

    public static unsafe CBaseEntity? UTIL_FindEntityByName(
        CEntityInstance? startEntity,
        string szName,
        CEntityInstance? searchingEntity = null,
        CEntityInstance? activator = null,
        CEntityInstance? caller = null,
        nint pFilter = 0)
    {
        if (string.IsNullOrEmpty(szName) || !EnsureEntityFinder())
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

        if (res == 0)
            return null;

        return _core?.EntitySystem.GetEntityByAddress(res)?.As<CBaseEntity>();
    }

    public static void SetGroundEntity(this CBaseEntity ent, CBaseEntity? target)
    {
        if (!EnsureSetGroundEntity())
            return;

        _fnSetGroundEntity!(ent.Address, target?.Address ?? 0, 0);
    }

    private static unsafe bool EnsureEntityFinder()
    {
        if (_entityFinderResolved)
            return _fnFindEntityByName is not null && _pEntitySystem != 0;

        _entityFinderResolved = true;
        var core = _core;
        if (core is null)
            return false;

        try
        {
            var sig = core.GameData.GetSignature("CGameEntitySystem_FindEntityByName");
            if (sig == 0)
                return false;

            var offset = core.GameData.GetOffset("GameEntitySystem");
            if (offset <= 0)
                return false;

            var pGameResourceService = core.Memory.GetInterfaceByName(GameResourceServiceServerInterface);
            if (!pGameResourceService.HasValue || pGameResourceService.Value == 0)
                return false;

            var entitySystem = *(nint*)(pGameResourceService.Value + offset);
            if (entitySystem == 0)
                return false;

            _fnFindEntityByName = Marshal.GetDelegateForFunctionPointer<CGameEntitySystem__FindEntityByName_t>(sig);
            _pEntitySystem = entitySystem;
            return true;
        }
        catch
        {
            _fnFindEntityByName = null;
            _pEntitySystem = 0;
            return false;
        }
    }

    private static bool EnsureSetGroundEntity()
    {
        if (_setGroundEntityResolved)
            return _fnSetGroundEntity is not null;

        _setGroundEntityResolved = true;
        var core = _core;
        if (core is null)
            return false;

        try
        {
            var sig = core.GameData.GetSignature("CBaseEntity::SetGroundEntity");
            if (sig == 0)
                return false;

            _fnSetGroundEntity = Marshal.GetDelegateForFunctionPointer<CBaseEntity__SetGroundEntity_t>(sig);
            return true;
        }
        catch
        {
            _fnSetGroundEntity = null;
            return false;
        }
    }
}
