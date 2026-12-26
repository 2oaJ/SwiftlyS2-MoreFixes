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
    private const int MaxLogicCaseCount = 16;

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
    /// 安全读取 <see cref="AcceptInputEntityParams.VariantValue"/> 中的浮点值或整值浮点字符串；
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
            return TryParseWholeFloatString(strVal, out targetValue);

        if (variant.TryGetFloat(out var fVal))
        {
            if (!float.IsFinite(fVal) || fVal < int.MinValue || fVal >= 2147483648f)
                return false;

            // 保留旧版向零截断语义（例如 InValue(1.5) 匹配整数 Case "1"），避免改变既有地图分支
            targetValue = (int)fVal;
            return true;
        }

        if (variant.TryGetDouble(out var dVal))
        {
            if (!double.IsFinite(dVal) || dVal < int.MinValue || dVal > int.MaxValue)
                return false;

            targetValue = (int)dVal;
            return true;
        }

        return false;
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
