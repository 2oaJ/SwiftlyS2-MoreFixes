using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Memory;

namespace ZombiEden.CS2.SwiftlyS2.Fixes;

/// <summary>
/// 统一管理原生 Signature / VTable Hook 的安装与幂等卸载，避免部分失败或重复拆卸残留。
/// </summary>
internal sealed class ManagedDetour<TDelegate> where TDelegate : Delegate
{
    private IUnmanagedFunction<TDelegate>? _function;
    private Guid _hookId;

    public bool IsAttached => _function is not null && _hookId != Guid.Empty;

    public void AttachBySignature(ISwiftlyCore core, string signatureName, Func<Func<TDelegate>, TDelegate> hookFactory)
    {
        if (IsAttached)
            return;

        var signature = core.GameData.GetSignature(signatureName);
        if (signature == 0)
            throw new InvalidOperationException($"未找到签名 {signatureName}。");

        var function = core.Memory.GetUnmanagedFunctionByAddress<TDelegate>(signature)
            ?? throw new InvalidOperationException($"无法为签名 {signatureName} 创建 unmanaged function。");

        var hookId = function.AddHook(hookFactory);
        if (hookId == Guid.Empty)
            throw new InvalidOperationException($"安装签名 {signatureName} hook 失败（返回空 HookId）。");

        _function = function;
        _hookId = hookId;
    }

    public void AttachByVTable(
        ISwiftlyCore core,
        string moduleName,
        string className,
        string offsetName,
        Func<Func<TDelegate>, TDelegate> hookFactory)
    {
        if (IsAttached)
            return;

        var vtable = core.Memory.GetVTableAddress(moduleName, className);
        if (!vtable.HasValue || vtable.Value == 0)
            throw new InvalidOperationException($"未找到 {moduleName}::{className} vtable。");

        var offset = core.GameData.GetOffset(offsetName);
        if (offset < 0)
            throw new InvalidOperationException($"未找到 offset {offsetName}。");

        var function = core.Memory.GetUnmanagedFunctionByVTable<TDelegate>(vtable.Value, offset)
            ?? throw new InvalidOperationException($"无法为 {className}::{offsetName} 创建 vtable hook。");

        var hookId = function.AddHook(hookFactory);
        if (hookId == Guid.Empty)
            throw new InvalidOperationException($"安装 {className}::{offsetName} vtable hook 失败（返回空 HookId）。");

        _function = function;
        _hookId = hookId;
    }

    public void Detach()
    {
        var function = _function;
        var hookId = _hookId;
        _function = null;
        _hookId = Guid.Empty;

        if (function is not null && hookId != Guid.Empty)
            function.RemoveHook(hookId);
    }
}
