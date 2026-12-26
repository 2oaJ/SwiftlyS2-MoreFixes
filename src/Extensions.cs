using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.SchemaDefinitions;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reflection;

namespace ZombiEden.CS2.SwiftlyS2.Fixes;

public static class Extensions
{
    private static ISwiftlyCore? _core;
    private static Type? _nativeCEntityKeyValues;
    private static MethodInfo? _fnNativeCEntityKeyValues__GetString;
    private static MethodInfo? _fnNativeCEntityKeyValues__GetValue;

    private enum CEntityKeyValuesValueKind
    {
        Bool,
        Int32,
        UInt32,
        Int64,
        UInt64,
        Float,
        Double,
        Ptr,
        StringToken,
        Color,
        Vector,
        Vector2D,
        Vector4D,
        QAngle
    }

    public static void Setup(ISwiftlyCore core)
    {
        _core = core;
        _nativeCEntityKeyValues = Type.GetType("SwiftlyS2.Core.Natives.NativeCEntityKeyValues, SwiftlyS2.CS2");
        _fnNativeCEntityKeyValues__GetString = _nativeCEntityKeyValues!.GetMethod("GetString", BindingFlags.Public | BindingFlags.Static | BindingFlags.InvokeMethod);
        _fnNativeCEntityKeyValues__GetValue = _nativeCEntityKeyValues!.GetMethod("GetValue", BindingFlags.Public | BindingFlags.Static | BindingFlags.InvokeMethod);
    }

    public static bool IsPlayerAlive(this CCSPlayerPawn? pawn)
    {
        if (!pawn.Valid())
        {
            return false;
        }

        return (LifeState_t)pawn.LifeState == LifeState_t.LIFE_ALIVE;
    }

    public static bool Valid([NotNullWhen(true)] this CBasePlayerPawn? pawn)
    {
        try
        {
            if (pawn is null)
            {
                return false;
            }
            if (!pawn.IsValid)
            {
                return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static matrix3x4_t EntityToWorldTransform(this CGameSceneNode node)
    {
        matrix3x4_t mat = new();

        // 获取绝对旋转和位置
        QAngle angles = node.AbsRotation;
        Vector pos = node.AbsOrigin;

        // 使用QAngle的属性直接访问
        float yawRad = angles.Yaw * MathF.PI / 180f;   // 使用MathF.PI / 180f 作为DEG2RAD
        float pitchRad = angles.Pitch * MathF.PI / 180f;
        float rollRad = angles.Roll * MathF.PI / 180f;

        float sy = MathF.Sin(yawRad);
        float cy = MathF.Cos(yawRad);
        float sp = MathF.Sin(pitchRad);
        float cp = MathF.Cos(pitchRad);
        float sr = MathF.Sin(rollRad);
        float cr = MathF.Cos(rollRad);

        // 预计算
        float crcy = cr * cy;
        float crsy = cr * sy;
        float srcy = sr * cy;
        float srsy = sr * sy;

        // 填充矩阵（第0行）
        mat[0, 0] = cp * cy;
        mat[0, 1] = sp * srcy - crsy;
        mat[0, 2] = sp * crcy + srsy;
        mat[0, 3] = pos.X;

        // 填充矩阵（第1行）
        mat[1, 0] = cp * sy;
        mat[1, 1] = sp * srsy + crcy;
        mat[1, 2] = sp * crsy - srcy;
        mat[1, 3] = pos.Y;

        // 填充矩阵（第2行）
        mat[2, 0] = -sp;
        mat[2, 1] = sr * cp;
        mat[2, 2] = cr * cp;
        mat[2, 3] = pos.Z;

        return mat;
    }

    public static void Disarm(this CBasePlayerWeapon weapon)
    {
        if (_core is null)
        {
            return;
        }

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

        nextPrimaryAttackTick = int.Max(nextPrimaryAttackTick, tickCount + 24);
        nextSecondaryAttackTick = int.Max(nextSecondaryAttackTick, tickCount + 24);
    }

    public static bool IsBot(this CBasePlayerController controller)
    {
        return (controller.Flags & (uint)Flags_t.FL_FAKECLIENT) != 0;
    }

    public static string NativeCEntityKeyValues__GetString(nint pEntityKv, string key)
    {
        return (string)_fnNativeCEntityKeyValues__GetString!.Invoke(null, [pEntityKv, key])!;
    }

    public static float NativeCEntityKeyValues__GetFloat(nint pEntityKv, string key)
    {
        float value = default;

        unsafe
        {
            _ = _fnNativeCEntityKeyValues__GetValue!.Invoke(null, [pEntityKv, key, CEntityKeyValuesValueKind.Float, (nint)(&value)])!;
        }

        return value;
    }

    /// <summary>
    /// 安全解析 ConVar 布尔字符串值：支持 "1"、"0"、"true"、"false"（忽略前后空白与大小写），永不抛异常。
    /// </summary>
    public static bool TryParseConVarBool(string? rawValue, out bool value)
    {
        value = false;
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return false;
        }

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
        {
            return false;
        }

        return int.TryParse(rawValue.AsSpan().Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }
}
