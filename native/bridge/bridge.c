// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL
#include <chiaki/regist.h>
#include <stdlib.h>
#include <string.h>

#define API __declspec(dllexport)
API int wpf_init(void) { return chiaki_lib_init(); }
API const char *wpf_error(int error) { return chiaki_error_string(error); }

typedef struct {
    ChiakiRegist reg;
    ChiakiLog log;
    void (*finished)(int status, const ChiakiRegisteredHost *result);
} Registration;

static void registration_done(ChiakiRegistEvent *event, void *user)
{
    Registration *registration = user;
    registration->finished(event->type, event->type == CHIAKI_REGIST_EVENT_TYPE_FINISHED_SUCCESS ? event->registered_host : NULL);
}

API int wpf_register_start(const char *address, int target, const uint8_t *account, const char *online_id,
                           uint32_t pin, uint32_t console_pin, int broadcast, ChiakiLogCb log_cb,
                           void (*finished)(int, const ChiakiRegisteredHost *), Registration **handle)
{
    *handle = NULL;
    Registration *r = calloc(1, sizeof(*r));
    if(!r) return CHIAKI_ERR_MEMORY;
    ChiakiRegistInfo info = {
        .target = target, .host = address, .broadcast = broadcast != 0,
        .psn_online_id = online_id, .pin = pin, .console_pin = console_pin
    };
    memcpy(info.psn_account_id, account, sizeof(info.psn_account_id));
    r->finished = finished;
    chiaki_log_init(&r->log, CHIAKI_LOG_INFO | CHIAKI_LOG_WARNING | CHIAKI_LOG_ERROR, log_cb, NULL);
    int err = chiaki_regist_start(&r->reg, &r->log, &info, registration_done, r);
    if(err) free(r);
    else *handle = r;
    return err;
}

API void wpf_register_stop(Registration *r) { chiaki_regist_stop(&r->reg); }
API void wpf_register_close(Registration *r)
{
    chiaki_regist_fini(&r->reg);
    free(r);
}
