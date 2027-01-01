#include "fieldpath_engine.hpp"

#include <algorithm>
#include <atomic>
#include <cstdint>
#include <cstring>

#if defined(_WIN32)
#  ifndef WIN32_LEAN_AND_MEAN
#    define WIN32_LEAN_AND_MEAN
#  endif
#  ifndef NOMINMAX
#    define NOMINMAX
#  endif
#  include <malloc.h>
#  include <windows.h>
#  include <tlhelp32.h>
#  include <vector>
#endif

namespace {

#if defined(_WIN32)

// Windows x64 下 networksystem.dll fieldpathpacker.cpp 两处 CThreadRWLock_FastRead 无锁缓存常量。
constexpr uint32_t kFieldPathCacheSlots = 1u << 17;
constexpr int kFieldPathCacheProbe = 32;
constexpr int kFieldPathLookupUnlockOffset = 0x9D;
constexpr int kFieldPathFindUnlockOffset = 0xDC;
constexpr uint32_t kFieldPathInFlightSlots = 256;
constexpr size_t kStolenPrologueBytes = 15;
constexpr size_t kAbsoluteJumpBytes = 14;
constexpr size_t kTrampolinePageBytes = 4096;
constexpr size_t kFindTrampolineOffset = 64;
constexpr int kThreadFreezeMaxRetries = 20;
constexpr int kDrainMaxWaitMs = 200;

constexpr uint8_t kUnlockBytes[5] = { 0xF0, 0x44, 0x0F, 0xC1, 0x0B };

// 前 15 字节均无 RIP 相对寻址：
// Lookup:    48 89 5C 24 08 48 89 74 24 10 57 48 83 EC 30
// FindOrAdd: 48 89 5C 24 08 48 89 6C 24 10 48 89 74 24 18
constexpr uint8_t kLookupSignature[] = {
    0x48, 0x89, 0x5C, 0x24, 0x08, 0x48, 0x89, 0x74, 0x24, 0x10, 0x57, 0x48, 0x83, 0xEC, 0x30,
    0x48, 0x8B, 0xFA, 0x41, 0x8B, 0xF0, 0xBA, 0x01, 0x00, 0x00, 0x00, 0x48, 0x8B, 0xD9, 0xF0,
    0x0F, 0xC1, 0x11
};

constexpr uint8_t kFindOrAddSignature[] = {
    0x48, 0x89, 0x5C, 0x24, 0x08, 0x48, 0x89, 0x6C, 0x24, 0x10, 0x48, 0x89, 0x74, 0x24, 0x18,
    0x57, 0x48, 0x83, 0xEC, 0x30, 0x48, 0x8B, 0xF2, 0x48, 0x8B, 0xD9, 0xBA, 0x01, 0x00, 0x00,
    0x00, 0xF0, 0x0F, 0xC1, 0x11, 0xFF, 0xC2
};

#if defined(_MSC_VER)
#  pragma warning(push)
#  pragma warning(disable : 4324)  // 故意按 64B 缓存行对齐以避免 false sharing
#endif

struct alignas(64) FieldPathCacheEntry {
    std::atomic<uint32_t> m_nState;
    uint32_t m_nField;
    uintptr_t m_pTable;
    uint16_t m_nCount;
    uint16_t m_nWords[10];
};

struct alignas(64) FieldPathFindCacheEntry {
    std::atomic<uint32_t> m_nState;
    int32_t m_nResult;
    uintptr_t m_pTable;
    uint32_t m_nHash;
    uint16_t m_nCount;
    uint16_t m_nWords[10];
};

using FieldPathLookupFn = void* (__fastcall*)(void* pTable, void* pOut, int nField);
using FieldPathFindOrAddFn = int32_t (__fastcall*)(void* pTable, const void* pFieldPath);

// 热路径控制块独占缓存行，避免与任何线程写操作发生 false sharing。
struct alignas(64) FieldPathHookControl {
    FieldPathLookupFn m_pfnLookup = nullptr;
    FieldPathFindOrAddFn m_pfnFindOrAdd = nullptr;
    FieldPathCacheEntry* m_pLookupCache = nullptr;
    FieldPathFindCacheEntry* m_pFindCache = nullptr;
    std::atomic<bool> m_bStopping{ false };
    std::atomic<bool> m_bEnabled{ false };
};

// 每线程独占 64B 缓存行记录在途深度，避免全核争抢同一全局原子计数（lock xadd）。
struct alignas(64) FieldPathInFlightSlot {
    std::atomic<int32_t> m_nDepth{ 0 };
};

#if defined(_MSC_VER)
#  pragma warning(pop)
#endif

struct HookSlotState {
    uint8_t* target = nullptr;
    uint8_t original_bytes[kStolenPrologueBytes]{};
    bool installed = false;
};

FieldPathHookControl s_FieldPathControl;
alignas(64) std::atomic<uint32_t> s_nFieldPathThreadSlots{ 0 };
alignas(64) std::atomic<int32_t> s_nFieldPathOverflowInFlight{ 0 };
FieldPathInFlightSlot s_FieldPathInFlightSlots[kFieldPathInFlightSlots];

void* s_pTrampolinePage = nullptr;
HookSlotState s_LookupHook;
HookSlotState s_FindHook;
ZedFixesFieldPathStatus s_Status{};
std::atomic_flag s_ApiLock = ATOMIC_FLAG_INIT;

struct ScopedApiLock {
    ScopedApiLock() noexcept
    {
        while (s_ApiLock.test_and_set(std::memory_order_acquire)) {
            YieldProcessor();
        }
    }
    ~ScopedApiLock() noexcept
    {
        s_ApiLock.clear(std::memory_order_release);
    }
    ScopedApiLock(const ScopedApiLock&) = delete;
    ScopedApiLock& operator=(const ScopedApiLock&) = delete;
};

struct FieldPathInFlightGuard {
    FieldPathInFlightSlot* m_pSlot = nullptr;
    int32_t m_nPrevDepth = 0;
    bool m_bOverflow = false;

    FieldPathInFlightGuard() noexcept
    {
        // 注意：s_nFieldPathThreadSlots 跨重装绝不清零，确保 CS2 存活工作线程始终持有唯一槽位。
        static thread_local int32_t t_nSlot = -1;
        int32_t nSlot = t_nSlot;
        if (nSlot < 0) {
            const uint32_t nClaimed = s_nFieldPathThreadSlots.fetch_add(1, std::memory_order_acq_rel);
            nSlot = (nClaimed < kFieldPathInFlightSlots)
                ? static_cast<int32_t>(nClaimed)
                : static_cast<int32_t>(kFieldPathInFlightSlots);
            t_nSlot = nSlot;
        }

        if (nSlot < static_cast<int32_t>(kFieldPathInFlightSlots)) {
            m_pSlot = &s_FieldPathInFlightSlots[nSlot];
            m_nPrevDepth = m_pSlot->m_nDepth.load(std::memory_order_relaxed);
            m_pSlot->m_nDepth.store(m_nPrevDepth + 1, std::memory_order_relaxed);
            std::atomic_signal_fence(std::memory_order_seq_cst);
        } else {
            m_bOverflow = true;
            s_nFieldPathOverflowInFlight.fetch_add(1, std::memory_order_acq_rel);
        }
    }

    ~FieldPathInFlightGuard() noexcept
    {
        if (m_pSlot) {
            m_pSlot->m_nDepth.store(m_nPrevDepth, std::memory_order_release);
        } else if (m_bOverflow) {
            s_nFieldPathOverflowInFlight.fetch_sub(1, std::memory_order_acq_rel);
        }
    }
};

int32_t CountFieldPathInFlight() noexcept
{
    int32_t nTotal = s_nFieldPathOverflowInFlight.load(std::memory_order_acquire);
    const uint32_t nClaimed = (std::min)(s_nFieldPathThreadSlots.load(std::memory_order_acquire), kFieldPathInFlightSlots);
    for (uint32_t i = 0; i < nClaimed; ++i) {
        nTotal += s_FieldPathInFlightSlots[i].m_nDepth.load(std::memory_order_acquire);
    }
    return nTotal;
}

uint32_t FieldPathCacheSlot(uintptr_t nTable, uint32_t nField) noexcept
{
    uint64_t nHash = static_cast<uint64_t>(nTable);
    nHash ^= static_cast<uint64_t>(nField) + 0x9E3779B97F4A7C15ull + (nHash << 6) + (nHash >> 2);
    return static_cast<uint32_t>(nHash) & (kFieldPathCacheSlots - 1);
}

void FieldPathCacheStore(FieldPathCacheEntry* pCache, uintptr_t nTable, uint32_t nKey, void* pOut) noexcept
{
    uint16_t nCount = 0;
    std::memcpy(&nCount, static_cast<uint8_t*>(pOut) + 0x18, sizeof(nCount));
    if (nCount > 10) {
        return;
    }

    uint32_t nSlot = FieldPathCacheSlot(nTable, nKey);
    for (int i = 0; i < kFieldPathCacheProbe; ++i) {
        FieldPathCacheEntry& entry = pCache[nSlot];
        const uint32_t nState = entry.m_nState.load(std::memory_order_acquire);
        if (nState == 2 && entry.m_nField == nKey && entry.m_pTable == nTable) {
            return;
        }

        if (nState == 0) {
            uint32_t nExpected = 0;
            if (entry.m_nState.compare_exchange_strong(nExpected, 1, std::memory_order_acq_rel, std::memory_order_acquire)) {
                entry.m_nField = nKey;
                entry.m_pTable = nTable;
                entry.m_nCount = nCount;
                if (nCount > 0) {
                    std::memcpy(entry.m_nWords, pOut, nCount * sizeof(uint16_t));
                }
                entry.m_nState.store(2, std::memory_order_release);
                return;
            }

            if (nExpected == 2 && entry.m_nField == nKey && entry.m_pTable == nTable) {
                return;
            }
        }

        nSlot = (nSlot + 1) & (kFieldPathCacheSlots - 1);
    }
}

void* __fastcall Hook_FieldPathLookup(void* pTable, void* pOut, int nField)
{
    FieldPathInFlightGuard guard;

    FieldPathLookupFn pfnLookup = s_FieldPathControl.m_pfnLookup;
    if (!pOut || !pfnLookup) {
        return pfnLookup ? pfnLookup(pTable, pOut, nField) : pOut;
    }

    FieldPathCacheEntry* pCache = s_FieldPathControl.m_pLookupCache;
    if (!pCache
        || s_FieldPathControl.m_bStopping.load(std::memory_order_relaxed)
        || !s_FieldPathControl.m_bEnabled.load(std::memory_order_relaxed)) {
        return pfnLookup(pTable, pOut, nField);
    }

    const uint32_t nKey = static_cast<uint32_t>(nField);
    const uintptr_t nTable = reinterpret_cast<uintptr_t>(pTable);
    uint32_t nSlot = FieldPathCacheSlot(nTable, nKey);
    for (int i = 0; i < kFieldPathCacheProbe; ++i) {
        const FieldPathCacheEntry& entry = pCache[nSlot];
        const uint32_t nState = entry.m_nState.load(std::memory_order_acquire);
        if (nState == 2 && entry.m_nField == nKey && entry.m_pTable == nTable) {
            const uint16_t nCount = entry.m_nCount;
            if (nCount > 0 && nCount <= 10) {
                std::memcpy(pOut, entry.m_nWords, nCount * sizeof(uint16_t));
            }
            std::memcpy(static_cast<uint8_t*>(pOut) + 0x18, &nCount, sizeof(nCount));
            static_cast<uint8_t*>(pOut)[0x1A] = 0;
            return pOut;
        }

        if (nState == 0) {
            break;
        }

        nSlot = (nSlot + 1) & (kFieldPathCacheSlots - 1);
    }

    void* pResult = pfnLookup(pTable, pOut, nField);
    FieldPathCacheStore(pCache, nTable, nKey, pOut);
    return pResult;
}

uint32_t FieldPathFindHash(uintptr_t nTable, const uint16_t* pWords, uint16_t nCount) noexcept
{
    uint32_t h = 2166136261u ^ static_cast<uint32_t>(nTable ^ (nTable >> 32));
    h = (h ^ nCount) * 16777619u;
    for (uint16_t i = 0; i < nCount; ++i) {
        h = (h ^ pWords[i]) * 16777619u;
    }
    h ^= h >> 16;
    h *= 0x85EBCA6Bu;
    h ^= h >> 13;
    return h;
}

void FieldPathFindCacheStore(
    FieldPathFindCacheEntry* pCache,
    uintptr_t nTable,
    uint32_t nHash,
    const uint16_t* pWords,
    uint16_t nCount,
    int32_t nResult) noexcept
{
    // networksystem!+0x1D387A 执行 bts edi, 0x1F，有效结果必带 bit31 且不为 -1。
    if ((static_cast<uint32_t>(nResult) & 0x80000000u) == 0 || nResult == -1) {
        return;
    }

    uint32_t nSlot = nHash & (kFieldPathCacheSlots - 1);
    for (int i = 0; i < kFieldPathCacheProbe; ++i) {
        FieldPathFindCacheEntry& entry = pCache[nSlot];
        const uint32_t nState = entry.m_nState.load(std::memory_order_acquire);
        if (nState == 2
            && entry.m_nHash == nHash
            && entry.m_pTable == nTable
            && entry.m_nCount == nCount
            && std::memcmp(entry.m_nWords, pWords, nCount * sizeof(uint16_t)) == 0) {
            return;
        }

        if (nState == 0) {
            uint32_t nExpected = 0;
            if (entry.m_nState.compare_exchange_strong(nExpected, 1, std::memory_order_acq_rel, std::memory_order_acquire)) {
                entry.m_nResult = nResult;
                entry.m_pTable = nTable;
                entry.m_nHash = nHash;
                entry.m_nCount = nCount;
                std::memcpy(entry.m_nWords, pWords, nCount * sizeof(uint16_t));
                entry.m_nState.store(2, std::memory_order_release);
                return;
            }

            if (nExpected == 2
                && entry.m_nHash == nHash
                && entry.m_pTable == nTable
                && entry.m_nCount == nCount
                && std::memcmp(entry.m_nWords, pWords, nCount * sizeof(uint16_t)) == 0) {
                return;
            }
        }

        nSlot = (nSlot + 1) & (kFieldPathCacheSlots - 1);
    }
}

int32_t __fastcall Hook_FieldPathFindOrAdd(void* pTable, const void* pFieldPath)
{
    FieldPathInFlightGuard guard;

    FieldPathFindOrAddFn pfnFind = s_FieldPathControl.m_pfnFindOrAdd;
    if (!pFieldPath || !pfnFind) {
        return pfnFind ? pfnFind(pTable, pFieldPath) : -1;
    }

    FieldPathFindCacheEntry* pCache = s_FieldPathControl.m_pFindCache;
    if (!pCache
        || s_FieldPathControl.m_bStopping.load(std::memory_order_relaxed)
        || !s_FieldPathControl.m_bEnabled.load(std::memory_order_relaxed)) {
        return pfnFind(pTable, pFieldPath);
    }

    const auto* pBytes = static_cast<const uint8_t*>(pFieldPath);
    int16_t nRawCount = 0;
    std::memcpy(&nRawCount, pBytes + 0x18, sizeof(nRawCount));
    if (nRawCount <= 0 || nRawCount > 10) {
        return pfnFind(pTable, pFieldPath);
    }

    const uint16_t nCount = static_cast<uint16_t>(nRawCount);
    const uint16_t* pWords = nullptr;
    if (pBytes[0x1A] == 0) {
        pWords = reinterpret_cast<const uint16_t*>(pBytes);
    } else {
        std::memcpy(&pWords, pBytes, sizeof(pWords));
        if (!pWords) {
            return pfnFind(pTable, pFieldPath);
        }
    }

    const uintptr_t nTable = reinterpret_cast<uintptr_t>(pTable);
    const uint32_t nHash = FieldPathFindHash(nTable, pWords, nCount);
    uint32_t nSlot = nHash & (kFieldPathCacheSlots - 1);
    for (int i = 0; i < kFieldPathCacheProbe; ++i) {
        const FieldPathFindCacheEntry& entry = pCache[nSlot];
        const uint32_t nState = entry.m_nState.load(std::memory_order_acquire);
        if (nState == 2
            && entry.m_nHash == nHash
            && entry.m_pTable == nTable
            && entry.m_nCount == nCount
            && std::memcmp(entry.m_nWords, pWords, nCount * sizeof(uint16_t)) == 0) {
            return entry.m_nResult;
        }

        if (nState == 0) {
            break;
        }

        nSlot = (nSlot + 1) & (kFieldPathCacheSlots - 1);
    }

    const int32_t nResult = pfnFind(pTable, pFieldPath);
    FieldPathFindCacheStore(pCache, nTable, nHash, pWords, nCount, nResult);
    return nResult;
}

void WriteAbsoluteJump(uint8_t* dst, const void* target) noexcept
{
    dst[0] = 0xFF;
    dst[1] = 0x25;
    dst[2] = 0x00;
    dst[3] = 0x00;
    dst[4] = 0x00;
    dst[5] = 0x00;
    const uint64_t addr = reinterpret_cast<uintptr_t>(target);
    std::memcpy(dst + 6, &addr, sizeof(addr));
}

uint8_t* FindUniqueSignatureInModule(HMODULE hModule, const uint8_t* pattern, size_t patternLen) noexcept
{
    if (!hModule || !pattern || patternLen == 0) {
        return nullptr;
    }

    auto* base = reinterpret_cast<uint8_t*>(hModule);
    auto* dos = reinterpret_cast<IMAGE_DOS_HEADER*>(base);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE) {
        return nullptr;
    }

    auto* nt = reinterpret_cast<IMAGE_NT_HEADERS64*>(base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE || nt->OptionalHeader.Magic != IMAGE_NT_OPTIONAL_HDR64_MAGIC) {
        return nullptr;
    }

    uint8_t* found = nullptr;
    auto* section = IMAGE_FIRST_SECTION(nt);
    for (WORD s = 0; s < nt->FileHeader.NumberOfSections; ++s) {
        if ((section[s].Characteristics & IMAGE_SCN_MEM_EXECUTE) == 0) {
            continue;
        }

        const size_t secSize = (std::max)(
            static_cast<size_t>(section[s].Misc.VirtualSize),
            static_cast<size_t>(section[s].SizeOfRawData));
        if (secSize < patternLen) {
            continue;
        }

        uint8_t* secStart = base + section[s].VirtualAddress;
        const size_t maxOffset = secSize - patternLen;
        for (size_t i = 0; i <= maxOffset; ++i) {
            if (secStart[i] != pattern[0]) {
                continue;
            }
            if (std::memcmp(secStart + i, pattern, patternLen) == 0) {
                if (found != nullptr) {
                    return nullptr;  // 必须唯一命中，避免误挂。
                }
                found = secStart + i;
            }
        }
    }

    return found;
}

class ScopedThreadFreeze {
public:
    ScopedThreadFreeze() = default;
    ~ScopedThreadFreeze() noexcept { ResumeAll(); }
    ScopedThreadFreeze(const ScopedThreadFreeze&) = delete;
    ScopedThreadFreeze& operator=(const ScopedThreadFreeze&) = delete;

    bool FreezeSafeForRange(uintptr_t start, uintptr_t end) noexcept
    {
        for (int attempt = 0; attempt < kThreadFreezeMaxRetries; ++attempt) {
            ResumeAll();

            const DWORD pid = GetCurrentProcessId();
            const DWORD selfTid = GetCurrentThreadId();
            HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
            if (snap == INVALID_HANDLE_VALUE) {
                return false;
            }

            THREADENTRY32 te{};
            te.dwSize = sizeof(te);
            bool conflict = false;

            if (Thread32First(snap, &te)) {
                do {
                    if (te.th32OwnerProcessID != pid || te.th32ThreadID == selfTid) {
                        continue;
                    }
                    HANDLE hThread = OpenThread(
                        THREAD_SUSPEND_RESUME | THREAD_GET_CONTEXT,
                        FALSE,
                        te.th32ThreadID);
                    if (!hThread) {
                        continue;
                    }
                    if (SuspendThread(hThread) == static_cast<DWORD>(-1)) {
                        CloseHandle(hThread);
                        continue;
                    }
                    m_threads.push_back(hThread);

                    CONTEXT ctx{};
                    ctx.ContextFlags = CONTEXT_CONTROL;
                    if (GetThreadContext(hThread, &ctx)) {
                        const uintptr_t rip = static_cast<uintptr_t>(ctx.Rip);
                        if (rip > start && rip < end) {
                            conflict = true;
                            break;
                        }
                    }
                } while (Thread32Next(snap, &te));
            }
            CloseHandle(snap);

            if (!conflict) {
                return true;
            }

            ResumeAll();
            Sleep(1);
        }

        return false;
    }

    void ResumeAll() noexcept
    {
        for (HANDLE hThread : m_threads) {
            ResumeThread(hThread);
            CloseHandle(hThread);
        }
        m_threads.clear();
    }

private:
    std::vector<HANDLE> m_threads;
};

bool WriteCodeBytesSafely(uint8_t* target, const uint8_t* bytes, size_t len) noexcept
{
    if (!target || !bytes || len == 0) {
        return false;
    }

    ScopedThreadFreeze freeze;
    const uintptr_t start = reinterpret_cast<uintptr_t>(target);
    if (!freeze.FreezeSafeForRange(start, start + len)) {
        return false;
    }

    DWORD oldProtect = 0;
    if (!VirtualProtect(target, len, PAGE_EXECUTE_READWRITE, &oldProtect)) {
        return false;
    }

    std::memcpy(target, bytes, len);
    FlushInstructionCache(GetCurrentProcess(), target, len);

    DWORD dummy = 0;
    VirtualProtect(target, len, oldProtect, &dummy);
    return true;
}

bool ValidateTarget(
    uint8_t* pFn,
    size_t unlockOffset,
    int32_t& outError) noexcept
{
    if (!pFn) {
        outError = ZED_FIXES_FP_ERR_SIGNATURE_NOT_FOUND;
        return false;
    }

    if (std::memcmp(pFn + unlockOffset, kUnlockBytes, sizeof(kUnlockBytes)) != 0) {
        outError = ZED_FIXES_FP_ERR_UNLOCK_BYTES_MISMATCH;
        return false;
    }

    outError = ZED_FIXES_FP_ERR_OK;
    return true;
}

void ResetStatus() noexcept
{
    s_Status = {};
    s_Status.abi_version = ZED_FIXES_ABI_VERSION;
    s_Status.struct_size = sizeof(ZedFixesFieldPathStatus);
}

void CopyStatus(ZedFixesFieldPathStatus* out_status) noexcept
{
    if (!out_status) {
        return;
    }
    s_Status.abi_version = ZED_FIXES_ABI_VERSION;
    s_Status.struct_size = sizeof(ZedFixesFieldPathStatus);
    s_Status.enabled = s_FieldPathControl.m_bEnabled.load(std::memory_order_relaxed) ? 1 : 0;
    *out_status = s_Status;
}

int32_t UninstallInternalLocked() noexcept
{
    if (!s_LookupHook.installed && !s_FindHook.installed && !s_pTrampolinePage
        && !s_FieldPathControl.m_pLookupCache && !s_FieldPathControl.m_pFindCache) {
        s_FieldPathControl.m_bEnabled.store(false, std::memory_order_relaxed);
        s_FieldPathControl.m_bStopping.store(false, std::memory_order_relaxed);
        ResetStatus();
        return 0;
    }

    s_FieldPathControl.m_bStopping.store(true, std::memory_order_release);
    s_FieldPathControl.m_bEnabled.store(false, std::memory_order_release);

    if (s_LookupHook.installed && s_LookupHook.target) {
        if (WriteCodeBytesSafely(s_LookupHook.target, s_LookupHook.original_bytes, kStolenPrologueBytes)) {
            s_LookupHook.installed = false;
            s_Status.lookup_installed = 0;
        }
    }
    if (s_FindHook.installed && s_FindHook.target) {
        if (WriteCodeBytesSafely(s_FindHook.target, s_FindHook.original_bytes, kStolenPrologueBytes)) {
            s_FindHook.installed = false;
            s_Status.find_installed = 0;
        }
    }

    // 刷新全核写缓冲，确保所有在途线程的普通 store 可见，且新进入者必见 m_bStopping == true。
    FlushProcessWriteBuffers();

    for (int i = 0; i < kDrainMaxWaitMs && CountFieldPathInFlight() > 0; ++i) {
        Sleep(1);
    }

    if (s_LookupHook.installed || s_FindHook.installed || CountFieldPathInFlight() > 0) {
        // 仍有挂钩未撤销或工作线程在途，保留跳板与缓存页以防崩溃。
        return 1;
    }

    s_FieldPathControl.m_pfnLookup = nullptr;
    s_FieldPathControl.m_pfnFindOrAdd = nullptr;

    if (s_FieldPathControl.m_pLookupCache) {
        _aligned_free(s_FieldPathControl.m_pLookupCache);
        s_FieldPathControl.m_pLookupCache = nullptr;
    }
    if (s_FieldPathControl.m_pFindCache) {
        _aligned_free(s_FieldPathControl.m_pFindCache);
        s_FieldPathControl.m_pFindCache = nullptr;
    }
    if (s_pTrampolinePage) {
        VirtualFree(s_pTrampolinePage, 0, MEM_RELEASE);
        s_pTrampolinePage = nullptr;
    }

    s_LookupHook = {};
    s_FindHook = {};
    s_FieldPathControl.m_bStopping.store(false, std::memory_order_release);
    ResetStatus();
    return 0;
}

int32_t InstallResolvedLocked(
    uint8_t* pLookupFn,
    int32_t lookupErr,
    uint8_t* pFindFn,
    int32_t findErr,
    uint8_t initialEnabled,
    ZedFixesFieldPathStatus* out_status) noexcept
{
    if (s_LookupHook.installed || s_FindHook.installed || s_pTrampolinePage) {
        s_FieldPathControl.m_bEnabled.store(initialEnabled != 0, std::memory_order_release);
        CopyStatus(out_status);
        return (s_LookupHook.installed || s_FindHook.installed) ? ZED_FIXES_FP_ERR_OK : ZED_FIXES_FP_ERR_HOOK_INSTALL_FAILED;
    }

    ResetStatus();
    s_Status.lookup_error = lookupErr;
    s_Status.find_error = findErr;
    s_Status.lookup_addr = reinterpret_cast<uint64_t>(pLookupFn);
    s_Status.find_addr = reinterpret_cast<uint64_t>(pFindFn);

    const bool wantLookup = (lookupErr == ZED_FIXES_FP_ERR_OK && pLookupFn != nullptr);
    const bool wantFind = (findErr == ZED_FIXES_FP_ERR_OK && pFindFn != nullptr);
    if (!wantLookup && !wantFind) {
        CopyStatus(out_status);
        return (lookupErr != ZED_FIXES_FP_ERR_OK) ? lookupErr : findErr;
    }

    void* pTrampPage = VirtualAlloc(nullptr, kTrampolinePageBytes, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    if (!pTrampPage) {
        if (wantLookup) {
            s_Status.lookup_error = ZED_FIXES_FP_ERR_HOOK_INSTALL_FAILED;
        }
        if (wantFind) {
            s_Status.find_error = ZED_FIXES_FP_ERR_HOOK_INSTALL_FAILED;
        }
        CopyStatus(out_status);
        return ZED_FIXES_FP_ERR_HOOK_INSTALL_FAILED;
    }

    auto* pTrampBase = static_cast<uint8_t*>(pTrampPage);
    FieldPathCacheEntry* pLookupCache = nullptr;
    FieldPathFindCacheEntry* pFindCache = nullptr;

    if (wantLookup) {
        pLookupCache = static_cast<FieldPathCacheEntry*>(
            _aligned_malloc(sizeof(FieldPathCacheEntry) * kFieldPathCacheSlots, 64));
        if (pLookupCache) {
            std::memset(pLookupCache, 0, sizeof(FieldPathCacheEntry) * kFieldPathCacheSlots);
            std::memcpy(s_LookupHook.original_bytes, pLookupFn, kStolenPrologueBytes);
            std::memcpy(pTrampBase, s_LookupHook.original_bytes, kStolenPrologueBytes);
            WriteAbsoluteJump(pTrampBase + kStolenPrologueBytes, pLookupFn + kStolenPrologueBytes);
        } else {
            s_Status.lookup_error = ZED_FIXES_FP_ERR_HOOK_INSTALL_FAILED;
        }
    }

    if (wantFind) {
        pFindCache = static_cast<FieldPathFindCacheEntry*>(
            _aligned_malloc(sizeof(FieldPathFindCacheEntry) * kFieldPathCacheSlots, 64));
        if (pFindCache) {
            std::memset(pFindCache, 0, sizeof(FieldPathFindCacheEntry) * kFieldPathCacheSlots);
            std::memcpy(s_FindHook.original_bytes, pFindFn, kStolenPrologueBytes);
            uint8_t* pFindTramp = pTrampBase + kFindTrampolineOffset;
            std::memcpy(pFindTramp, s_FindHook.original_bytes, kStolenPrologueBytes);
            WriteAbsoluteJump(pFindTramp + kStolenPrologueBytes, pFindFn + kStolenPrologueBytes);
        } else {
            s_Status.find_error = ZED_FIXES_FP_ERR_HOOK_INSTALL_FAILED;
        }
    }

    if (!pLookupCache && !pFindCache) {
        VirtualFree(pTrampPage, 0, MEM_RELEASE);
        CopyStatus(out_status);
        return ZED_FIXES_FP_ERR_HOOK_INSTALL_FAILED;
    }

    DWORD oldProt = 0;
    if (!VirtualProtect(pTrampPage, kTrampolinePageBytes, PAGE_EXECUTE_READ, &oldProt)) {
        if (pLookupCache) {
            _aligned_free(pLookupCache);
        }
        if (pFindCache) {
            _aligned_free(pFindCache);
        }
        VirtualFree(pTrampPage, 0, MEM_RELEASE);
        if (wantLookup) {
            s_Status.lookup_error = ZED_FIXES_FP_ERR_HOOK_INSTALL_FAILED;
        }
        if (wantFind) {
            s_Status.find_error = ZED_FIXES_FP_ERR_HOOK_INSTALL_FAILED;
        }
        CopyStatus(out_status);
        return ZED_FIXES_FP_ERR_HOOK_INSTALL_FAILED;
    }
    FlushInstructionCache(GetCurrentProcess(), pTrampPage, kTrampolinePageBytes);

    // 必须先写入跳板与缓存指针，再对目标函数打补丁。
    s_pTrampolinePage = pTrampPage;
    s_FieldPathControl.m_pLookupCache = pLookupCache;
    s_FieldPathControl.m_pFindCache = pFindCache;
    s_FieldPathControl.m_pfnLookup = pLookupCache ? reinterpret_cast<FieldPathLookupFn>(pTrampBase) : nullptr;
    s_FieldPathControl.m_pfnFindOrAdd = pFindCache
        ? reinterpret_cast<FieldPathFindOrAddFn>(pTrampBase + kFindTrampolineOffset)
        : nullptr;
    s_FieldPathControl.m_bStopping.store(false, std::memory_order_release);
    s_FieldPathControl.m_bEnabled.store(initialEnabled != 0, std::memory_order_release);

    if (pLookupCache) {
        uint8_t patch[kStolenPrologueBytes]{};
        WriteAbsoluteJump(patch, reinterpret_cast<const void*>(Hook_FieldPathLookup));
        patch[kAbsoluteJumpBytes] = 0x90;
        if (WriteCodeBytesSafely(pLookupFn, patch, sizeof(patch))) {
            s_LookupHook.target = pLookupFn;
            s_LookupHook.installed = true;
            s_Status.lookup_installed = 1;
        } else {
            s_Status.lookup_error = ZED_FIXES_FP_ERR_HOOK_INSTALL_FAILED;
        }
    }

    if (pFindCache) {
        uint8_t patch[kStolenPrologueBytes]{};
        WriteAbsoluteJump(patch, reinterpret_cast<const void*>(Hook_FieldPathFindOrAdd));
        patch[kAbsoluteJumpBytes] = 0x90;
        if (WriteCodeBytesSafely(pFindFn, patch, sizeof(patch))) {
            s_FindHook.target = pFindFn;
            s_FindHook.installed = true;
            s_Status.find_installed = 1;
        } else {
            s_Status.find_error = ZED_FIXES_FP_ERR_HOOK_INSTALL_FAILED;
        }
    }

    if (!s_LookupHook.installed && !s_FindHook.installed) {
        UninstallInternalLocked();
        s_Status.lookup_error = wantLookup ? ZED_FIXES_FP_ERR_HOOK_INSTALL_FAILED : lookupErr;
        s_Status.find_error = wantFind ? ZED_FIXES_FP_ERR_HOOK_INSTALL_FAILED : findErr;
        CopyStatus(out_status);
        return ZED_FIXES_FP_ERR_HOOK_INSTALL_FAILED;
    }

    CopyStatus(out_status);
    return ZED_FIXES_FP_ERR_OK;
}

#endif  // defined(_WIN32)

}  // namespace

namespace zed::fixes {

int32_t InstallFieldPathAtForTest(
    void* lookup_fn,
    void* find_fn,
    uint8_t initial_enabled,
    ZedFixesFieldPathStatus* out_status)
{
#if defined(_WIN32)
    ScopedApiLock lock;
    auto* pLookup = static_cast<uint8_t*>(lookup_fn);
    auto* pFind = static_cast<uint8_t*>(find_fn);
    int32_t lookupErr = ZED_FIXES_FP_ERR_SIGNATURE_NOT_FOUND;
    int32_t findErr = ZED_FIXES_FP_ERR_SIGNATURE_NOT_FOUND;
    if (pLookup) {
        ValidateTarget(pLookup, kFieldPathLookupUnlockOffset, lookupErr);
    }
    if (pFind) {
        ValidateTarget(pFind, kFieldPathFindUnlockOffset, findErr);
    }
    return InstallResolvedLocked(
        lookupErr == ZED_FIXES_FP_ERR_OK ? pLookup : nullptr,
        lookupErr,
        findErr == ZED_FIXES_FP_ERR_OK ? pFind : nullptr,
        findErr,
        initial_enabled,
        out_status);
#else
    (void)lookup_fn;
    (void)find_fn;
    (void)initial_enabled;
    if (out_status) {
        *out_status = {};
        out_status->abi_version = ZED_FIXES_ABI_VERSION;
        out_status->struct_size = sizeof(ZedFixesFieldPathStatus);
        out_status->lookup_error = ZED_FIXES_FP_ERR_UNSUPPORTED_PLATFORM;
        out_status->find_error = ZED_FIXES_FP_ERR_UNSUPPORTED_PLATFORM;
    }
    return ZED_FIXES_FP_ERR_UNSUPPORTED_PLATFORM;
#endif
}

}  // namespace zed::fixes

extern "C" {

ZED_FIXES_API uint32_t zed_fixes_get_abi_version(void)
{
    return ZED_FIXES_ABI_VERSION;
}

ZED_FIXES_API int32_t zed_fixes_fieldpath_install(uint8_t initial_enabled, ZedFixesFieldPathStatus* out_status)
{
#if defined(_WIN32)
    ScopedApiLock lock;
    HMODULE hNetSys = GetModuleHandleW(L"networksystem.dll");
    if (!hNetSys) {
        ResetStatus();
        s_Status.lookup_error = ZED_FIXES_FP_ERR_MODULE_NOT_FOUND;
        s_Status.find_error = ZED_FIXES_FP_ERR_MODULE_NOT_FOUND;
        CopyStatus(out_status);
        return ZED_FIXES_FP_ERR_MODULE_NOT_FOUND;
    }

    uint8_t* pLookup = FindUniqueSignatureInModule(hNetSys, kLookupSignature, sizeof(kLookupSignature));
    uint8_t* pFind = FindUniqueSignatureInModule(hNetSys, kFindOrAddSignature, sizeof(kFindOrAddSignature));

    int32_t lookupErr = ZED_FIXES_FP_ERR_OK;
    int32_t findErr = ZED_FIXES_FP_ERR_OK;
    ValidateTarget(pLookup, kFieldPathLookupUnlockOffset, lookupErr);
    ValidateTarget(pFind, kFieldPathFindUnlockOffset, findErr);

    return InstallResolvedLocked(
        lookupErr == ZED_FIXES_FP_ERR_OK ? pLookup : nullptr,
        lookupErr,
        findErr == ZED_FIXES_FP_ERR_OK ? pFind : nullptr,
        findErr,
        initial_enabled,
        out_status);
#else
    (void)initial_enabled;
    if (out_status) {
        *out_status = {};
        out_status->abi_version = ZED_FIXES_ABI_VERSION;
        out_status->struct_size = sizeof(ZedFixesFieldPathStatus);
        out_status->lookup_error = ZED_FIXES_FP_ERR_UNSUPPORTED_PLATFORM;
        out_status->find_error = ZED_FIXES_FP_ERR_UNSUPPORTED_PLATFORM;
    }
    return ZED_FIXES_FP_ERR_UNSUPPORTED_PLATFORM;
#endif
}

ZED_FIXES_API void zed_fixes_fieldpath_set_enabled(uint8_t enabled)
{
#if defined(_WIN32)
    s_FieldPathControl.m_bEnabled.store(enabled != 0, std::memory_order_release);
#else
    (void)enabled;
#endif
}

ZED_FIXES_API void zed_fixes_fieldpath_get_status(ZedFixesFieldPathStatus* out_status)
{
#if defined(_WIN32)
    ScopedApiLock lock;
    CopyStatus(out_status);
#else
    if (out_status) {
        *out_status = {};
        out_status->abi_version = ZED_FIXES_ABI_VERSION;
        out_status->struct_size = sizeof(ZedFixesFieldPathStatus);
        out_status->lookup_error = ZED_FIXES_FP_ERR_UNSUPPORTED_PLATFORM;
        out_status->find_error = ZED_FIXES_FP_ERR_UNSUPPORTED_PLATFORM;
    }
#endif
}

ZED_FIXES_API int32_t zed_fixes_fieldpath_uninstall(void)
{
#if defined(_WIN32)
    ScopedApiLock lock;
    return UninstallInternalLocked();
#else
    return 0;
#endif
}

}  // extern "C"
