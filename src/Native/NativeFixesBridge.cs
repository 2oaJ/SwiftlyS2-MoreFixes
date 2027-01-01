using System.Runtime.InteropServices;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Native;

internal enum ZedFixesFieldPathError
{
    Ok = 0,
    UnsupportedPlatform = 1,
    ModuleNotFound = 2,
    SignatureNotFound = 3,
    UnlockBytesMismatch = 4,
    HookInstallFailed = 5
}

[StructLayout(LayoutKind.Sequential)]
internal struct ZedFixesFieldPathStatus
{
    public uint AbiVersion;
    public uint StructSize;
    public byte LookupInstalled;
    public byte FindInstalled;
    public byte Enabled;
    public byte Reserved;
    public ulong LookupAddr;
    public ulong FindAddr;
    public int LookupError;
    public int FindError;
}

/// <summary>
/// 封装 zed_fixes_native.dll 的加载、ABI 校验与无锁 FieldPath 缓存导出的生命周期。
/// </summary>
internal sealed unsafe class NativeFixesBridge
{
    internal const uint ExpectedAbiVersion = 1u;

    private nint _libraryHandle;
    private delegate* unmanaged[Cdecl]<uint> _getAbiVersion;
    private delegate* unmanaged[Cdecl]<byte, ZedFixesFieldPathStatus*, int> _install;
    private delegate* unmanaged[Cdecl]<byte, void> _setEnabled;
    private delegate* unmanaged[Cdecl]<ZedFixesFieldPathStatus*, void> _getStatus;
    private delegate* unmanaged[Cdecl]<int> _uninstall;

    public bool IsLoaded => _libraryHandle != 0;

    public bool TryLoad(string libraryPath, out string? error)
    {
        if (_libraryHandle != 0)
        {
            error = null;
            return true;
        }

        if (!File.Exists(libraryPath))
        {
            error = $"未找到原生库文件: {libraryPath}";
            return false;
        }

        if (!NativeLibrary.TryLoad(libraryPath, out nint handle))
        {
            error = $"NativeLibrary.TryLoad 加载失败: {libraryPath}";
            return false;
        }

        try
        {
            nint pAbi = NativeLibrary.GetExport(handle, "zed_fixes_get_abi_version");
            nint pInstall = NativeLibrary.GetExport(handle, "zed_fixes_fieldpath_install");
            nint pSetEnabled = NativeLibrary.GetExport(handle, "zed_fixes_fieldpath_set_enabled");
            nint pGetStatus = NativeLibrary.GetExport(handle, "zed_fixes_fieldpath_get_status");
            nint pUninstall = NativeLibrary.GetExport(handle, "zed_fixes_fieldpath_uninstall");

            var getAbi = (delegate* unmanaged[Cdecl]<uint>)pAbi;
            uint abi = getAbi();
            if (abi != ExpectedAbiVersion)
            {
                NativeLibrary.Free(handle);
                error = $"原生库 ABI 版本不匹配: actual={abi}, expected={ExpectedAbiVersion}";
                return false;
            }

            _libraryHandle = handle;
            _getAbiVersion = getAbi;
            _install = (delegate* unmanaged[Cdecl]<byte, ZedFixesFieldPathStatus*, int>)pInstall;
            _setEnabled = (delegate* unmanaged[Cdecl]<byte, void>)pSetEnabled;
            _getStatus = (delegate* unmanaged[Cdecl]<ZedFixesFieldPathStatus*, void>)pGetStatus;
            _uninstall = (delegate* unmanaged[Cdecl]<int>)pUninstall;
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            NativeLibrary.Free(handle);
            error = $"解析原生导出或校验 ABI 异常: {ex.Message}";
            return false;
        }
    }

    public int Install(bool initialEnabled, out ZedFixesFieldPathStatus status)
    {
        if (_install is null)
        {
            status = default;
            return (int)ZedFixesFieldPathError.HookInstallFailed;
        }

        ZedFixesFieldPathStatus local = default;
        int rc = _install(initialEnabled ? (byte)1 : (byte)0, &local);
        status = local;
        return rc;
    }

    public void SetEnabled(bool enabled)
    {
        if (_setEnabled is not null)
            _setEnabled(enabled ? (byte)1 : (byte)0);
    }

    public void GetStatus(out ZedFixesFieldPathStatus status)
    {
        if (_getStatus is null)
        {
            status = default;
            return;
        }

        ZedFixesFieldPathStatus local = default;
        _getStatus(&local);
        status = local;
    }

    /// <summary>
    /// 卸载原生挂钩并在全部工作线程排空时释放 DLL；若仍有线程在途则返回 false 且保留映射防崩。
    /// </summary>
    public bool TryUninstallAndFree()
    {
        if (_libraryHandle == 0)
            return true;

        int drainRc = _uninstall is not null ? _uninstall() : 0;
        if (drainRc != 0)
            return false;

        nint handle = _libraryHandle;
        _libraryHandle = 0;
        _getAbiVersion = null;
        _install = null;
        _setEnabled = null;
        _getStatus = null;
        _uninstall = null;

        NativeLibrary.Free(handle);
        return true;
    }
}
