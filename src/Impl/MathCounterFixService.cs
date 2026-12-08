using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.GameHooks;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.SchemaDefinitions;
using System.Runtime.InteropServices;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl;

/// <summary>
/// 修复 math_counter 向 logic_case 传入浮点值时无法匹配整数 Case 的问题。
/// </summary>
public sealed class MathCounterFixService(ISwiftlyCore core, ILogger<MathCounterFixService> logger)
    : ToggleableGameFixServiceBase(core, logger)
{
    private const int MaxLogicCaseCount = 16;
    private const float IntegerEpsilon = 1e-4f;

    private bool _hookAttached;

    public override string ServiceName => "MathCounterFix";
    protected override string ConVarName => "sw_mathcounterfix_enable";
    protected override string ConVarDescription => "启用 math_counter 浮点传值修复";
    protected override bool DefaultEnabled => true;

    protected override void OnEnable()
    {
        if (_hookAttached)
            return;

        Core.GameHooks.Entities.AcceptInput.Pre += OnEntityIdentityAcceptInput;
        _hookAttached = true;
    }

    protected override void OnDisable()
    {
        if (!_hookAttached)
            return;

        Core.GameHooks.Entities.AcceptInput.Pre -= OnEntityIdentityAcceptInput;
        _hookAttached = false;
    }

    private void OnEntityIdentityAcceptInput(ref AcceptInputEntityPreContext ctx)
    {
        if (ctx.Params.EntityInstance is not CLogicCase logicCase)
            return;

        if (!string.Equals(ctx.Params.InputName, "InValue", StringComparison.OrdinalIgnoreCase))
            return;

        if (!ctx.Params.VariantValue.TryGetFloat(out var fVal) || !float.IsFinite(fVal))
            return;

        float rounded = MathF.Round(fVal);
        if (MathF.Abs(fVal - rounded) >= IntegerEpsilon || rounded < int.MinValue || rounded > int.MaxValue)
            return;

        int targetValue = (int)rounded;
        var cases = logicCase.Case;
        if (cases is null || cases.Address == 0)
            return;

        int count = Math.Min(cases.ElementCount, MaxLogicCaseCount);
        for (int i = 0; i < count; i++)
        {
            var pszCase = Marshal.ReadIntPtr(cases.Address + i * 8);
            if (pszCase == 0)
                continue;

            var sCase = Marshal.PtrToStringUTF8(pszCase);
            if (sCase is not null && int.TryParse(sCase, out var val) && val == targetValue)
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
}
