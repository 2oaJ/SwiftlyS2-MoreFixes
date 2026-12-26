using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Convars;
using SwiftlyS2.Shared.Events;
using SwiftlyS2.Shared.GameHooks;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.SchemaDefinitions;
using System.Globalization;
using System.Runtime.InteropServices;
using ZombiEden.CS2.SwiftlyS2.Fixes.Interface;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl;

public class MathCounterFixService : IMathCounterFixService
{
    private const string EnableConVarName = "sw_mathcounterfix_enable";
    public string ServiceName => "MathCounterFix";

    private readonly ISwiftlyCore _core;
    private readonly ILogger _logger;

    private IConVar<bool>? _enableConVar;
    private bool _enabled;

    public MathCounterFixService(ISwiftlyCore core, ILogger<MathCounterFixService> logger)
    {
        _core = core;
        _logger = logger;
    }

    public void Install()
    {
        try
        {
            _enableConVar = _core.ConVar.CreateOrFind(EnableConVarName, "启用 math_counter 浮点传值修复", true, ConvarFlags.SERVER_CAN_EXECUTE);
            _enabled = _enableConVar.Value;

            _core.Event.OnConVarValueChanged += OnConVarValueChanged;

            _core.GameHooks.Entities.AcceptInput.Pre += OnEntityIdentityAcceptInput;

            _logger.LogInformation("{ServiceName} 安装完成，当前启用状态: {Enabled}", ServiceName, _enabled);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "安装 {ServiceName} 失败。", ServiceName);
            throw;
        }
    }

    public void Uninstall()
    {
        try
        {
            _core.Event.OnConVarValueChanged -= OnConVarValueChanged;

            _core.GameHooks.Entities.AcceptInput.Pre -= OnEntityIdentityAcceptInput;

            _logger.LogInformation("{ServiceName} 已卸载。", ServiceName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "卸载 {ServiceName} 失败。", ServiceName);
        }
    }

    private void OnConVarValueChanged(IOnConVarValueChanged @event)
    {
        if (_enableConVar is null || @event.ConVarName != EnableConVarName)
        {
            return;
        }

        if (!Extensions.TryParseConVarBool(@event.NewValue, out var newValue))
        {
            _logger.LogWarning("{ServiceName} 收到无法解析的 ConVar 值: {Value}", ServiceName, @event.NewValue);
            return;
        }

        if (_enabled == newValue)
        {
            return;
        }

        _enabled = newValue;
        _logger.LogInformation("{ServiceName} 开关切换为 {Enabled}", ServiceName, _enabled);
    }

    private void OnEntityIdentityAcceptInput(ref AcceptInputEntityPreContext ctx)
    {
        if (!_enabled)
        {
            return;
        }

        // 仅处理 logic_case 的 InValue 输入，避免误拦截其他输入
        if (!string.Equals(ctx.Params.InputName, "InValue", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (ctx.Params.EntityInstance is CLogicCase logicCase)
        {
            HandleLogicCase(logicCase, ref ctx);
        }
    }

    private void HandleLogicCase(CLogicCase logicCase, ref AcceptInputEntityPreContext ctx)
    {
        if (!TryExtractWholeFloatValue(ref ctx.Params, out var intValue))
        {
            return;
        }

        var cases = logicCase.Case;
        if (cases == null)
        {
            return;
        }

        for (int i = 0; i < cases.ElementCount; i++)
        {
            // SDK 索引器访问 CUtlSymbolLarge/string 数组存在崩溃问题，保留直接读取指针的绕过方式
            var pszCase = Marshal.ReadIntPtr(cases.Address + i * 8);
            if (pszCase == 0)
            {
                continue;
            }

            var sCase = Marshal.PtrToStringUTF8(pszCase);
            if (sCase == null)
            {
                continue;
            }

            if (int.TryParse(sCase, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var caseVal) && caseVal == intValue)
            {
                ctx.SetHookResult(HookResult.Stop);
                logicCase.AcceptInput(ctx.Params.InputName, intValue, ctx.Params.Activator, ctx.Params.Caller, ctx.Params.OutputId);
                return;
            }
        }
    }

    /// <summary>
    /// 安全读取 <see cref="AcceptInputEntityParams.VariantValue"/> 中的整值浮点；
    /// 当无参输入底层 <c>_variant</c> 为空指针时静默返回 <c>false</c>，避免抛出 <see cref="InvalidOperationException"/>。
    /// </summary>
    private static bool TryExtractWholeFloatValue(ref AcceptInputEntityParams hookParams, out int intValue)
    {
        try
        {
            return TryExtractWholeFloatValue(in hookParams.VariantValue, out intValue);
        }
        catch (InvalidOperationException)
        {
            intValue = 0;
            return false;
        }
    }

    /// <summary>
    /// 仅当入参为整值浮点字符串（例如 "1.0"、"-2.00"）或整值浮点数值（例如 1.0f）时提取精确整数；
    /// 绝不静默截断非整数浮点（例如 "1.5" 或 1.5f）。
    /// </summary>
    private static bool TryExtractWholeFloatValue(in CVariant<CVariantDefaultAllocator> variant, out int intValue)
    {
        intValue = 0;

        if (variant.TryGetString(out var strVal))
        {
            return TryParseWholeFloatString(strVal, out intValue);
        }

        if (variant.TryGetFloat(out var fVal))
        {
            if (!float.IsFinite(fVal) || fVal < int.MinValue || fVal > int.MaxValue)
            {
                return false;
            }

            if (MathF.Truncate(fVal) != fVal)
            {
                return false;
            }

            intValue = (int)fVal;
            return true;
        }

        if (variant.TryGetDouble(out var dVal))
        {
            if (!double.IsFinite(dVal) || dVal < int.MinValue || dVal > int.MaxValue)
            {
                return false;
            }

            if (Math.Truncate(dVal) != dVal)
            {
                return false;
            }

            intValue = (int)dVal;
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
        {
            return false;
        }

        var span = raw.AsSpan().Trim();
        var dotIndex = span.IndexOf('.');
        if (dotIndex < 0)
        {
            return false;
        }

        var intPart = span[..dotIndex];
        var fracPart = span[(dotIndex + 1)..];
        if (intPart.IsEmpty || fracPart.IsEmpty)
        {
            return false;
        }

        // 小数部分必须全部为 '0'，避免静默截断 "1.5" 等非整数
        for (int i = 0; i < fracPart.Length; i++)
        {
            if (fracPart[i] != '0')
            {
                return false;
            }
        }

        return int.TryParse(intPart, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out intValue);
    }
}
