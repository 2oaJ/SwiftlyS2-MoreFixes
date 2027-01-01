using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;

namespace ZombiEden.CS2.SwiftlyS2.Fixes.Impl;

/// <summary>
/// 跨平台内联补丁：跳过 GameSystem_Think_CheckSteamBan 到期时
/// 同步调用 ISteamGameServer 造成的约 66~68ms 主线程卡顿。
/// - Windows：将单字节 0x7F (jg rel8) 改为 0xEB (jmp rel8)；
/// - Linux：将 6 字节 0F 8E xx xx xx xx (jle rel32) 改为 6×0x90 (NOP)。
/// 关闭开关或卸载插件时校验并自动还原原始字节。
/// </summary>
public sealed class SteamBanRefreshFixService(
    ISwiftlyCore core,
    ILogger<SteamBanRefreshFixService> logger)
    : ToggleableGameFixServiceBase(core, logger)
{
    private const string SignatureName = "GameSystem_Think_CheckSteamBan";
    private const int ScanRangeBytes = 56;
    private const uint PageExecuteReadWrite = 0x40;
    private const int ProtReadExec = 0x1 | 0x4;
    private const int ProtReadWriteExec = 0x1 | 0x2 | 0x4;
    private const byte OpcodeJgShort = 0x7F;
    private const byte OpcodeJmpShort = 0xEB;
    private const byte OpcodeNop = 0x90;

    private static readonly byte[] LinuxNopBytes = [OpcodeNop, OpcodeNop, OpcodeNop, OpcodeNop, OpcodeNop, OpcodeNop];

    public override string ServiceName => "SteamBanRefreshFix";
    protected override string ConVarName => "sw_patch_skip_steam_ban_refresh_enable";
    protected override string ConVarDescription => "跳过 CheckSteamBan 定期同步刷新 steamclient 导致的 66~68ms 主线程卡顿（Windows/Linux）。";
    protected override bool DefaultEnabled => true;

    private nint _patchAddress;
    private byte[]? _originalBytes;
    private byte[]? _patchedBytes;
    private bool _patchedByUs;

    protected override void OnEnable()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux())
        {
            Logger.LogInformation("{ServiceName} 仅适用于 Windows/Linux，已跳过。", ServiceName);
            return;
        }

        if (_patchedByUs && _patchAddress != 0)
            return;

        nint funcAddress;
        try
        {
            funcAddress = Core.GameData.GetSignature(SignatureName);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "{ServiceName} 解析签名 {SignatureName} 失败，已跳过补丁。", ServiceName, SignatureName);
            return;
        }

        if (funcAddress == 0)
        {
            Logger.LogWarning("{ServiceName} 未找到签名 {SignatureName}，已跳过补丁。", ServiceName, SignatureName);
            return;
        }

        if (OperatingSystem.IsWindows())
            ApplyWindowsPatch(funcAddress);
        else
            ApplyLinuxPatch(funcAddress);
    }

    private void ApplyWindowsPatch(nint funcAddress)
    {
        unsafe
        {
            byte* pFunc = (byte*)funcAddress;
            for (int i = 0; i < ScanRangeBytes; i++)
            {
                // mov r12d, [rax+58h]; test r12d, r12d; jg/jmp rel8
                if (pFunc[i] != 0x44 || pFunc[i + 1] != 0x8B || pFunc[i + 2] != 0x60 || pFunc[i + 3] != 0x58)
                    continue;
                if (pFunc[i + 4] != 0x45 || pFunc[i + 5] != 0x85 || pFunc[i + 6] != 0xE4)
                    continue;

                byte opcode = pFunc[i + 7];
                if (opcode != OpcodeJgShort && opcode != OpcodeJmpShort)
                    continue;

                nint target = funcAddress + i + 7;
                if (opcode == OpcodeJmpShort)
                {
                    ClearPatchState();
                    Logger.LogInformation("{ServiceName} 检测到 0x{Address:X} 处已是 jmp (0xEB)，保持现状。", ServiceName, target);
                    return;
                }

                byte[] original = [OpcodeJgShort];
                byte[] patched = [OpcodeJmpShort];
                if (!WriteExecutableBytes(target, patched))
                {
                    Logger.LogError("{ServiceName} 修改 0x{Address:X} 处指令保护或写入失败。", ServiceName, target);
                    return;
                }

                _patchAddress = target;
                _originalBytes = original;
                _patchedBytes = patched;
                _patchedByUs = true;
                Logger.LogInformation("{ServiceName} 已在 0x{Address:X} 处将 jg(0x7F) 改为 jmp(0xEB)。", ServiceName, target);
                return;
            }
        }

        Logger.LogWarning("{ServiceName} 在 {SignatureName}+[0..{Range}] 内未匹配到 Windows 刷新分支指令，已跳过补丁。", ServiceName, SignatureName, ScanRangeBytes);
    }

    private void ApplyLinuxPatch(nint funcAddress)
    {
        unsafe
        {
            byte* pFunc = (byte*)funcAddress;
            for (int i = 0; i < ScanRangeBytes; i++)
            {
                // mov r13d, [rax+disp8]; test r13d, r13d; (jle rel32 | 6×NOP); mov edx, [rip+disp32]
                if (pFunc[i] != 0x44 || pFunc[i + 1] != 0x8B || pFunc[i + 2] != 0x68)
                    continue;
                if (pFunc[i + 4] != 0x45 || pFunc[i + 5] != 0x85 || pFunc[i + 6] != 0xED)
                    continue;
                if (pFunc[i + 13] != 0x8B || pFunc[i + 14] != 0x15)
                    continue;

                nint target = funcAddress + i + 7;
                byte* pBranch = pFunc + i + 7;

                bool alreadyNop = true;
                for (int k = 0; k < 6; k++)
                {
                    if (pBranch[k] != OpcodeNop)
                    {
                        alreadyNop = false;
                        break;
                    }
                }

                if (alreadyNop)
                {
                    ClearPatchState();
                    Logger.LogInformation("{ServiceName} 检测到 0x{Address:X} 处已是 6×NOP，保持现状。", ServiceName, target);
                    return;
                }

                if (pBranch[0] != 0x0F || pBranch[1] != 0x8E)
                    continue;

                byte[] original = new byte[6];
                for (int k = 0; k < 6; k++)
                    original[k] = pBranch[k];

                if (!WriteExecutableBytes(target, LinuxNopBytes))
                {
                    Logger.LogError("{ServiceName} 修改 Linux 0x{Address:X} 处指令保护或写入失败。", ServiceName, target);
                    return;
                }

                _patchAddress = target;
                _originalBytes = original;
                _patchedBytes = (byte[])LinuxNopBytes.Clone();
                _patchedByUs = true;
                Logger.LogInformation("{ServiceName} 已在 Linux 0x{Address:X} 处将 6 字节 jle(0F 8E) 改为 6×NOP。", ServiceName, target);
                return;
            }
        }

        Logger.LogWarning("{ServiceName} 在 {SignatureName}+[0..{Range}] 内未匹配到 Linux 刷新分支指令，已跳过补丁。", ServiceName, SignatureName, ScanRangeBytes);
    }

    protected override void OnDisable()
    {
        if (!_patchedByUs || _patchAddress == 0 || _originalBytes is null || _patchedBytes is null)
            return;

        unsafe
        {
            byte* pTarget = (byte*)_patchAddress;
            bool matchesPatched = true;
            for (int k = 0; k < _patchedBytes.Length; k++)
            {
                if (pTarget[k] != _patchedBytes[k])
                {
                    matchesPatched = false;
                    break;
                }
            }

            if (!matchesPatched)
            {
                Logger.LogWarning("{ServiceName} 卸载时发现 0x{Address:X} 处字节已被外部修改，放弃覆盖还原。", ServiceName, _patchAddress);
            }
            else if (WriteExecutableBytes(_patchAddress, _originalBytes))
            {
                Logger.LogInformation("{ServiceName} 已还原 0x{Address:X} 处原始指令（{Length} 字节）。", ServiceName, _patchAddress, _originalBytes.Length);
            }
            else
            {
                Logger.LogError("{ServiceName} 还原 0x{Address:X} 处原始指令失败。", ServiceName, _patchAddress);
            }
        }

        ClearPatchState();
    }

    private void ClearPatchState()
    {
        _patchAddress = 0;
        _originalBytes = null;
        _patchedBytes = null;
        _patchedByUs = false;
    }

    private static unsafe bool WriteExecutableBytes(nint address, ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return false;

        if (OperatingSystem.IsWindows())
        {
            if (!VirtualProtect(address, (nuint)bytes.Length, PageExecuteReadWrite, out uint oldProtect))
                return false;

            try
            {
                fixed (byte* pSrc = bytes)
                {
                    Buffer.MemoryCopy(pSrc, (void*)address, bytes.Length, bytes.Length);
                }
                FlushInstructionCache(GetCurrentProcess(), address, (nuint)bytes.Length);
                return true;
            }
            finally
            {
                VirtualProtect(address, (nuint)bytes.Length, oldProtect, out _);
            }
        }

        if (OperatingSystem.IsLinux())
        {
            ulong pageSize = (ulong)Math.Max(4096, Environment.SystemPageSize);
            ulong start = (ulong)address & ~(pageSize - 1);
            ulong end = ((ulong)address + (ulong)bytes.Length + pageSize - 1) & ~(pageSize - 1);
            nuint length = (nuint)(end - start);

            if (MProtect((nint)start, length, ProtReadWriteExec) != 0)
                return false;

            try
            {
                fixed (byte* pSrc = bytes)
                {
                    Buffer.MemoryCopy(pSrc, (void*)address, bytes.Length, bytes.Length);
                }
                return true;
            }
            finally
            {
                MProtect((nint)start, length, ProtReadExec);
            }
        }

        return false;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool VirtualProtect(nint lpAddress, nuint dwSize, uint flNewProtect, out uint lpflOldProtect);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FlushInstructionCache(nint hProcess, nint lpBaseAddress, nuint dwSize);

    [DllImport("libc", EntryPoint = "mprotect", SetLastError = true)]
    private static extern int MProtect(nint addr, nuint len, int prot);
}
