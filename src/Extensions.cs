using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.SchemaDefinitions;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;

namespace ZombiEden.CS2.SwiftlyS2.Fixes;

public static class Extensions
{
    public const uint EntityMurmurHashSeed = 0x97984357;
    public const uint EntityUniqueInvalid = ~0u;

    private const int KeyValuesFloatKind = 5;

    private static ISwiftlyCore? _core;
    private static Func<nint, string, string>? _kvGetString;
    private static Action<nint, string, int, nint>? _kvGetValue;

    public static void Setup(ISwiftlyCore core)
    {
        _core = core;
        // 生产宿主运行于 SwiftlyS2 1.4.14+/1.5.x（编译期仍锁定 1.4.2-beta.25），NativeCEntityKeyValues 为 internal，通过委托直接绑定 GetValue
        var nativeType = Type.GetType("SwiftlyS2.Core.Natives.NativeCEntityKeyValues, SwiftlyS2.CS2")
            ?? throw new InvalidOperationException("未找到 NativeCEntityKeyValues 类型。");

        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
        _kvGetString = nativeType.GetMethod("GetString", flags, [typeof(nint), typeof(string)])
            ?.CreateDelegate<Func<nint, string, string>>()
            ?? throw new InvalidOperationException("未找到 NativeCEntityKeyValues.GetString 方法。");
        _kvGetValue = nativeType.GetMethod("GetValue", flags, [typeof(nint), typeof(string), typeof(int), typeof(nint)])
            ?.CreateDelegate<Action<nint, string, int, nint>>()
            ?? throw new InvalidOperationException("未找到 NativeCEntityKeyValues.GetValue 方法。");
    }

    /// <summary>
    /// 安全解析 ConVar 布尔字符串值：支持 "1"、"0"、"true"、"false"（忽略前后空白与大小写），永不抛异常。
    /// </summary>
    public static bool TryParseConVarBool(string? rawValue, out bool value)
    {
        value = false;
        if (string.IsNullOrWhiteSpace(rawValue))
            return false;

        var trimmed = rawValue.AsSpan().Trim();
        if (trimmed.Equals("1", StringComparison.Ordinal) ||
            trimmed.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            value = true;
            return true;
        }

        if (trimmed.Equals("0", StringComparison.Ordinal) ||
            trimmed.Equals("false", StringComparison.OrdinalIgnoreCase))
        {
            value = false;
            return true;
        }

        return false;
    }

    /// <summary>
    /// 安全解析 ConVar 整数字符串值（忽略前后空白），永不抛异常。
    /// </summary>
    public static bool TryParseConVarInt(string? rawValue, out int value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(rawValue))
            return false;

        return int.TryParse(rawValue.AsSpan().Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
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

        int tickCount;
        try
        {
            tickCount = _core.Engine.GlobalVars.TickCount;
        }
        catch
        {
            return;
        }

        ref var nextPrimaryAttackTick = ref weapon.NextPrimaryAttackTick.Value;
        ref var nextSecondaryAttackTick = ref weapon.NextSecondaryAttackTick.Value;

        int disarmUntil = tickCount + 24;
        nextPrimaryAttackTick = int.Max(nextPrimaryAttackTick, disarmUntil);
        nextSecondaryAttackTick = int.Max(nextSecondaryAttackTick, disarmUntil);
    }

    public static bool IsBot(this CBasePlayerController controller) =>
        (controller.Flags & (uint)Flags_t.FL_FAKECLIENT) != 0;

    public static string NativeCEntityKeyValues__GetString(nint pEntityKv, string key) =>
        pEntityKv != 0 ? _kvGetString!(pEntityKv, key) ?? string.Empty : string.Empty;

    public static unsafe float NativeCEntityKeyValues__GetFloat(nint pEntityKv, string key)
    {
        if (pEntityKv == 0)
            return 0f;

        float value = default;
        _kvGetValue!(pEntityKv, key, KeyValuesFloatKind, (nint)(&value));
        return value;
    }
}
