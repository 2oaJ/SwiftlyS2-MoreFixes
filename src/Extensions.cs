using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.SchemaDefinitions;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;

namespace ZombiEden.CS2.SwiftlyS2.Fixes;

public static class Extensions
{
    public const uint EntityMurmurHashSeed = 0x97984357;
    public const uint EntityUniqueInvalid = ~0u;

    private const int KeyValuesFloatKind = 5;

    private static ISwiftlyCore? _core;
    private static Func<nint, string, string>? _kvGetString;
    private static Func<nint, string, float>? _kvGetFloat;
    private static bool _kvInitialized;

    public static void Setup(ISwiftlyCore core)
    {
        _core = core;
        _kvInitialized = false;
        _kvGetString = null;
        _kvGetFloat = null;
    }

    public static void Reset()
    {
        _core = null;
        _kvInitialized = false;
        _kvGetString = null;
        _kvGetFloat = null;
    }

    public static bool TryParseConVarBool(string? raw, out bool value)
    {
        if (bool.TryParse(raw, out value))
            return true;

        if (int.TryParse(raw, out var numeric))
        {
            value = numeric != 0;
            return true;
        }

        value = false;
        return false;
    }

    public static uint HashHammerUniqueId(string? hammerUniqueId)
    {
        if (string.IsNullOrEmpty(hammerUniqueId))
            return EntityUniqueInvalid;

        return MurmurHash2.HashStringLowercase(hammerUniqueId, EntityMurmurHashSeed);
    }

    public static uint GetEntityUniqueHash(this CBaseEntity entity) =>
        HashHammerUniqueId(entity.UniqueHammerID);

    public static bool IsPlayerAlive([NotNullWhen(true)] this CCSPlayerPawn? pawn) =>
        pawn.Valid() && (LifeState_t)pawn.LifeState == LifeState_t.LIFE_ALIVE;

    public static bool Valid([NotNullWhen(true)] this CBasePlayerPawn? pawn)
    {
        try
        {
            return pawn is not null && pawn.IsValid;
        }
        catch
        {
            return false;
        }
    }

    public static matrix3x4_t EntityToWorldTransform(this CGameSceneNode node)
    {
        matrix3x4_t mat = new();

        QAngle angles = node.AbsRotation;
        Vector pos = node.AbsOrigin;

        const float deg2Rad = MathF.PI / 180f;
        (float sy, float cy) = MathF.SinCos(angles.Yaw * deg2Rad);
        (float sp, float cp) = MathF.SinCos(angles.Pitch * deg2Rad);
        (float sr, float cr) = MathF.SinCos(angles.Roll * deg2Rad);

        float crcy = cr * cy;
        float crsy = cr * sy;
        float srcy = sr * cy;
        float srsy = sr * sy;

        mat[0, 0] = cp * cy;
        mat[0, 1] = sp * srcy - crsy;
        mat[0, 2] = sp * crcy + srsy;
        mat[0, 3] = pos.X;

        mat[1, 0] = cp * sy;
        mat[1, 1] = sp * srsy + crcy;
        mat[1, 2] = sp * crsy - srcy;
        mat[1, 3] = pos.Y;

        mat[2, 0] = -sp;
        mat[2, 1] = sr * cp;
        mat[2, 2] = cr * cp;
        mat[2, 3] = pos.Z;

        return mat;
    }

    public static void Disarm(this CBasePlayerWeapon weapon)
    {
        if (_core is null)
            return;

        ref var globals = ref _core.Engine.GlobalVars;
        ref var nextPrimaryAttackTick = ref weapon.NextPrimaryAttackTick.Value;
        ref var nextSecondaryAttackTick = ref weapon.NextSecondaryAttackTick.Value;

        int disarmUntil = globals.TickCount + 24;
        nextPrimaryAttackTick = int.Max(nextPrimaryAttackTick, disarmUntil);
        nextSecondaryAttackTick = int.Max(nextSecondaryAttackTick, disarmUntil);
    }

    public static bool IsBot(this CBasePlayerController controller) =>
        (controller.Flags & (uint)Flags_t.FL_FAKECLIENT) != 0;

    public static string NativeCEntityKeyValues__GetString(nint pEntityKv, string key)
    {
        EnsureKeyValuesBindings();
        if (_kvGetString is null || pEntityKv == 0)
            return string.Empty;

        return _kvGetString(pEntityKv, key) ?? string.Empty;
    }

    public static float NativeCEntityKeyValues__GetFloat(nint pEntityKv, string key)
    {
        EnsureKeyValuesBindings();
        if (_kvGetFloat is null || pEntityKv == 0)
            return 0f;

        return _kvGetFloat(pEntityKv, key);
    }

    private static void EnsureKeyValuesBindings()
    {
        if (_kvInitialized)
            return;

        _kvInitialized = true;
        var nativeType = Type.GetType("SwiftlyS2.Core.Natives.NativeCEntityKeyValues, SwiftlyS2.CS2");
        if (nativeType is null)
            return;

        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        var getStringMethod = nativeType.GetMethod("GetString", flags, [typeof(nint), typeof(string)]);
        if (getStringMethod is not null)
            _kvGetString = getStringMethod.CreateDelegate<Func<nint, string, string>>();

        // 1.4.x 提供 GetFloat(nint, string)；1.5.x 提供 GetValue(nint, string, kind, nint)
        var getFloatMethod = nativeType.GetMethod("GetFloat", flags, [typeof(nint), typeof(string)]);
        if (getFloatMethod is not null)
        {
            _kvGetFloat = getFloatMethod.CreateDelegate<Func<nint, string, float>>();
            return;
        }

        var getValueMethod = nativeType.GetMethod("GetValue", flags);
        if (getValueMethod is not null)
        {
            var parameters = getValueMethod.GetParameters();
            if (parameters.Length == 4)
            {
                var pKv = Expression.Parameter(typeof(nint), "pKv");
                var pKey = Expression.Parameter(typeof(string), "key");
                var pOut = Expression.Parameter(typeof(nint), "pOut");
                var kindArg = Expression.Convert(Expression.Constant(KeyValuesFloatKind), parameters[2].ParameterType);
                var call = Expression.Call(getValueMethod, pKv, pKey, kindArg, pOut);
                var invoker = Expression.Lambda<Action<nint, string, nint>>(call, pKv, pKey, pOut).Compile();

                _kvGetFloat = (kv, key) =>
                {
                    float value = default;
                    unsafe
                    {
                        invoker(kv, key, (nint)(&value));
                    }
                    return value;
                };
            }
        }
    }
}
