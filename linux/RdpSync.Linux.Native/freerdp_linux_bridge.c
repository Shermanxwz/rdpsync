/* SPDX-License-Identifier: GPL-3.0-only */
#define _GNU_SOURCE
#include "freerdp_linux_bridge.h"

#include <ctype.h>
#include <limits.h>
#include <pthread.h>
#include <stdarg.h>
#include <stdatomic.h>
#include <stdbool.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/stat.h>
#include <unistd.h>

#include <openssl/bio.h>
#include <openssl/crypto.h>
#include <openssl/evp.h>
#include <openssl/pem.h>
#include <openssl/x509.h>

#include <freerdp/channels/channels.h>
#include <freerdp/channels/cliprdr.h>
#include <freerdp/channels/disp.h>
#include <freerdp/client.h>
#include <freerdp/client/channels.h>
#include <freerdp/client/cliprdr.h>
#include <freerdp/client/disp.h>
#include <freerdp/client/rdpgfx.h>
#include <freerdp/codec/color.h>
#include <freerdp/constants.h>
#include <freerdp/error.h>
#include <freerdp/freerdp.h>
#include <freerdp/gdi/gdi.h>
#include <freerdp/gdi/gfx.h>
#include <freerdp/graphics.h>
#include <freerdp/input.h>
#include <freerdp/scancode.h>
#include <freerdp/settings.h>
#include <freerdp/update.h>
#include <freerdp/version.h>
#include <winpr/synch.h>

#define CMD_RING_CAPACITY 2048
#define MAX_CLIPBOARD_UTF8 (2 * 1024 * 1024)
#define CF_TEXT_FMT 1
#define CF_OEMTEXT_FMT 7
#define CF_UNICODETEXT_FMT 13

typedef enum {
    CMD_MOUSE = 1,
    CMD_KEY_SCANCODE = 2,
    CMD_UNICODE = 3,
    CMD_CTRL_ALT_DEL = 4
} InputCmdKind;

typedef struct {
    InputCmdKind kind;
    uint16_t flags;
    int32_t x;
    int32_t y;
    int32_t extended;
} InputCmd;

typedef struct {
    rdpClientContext common;
    RdpSyncNativeSession* session;
} RdpSyncBridgeContext;

struct RdpSyncNativeSession {
    pthread_mutex_t mutex;
    pthread_mutex_t channel_mutex;
    atomic_int started;
    atomic_int connected;
    atomic_int terminating;
    atomic_int stopped;

    freerdp* instance;
    pthread_t thread;
    int thread_created;
    HANDLE wake_event;

    RdpSyncCallbacks cbs;

    char host[256];
    int32_t port;
    char cred_user[256];
    char cred_pass[512];
    char cred_domain[256];
    char server_name[256];
    char config_dir[PATH_MAX];
    char shared_dir[PATH_MAX];

    int32_t init_width;
    int32_t init_height;
    int32_t color_depth;
    int32_t auto_resize;
    int32_t enable_clipboard;
    int32_t audio_mode;
    int32_t enable_audio_capture;
    int32_t enable_shared_dir;

    char security_mode[64];
    int cert_approved;

    InputCmd cmd_ring[CMD_RING_CAPACITY];
    size_t cmd_head;
    size_t cmd_count;

    uint8_t held_keys[3][256];
    uint8_t held_buttons[3];
    int32_t last_mouse_x;
    int32_t last_mouse_y;

    DispClientContext* disp;
    atomic_int disp_ready;
    int resize_pending;
    int32_t resize_w;
    int32_t resize_h;

    CliprdrClientContext* cliprdr;
    int cliprdr_ready;
    int cliprdr_announce_pending;
    char* local_clip_utf8;
    size_t local_clip_len;

    uint8_t* opaque_bgra;
    int32_t opaque_w;
    int32_t opaque_h;
    atomic_int rdpdr_mounted;
    atomic_llong frame_count;
    atomic_llong cad_sent_count;
};

static RdpSyncNativeSession* session_from_ctx(rdpContext* ctx) {
    if (!ctx) return NULL;
    return ((RdpSyncBridgeContext*)ctx)->session;
}

static void zeroize_session_credentials(RdpSyncNativeSession* s) {
    if (!s) return;
    OPENSSL_cleanse(s->cred_pass, sizeof(s->cred_pass));
    OPENSSL_cleanse(s->cred_user, sizeof(s->cred_user));
    OPENSSL_cleanse(s->cred_domain, sizeof(s->cred_domain));
    if (s->instance && s->instance->context && s->instance->context->settings) {
        (void)freerdp_settings_set_string(s->instance->context->settings, FreeRDP_Password, NULL);
    }
}

static void emit_state(RdpSyncNativeSession* s, int32_t state, const char* msg) {
    if (!s || !s->cbs.on_state_changed) return;
    s->cbs.on_state_changed(
        s->cbs.user_data,
        state,
        s->security_mode[0] ? s->security_mode : "TLS",
        msg ? msg : "");
}

static int pulse_audio_available(void) {
    const char* pulse_srv = getenv("PULSE_SERVER");
    if (pulse_srv && pulse_srv[0]) return 1;
    char sock_path[256];
    snprintf(sock_path, sizeof(sock_path), "/run/user/%u/pulse/native", (unsigned)geteuid());
    struct stat st;
    if (stat(sock_path, &st) == 0) return 1;
    const char* xdg = getenv("XDG_RUNTIME_DIR");
    if (xdg && xdg[0]) {
        snprintf(sock_path, sizeof(sock_path), "%s/pulse/native", xdg);
        if (stat(sock_path, &st) == 0) return 1;
    }
    return 0;
}

static void sanitize_x509_name(X509_NAME* name, char out[512]) {
    out[0] = '\0';
    if (!name) return;
    BIO* bio = BIO_new(BIO_s_mem());
    if (!bio) return;
    if (X509_NAME_print_ex(bio, name, 0, XN_FLAG_RFC2253) >= 0) {
        char* data = NULL;
        long len = BIO_get_mem_data(bio, &data);
        size_t n = (len > 0) ? (size_t)len : 0;
        if (n > 511) n = 511;
        for (size_t i = 0; i < n; i++) {
            unsigned char c = (unsigned char)data[i];
            out[i] = (c >= 32 && c <= 126) ? (char)c : '?';
        }
        out[n] = '\0';
    }
    BIO_free(bio);
}

static int parse_pem_cert_sha256(
    const unsigned char* pem,
    size_t pem_len,
    char out_hex[65],
    char out_subj[512],
    char out_iss[512])
{
    out_hex[0] = '\0';
    if (out_subj) out_subj[0] = '\0';
    if (out_iss) out_iss[0] = '\0';
    if (!pem || pem_len == 0 || pem_len > 1024U * 1024U || pem_len > (size_t)INT_MAX)
        return 0;

    BIO* bio = BIO_new_mem_buf(pem, (int)pem_len);
    if (!bio) return 0;
    X509* cert = PEM_read_bio_X509(bio, NULL, NULL, NULL);
    BIO_free(bio);
    if (!cert) return 0;

    unsigned char md[EVP_MAX_MD_SIZE];
    unsigned int md_len = 0;
    int ok = (X509_digest(cert, EVP_sha256(), md, &md_len) == 1 && md_len == 32);
    if (ok) {
        static const char hex_lut[] = "0123456789abcdef";
        for (size_t i = 0; i < 32; i++) {
            out_hex[i * 2] = hex_lut[(md[i] >> 4) & 0xF];
            out_hex[i * 2 + 1] = hex_lut[md[i] & 0xF];
        }
        out_hex[64] = '\0';
        if (out_subj) sanitize_x509_name(X509_get_subject_name(cert), out_subj);
        if (out_iss) sanitize_x509_name(X509_get_issuer_name(cert), out_iss);
    }
    X509_free(cert);
    return ok;
}

static int parse_fingerprint_string_sha256(const char* fp, char out_hex[65]) {
    out_hex[0] = '\0';
    if (!fp) return 0;
    if (strncasecmp(fp, "sha256:", 7) == 0) fp += 7;
    else if (strncasecmp(fp, "sha-256:", 8) == 0) fp += 8;

    size_t idx = 0;
    for (const char* p = fp; *p != '\0'; ++p) {
        if (*p == ':' || *p == ' ' || *p == '-') continue;
        unsigned char c = (unsigned char)*p;
        if (c >= 'A' && c <= 'F') c = (unsigned char)(c - 'A' + 'a');
        if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) {
            out_hex[0] = '\0';
            return 0;
        }
        if (idx >= 64) {
            out_hex[0] = '\0';
            return 0;
        }
        out_hex[idx++] = (char)c;
    }
    if (idx != 64) {
        out_hex[0] = '\0';
        return 0;
    }
    out_hex[64] = '\0';
    return 1;
}

static DWORD invoke_managed_cert_check(
    RdpSyncNativeSession* s,
    const char* host,
    UINT16 port,
    const char* subject,
    const char* issuer,
    const char* fp_or_pem,
    DWORD flags,
    int is_changed)
{
    if (!s || atomic_load(&s->terminating)) return 0;
    if (!s->cbs.on_verify_certificate) return 0;

    char sha256_hex[65] = {0};
    char parsed_subj[512] = {0};
    char parsed_iss[512] = {0};

    if (fp_or_pem && ((flags & VERIFY_CERT_FLAG_FP_IS_PEM) || strstr(fp_or_pem, "-----BEGIN") != NULL)) {
        if (!parse_pem_cert_sha256((const unsigned char*)fp_or_pem, strlen(fp_or_pem), sha256_hex, parsed_subj, parsed_iss))
            return 0;
    } else if (!parse_fingerprint_string_sha256(fp_or_pem, sha256_hex)) {
        return 0;
    }

    const char* eff_subj = (subject && subject[0]) ? subject : parsed_subj;
    const char* eff_iss = (issuer && issuer[0]) ? issuer : parsed_iss;
    const char* eff_host = (host && host[0]) ? host : s->host;
    int32_t eff_port = (port > 0) ? (int32_t)port : s->port;
    int32_t changed_flag = (is_changed || (flags & VERIFY_CERT_FLAG_CHANGED)) ? 1 : 0;

    int32_t approved = s->cbs.on_verify_certificate(
        s->cbs.user_data,
        eff_host,
        eff_port,
        sha256_hex,
        eff_subj ? eff_subj : "",
        eff_iss ? eff_iss : "",
        changed_flag);

    if (approved == 1 && !atomic_load(&s->terminating)) {
        s->cert_approved = 1;
        /* Return 2: accept for this session only; C# RdpCertificatePins owns durable pin state. */
        return 2;
    }
    s->cert_approved = 0;
    return 0;
}

static DWORD cb_verify_certificate_ex(
    freerdp* instance,
    const char* host,
    UINT16 port,
    const char* common_name,
    const char* subject,
    const char* issuer,
    const char* fingerprint,
    DWORD flags)
{
    (void)common_name;
    RdpSyncNativeSession* s = instance ? session_from_ctx(instance->context) : NULL;
    return invoke_managed_cert_check(s, host, port, subject, issuer, fingerprint, flags, 0);
}

static DWORD cb_verify_changed_certificate_ex(
    freerdp* instance,
    const char* host,
    UINT16 port,
    const char* common_name,
    const char* subject,
    const char* issuer,
    const char* new_fingerprint,
    const char* old_subject,
    const char* old_issuer,
    const char* old_fingerprint,
    DWORD flags)
{
    (void)common_name;
    (void)old_subject;
    (void)old_issuer;
    (void)old_fingerprint;
    RdpSyncNativeSession* s = instance ? session_from_ctx(instance->context) : NULL;
    return invoke_managed_cert_check(s, host, port, subject, issuer, new_fingerprint, flags, 1);
}

static int cb_verify_x509_certificate(
    freerdp* instance,
    const BYTE* data,
    size_t length,
    const char* hostname,
    UINT16 port,
    DWORD flags)
{
    RdpSyncNativeSession* s = instance ? session_from_ctx(instance->context) : NULL;
    if (!s || atomic_load(&s->terminating) || !s->cbs.on_verify_certificate) return 0;

    char sha256_hex[65] = {0};
    char subj[512] = {0};
    char iss[512] = {0};
    if (!parse_pem_cert_sha256(data, length, sha256_hex, subj, iss))
        return 0;

    int32_t changed_flag = (flags & VERIFY_CERT_FLAG_CHANGED) ? 1 : 0;
    int32_t approved = s->cbs.on_verify_certificate(
        s->cbs.user_data,
        (hostname && hostname[0]) ? hostname : s->host,
        (port > 0) ? (int32_t)port : s->port,
        sha256_hex,
        subj,
        iss,
        changed_flag);

    if (approved == 1 && !atomic_load(&s->terminating)) {
        s->cert_approved = 1;
        return 2;
    }
    s->cert_approved = 0;
    return 0;
}

static BOOL cb_authenticate_ex(
    freerdp* instance,
    char** username,
    char** password,
    char** domain,
    rdp_auth_reason reason)
{
    (void)reason;
    RdpSyncNativeSession* s = instance ? session_from_ctx(instance->context) : NULL;
    if (!s) return FALSE;
    if (username && (!*username || !(*username)[0]) && s->cred_user[0])
        *username = strdup(s->cred_user);
    if (password && (!*password || !(*password)[0]) && s->cred_pass[0])
        *password = strdup(s->cred_pass);
    if (domain && (!*domain || !(*domain)[0]) && s->cred_domain[0])
        *domain = strdup(s->cred_domain);
    return TRUE;
}

/* ==================== UTF-8 <-> UTF-16LE helpers for CLIPRDR ==================== */
static uint8_t* utf8_to_utf16le_crlf(const char* utf8, size_t* out_byte_len) {
    *out_byte_len = 0;
    if (!utf8) return NULL;
    size_t in_len = strlen(utf8);
    /* Worst case: every '\n' expands to '\r\n' (2 UTF-16 units) + trailing NUL */
    size_t cap_units = in_len * 2 + 2;
    uint16_t* buf = (uint16_t*)calloc(cap_units, sizeof(uint16_t));
    if (!buf) return NULL;

    size_t out_u = 0;
    size_t i = 0;
    while (i < in_len) {
        unsigned char c = (unsigned char)utf8[i];
        uint32_t cp = 0;
        if (c < 0x80) {
            cp = c;
            i += 1;
        } else if ((c & 0xE0) == 0xC0 && i + 1 < in_len) {
            cp = ((uint32_t)(c & 0x1F) << 6) | ((uint32_t)(utf8[i + 1] & 0x3F));
            i += 2;
        } else if ((c & 0xF0) == 0xE0 && i + 2 < in_len) {
            cp = ((uint32_t)(c & 0x0F) << 12) |
                 ((uint32_t)(utf8[i + 1] & 0x3F) << 6) |
                 ((uint32_t)(utf8[i + 2] & 0x3F));
            i += 3;
        } else if ((c & 0xF8) == 0xF0 && i + 3 < in_len) {
            cp = ((uint32_t)(c & 0x07) << 18) |
                 ((uint32_t)(utf8[i + 1] & 0x3F) << 12) |
                 ((uint32_t)(utf8[i + 2] & 0x3F) << 6) |
                 ((uint32_t)(utf8[i + 3] & 0x3F));
            i += 4;
        } else {
            cp = '?';
            i += 1;
        }

        if (cp == '\r') {
            if (i < in_len && utf8[i] == '\n') i++;
            buf[out_u++] = '\r';
            buf[out_u++] = '\n';
        } else if (cp == '\n') {
            buf[out_u++] = '\r';
            buf[out_u++] = '\n';
        } else if (cp <= 0xFFFF) {
            buf[out_u++] = (uint16_t)cp;
        } else if (cp <= 0x10FFFF) {
            cp -= 0x10000;
            buf[out_u++] = (uint16_t)(0xD800 + ((cp >> 10) & 0x3FF));
            buf[out_u++] = (uint16_t)(0xDC00 + (cp & 0x3FF));
        }
    }
    buf[out_u++] = 0; /* NUL terminator */
    *out_byte_len = out_u * sizeof(uint16_t);
    return (uint8_t*)buf;
}

static char* utf16le_to_utf8_lf(const uint8_t* bytes, size_t byte_len) {
    if (!bytes || byte_len < 2) return strdup("");
    size_t units = byte_len / 2;
    if (units > MAX_CLIPBOARD_UTF8) units = MAX_CLIPBOARD_UTF8;
    char* out = (char*)calloc(units * 3 + 4, 1);
    if (!out) return NULL;

    size_t o = 0;
    for (size_t i = 0; i < units; i++) {
        uint16_t u = (uint16_t)bytes[i * 2] | ((uint16_t)bytes[i * 2 + 1] << 8);
        if (u == 0) break;
        if (u == '\r') continue;
        uint32_t cp = u;
        if (u >= 0xD800 && u <= 0xDBFF && i + 1 < units) {
            uint16_t low = (uint16_t)bytes[(i + 1) * 2] | ((uint16_t)bytes[(i + 1) * 2 + 1] << 8);
            if (low >= 0xDC00 && low <= 0xDFFF) {
                cp = 0x10000U + (((uint32_t)(u - 0xD800) << 10) | (uint32_t)(low - 0xDC00));
                i++;
            }
        }
        if (cp < 0x80) {
            out[o++] = (char)cp;
        } else if (cp < 0x800) {
            out[o++] = (char)(0xC0 | (cp >> 6));
            out[o++] = (char)(0x80 | (cp & 0x3F));
        } else if (cp < 0x10000) {
            out[o++] = (char)(0xE0 | (cp >> 12));
            out[o++] = (char)(0x80 | ((cp >> 6) & 0x3F));
            out[o++] = (char)(0x80 | (cp & 0x3F));
        } else {
            out[o++] = (char)(0xF0 | (cp >> 18));
            out[o++] = (char)(0x80 | ((cp >> 12) & 0x3F));
            out[o++] = (char)(0x80 | ((cp >> 6) & 0x3F));
            out[o++] = (char)(0x80 | (cp & 0x3F));
        }
    }
    out[o] = '\0';
    return out;
}

/* ==================== CLIPRDR Callbacks ==================== */
static UINT cliprdr_send_format_list(RdpSyncNativeSession* s) {
    if (!s || !s->cliprdr || !s->cliprdr->ClientFormatList) return CHANNEL_RC_OK;
    CLIPRDR_FORMAT formats[2];
    memset(formats, 0, sizeof(formats));
    formats[0].formatId = CF_UNICODETEXT_FMT;
    formats[1].formatId = CF_TEXT_FMT;

    CLIPRDR_FORMAT_LIST list;
    memset(&list, 0, sizeof(list));
    list.common.msgType = CB_FORMAT_LIST;
    list.numFormats = 2;
    list.formats = formats;
    return s->cliprdr->ClientFormatList(s->cliprdr, &list);
}

static UINT cb_cliprdr_monitor_ready(CliprdrClientContext* cliprdr, const CLIPRDR_MONITOR_READY* monitorReady) {
    (void)monitorReady;
    RdpSyncNativeSession* s = cliprdr ? (RdpSyncNativeSession*)cliprdr->custom : NULL;
    if (!s) return CHANNEL_RC_OK;

    if (cliprdr->ClientCapabilities) {
        CLIPRDR_GENERAL_CAPABILITY_SET gen;
        memset(&gen, 0, sizeof(gen));
        gen.capabilitySetType = CB_CAPSTYPE_GENERAL;
        gen.capabilitySetLength = 12;
        gen.version = CB_CAPS_VERSION_2;
        gen.generalFlags = CB_USE_LONG_FORMAT_NAMES;

        CLIPRDR_CAPABILITIES caps;
        memset(&caps, 0, sizeof(caps));
        caps.cCapabilitiesSets = 1;
        caps.capabilitySets = (CLIPRDR_CAPABILITY_SET*)&gen;
        (void)cliprdr->ClientCapabilities(cliprdr, &caps);
    }

    int has_local = 0;
    pthread_mutex_lock(&s->mutex);
    s->cliprdr_ready = 1;
    has_local = (s->local_clip_utf8 != NULL && s->local_clip_len > 0);
    s->cliprdr_announce_pending = 0;
    pthread_mutex_unlock(&s->mutex);

    if (has_local) {
        (void)cliprdr_send_format_list(s);
    }
    return CHANNEL_RC_OK;
}

static UINT cb_cliprdr_server_capabilities(CliprdrClientContext* cliprdr, const CLIPRDR_CAPABILITIES* caps) {
    (void)cliprdr;
    (void)caps;
    return CHANNEL_RC_OK;
}

static UINT cb_cliprdr_server_format_list(CliprdrClientContext* cliprdr, const CLIPRDR_FORMAT_LIST* formatList) {
    RdpSyncNativeSession* s = cliprdr ? (RdpSyncNativeSession*)cliprdr->custom : NULL;
    if (!s || !formatList) return CHANNEL_RC_OK;

    if (cliprdr->ClientFormatListResponse) {
        CLIPRDR_FORMAT_LIST_RESPONSE resp;
        memset(&resp, 0, sizeof(resp));
        resp.common.msgType = CB_FORMAT_LIST_RESPONSE;
        resp.common.msgFlags = CB_RESPONSE_OK;
        (void)cliprdr->ClientFormatListResponse(cliprdr, &resp);
    }

    UINT32 target_fmt = 0;
    for (UINT32 i = 0; i < formatList->numFormats; i++) {
        UINT32 fid = formatList->formats[i].formatId;
        if (fid == CF_UNICODETEXT_FMT) {
            target_fmt = CF_UNICODETEXT_FMT;
            break;
        }
        if ((fid == CF_TEXT_FMT || fid == CF_OEMTEXT_FMT) && target_fmt == 0) {
            target_fmt = fid;
        }
    }

    if (target_fmt != 0 && cliprdr->ClientFormatDataRequest) {
        cliprdr->lastRequestedFormatId = target_fmt;
        CLIPRDR_FORMAT_DATA_REQUEST req;
        memset(&req, 0, sizeof(req));
        req.common.msgType = CB_FORMAT_DATA_REQUEST;
        req.requestedFormatId = target_fmt;
        (void)cliprdr->ClientFormatDataRequest(cliprdr, &req);
    }
    return CHANNEL_RC_OK;
}

static UINT cb_cliprdr_server_format_list_response(CliprdrClientContext* cliprdr, const CLIPRDR_FORMAT_LIST_RESPONSE* resp) {
    (void)cliprdr;
    (void)resp;
    return CHANNEL_RC_OK;
}

static UINT cb_cliprdr_server_format_data_request(CliprdrClientContext* cliprdr, const CLIPRDR_FORMAT_DATA_REQUEST* req) {
    RdpSyncNativeSession* s = cliprdr ? (RdpSyncNativeSession*)cliprdr->custom : NULL;
    if (!s || !req || !cliprdr->ClientFormatDataResponse) return CHANNEL_RC_OK;

    char* copy = NULL;
    pthread_mutex_lock(&s->mutex);
    if (s->local_clip_utf8) copy = strdup(s->local_clip_utf8);
    pthread_mutex_unlock(&s->mutex);

    CLIPRDR_FORMAT_DATA_RESPONSE resp;
    memset(&resp, 0, sizeof(resp));
    resp.common.msgType = CB_FORMAT_DATA_RESPONSE;

    if (!copy) {
        resp.common.msgFlags = CB_RESPONSE_FAIL;
        UINT rc = cliprdr->ClientFormatDataResponse(cliprdr, &resp);
        return rc;
    }

    if (req->requestedFormatId == CF_UNICODETEXT_FMT) {
        size_t u16_len = 0;
        uint8_t* u16 = utf8_to_utf16le_crlf(copy, &u16_len);
        free(copy);
        if (!u16) {
            resp.common.msgFlags = CB_RESPONSE_FAIL;
            return cliprdr->ClientFormatDataResponse(cliprdr, &resp);
        }
        resp.common.msgFlags = CB_RESPONSE_OK;
        resp.common.dataLen = (UINT32)u16_len;
        resp.requestedFormatData = u16;
        UINT rc = cliprdr->ClientFormatDataResponse(cliprdr, &resp);
        free(u16);
        return rc;
    } else if (req->requestedFormatId == CF_TEXT_FMT || req->requestedFormatId == CF_OEMTEXT_FMT) {
        size_t len = strlen(copy) + 1;
        resp.common.msgFlags = CB_RESPONSE_OK;
        resp.common.dataLen = (UINT32)len;
        resp.requestedFormatData = (const BYTE*)copy;
        UINT rc = cliprdr->ClientFormatDataResponse(cliprdr, &resp);
        free(copy);
        return rc;
    }

    free(copy);
    resp.common.msgFlags = CB_RESPONSE_FAIL;
    return cliprdr->ClientFormatDataResponse(cliprdr, &resp);
}

static UINT cb_cliprdr_server_format_data_response(CliprdrClientContext* cliprdr, const CLIPRDR_FORMAT_DATA_RESPONSE* resp) {
    RdpSyncNativeSession* s = cliprdr ? (RdpSyncNativeSession*)cliprdr->custom : NULL;
    if (!s || !resp || !(resp->common.msgFlags & CB_RESPONSE_OK) || !resp->requestedFormatData)
        return CHANNEL_RC_OK;

    UINT32 len = resp->common.dataLen;
    if (len == 0 || len > MAX_CLIPBOARD_UTF8 * 2) return CHANNEL_RC_OK;

    char* utf8 = NULL;
    if (cliprdr->lastRequestedFormatId == CF_UNICODETEXT_FMT) {
        utf8 = utf16le_to_utf8_lf(resp->requestedFormatData, len);
    } else {
        size_t slen = len;
        while (slen > 0 && resp->requestedFormatData[slen - 1] == 0) slen--;
        utf8 = (char*)calloc(slen + 1, 1);
        if (utf8) memcpy(utf8, resp->requestedFormatData, slen);
    }

    if (utf8) {
        if (s->cbs.on_remote_clipboard_text) {
            s->cbs.on_remote_clipboard_text(s->cbs.user_data, utf8);
        }
        free(utf8);
    }
    return CHANNEL_RC_OK;
}

/* ==================== DISP Dynamic Resolution Callback ==================== */
static UINT cb_disp_caps(
    DispClientContext* disp,
    UINT32 maxNumMonitors,
    UINT32 maxMonitorAreaFactorA,
    UINT32 maxMonitorAreaFactorB)
{
    RdpSyncNativeSession* s = disp ? (RdpSyncNativeSession*)disp->custom : NULL;
    if (s && maxNumMonitors > 0 && maxMonitorAreaFactorA > 0 && maxMonitorAreaFactorB > 0) {
        atomic_store(&s->disp_ready, 1);
        if (s->wake_event) SetEvent(s->wake_event);
    }
    return CHANNEL_RC_OK;
}

/* ==================== Channel PubSub Events ==================== */
static void cb_channel_connected(void* context, const ChannelConnectedEventArgs* e) {
    if (!context || !e || !e->name) return;
    rdpContext* ctx = (rdpContext*)context;
    RdpSyncNativeSession* s = session_from_ctx(ctx);
    if (!s) return;

    pthread_mutex_lock(&s->channel_mutex);
    if (strcmp(e->name, DISP_DVC_CHANNEL_NAME) == 0) {
        s->disp = (DispClientContext*)e->pInterface;
        if (s->disp) {
            s->disp->custom = s;
            s->disp->DisplayControlCaps = cb_disp_caps;
        }
        freerdp_client_OnChannelConnectedEventHandler(context, e);
    } else if (strcmp(e->name, CLIPRDR_SVC_CHANNEL_NAME) == 0 && s->enable_clipboard) {
        s->cliprdr = (CliprdrClientContext*)e->pInterface;
        if (s->cliprdr) {
            s->cliprdr->custom = s;
            s->cliprdr->MonitorReady = cb_cliprdr_monitor_ready;
            s->cliprdr->ServerCapabilities = cb_cliprdr_server_capabilities;
            s->cliprdr->ServerFormatList = cb_cliprdr_server_format_list;
            s->cliprdr->ServerFormatListResponse = cb_cliprdr_server_format_list_response;
            s->cliprdr->ServerFormatDataRequest = cb_cliprdr_server_format_data_request;
            s->cliprdr->ServerFormatDataResponse = cb_cliprdr_server_format_data_response;
        }
    } else {
        freerdp_client_OnChannelConnectedEventHandler(context, e);
    }
    pthread_mutex_unlock(&s->channel_mutex);
}

static void cb_channel_disconnected(void* context, const ChannelDisconnectedEventArgs* e) {
    if (!context || !e || !e->name) return;
    rdpContext* ctx = (rdpContext*)context;
    RdpSyncNativeSession* s = session_from_ctx(ctx);
    if (!s) return;

    pthread_mutex_lock(&s->channel_mutex);
    if (strcmp(e->name, DISP_DVC_CHANNEL_NAME) == 0) {
        atomic_store(&s->disp_ready, 0);
        if (s->disp) {
            s->disp->custom = NULL;
            s->disp->DisplayControlCaps = NULL;
        }
        s->disp = NULL;
        freerdp_client_OnChannelDisconnectedEventHandler(context, e);
    } else if (strcmp(e->name, CLIPRDR_SVC_CHANNEL_NAME) == 0 && s->enable_clipboard) {
        pthread_mutex_lock(&s->mutex);
        s->cliprdr_ready = 0;
        pthread_mutex_unlock(&s->mutex);
        if (s->cliprdr) s->cliprdr->custom = NULL;
        s->cliprdr = NULL;
    } else {
        freerdp_client_OnChannelDisconnectedEventHandler(context, e);
    }
    pthread_mutex_unlock(&s->channel_mutex);
}

/* ==================== GDI Frame & Resize Callbacks ==================== */
static const uint8_t* sync_opaque_bgra(
    RdpSyncNativeSession* s,
    const uint8_t* src,
    int32_t w,
    int32_t h,
    int32_t src_stride,
    int32_t dx,
    int32_t dy,
    int32_t dw,
    int32_t dh)
{
    if (!s || !src || w <= 0 || h <= 0) return src;
    if (s->opaque_w != w || s->opaque_h != h || !s->opaque_bgra) {
        size_t bytes = (size_t)w * (size_t)h * 4U;
        uint8_t* nb = (uint8_t*)malloc(bytes);
        if (!nb) return src;
        free(s->opaque_bgra);
        s->opaque_bgra = nb;
        s->opaque_w = w;
        s->opaque_h = h;
        dx = 0; dy = 0; dw = w; dh = h;
    }
    int32_t dst_stride = w * 4;
    for (int32_t row = 0; row < dh; row++) {
        const uint32_t* srow = (const uint32_t*)(src + (size_t)(dy + row) * (size_t)src_stride + (size_t)dx * 4U);
        uint32_t* drow = (uint32_t*)(s->opaque_bgra + (size_t)(dy + row) * (size_t)dst_stride + (size_t)dx * 4U);
        for (int32_t col = 0; col < dw; col++) {
            drow[col] = srow[col] | 0xFF000000U;
        }
    }
    return s->opaque_bgra;
}

static BOOL cb_begin_paint(rdpContext* ctx) {
    if (!ctx || !ctx->gdi || !ctx->gdi->primary || !ctx->gdi->primary->hdc || !ctx->gdi->primary->hdc->hwnd)
        return TRUE;
    HGDI_WND hwnd = ctx->gdi->primary->hdc->hwnd;
    if (hwnd->invalid) hwnd->invalid->null = TRUE;
    hwnd->ninvalid = 0;
    return TRUE;
}

static BOOL cb_end_paint(rdpContext* ctx) {
    RdpSyncNativeSession* s = session_from_ctx(ctx);
    if (!s || !ctx || !ctx->gdi || !ctx->gdi->primary_buffer) return TRUE;

    rdpGdi* gdi = ctx->gdi;
    int32_t w = gdi->width;
    int32_t h = gdi->height;
    int32_t stride = (int32_t)gdi->stride;
    if (w <= 0 || h <= 0 || stride < w * 4) return TRUE;

    int32_t dx = 0, dy = 0, dw = w, dh = h;
    HGDI_WND hwnd = (gdi->primary && gdi->primary->hdc) ? gdi->primary->hdc->hwnd : NULL;
    if (hwnd && hwnd->invalid) {
        if (hwnd->invalid->null) {
            return TRUE;
        }
        dx = hwnd->invalid->x;
        dy = hwnd->invalid->y;
        dw = hwnd->invalid->w;
        dh = hwnd->invalid->h;
        hwnd->invalid->null = TRUE;
        hwnd->ninvalid = 0;
    }

    if (dx < 0) { dw += dx; dx = 0; }
    if (dy < 0) { dh += dy; dy = 0; }
    if (dx + dw > w) dw = w - dx;
    if (dy + dh > h) dh = h - dy;
    if (dw <= 0 || dh <= 0) return TRUE;

    atomic_fetch_add(&s->frame_count, 1);
    const uint8_t* opaque = sync_opaque_bgra(s, gdi->primary_buffer, w, h, stride, dx, dy, dw, dh);
    if (s->cbs.on_frame && !atomic_load(&s->terminating)) {
        s->cbs.on_frame(s->cbs.user_data, opaque, w, h, w * 4, dx, dy, dw, dh);
    }
    return TRUE;
}

static BOOL cb_desktop_resize(rdpContext* ctx) {
    RdpSyncNativeSession* s = session_from_ctx(ctx);
    if (!ctx || !ctx->settings) return FALSE;
    UINT32 w = freerdp_settings_get_uint32(ctx->settings, FreeRDP_DesktopWidth);
    UINT32 h = freerdp_settings_get_uint32(ctx->settings, FreeRDP_DesktopHeight);
    if (w < 64 || h < 64 || w > 8192 || h > 8192) return FALSE;
    if (ctx->gdi && !gdi_resize(ctx->gdi, w, h)) return FALSE;
    if (s && s->cbs.on_desktop_resize && !atomic_load(&s->terminating)) {
        s->cbs.on_desktop_resize(s->cbs.user_data, (int32_t)w, (int32_t)h);
    }
    if (s && ctx->gdi && ctx->gdi->primary_buffer && s->cbs.on_frame && !atomic_load(&s->terminating)) {
        const uint8_t* opaque = sync_opaque_bgra(s, ctx->gdi->primary_buffer, (int32_t)w, (int32_t)h, (int32_t)ctx->gdi->stride, 0, 0, (int32_t)w, (int32_t)h);
        s->cbs.on_frame(
            s->cbs.user_data,
            opaque,
            (int32_t)w,
            (int32_t)h,
            (int32_t)w * 4,
            0, 0, (int32_t)w, (int32_t)h);
    }
    return TRUE;
}

static BOOL cb_pre_connect(freerdp* instance) {
    if (!instance || !instance->context) return FALSE;
    if (PubSub_SubscribeChannelConnected(instance->context->pubSub, cb_channel_connected) != CHANNEL_RC_OK)
        return FALSE;
    if (PubSub_SubscribeChannelDisconnected(instance->context->pubSub, cb_channel_disconnected) != CHANNEL_RC_OK)
        return FALSE;
    return TRUE;
}

static BOOL cb_post_connect(freerdp* instance) {
    RdpSyncNativeSession* s = instance ? session_from_ctx(instance->context) : NULL;
    if (!s || !instance->context || !instance->context->settings) return FALSE;

    if (!gdi_init(instance, PIXEL_FORMAT_BGRA32))
        return FALSE;


    instance->context->update->BeginPaint = cb_begin_paint;
    instance->context->update->EndPaint = cb_end_paint;
    instance->context->update->DesktopResize = cb_desktop_resize;

    UINT32 sel = freerdp_settings_get_uint32(instance->context->settings, FreeRDP_SelectedProtocol);
    if (sel & 0x0AU) {
        snprintf(s->security_mode, sizeof(s->security_mode), "NLA (CredSSP/TLS)");
    } else if (sel & 0x01U) {
        snprintf(s->security_mode, sizeof(s->security_mode), "TLS");
    } else {
        snprintf(s->security_mode, sizeof(s->security_mode), "TLS/Negotiated");
    }

    /* Emit initial full-frame snapshot */
    if (instance->context->gdi && instance->context->gdi->primary_buffer && s->cbs.on_frame) {
        rdpGdi* gdi = instance->context->gdi;
        const uint8_t* opaque = sync_opaque_bgra(s, gdi->primary_buffer, gdi->width, gdi->height, (int32_t)gdi->stride, 0, 0, gdi->width, gdi->height);
        s->cbs.on_frame(
            s->cbs.user_data,
            opaque,
            gdi->width,
            gdi->height,
            gdi->width * 4,
            0, 0, gdi->width, gdi->height);
    }
    return TRUE;
}

static void cb_post_final_disconnect(freerdp* instance) {
    if (!instance || !instance->context) return;
    gdi_free(instance);
    PubSub_UnsubscribeChannelConnected(instance->context->pubSub, cb_channel_connected);
    PubSub_UnsubscribeChannelDisconnected(instance->context->pubSub, cb_channel_disconnected);
}

static BOOL cb_load_channels(freerdp* instance) {
    return freerdp_client_load_channels(instance);
}

static BOOL cb_client_new(freerdp* instance, rdpContext* context) {
    (void)context;
    instance->PreConnect = cb_pre_connect;
    instance->PostConnect = cb_post_connect;
    instance->PostFinalDisconnect = cb_post_final_disconnect;
    instance->LoadChannels = cb_load_channels;
    instance->AuthenticateEx = cb_authenticate_ex;
    instance->VerifyCertificateEx = cb_verify_certificate_ex;
    instance->VerifyChangedCertificateEx = cb_verify_changed_certificate_ex;
    instance->VerifyX509Certificate = cb_verify_x509_certificate;
    return TRUE;
}

static freerdp* allocate_freerdp_instance(RdpSyncNativeSession* s) {
    RDP_CLIENT_ENTRY_POINTS entry;
    memset(&entry, 0, sizeof(entry));
    entry.Version = RDP_CLIENT_INTERFACE_VERSION;
    entry.Size = sizeof(RDP_CLIENT_ENTRY_POINTS_V1);
    entry.ContextSize = sizeof(RdpSyncBridgeContext);
    entry.ClientNew = cb_client_new;

    rdpContext* ctx = freerdp_client_context_new(&entry);
    if (!ctx) return NULL;
    freerdp* instance = ctx->instance;
    ((RdpSyncBridgeContext*)instance->context)->session = s;
    return instance;
}

static BOOL configure_freerdp_settings(RdpSyncNativeSession* s, rdpSettings* settings) {
    if (!s || !settings) return FALSE;

    if (!freerdp_settings_set_string(settings, FreeRDP_ServerHostname, s->host)) return FALSE;
    if (!freerdp_settings_set_uint32(settings, FreeRDP_ServerPort, (UINT32)s->port)) return FALSE;

    if (s->config_dir[0]) {
        (void)freerdp_settings_set_string(settings, FreeRDP_ConfigPath, s->config_dir);
    }

    if (s->cred_user[0]) {
        if (!freerdp_settings_set_string(settings, FreeRDP_Username, s->cred_user)) return FALSE;
    }
    if (s->cred_pass[0]) {
        if (!freerdp_settings_set_string(settings, FreeRDP_Password, s->cred_pass)) return FALSE;
    }
    if (s->cred_domain[0]) {
        if (!freerdp_settings_set_string(settings, FreeRDP_Domain, s->cred_domain)) return FALSE;
    }

    (void)freerdp_settings_set_bool(settings, FreeRDP_AutoLogonEnabled, s->cred_user[0] ? TRUE : FALSE);

    /* Strict TLS/NLA security with managed TOFU/changed-cert verification */
    if (!freerdp_settings_set_bool(settings, FreeRDP_IgnoreCertificate, FALSE)) return FALSE;
    if (!freerdp_settings_set_bool(settings, FreeRDP_AutoAcceptCertificate, FALSE)) return FALSE;
    if (!freerdp_settings_set_bool(settings, FreeRDP_AutoDenyCertificate, FALSE)) return FALSE;
    if (!freerdp_settings_set_bool(settings, FreeRDP_ExternalCertificateManagement, TRUE)) return FALSE;
    if (!freerdp_settings_set_bool(settings, FreeRDP_RdpSecurity, FALSE)) return FALSE;
    if (!freerdp_settings_set_bool(settings, FreeRDP_UseRdpSecurityLayer, FALSE)) return FALSE;
    if (!freerdp_settings_set_bool(settings, FreeRDP_TlsSecurity, TRUE)) return FALSE;
    const BOOL allow_nla = (s->cred_user[0] != '\0' && s->cred_pass[0] != '\0') ? TRUE : FALSE;
    if (!freerdp_settings_set_bool(settings, FreeRDP_NlaSecurity, allow_nla)) return FALSE;
    if (!freerdp_settings_set_bool(settings, FreeRDP_NegotiateSecurityLayer, TRUE)) return FALSE;
    (void)freerdp_settings_set_uint32(settings, FreeRDP_TlsSecLevel, 0);

    /* Desktop geometry & graphics pipeline */
    UINT32 w = (UINT32)(s->init_width >= 320 ? s->init_width : 1280);
    UINT32 h = (UINT32)(s->init_height >= 240 ? s->init_height : 720);
    UINT32 bpp = (UINT32)((s->color_depth == 16 || s->color_depth == 24 || s->color_depth == 32) ? s->color_depth : 32);

    if (!freerdp_settings_set_uint32(settings, FreeRDP_DesktopWidth, w)) return FALSE;
    if (!freerdp_settings_set_uint32(settings, FreeRDP_DesktopHeight, h)) return FALSE;
    if (!freerdp_settings_set_uint32(settings, FreeRDP_ColorDepth, bpp)) return FALSE;
    (void)freerdp_settings_set_bool(settings, FreeRDP_SupportMonitorLayoutPdu, FALSE);
    (void)freerdp_settings_set_bool(settings, FreeRDP_SoftwareGdi, TRUE);
    (void)freerdp_settings_set_bool(settings, FreeRDP_SupportGraphicsPipeline, TRUE);
    (void)freerdp_settings_set_bool(settings, FreeRDP_GfxH264, FALSE);
    (void)freerdp_settings_set_bool(settings, FreeRDP_GfxAVC444, FALSE);
    (void)freerdp_settings_set_bool(settings, FreeRDP_GfxAVC444v2, FALSE);
    (void)freerdp_settings_set_bool(settings, FreeRDP_FastPathOutput, TRUE);
    (void)freerdp_settings_set_bool(settings, FreeRDP_FastPathInput, TRUE);
    (void)freerdp_settings_set_bool(settings, FreeRDP_FrameMarkerCommandEnabled, TRUE);
    (void)freerdp_settings_set_bool(settings, FreeRDP_SurfaceFrameMarkerEnabled, TRUE);
    (void)freerdp_settings_set_bool(settings, FreeRDP_WaitForOutputBufferFlush, FALSE);
    (void)freerdp_settings_set_bool(settings, FreeRDP_SupportDynamicChannels, TRUE);
    (void)freerdp_settings_set_bool(settings, FreeRDP_SynchronousDynamicChannels, TRUE);

    /* DISP dynamic resize channel */
    const BOOL dyn_resize = s->auto_resize ? TRUE : FALSE;
    (void)freerdp_settings_set_bool(settings, FreeRDP_SupportDisplayControl, dyn_resize);
    (void)freerdp_settings_set_bool(settings, FreeRDP_DynamicResolutionUpdate, dyn_resize);

    /* CLIPRDR 2-way text clipboard */
    const BOOL clip_on = s->enable_clipboard ? TRUE : FALSE;
    if (!freerdp_settings_set_bool(settings, FreeRDP_RedirectClipboard, clip_on)) return FALSE;
    if (clip_on) {
        (void)freerdp_settings_set_uint32(
            settings,
            FreeRDP_ClipboardFeatureMask,
            CLIPRDR_FLAG_LOCAL_TO_REMOTE | CLIPRDR_FLAG_REMOTE_TO_LOCAL);
    } else {
        (void)freerdp_settings_set_uint32(settings, FreeRDP_ClipboardFeatureMask, 0);
    }

    /* RDPSND audio redirection (PulseAudio when live, sys:fake graceful fallback in headless Xvfb/CI) */
    const BOOL play_local = (s->audio_mode == 0) ? TRUE : FALSE;
    const BOOL play_remote = (s->audio_mode == 1) ? TRUE : FALSE;
    const BOOL cap_mic = s->enable_audio_capture ? TRUE : FALSE;
    if (!freerdp_settings_set_bool(settings, FreeRDP_AudioPlayback, play_local)) return FALSE;
    if (!freerdp_settings_set_bool(settings, FreeRDP_RemoteConsoleAudio, play_remote)) return FALSE;
    if (!freerdp_settings_set_bool(settings, FreeRDP_AudioCapture, cap_mic)) return FALSE;

    if (play_local) {
        const char* subsys = pulse_audio_available() ? "sys:pulse" : "sys:fake";
        const char* rdpsnd_argv[2] = { "rdpsnd", subsys };
        ADDIN_ARGV* args = freerdp_addin_argv_new(2, rdpsnd_argv);
        if (args) {
            if (!freerdp_static_channel_collection_add(settings, args))
                freerdp_addin_argv_free(args);
        }
    }

    /* RDPDR local directory mapping — STRICTLY OFF by default! */
    if (!freerdp_settings_set_bool(settings, FreeRDP_RedirectDrives, FALSE)) return FALSE;
    if (!freerdp_settings_set_bool(settings, FreeRDP_RedirectHomeDrive, FALSE)) return FALSE;
    if (!freerdp_settings_set_bool(settings, FreeRDP_RedirectPrinters, FALSE)) return FALSE;
    if (!freerdp_settings_set_bool(settings, FreeRDP_RedirectSmartCards, FALSE)) return FALSE;
    if (!freerdp_settings_set_bool(settings, FreeRDP_RedirectSerialPorts, FALSE)) return FALSE;
    if (!freerdp_settings_set_bool(settings, FreeRDP_RedirectParallelPorts, FALSE)) return FALSE;

    atomic_store(&s->rdpdr_mounted, 0);
    if (s->enable_shared_dir && s->shared_dir[0]) {
        char resolved[PATH_MAX];
        struct stat st;
        if (realpath(s->shared_dir, resolved) != NULL &&
            stat(resolved, &st) == 0 && S_ISDIR(st.st_mode)) {
            if (!freerdp_settings_set_bool(settings, FreeRDP_DeviceRedirection, TRUE)) return FALSE;
            const char* drive_args[2] = { "RdpSyncShare", resolved };
            RDPDR_DEVICE* dev = freerdp_device_new(RDPDR_DTYP_FILESYSTEM, 2, drive_args);
            if (dev) {
                if (freerdp_device_collection_add(settings, dev)) {
                    atomic_store(&s->rdpdr_mounted, 1);
                }
            }
        } else {
            if (!freerdp_settings_set_bool(settings, FreeRDP_DeviceRedirection, FALSE)) return FALSE;
        }
    } else {
        if (!freerdp_settings_set_bool(settings, FreeRDP_DeviceRedirection, FALSE)) return FALSE;
    }

    /* TCP keepalive */
    (void)freerdp_settings_set_bool(settings, FreeRDP_TcpKeepAlive, TRUE);
    (void)freerdp_settings_set_uint32(settings, FreeRDP_TcpKeepAliveDelay, 15);
    (void)freerdp_settings_set_uint32(settings, FreeRDP_TcpKeepAliveInterval, 5);
    (void)freerdp_settings_set_uint32(settings, FreeRDP_TcpKeepAliveRetries, 3);

    return TRUE;
}

static int clamp_coord(int v, int limit) {
    if (limit <= 1) return 0;
    if (v < 0) return 0;
    if (v >= limit) return limit - 1;
    return v;
}

static void release_held_inputs(RdpSyncNativeSession* s) {
    if (!s || !s->instance || !s->instance->context || !s->instance->context->input) return;
    rdpInput* input = s->instance->context->input;
    for (int bank = 0; bank < 3; bank++) {
        for (int k = 0; k < 256; k++) {
            if (!s->held_keys[bank][k]) continue;
            UINT16 flags = KBD_FLAGS_RELEASE |
                (bank == 1 ? KBD_FLAGS_EXTENDED : bank == 2 ? KBD_FLAGS_EXTENDED1 : 0);
            (void)freerdp_input_send_keyboard_event(input, flags, (UINT8)k);
            s->held_keys[bank][k] = 0;
        }
    }
    const UINT16 btn_flags[3] = { PTR_FLAGS_BUTTON1, PTR_FLAGS_BUTTON2, PTR_FLAGS_BUTTON3 };
    for (int b = 0; b < 3; b++) {
        if (!s->held_buttons[b]) continue;
        (void)freerdp_input_send_mouse_event(
            input,
            btn_flags[b],
            (UINT16)s->last_mouse_x,
            (UINT16)s->last_mouse_y);
        s->held_buttons[b] = 0;
    }
}

static void drain_commands(RdpSyncNativeSession* s) {
    if (!s || !s->instance || !s->instance->context || !s->instance->context->input) return;
    rdpContext* ctx = s->instance->context;
    rdpInput* input = ctx->input;
    int max_w = (int)freerdp_settings_get_uint32(ctx->settings, FreeRDP_DesktopWidth);
    int max_h = (int)freerdp_settings_get_uint32(ctx->settings, FreeRDP_DesktopHeight);

    for (size_t batch = 0; batch < 256; batch++) {
        if (atomic_load(&s->terminating)) break;
        InputCmd cmd;
        pthread_mutex_lock(&s->mutex);
        if (s->cmd_count == 0) {
            pthread_mutex_unlock(&s->mutex);
            break;
        }
        cmd = s->cmd_ring[s->cmd_head];
        s->cmd_head = (s->cmd_head + 1) % CMD_RING_CAPACITY;
        s->cmd_count--;
        pthread_mutex_unlock(&s->mutex);

        switch (cmd.kind) {
            case CMD_MOUSE: {
                UINT16 mx = (UINT16)clamp_coord(cmd.x, max_w);
                UINT16 my = (UINT16)clamp_coord(cmd.y, max_h);
                s->last_mouse_x = mx;
                s->last_mouse_y = my;
                if (cmd.extended) {
                    (void)freerdp_input_send_extended_mouse_event(input, cmd.flags, mx, my);
                } else {
                    if (cmd.flags & PTR_FLAGS_BUTTON1) s->held_buttons[0] = (cmd.flags & PTR_FLAGS_DOWN) ? 1 : 0;
                    if (cmd.flags & PTR_FLAGS_BUTTON2) s->held_buttons[1] = (cmd.flags & PTR_FLAGS_DOWN) ? 1 : 0;
                    if (cmd.flags & PTR_FLAGS_BUTTON3) s->held_buttons[2] = (cmd.flags & PTR_FLAGS_DOWN) ? 1 : 0;
                    (void)freerdp_input_send_mouse_event(input, cmd.flags, mx, my);
                }
                break;
            }
            case CMD_KEY_SCANCODE: {
                UINT8 sc = (UINT8)(cmd.flags & 0xFF);
                int pressed = (cmd.x != 0);
                int bank = (cmd.extended == 2) ? 2 : (cmd.extended ? 1 : 0);
                UINT16 kflags = pressed ? 0 : KBD_FLAGS_RELEASE;
                if (bank == 1) kflags |= KBD_FLAGS_EXTENDED;
                else if (bank == 2) kflags |= KBD_FLAGS_EXTENDED1;
                s->held_keys[bank][sc] = pressed ? 1 : 0;
                (void)freerdp_input_send_keyboard_event(input, kflags, sc);
                break;
            }
            case CMD_UNICODE: {
                UINT16 kflags = (cmd.x != 0) ? 0 : KBD_FLAGS_RELEASE;
                (void)freerdp_input_send_unicode_keyboard_event(input, kflags, cmd.flags);
                break;
            }
            case CMD_CTRL_ALT_DEL: {
                /* Standard RDP Ctrl (0x1D) + Alt (0x38) + Extended Delete (0x53) chord */
                (void)freerdp_input_send_keyboard_event(input, 0, 0x1D);
                (void)freerdp_input_send_keyboard_event(input, 0, 0x38);
                (void)freerdp_input_send_keyboard_event(input, KBD_FLAGS_EXTENDED, 0x53);
                (void)freerdp_input_send_keyboard_event(input, KBD_FLAGS_RELEASE | KBD_FLAGS_EXTENDED, 0x53);
                (void)freerdp_input_send_keyboard_event(input, KBD_FLAGS_RELEASE, 0x38);
                (void)freerdp_input_send_keyboard_event(input, KBD_FLAGS_RELEASE, 0x1D);
                atomic_fetch_add(&s->cad_sent_count, 1);
                break;
            }
        }
    }

    int do_resize = 0;
    int32_t rw = 0, rh = 0;
    int do_clip = 0;
    pthread_mutex_lock(&s->mutex);
    if (s->resize_pending && atomic_load(&s->disp_ready)) {
        do_resize = 1;
        rw = s->resize_w;
        rh = s->resize_h;
        s->resize_pending = 0;
    }
    if (s->cliprdr_announce_pending && s->cliprdr_ready) {
        do_clip = 1;
        s->cliprdr_announce_pending = 0;
    }
    pthread_mutex_unlock(&s->mutex);

    if (do_resize && !atomic_load(&s->terminating)) {
        pthread_mutex_lock(&s->channel_mutex);
        if (s->disp && s->disp->SendMonitorLayout) {
            DISPLAY_CONTROL_MONITOR_LAYOUT layout;
            memset(&layout, 0, sizeof(layout));
            layout.Flags = DISPLAY_CONTROL_MONITOR_PRIMARY;
            layout.Width = (UINT32)rw;
            layout.Height = (UINT32)rh;
            layout.PhysicalWidth = (UINT32)(rw * 254 / 960);
            layout.PhysicalHeight = (UINT32)(rh * 254 / 960);
            layout.Orientation = (rh > rw) ? ORIENTATION_PORTRAIT : ORIENTATION_LANDSCAPE;
            layout.DesktopScaleFactor = 100;
            layout.DeviceScaleFactor = 100;
            (void)s->disp->SendMonitorLayout(s->disp, 1, &layout);
        }
        pthread_mutex_unlock(&s->channel_mutex);
    }

    if (do_clip && !atomic_load(&s->terminating)) {
        pthread_mutex_lock(&s->channel_mutex);
        (void)cliprdr_send_format_list(s);
        pthread_mutex_unlock(&s->channel_mutex);
    }
}

static void* session_thread_main(void* arg) {
    RdpSyncNativeSession* s = (RdpSyncNativeSession*)arg;
    freerdp* instance = s->instance;
    emit_state(s, RDPSYNC_RDP_STATE_CONNECTING, "正在建立 FreeRDP 3 原生会话...");

    BOOL ok = freerdp_connect(instance);
    /* Immediately zeroize plaintext password copy after handshake completes or fails */
    OPENSSL_cleanse(s->cred_pass, sizeof(s->cred_pass));

    if (!ok) {
        UINT32 err = freerdp_get_last_error(instance->context);
        if (!atomic_load(&s->terminating)) {
            char msg[512];
            if (!s->cert_approved) {
                snprintf(msg, sizeof(msg), "TLS 证书未被信任或已变更，连接已安全阻断。");
            } else {
                snprintf(
                    msg,
                    sizeof(msg),
                    "FreeRDP 连接失败 [0x%08X]: %s",
                    (unsigned)err,
                    freerdp_get_last_error_string(err));
            }
            emit_state(s, RDPSYNC_RDP_STATE_ERROR, msg);
        }
        return NULL;
    }

    atomic_store(&s->connected, 1);
    emit_state(s, RDPSYNC_RDP_STATE_CONNECTED, "已连接");

    while (!atomic_load(&s->terminating)) {
        if (s->wake_event) ResetEvent(s->wake_event);
        drain_commands(s);

        HANDLE handles[MAXIMUM_WAIT_OBJECTS];
        memset(handles, 0, sizeof(handles));
        DWORD count = freerdp_get_event_handles(instance->context, handles, MAXIMUM_WAIT_OBJECTS - 1);
        if (count == 0) {
            if (!atomic_load(&s->terminating)) {
                emit_state(s, RDPSYNC_RDP_STATE_ERROR, "无法获取 FreeRDP 事件句柄，会话已中断。");
            }
            break;
        }
        if (s->wake_event) {
            handles[count++] = s->wake_event;
        }

        DWORD wait_rc = WaitForMultipleObjects(count, handles, FALSE, 100);
        if (atomic_load(&s->terminating)) break;
        if (wait_rc == WAIT_FAILED) {
            emit_state(s, RDPSYNC_RDP_STATE_ERROR, "FreeRDP 事件循环等待异常。");
            break;
        }
        if (wait_rc != WAIT_TIMEOUT && !freerdp_check_event_handles(instance->context)) {
            if (!freerdp_shall_disconnect_context(instance->context) && !atomic_load(&s->terminating)) {
                UINT32 err = freerdp_get_last_error(instance->context);
                char msg[512];
                snprintf(
                    msg,
                    sizeof(msg),
                    "远程桌面会话异常断开 [0x%08X]: %s",
                    (unsigned)err,
                    freerdp_get_last_error_string(err));
                atomic_store(&s->connected, 0);
                release_held_inputs(s);
                (void)freerdp_disconnect(instance);
                zeroize_session_credentials(s);
                emit_state(s, RDPSYNC_RDP_STATE_ERROR, msg);
                return NULL;
            }
            break;
        }
        if (freerdp_shall_disconnect_context(instance->context)) break;
    }

    release_held_inputs(s);
    atomic_store(&s->connected, 0);
    (void)freerdp_disconnect(instance);
    zeroize_session_credentials(s);
    emit_state(s, RDPSYNC_RDP_STATE_DISCONNECTED, "会话已断开");
    return NULL;
}

static int32_t enqueue_cmd(RdpSyncNativeSession* s, InputCmd cmd) {
    if (!s || !atomic_load(&s->connected) || atomic_load(&s->terminating))
        return -1;
    pthread_mutex_lock(&s->mutex);
    /* Coalesce consecutive pure mouse moves */
    if (cmd.kind == CMD_MOUSE && cmd.flags == PTR_FLAGS_MOVE && !cmd.extended && s->cmd_count > 0) {
        size_t last_idx = (s->cmd_head + s->cmd_count - 1) % CMD_RING_CAPACITY;
        InputCmd* prev = &s->cmd_ring[last_idx];
        if (prev->kind == CMD_MOUSE && prev->flags == PTR_FLAGS_MOVE && !prev->extended) {
            *prev = cmd;
            pthread_mutex_unlock(&s->mutex);
            if (s->wake_event) SetEvent(s->wake_event);
            return 0;
        }
    }
    if (s->cmd_count >= CMD_RING_CAPACITY) {
        pthread_mutex_unlock(&s->mutex);
        return -2;
    }
    size_t tail = (s->cmd_head + s->cmd_count) % CMD_RING_CAPACITY;
    s->cmd_ring[tail] = cmd;
    s->cmd_count++;
    pthread_mutex_unlock(&s->mutex);
    if (s->wake_event) SetEvent(s->wake_event);
    return 0;
}

/* ==================== Public C ABI ==================== */
RDPSYNC_API const char* rdpsync_rdp_version(void) {
    return freerdp_get_version_string();
}

RDPSYNC_API int32_t rdpsync_rdp_self_check(char* err_buf, int32_t err_buf_len) {
    if (err_buf && err_buf_len > 0) err_buf[0] = '\0';
    RdpSyncNativeSession probe;
    memset(&probe, 0, sizeof(probe));
    pthread_mutex_init(&probe.mutex, NULL);
    pthread_mutex_init(&probe.channel_mutex, NULL);
    snprintf(probe.host, sizeof(probe.host), "127.0.0.1");
    probe.port = 3389;
    snprintf(probe.cred_user, sizeof(probe.cred_user), "probe");
    snprintf(probe.cred_pass, sizeof(probe.cred_pass), "probe");
    probe.init_width = 1280;
    probe.init_height = 720;
    probe.color_depth = 32;
    probe.auto_resize = 1;
    probe.enable_clipboard = 1;
    probe.audio_mode = 0;
    probe.enable_shared_dir = 0;

    freerdp* inst = allocate_freerdp_instance(&probe);
    if (!inst) {
        if (err_buf && err_buf_len > 0)
            snprintf(err_buf, (size_t)err_buf_len, "freerdp_client_context_new failed");
        pthread_mutex_destroy(&probe.channel_mutex);
        pthread_mutex_destroy(&probe.mutex);
        return 0;
    }
    probe.instance = inst;

    int32_t ok = 1;
    if (session_from_ctx(inst->context) != &probe) {
        ok = 0;
        if (err_buf && err_buf_len > 0)
            snprintf(err_buf, (size_t)err_buf_len, "context session pointer mismatch");
    } else if (!configure_freerdp_settings(&probe, inst->context->settings)) {
        ok = 0;
        if (err_buf && err_buf_len > 0)
            snprintf(err_buf, (size_t)err_buf_len, "configure_freerdp_settings failed");
    } else if (freerdp_settings_get_bool(inst->context->settings, FreeRDP_RedirectDrives) != FALSE ||
               atomic_load(&probe.rdpdr_mounted) != 0) {
        ok = 0;
        if (err_buf && err_buf_len > 0)
            snprintf(err_buf, (size_t)err_buf_len, "rdpdr default-off invariant violated");
    } else if (!inst->LoadChannels || !inst->LoadChannels(inst)) {
        ok = 0;
        if (err_buf && err_buf_len > 0)
            snprintf(err_buf, (size_t)err_buf_len, "freerdp_client_load_channels failed");
    }

    (void)freerdp_disconnect(inst);
    zeroize_session_credentials(&probe);
    freerdp_client_context_free(inst->context);
    pthread_mutex_destroy(&probe.channel_mutex);
    pthread_mutex_destroy(&probe.mutex);
    OPENSSL_cleanse(&probe, sizeof(probe));
    return ok;
}

RDPSYNC_API RdpSyncNativeSession* rdpsync_rdp_create(
    const RdpSyncConnectConfig* cfg,
    const RdpSyncCallbacks* cbs)
{
    if (!cfg || !cfg->host || !cfg->host[0] || cfg->port <= 0 || cfg->port > 65535)
        return NULL;

    RdpSyncNativeSession* s = (RdpSyncNativeSession*)calloc(1, sizeof(RdpSyncNativeSession));
    if (!s) return NULL;

    pthread_mutex_init(&s->mutex, NULL);
    pthread_mutex_init(&s->channel_mutex, NULL);
    atomic_init(&s->started, 0);
    atomic_init(&s->connected, 0);
    atomic_init(&s->terminating, 0);
    atomic_init(&s->stopped, 0);
    atomic_init(&s->disp_ready, 0);
    atomic_init(&s->rdpdr_mounted, 0);
    atomic_init(&s->frame_count, 0);
    atomic_init(&s->cad_sent_count, 0);

    if (cbs) s->cbs = *cbs;
    snprintf(s->host, sizeof(s->host), "%s", cfg->host);
    s->port = cfg->port;
    if (cfg->username) snprintf(s->cred_user, sizeof(s->cred_user), "%s", cfg->username);
    if (cfg->password) snprintf(s->cred_pass, sizeof(s->cred_pass), "%s", cfg->password);
    if (cfg->domain) snprintf(s->cred_domain, sizeof(s->cred_domain), "%s", cfg->domain);
    if (cfg->server_name) snprintf(s->server_name, sizeof(s->server_name), "%s", cfg->server_name);
    if (cfg->config_dir) snprintf(s->config_dir, sizeof(s->config_dir), "%s", cfg->config_dir);
    if (cfg->shared_dir_path) snprintf(s->shared_dir, sizeof(s->shared_dir), "%s", cfg->shared_dir_path);

    s->init_width = cfg->width >= 320 ? cfg->width : 1280;
    s->init_height = cfg->height >= 240 ? cfg->height : 720;
    s->color_depth = cfg->color_depth;
    s->auto_resize = cfg->auto_resize;
    s->enable_clipboard = cfg->enable_clipboard;
    s->audio_mode = cfg->audio_mode;
    s->enable_audio_capture = cfg->enable_audio_capture;
    s->enable_shared_dir = cfg->enable_shared_dir;
    snprintf(s->security_mode, sizeof(s->security_mode), "TLS");

    s->wake_event = CreateEvent(NULL, TRUE, FALSE, NULL);
    if (!s->wake_event) {
        rdpsync_rdp_destroy(s);
        return NULL;
    }

    s->instance = allocate_freerdp_instance(s);
    if (!s->instance || !configure_freerdp_settings(s, s->instance->context->settings)) {
        rdpsync_rdp_destroy(s);
        return NULL;
    }

    return s;
}

RDPSYNC_API int32_t rdpsync_rdp_start(RdpSyncNativeSession* s) {
    if (!s || !s->instance) return -1;
    int expected = 0;
    if (!atomic_compare_exchange_strong(&s->started, &expected, 1))
        return -2;

    if (pthread_create(&s->thread, NULL, session_thread_main, s) != 0) {
        atomic_store(&s->started, 0);
        return -3;
    }
    s->thread_created = 1;
    return 0;
}

RDPSYNC_API int32_t rdpsync_rdp_send_mouse(
    RdpSyncNativeSession* s,
    uint16_t flags,
    int32_t x,
    int32_t y,
    int32_t extended)
{
    InputCmd cmd = { CMD_MOUSE, flags, x, y, extended };
    return enqueue_cmd(s, cmd);
}

RDPSYNC_API int32_t rdpsync_rdp_send_key_scancode(
    RdpSyncNativeSession* s,
    uint16_t scancode,
    int32_t pressed,
    int32_t extended)
{
    InputCmd cmd = { CMD_KEY_SCANCODE, scancode, pressed ? 1 : 0, 0, extended };
    return enqueue_cmd(s, cmd);
}

RDPSYNC_API int32_t rdpsync_rdp_send_unicode(
    RdpSyncNativeSession* s,
    uint16_t utf16_code,
    int32_t pressed)
{
    InputCmd cmd = { CMD_UNICODE, utf16_code, pressed ? 1 : 0, 0, 0 };
    return enqueue_cmd(s, cmd);
}

RDPSYNC_API int32_t rdpsync_rdp_send_ctrl_alt_del(RdpSyncNativeSession* s) {
    InputCmd cmd = { CMD_CTRL_ALT_DEL, 0, 0, 0, 0 };
    return enqueue_cmd(s, cmd);
}

RDPSYNC_API int32_t rdpsync_rdp_request_resize(
    RdpSyncNativeSession* s,
    int32_t width,
    int32_t height)
{
    if (!s || !s->auto_resize || atomic_load(&s->terminating)) return -1;
    int32_t w = (width & ~1);
    int32_t h = (height & ~1);
    if (w < 320) w = 320;
    if (w > 8192) w = 8192;
    if (h < 240) h = 240;
    if (h > 8192) h = 8192;

    pthread_mutex_lock(&s->mutex);
    s->resize_w = w;
    s->resize_h = h;
    s->resize_pending = 1;
    pthread_mutex_unlock(&s->mutex);
    if (s->wake_event) SetEvent(s->wake_event);
    return 0;
}

RDPSYNC_API int32_t rdpsync_rdp_set_clipboard_text(
    RdpSyncNativeSession* s,
    const char* utf8_text)
{
    if (!s || !s->enable_clipboard || !utf8_text || atomic_load(&s->terminating))
        return -1;
    size_t len = strlen(utf8_text);
    if (len > MAX_CLIPBOARD_UTF8) return -2;

    char* copy = strdup(utf8_text);
    if (!copy) return -3;

    pthread_mutex_lock(&s->mutex);
    if (s->local_clip_utf8 && strcmp(s->local_clip_utf8, copy) == 0) {
        pthread_mutex_unlock(&s->mutex);
        free(copy);
        return 0;
    }
    free(s->local_clip_utf8);
    s->local_clip_utf8 = copy;
    s->local_clip_len = len;
    s->cliprdr_announce_pending = 1;
    pthread_mutex_unlock(&s->mutex);

    if (s->wake_event) SetEvent(s->wake_event);
    return 0;
}

RDPSYNC_API int32_t rdpsync_rdp_get_stats(
    RdpSyncNativeSession* s,
    int64_t* out_frames,
    int64_t* out_cad_count,
    int32_t* out_disp_ready,
    int32_t* out_rdpdr_mounted)
{
    if (!s) return -1;
    if (out_frames) *out_frames = (int64_t)atomic_load(&s->frame_count);
    if (out_cad_count) *out_cad_count = (int64_t)atomic_load(&s->cad_sent_count);
    if (out_disp_ready) *out_disp_ready = (int32_t)atomic_load(&s->disp_ready);
    if (out_rdpdr_mounted) *out_rdpdr_mounted = (int32_t)atomic_load(&s->rdpdr_mounted);
    return 0;
}

RDPSYNC_API void rdpsync_rdp_stop(RdpSyncNativeSession* s) {
    if (!s) return;
    int expected = 0;
    if (!atomic_compare_exchange_strong(&s->stopped, &expected, 1))
        return;

    atomic_store(&s->terminating, 1);
    if (s->instance && s->instance->context && !atomic_load(&s->connected)) {
        (void)freerdp_abort_connect_context(s->instance->context);
    }
    if (s->wake_event) SetEvent(s->wake_event);
    if (s->thread_created) {
        pthread_join(s->thread, NULL);
        s->thread_created = 0;
    }
    zeroize_session_credentials(s);
}

RDPSYNC_API void rdpsync_rdp_destroy(RdpSyncNativeSession* s) {
    if (!s) return;
    rdpsync_rdp_stop(s);
    if (s->instance && s->instance->context) {
        zeroize_session_credentials(s);
        freerdp_client_context_free(s->instance->context);
        s->instance = NULL;
    }
    if (s->wake_event) {
        CloseHandle(s->wake_event);
        s->wake_event = NULL;
    }
    if (s->opaque_bgra) {
        free(s->opaque_bgra);
        s->opaque_bgra = NULL;
    }
    if (s->local_clip_utf8) {
        OPENSSL_cleanse(s->local_clip_utf8, s->local_clip_len);
        free(s->local_clip_utf8);
        s->local_clip_utf8 = NULL;
    }
    pthread_mutex_destroy(&s->channel_mutex);
    pthread_mutex_destroy(&s->mutex);
    OPENSSL_cleanse(s, sizeof(*s));
    free(s);
}
