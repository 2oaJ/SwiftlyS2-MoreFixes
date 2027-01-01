using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using ZombiEden.CS2.SwiftlyS2.Fixes.Native;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl;

/// <summary>
/// 高性能原生双无锁 FieldPath 缓存服务（仅 Windows）：
/// 通过 zed_fixes_native.dll 挂接 networksystem.dll 的 FieldPathLookup 与 FieldPathFindOrAdd，
/// 消除多线程快照打包时 CThreadRWLock_FastRead 全核缓存行争用导致的进服卡顿。
/// </summary>
public sealed class FieldPathCacheFixService(
    ISwiftlyCore core,
    ILogger<FieldPathCacheFixService> logger)
    : ToggleableGameFixServiceBase(core, logger)
{
    private const string NativeLibraryName = "zed_fixes_native.dll";

    public override string ServiceName => "FieldPathCacheFix";
    protected override string ConVarName => "sw_fieldpath_cache_enable";
    protected override string ConVarDescription => "启用原生无锁 FieldPathLookup 与 FieldPathFindOrAdd 缓存（消除进服快照多核锁争用，仅 Windows）。";
    protected override bool DefaultEnabled => true;

    private readonly NativeFixesBridge _bridge = new();
    private bool _hooksInitialized;

    protected override void OnEnable()
    {
        if (!OperatingSystem.IsWindows())
        {
            Logger.LogInformation("{ServiceName} 仅适用于 Windows，已跳过。", ServiceName);
            return;
        }

        if (_hooksInitialized)
        {
            _bridge.SetEnabled(true);
            return;
        }

        string libraryPath = ResolveNativeLibraryPath();
        if (!_bridge.TryLoad(libraryPath, out string? loadError))
        {
            Logger.LogError("{ServiceName} 加载原生缓存库失败：{Error}", ServiceName, loadError);
            return;
        }

        int rc = _bridge.Install(initialEnabled: true, out ZedFixesFieldPathStatus status);
        bool anyInstalled = status.LookupInstalled != 0 || status.FindInstalled != 0;
        if (rc != (int)ZedFixesFieldPathError.Ok || !anyInstalled)
        {
            Logger.LogWarning(
                "{ServiceName} 安装未成功 (rc={Rc}, lookupErr={LookupErr}, findErr={FindErr}, lookupAddr=0x{LookupAddr:X}, findAddr=0x{FindAddr:X})。",
                ServiceName,
                rc,
                (ZedFixesFieldPathError)status.LookupError,
                (ZedFixesFieldPathError)status.FindError,
                status.LookupAddr,
                status.FindAddr);
            return;
        }

        _hooksInitialized = true;
        Logger.LogInformation(
            "{ServiceName} 已安装：FieldPathLookup={LookupOk}(0x{LookupAddr:X}, err={LookupErr})，FieldPathFindOrAdd={FindOk}(0x{FindAddr:X}, err={FindErr})。",
            ServiceName,
            status.LookupInstalled != 0,
            status.LookupAddr,
            (ZedFixesFieldPathError)status.LookupError,
            status.FindInstalled != 0,
            status.FindAddr,
            (ZedFixesFieldPathError)status.FindError);
    }

    protected override void OnDisable()
    {
        if (!_hooksInitialized)
            return;

        _bridge.SetEnabled(false);
    }

    protected override void OnUninstall()
    {
        _hooksInitialized = false;

        if (!_bridge.IsLoaded)
            return;

        if (!_bridge.TryUninstallAndFree())
        {
            Logger.LogError("{ServiceName} 卸载时仍有工作线程处于原生挂钩在途，已保留原生库映射以避免崩溃。", ServiceName);
            return;
        }

        Logger.LogInformation("{ServiceName} 原生挂钩与缓存已安全卸载并释放。", ServiceName);
    }

    private string ResolveNativeLibraryPath()
    {
        string? assemblyDir = Path.GetDirectoryName(typeof(Fixes).Assembly.Location);
        if (!string.IsNullOrEmpty(assemblyDir))
        {
            string candidate = Path.GetFullPath(Path.Combine(assemblyDir, "resources", "native", NativeLibraryName));
            if (File.Exists(candidate))
                return candidate;
        }

        return Path.GetFullPath(Path.Combine(Core.PluginPath, "resources", "native", NativeLibraryName));
    }
}
