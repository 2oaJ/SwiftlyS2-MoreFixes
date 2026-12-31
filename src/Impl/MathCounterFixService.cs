using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.GameHooks;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.SchemaDefinitions;
using System.Globalization;
using System.Runtime.InteropServices;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl;

/// <summary>
/// 修复 math_counter 向 logic_case 传入浮点值时无法匹配整数 Case 的问题。
/// </summary>
public sealed class MathCounterFixService(ISwiftlyCore core, ILogger<MathCounterFixService> logger)
    : ToggleableGameFixServiceBase(core, logger)
{
    private const int MaxLogicCaseCount = 32;

    public override string ServiceName => "MathCounterFix";
    protected override string ConVarName => "sw_mathcounterfix_enable";
    protected override string ConVarDescription => "启用 math_counter 浮点传值修复";
    protected override bool DefaultEnabled => true;

    protected override void OnEnable() =>
        Core.GameHooks.Entities.AcceptInput.Pre += OnEntityIdentityAcceptInput;

    protected override void OnDisable() =>
        Core.GameHooks.Entities.AcceptInput.Pre -= OnEntityIdentityAcceptInput;

    private void OnEntityIdentityAcceptInput(ref AcceptInputEntityPreContext ctx)
    {
        if (ctx.Params.EntityInstance is not CLogicCase logicCase)
            return;

        // 仅处理 logic_case 的 InValue 输入，避免误拦截其他输入
        if (!string.Equals(ctx.Params.InputName, "InValue", StringComparison.OrdinalIgnoreCase))
            return;

        if (!TryExtractFloatTargetValue(ref ctx.Params, out var targetValue))
            return;

        var cases = logicCase.Case;
        if (cases is null || cases.Address == 0)
            return;

        int count = Math.Min(cases.ElementCount, MaxLogicCaseCount);
        for (int i = 0; i < count; i++)
        {
            // SDK 索引器访问 CUtlSymbolLarge/string 数组存在崩溃问题，保留直接读取指针的绕过方式
            var pszCase = Marshal.ReadIntPtr(cases.Address + i * 8);
            if (pszCase == 0)
                continue;

            var sCase = Marshal.PtrToStringUTF8(pszCase);
            if (sCase is not null &&
                int.TryParse(sCase, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var val) &&
                val == targetValue)
            {
                ctx.SetHookResult(HookResult.Stop);
                logicCase.AcceptInput(
                    ctx.Params.InputName,
                    val,
                    ctx.Params.Activator,
                    ctx.Params.Caller,
                    ctx.Params.OutputId);
                return;
            }
        }
    }

    /// <summary>
    /// 安全读取 <see cref="AcceptInputEntityParams.VariantValue"/> 中的整值浮点、整值浮点字符串或 Type 5 原始浮点比特；
    /// 当无参输入底层 <c>_variant</c> 为空指针时静默返回 <c>false</c>，避免抛出 <see cref="InvalidOperationException"/>。
    /// </summary>
    private static bool TryExtractFloatTargetValue(ref AcceptInputEntityParams hookParams, out int targetValue)
    {
        try
        {
            return TryExtractFloatTargetValue(in hookParams.VariantValue, out targetValue);
        }
        catch (InvalidOperationException)
        {
            targetValue = 0;
            return false;
        }
    }

    private static bool TryExtractFloatTargetValue(in CVariant<CVariantDefaultAllocator> variant, out int targetValue)
    {
        targetValue = 0;

        if (variant.TryGetString(out var strVal))
        {
            return TryParseWholeFloatString(strVal, out targetValue)
                || TryParseFloatBitsTextToWholeInt(strVal, out targetValue);
        }

        if (variant.TryGetFloat(out var fVal))
            return TryConvertWholeFloatToInt(fVal, out targetValue);

        if (variant.TryGetDouble(out var dVal))
        {
            if (!double.IsFinite(dVal) || dVal < int.MinValue || dVal > int.MaxValue || Math.Truncate(dVal) != dVal)
                return false;

            targetValue = (int)dVal;
            return true;
        }

        // 1:1 对齐原版 ZED-CS2Fixes/src/customio.cpp:678-683：
        // Variant Type 5（FIELD_INT32）携带原始 IEEE-754 float 比特（例如 1065353216 == 1.0f），
        // 真实小整数（如 1）解码为次正规浮点不满足整值校验，不会被误改。
        if (variant.TryGetInt32(out var rawInt))
            return TryConvertFloatBitsIntToWholeInt(rawInt, out targetValue);

        return false;
    }

    /// <summary>
    /// 1:1 对齐原版 <c>LogicCase_WholeFloatBits</c>：仅接受精确整值浮点（如 1.0f、-2.0f），不截断 1.5f 等非整数。
    /// </summary>
    internal static bool TryConvertWholeFloatToInt(float flValue, out int intValue)
    {
        intValue = 0;
        if (!float.IsFinite(flValue) || flValue > 2147483647f || flValue < -2147483648f)
            return false;

        int iValue = (int)flValue;
        if (flValue != (float)iValue)
            return false;

        intValue = iValue;
        return true;
    }

    /// <summary>
    /// 1:1 对齐原版 <c>FIELD_INT32</c> 携带原始 float 比特解码（排除次正规/零/NaN/Inf）。
    /// </summary>
    internal static bool TryConvertFloatBitsIntToWholeInt(int rawBits, out int intValue)
    {
        intValue = 0;
        uint uBits = unchecked((uint)rawBits);
        uint exp = (uBits >> 23) & 0xFFu;
        if (exp == 0u || exp == 0xFFu)
            return false;

        float flValue = BitConverter.Int32BitsToSingle(rawBits);
        return TryConvertWholeFloatToInt(flValue, out intValue);
    }

    /// <summary>
    /// 1:1 对齐原版 <c>LogicCase_FloatBitsText</c>：把 ToString 用 %d 输出的原始浮点比特文本（如 "1065353216"）还原为整值整数。
    /// </summary>
    internal static bool TryParseFloatBitsTextToWholeInt(string? raw, out int intValue)
    {
        intValue = 0;
        if (string.IsNullOrEmpty(raw))
            return false;

        ReadOnlySpan<char> span = raw.AsSpan();
        bool neg = span[0] == '-';
        int idx = neg ? 1 : 0;
        if (idx >= span.Length || span[idx] < '0' || span[idx] > '9')
            return false;

        ulong mag = 0;
        for (int i = idx; i < span.Length; i++)
        {
            char c = span[i];
            if (c < '0' || c > '9')
                return false;
            mag = mag * 10ul + (ulong)(c - '0');
            if (mag > 2147483648ul)
                return false;
        }

        if (mag <= 1000000ul)
            return false;
        if (!neg && mag > 2147483647ul)
            return false;

        int iBits = neg ? unchecked((int)(0L - (long)mag)) : (int)mag;
        uint uBits = unchecked((uint)iBits);
        uint exp = (uBits >> 23) & 0xFFu;
        if (exp == 0u || exp == 0xFFu)
            return false;

        float flValue = BitConverter.Int32BitsToSingle(iBits);
        if (flValue > 1000000000f || flValue < -1000000000f)
            return false;

        return TryConvertWholeFloatToInt(flValue, out intValue);
    }

    /// <summary>
    /// 解析带小数点的整值浮点字符串（如 "1.0"、"-0.00"），要求小数部分全为 '0'。
    /// 纯整数字符串（不含小数点）返回 false，交由引擎原生逻辑处理。
    /// </summary>
    internal static bool TryParseWholeFloatString(string? raw, out int intValue)
    {
        intValue = 0;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var span = raw.AsSpan().Trim();
        var dotIndex = span.IndexOf('.');
        if (dotIndex < 0)
            return false;

        var intPart = span[..dotIndex];
        var fracPart = span[(dotIndex + 1)..];
        if (intPart.IsEmpty || fracPart.IsEmpty)
            return false;

        for (int i = 0; i < fracPart.Length; i++)
        {
            if (fracPart[i] != '0')
                return false;
        }

        return int.TryParse(intPart, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out intValue);
    }
}
