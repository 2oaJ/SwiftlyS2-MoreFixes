#pragma once

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#if defined(_WIN32)
#  if defined(ZED_FIXES_EXPORTS)
#    define ZED_FIXES_API __declspec(dllexport)
#  else
#    define ZED_FIXES_API __declspec(dllimport)
#  endif
#else
#  define ZED_FIXES_API __attribute__((visibility("default")))
#endif

#define ZED_FIXES_ABI_VERSION 1u

typedef enum ZedFixesFieldPathError : int32_t {
    ZED_FIXES_FP_ERR_OK = 0,
    ZED_FIXES_FP_ERR_UNSUPPORTED_PLATFORM = 1,
    ZED_FIXES_FP_ERR_MODULE_NOT_FOUND = 2,
    ZED_FIXES_FP_ERR_SIGNATURE_NOT_FOUND = 3,
    ZED_FIXES_FP_ERR_UNLOCK_BYTES_MISMATCH = 4,
    ZED_FIXES_FP_ERR_HOOK_INSTALL_FAILED = 5
} ZedFixesFieldPathError;

typedef struct ZedFixesFieldPathStatus {
    uint32_t abi_version;
    uint32_t struct_size;
    uint8_t lookup_installed;
    uint8_t find_installed;
    uint8_t enabled;
    uint8_t reserved;
    uint64_t lookup_addr;
    uint64_t find_addr;
    int32_t lookup_error;
    int32_t find_error;
} ZedFixesFieldPathStatus;

ZED_FIXES_API uint32_t zed_fixes_get_abi_version(void);
ZED_FIXES_API int32_t zed_fixes_fieldpath_install(uint8_t initial_enabled, ZedFixesFieldPathStatus* out_status);
ZED_FIXES_API void zed_fixes_fieldpath_set_enabled(uint8_t enabled);
ZED_FIXES_API void zed_fixes_fieldpath_get_status(ZedFixesFieldPathStatus* out_status);
/* 返回 0 表示所有在途线程已排空并释放跳板与缓存；返回 1 表示超时仍有线程在途，调用方必须跳过 Free。 */
ZED_FIXES_API int32_t zed_fixes_fieldpath_uninstall(void);

#ifdef __cplusplus
}
#endif
