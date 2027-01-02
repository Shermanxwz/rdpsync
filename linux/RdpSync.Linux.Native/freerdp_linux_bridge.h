/* SPDX-License-Identifier: GPL-3.0-only */
#ifndef RDPSYNC_FREERDP_LINUX_BRIDGE_H
#define RDPSYNC_FREERDP_LINUX_BRIDGE_H

#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define RDPSYNC_API __attribute__((visibility("default")))

typedef struct RdpSyncNativeSession RdpSyncNativeSession;

/* State codes delivered via rdpsync_state_cb */
#define RDPSYNC_RDP_STATE_CONNECTING   1
#define RDPSYNC_RDP_STATE_CONNECTED    2
#define RDPSYNC_RDP_STATE_DISCONNECTED 3
#define RDPSYNC_RDP_STATE_ERROR        4

/* Returns 1 to trust certificate for this session, 0 to reject/abort. */
typedef int32_t (*rdpsync_verify_cert_cb)(
    void* user_data,
    const char* host,
    int32_t port,
    const char* sha256_hex,
    const char* subject,
    const char* issuer,
    int32_t is_changed);

typedef void (*rdpsync_frame_cb)(
    void* user_data,
    const uint8_t* bgra_buffer,
    int32_t width,
    int32_t height,
    int32_t stride,
    int32_t dirty_x,
    int32_t dirty_y,
    int32_t dirty_w,
    int32_t dirty_h);

typedef void (*rdpsync_resize_cb)(
    void* user_data,
    int32_t width,
    int32_t height);

typedef void (*rdpsync_clipboard_text_cb)(
    void* user_data,
    const char* utf8_text);

typedef void (*rdpsync_state_cb)(
    void* user_data,
    int32_t state,
    const char* security_mode,
    const char* message);

typedef struct {
    const char* host;
    int32_t port;
    const char* username;
    const char* password;
    const char* domain;
    const char* server_name;
    int32_t width;
    int32_t height;
    int32_t color_depth;
    int32_t auto_resize;
    int32_t enable_clipboard;
    int32_t audio_mode;           /* 0 = PlayOnLocal, 1 = PlayOnRemote, 2 = Disabled */
    int32_t enable_audio_capture;
    int32_t enable_shared_dir;    /* 0 by default; mounted ONLY when != 0 and path exists */
    const char* shared_dir_path;
    const char* config_dir;
} RdpSyncConnectConfig;

typedef struct {
    void* user_data;
    rdpsync_verify_cert_cb on_verify_certificate;
    rdpsync_frame_cb on_frame;
    rdpsync_resize_cb on_desktop_resize;
    rdpsync_clipboard_text_cb on_remote_clipboard_text;
    rdpsync_state_cb on_state_changed;
} RdpSyncCallbacks;

RDPSYNC_API const char* rdpsync_rdp_version(void);
RDPSYNC_API int32_t rdpsync_rdp_self_check(char* err_buf, int32_t err_buf_len);

RDPSYNC_API RdpSyncNativeSession* rdpsync_rdp_create(
    const RdpSyncConnectConfig* cfg,
    const RdpSyncCallbacks* cbs);

RDPSYNC_API int32_t rdpsync_rdp_start(RdpSyncNativeSession* s);

RDPSYNC_API int32_t rdpsync_rdp_send_mouse(
    RdpSyncNativeSession* s,
    uint16_t flags,
    int32_t x,
    int32_t y,
    int32_t extended);

RDPSYNC_API int32_t rdpsync_rdp_send_key_scancode(
    RdpSyncNativeSession* s,
    uint16_t scancode,
    int32_t pressed,
    int32_t extended);

RDPSYNC_API int32_t rdpsync_rdp_send_unicode(
    RdpSyncNativeSession* s,
    uint16_t utf16_code,
    int32_t pressed);

RDPSYNC_API int32_t rdpsync_rdp_send_ctrl_alt_del(RdpSyncNativeSession* s);

RDPSYNC_API int32_t rdpsync_rdp_request_resize(
    RdpSyncNativeSession* s,
    int32_t width,
    int32_t height);

RDPSYNC_API int32_t rdpsync_rdp_set_clipboard_text(
    RdpSyncNativeSession* s,
    const char* utf8_text);

RDPSYNC_API int32_t rdpsync_rdp_get_stats(
    RdpSyncNativeSession* s,
    int64_t* out_frames,
    int64_t* out_cad_count,
    int32_t* out_disp_ready,
    int32_t* out_rdpdr_mounted);

RDPSYNC_API void rdpsync_rdp_stop(RdpSyncNativeSession* s);
RDPSYNC_API void rdpsync_rdp_destroy(RdpSyncNativeSession* s);

#ifdef __cplusplus
}
#endif

#endif /* RDPSYNC_FREERDP_LINUX_BRIDGE_H */
