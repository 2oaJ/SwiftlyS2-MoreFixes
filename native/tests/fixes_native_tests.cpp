#include "fieldpath_engine.hpp"

#include <atomic>
#include <cassert>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <thread>
#include <vector>

#if defined(_WIN32)
#  include <windows.h>

namespace {

struct FakeFieldPath {
    uint16_t words[10]{};
    uint32_t pad = 0;
    uint16_t count = 0;
    uint8_t flag = 0;
    uint8_t pad2[5]{};
};
static_assert(offsetof(FakeFieldPath, count) == 0x18);
static_assert(offsetof(FakeFieldPath, flag) == 0x1A);

using LookupFn = void* (__fastcall*)(void* pTable, void* pOut, int nField);
using FindFn = int32_t (__fastcall*)(void* pTable, const void* pFieldPath);

std::atomic<int64_t> g_lookupCalls{ 0 };
std::atomic<int64_t> g_findCalls{ 0 };
std::atomic<int32_t> g_nextFindResult{ 100 };

void* __fastcall FakeLookupImpl(void* pTable, void* pOut, int nField)
{
    g_lookupCalls.fetch_add(1, std::memory_order_relaxed);
    auto* fp = static_cast<FakeFieldPath*>(pOut);
    std::memset(fp, 0, sizeof(*fp));
    if (nField < 0) {
        fp->count = 11;  // 故意大于 10，验证缓存不写入超长项。
        return pOut;
    }
    const uint16_t count = static_cast<uint16_t>((nField % 6) + 1);
    fp->count = count;
    fp->flag = 0;
    const uint16_t tableTag = static_cast<uint16_t>(reinterpret_cast<uintptr_t>(pTable) & 0xFFFFu);
    for (uint16_t i = 0; i < count; ++i) {
        fp->words[i] = static_cast<uint16_t>(tableTag ^ (nField * 13 + i));
    }
    return pOut;
}

int32_t __fastcall FakeFindImpl(void* pTable, const void* pFieldPath)
{
    g_findCalls.fetch_add(1, std::memory_order_relaxed);
    const auto* bytes = static_cast<const uint8_t*>(pFieldPath);
    int16_t count = 0;
    std::memcpy(&count, bytes + 0x18, sizeof(count));
    if (count <= 0 || count > 10) {
        return -1;
    }
    const uint16_t* words = nullptr;
    if (bytes[0x1A] == 0) {
        words = reinterpret_cast<const uint16_t*>(bytes);
    } else {
        std::memcpy(&words, bytes, sizeof(words));
    }
    if (!words || words[0] == 0xBEEF) {
        return -1;  // 无效结果，不应缓存。
    }
    if (words[0] == 0xCAFE) {
        return 0x1234;  // 缺 bit31，不应缓存。
    }
    (void)pTable;
    const uint32_t idx = static_cast<uint32_t>((words[0] * 31 + count + (reinterpret_cast<uintptr_t>(pTable) & 0xFF)) & 0x7FFF);
    g_nextFindResult.fetch_add(1, std::memory_order_relaxed);
    return static_cast<int32_t>(0x80000000u | idx);
}

uint8_t* BuildExecutableStub(const uint8_t* prologue15, const void* targetFn, size_t unlockOffset, bool writeUnlock)
{
    auto* page = static_cast<uint8_t*>(VirtualAlloc(nullptr, 4096, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE));
    assert(page != nullptr);
    std::memset(page, 0xCC, 4096);

    // 精确前 15 字节：模拟被 hook 目标的真实序言（无 RIP 相对指令）。
    std::memcpy(page, prologue15, 15);
    // 后接绝对间接跳转至 C++ Fake 实现（保留 rcx/rdx/r8）。
    // 注意：Fake 实现直接被尾跳转调用，不能保留栈上的额外 frame，所以恢复前面保存的栈仅在普通函数内需要，
    // 这里直接在 stub 末尾加回 add rsp, 30h 之前改为用独立 stub：
    // 实际上最简洁的是将 target 的前 15 字节改为完整 15 字节无副作用指令序列后再尾跳。
    // 由于被测 hooker 复制前 15 字节后回跳到 page+15，只要前 15 字节与 rsp 平衡匹配尾跳即可。
    // 对 Lookup: mov [rsp+8],rbx; mov [rsp+10h],rsi; push rdi; sub rsp,30h -> 栈下移 0x38，故尾调前需 call rax 再恢复。
    // mov rax, targetFn; call rax; add rsp,30h; pop rdi; mov rsi,[rsp+10h]; mov rbx,[rsp+8]; ret
    uint8_t* p = page + 15;
    if (unlockOffset == 0x9D) {
        // mov rax, imm64
        *p++ = 0x48; *p++ = 0xB8;
        const uint64_t fnAddr = reinterpret_cast<uintptr_t>(targetFn);
        std::memcpy(p, &fnAddr, 8); p += 8;
        // call rax
        *p++ = 0xFF; *p++ = 0xD0;
        // add rsp, 30h
        *p++ = 0x48; *p++ = 0x83; *p++ = 0xC4; *p++ = 0x30;
        // pop rdi
        *p++ = 0x5F;
        // mov rsi, [rsp+10h]
        *p++ = 0x48; *p++ = 0x8B; *p++ = 0x74; *p++ = 0x24; *p++ = 0x10;
        // mov rbx, [rsp+8]
        *p++ = 0x48; *p++ = 0x8B; *p++ = 0x5C; *p++ = 0x24; *p++ = 0x08;
        // ret
        *p++ = 0xC3;
    } else {
        // FindOrAdd 前 15 字节仅保存寄存器到 shadow space，未动 rsp：直接尾跳至 targetFn。
        *p++ = 0xFF; *p++ = 0x25; *p++ = 0x00; *p++ = 0x00; *p++ = 0x00; *p++ = 0x00;
        const uint64_t fnAddr = reinterpret_cast<uintptr_t>(targetFn);
        std::memcpy(p, &fnAddr, 8); p += 8;
    }

    if (writeUnlock) {
        static constexpr uint8_t kUnlock[5] = { 0xF0, 0x44, 0x0F, 0xC1, 0x0B };
        std::memcpy(page + unlockOffset, kUnlock, sizeof(kUnlock));
    } else {
        std::memset(page + unlockOffset, 0x90, 5);
    }

    DWORD oldProt = 0;
    const BOOL ok = VirtualProtect(page, 4096, PAGE_EXECUTE_READ, &oldProt);
    if (!ok) {
        std::fprintf(stderr, "FAIL: VirtualProtect RX failed\n");
        std::abort();
    }
    FlushInstructionCache(GetCurrentProcess(), page, 4096);
    return page;
}

void CheckCondition(bool cond, const char* msg)
{
    if (!cond) {
        std::fprintf(stderr, "FAIL: %s\n", msg);
        std::abort();
    }
}

}  // namespace

int main()
{
    static constexpr uint8_t kLookupPrologue[15] = {
        0x48, 0x89, 0x5C, 0x24, 0x08, 0x48, 0x89, 0x74, 0x24, 0x10, 0x57, 0x48, 0x83, 0xEC, 0x30
    };
    static constexpr uint8_t kFindPrologue[15] = {
        0x48, 0x89, 0x5C, 0x24, 0x08, 0x48, 0x89, 0x6C, 0x24, 0x10, 0x48, 0x89, 0x74, 0x24, 0x18
    };

    CheckCondition(zed_fixes_get_abi_version() == ZED_FIXES_ABI_VERSION, "ABI version mismatch");

    // 1. unlock 字节不匹配时必须拒绝打补丁且保持目标原字节不变。
    uint8_t* badLookup = BuildExecutableStub(kLookupPrologue, reinterpret_cast<const void*>(FakeLookupImpl), 0x9D, false);
    uint8_t* badFind = BuildExecutableStub(kFindPrologue, reinterpret_cast<const void*>(FakeFindImpl), 0xDC, false);
    ZedFixesFieldPathStatus st{};
    const int32_t badRc = zed::fixes::InstallFieldPathAtForTest(badLookup, badFind, 1, &st);
    CheckCondition(badRc == ZED_FIXES_FP_ERR_UNLOCK_BYTES_MISMATCH, "expected UNLOCK_BYTES_MISMATCH");
    CheckCondition(st.lookup_error == ZED_FIXES_FP_ERR_UNLOCK_BYTES_MISMATCH, "lookup_error mismatch");
    CheckCondition(st.find_error == ZED_FIXES_FP_ERR_UNLOCK_BYTES_MISMATCH, "find_error mismatch");
    CheckCondition(std::memcmp(badLookup, kLookupPrologue, 15) == 0, "badLookup bytes mutated");
    CheckCondition(std::memcmp(badFind, kFindPrologue, 15) == 0, "badFind bytes mutated");
    VirtualFree(badLookup, 0, MEM_RELEASE);
    VirtualFree(badFind, 0, MEM_RELEASE);

    // 2. 正常安装双缓存并验证 Lookup 与 FindOrAdd 的命中、开关旁路、指针模式及异常结果不缓存。
    uint8_t* lookupStub = BuildExecutableStub(kLookupPrologue, reinterpret_cast<const void*>(FakeLookupImpl), 0x9D, true);
    uint8_t* findStub = BuildExecutableStub(kFindPrologue, reinterpret_cast<const void*>(FakeFindImpl), 0xDC, true);
    auto lookupFn = reinterpret_cast<LookupFn>(lookupStub);
    auto findFn = reinterpret_cast<FindFn>(findStub);

    g_lookupCalls = 0;
    g_findCalls = 0;
    st = {};
    const int32_t okRc = zed::fixes::InstallFieldPathAtForTest(lookupStub, findStub, 1, &st);
    CheckCondition(okRc == ZED_FIXES_FP_ERR_OK, "install failed");
    CheckCondition(st.lookup_installed == 1 && st.find_installed == 1, "both hooks should be installed");

    void* dummyTable = reinterpret_cast<void*>(static_cast<uintptr_t>(0x11223344ull));
    FakeFieldPath out1{}, out2{}, out3{};
    lookupFn(dummyTable, &out1, 42);
    CheckCondition(g_lookupCalls.load() == 1, "first lookup must miss");
    lookupFn(dummyTable, &out2, 42);
    CheckCondition(g_lookupCalls.load() == 1, "second lookup must hit cache");
    CheckCondition(out1.count == out2.count && out2.flag == 0 && std::memcmp(out1.words, out2.words, sizeof(out1.words)) == 0, "cached lookup bytes differ");

    // 动态关闭旁路验证。
    zed_fixes_fieldpath_set_enabled(0);
    lookupFn(dummyTable, &out3, 42);
    CheckCondition(g_lookupCalls.load() == 2, "disabled lookup must call original");
    zed_fixes_fieldpath_set_enabled(1);
    lookupFn(dummyTable, &out3, 42);
    CheckCondition(g_lookupCalls.load() == 2, "re-enabled lookup must hit cache again");

    // 超长 count (>10) 不得缓存。
    lookupFn(dummyTable, &out3, -1);
    lookupFn(dummyTable, &out3, -1);
    CheckCondition(g_lookupCalls.load() == 4, "count>10 must not be cached");

    // FindOrAdd 内联模式。
    FakeFieldPath inInline{};
    inInline.count = 3;
    inInline.flag = 0;
    inInline.words[0] = 7;
    inInline.words[1] = 8;
    inInline.words[2] = 9;
    const int32_t r1 = findFn(dummyTable, &inInline);
    const int32_t r2 = findFn(dummyTable, &inInline);
    CheckCondition((static_cast<uint32_t>(r1) & 0x80000000u) != 0 && r1 == r2, "inline find result mismatch");
    CheckCondition(g_findCalls.load() == 1, "second inline find must hit cache");

    // FindOrAdd 堆指针模式（flag != 0）。
    uint16_t extWords[4] = { 100, 200, 300, 400 };
    uint8_t ptrBuf[0x20]{};
    const uint16_t* pExt = extWords;
    const uint16_t extCount = 4;
    std::memcpy(ptrBuf, &pExt, sizeof(pExt));
    std::memcpy(ptrBuf + 0x18, &extCount, sizeof(extCount));
    ptrBuf[0x1A] = 1;
    const int32_t pr1 = findFn(dummyTable, ptrBuf);
    const int32_t pr2 = findFn(dummyTable, ptrBuf);
    CheckCondition((static_cast<uint32_t>(pr1) & 0x80000000u) != 0 && pr1 == pr2, "pointer find result mismatch");
    CheckCondition(g_findCalls.load() == 2, "second pointer find must hit cache");

    // 无效结果 (-1) 与缺少 bit31 的结果不得缓存。
    FakeFieldPath badNeg{};
    badNeg.count = 1; badNeg.words[0] = 0xBEEF;
    CheckCondition(findFn(dummyTable, &badNeg) == -1 && findFn(dummyTable, &badNeg) == -1, "negative find return");
    CheckCondition(g_findCalls.load() == 4, "-1 must not be cached");

    FakeFieldPath badNoBit31{};
    badNoBit31.count = 1; badNoBit31.words[0] = 0xCAFE;
    CheckCondition(findFn(dummyTable, &badNoBit31) == 0x1234 && findFn(dummyTable, &badNoBit31) == 0x1234, "nobit31 return");
    CheckCondition(g_findCalls.load() == 6, "missing bit31 must not be cached");

    // 3. 8 线程并发压测 + 动态开关 + 在途卸载。
    std::atomic<bool> stop{ false };
    std::vector<std::thread> workers;
    workers.reserve(8);
    for (int t = 0; t < 8; ++t) {
        workers.emplace_back([&, t]() {
            FakeFieldPath fp{};
            FakeFieldPath query{};
            for (int iter = 0; !stop.load(std::memory_order_relaxed) && iter < 200000; ++iter) {
                const int key = (iter + t * 37) % 1024;
                lookupFn(dummyTable, &fp, key);
                CheckCondition(fp.count == static_cast<uint16_t>((key % 6) + 1), "concurrent lookup corrupted");

                query.count = 2;
                query.flag = 0;
                query.words[0] = static_cast<uint16_t>(key);
                query.words[1] = static_cast<uint16_t>(t);
                const int32_t id = findFn(dummyTable, &query);
                CheckCondition((static_cast<uint32_t>(id) & 0x80000000u) != 0, "concurrent find corrupted");
            }
        });
    }

    for (int i = 0; i < 40; ++i) {
        zed_fixes_fieldpath_set_enabled(static_cast<uint8_t>(i & 1));
        Sleep(1);
    }

    const int32_t drainRc = zed_fixes_fieldpath_uninstall();
    stop.store(true, std::memory_order_release);
    for (auto& w : workers) {
        w.join();
    }

    CheckCondition(drainRc == 0, "uninstall did not drain cleanly");
    CheckCondition(std::memcmp(lookupStub, kLookupPrologue, 15) == 0, "lookup prologue not restored");
    CheckCondition(std::memcmp(findStub, kFindPrologue, 15) == 0, "find prologue not restored");

    VirtualFree(lookupStub, 0, MEM_RELEASE);
    VirtualFree(findStub, 0, MEM_RELEASE);

    std::printf("PASS: fixes_native_tests completed (lookupCalls=%lld, findCalls=%lld)\n",
        static_cast<long long>(g_lookupCalls.load()),
        static_cast<long long>(g_findCalls.load()));
    return 0;
}

#else
int main() { return 0; }
#endif
