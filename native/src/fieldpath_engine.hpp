#pragma once

#include "zed_fixes_abi.h"

namespace zed::fixes {

// 仅供离线单元测试在合成可执行存根上验证真实 x64 跳板、双缓存与并发卸载。
int32_t InstallFieldPathAtForTest(
    void* lookup_fn,
    void* find_fn,
    uint8_t initial_enabled,
    ZedFixesFieldPathStatus* out_status);

}  // namespace zed::fixes
