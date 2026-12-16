// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL
#include <chiaki/remote/holepunch.h>
#include <chiaki/session.h>

#define API __declspec(dllexport)
static ChiakiLog quiet;

API int wpf_psn_duid(char *output, size_t size) { return chiaki_holepunch_generate_client_device_uid(output, &size); }

typedef struct {
    ChiakiRegisteredHost *host;
    bool registered;
} AutoRegistration;

static void receive_registration(ChiakiEvent *event, void *user)
{
    AutoRegistration *r = user;
    if(event->type == CHIAKI_EVENT_REGIST) {
        *r->host = event->host;
        r->registered = true;
    }
}

// chiaki_session_init takes ownership of the negotiated holepunch session.
API int wpf_remote_register(ChiakiHolepunchSession remote, int ps5, const uint8_t *account, ChiakiRegisteredHost *host)
{
    ChiakiConnectInfo info = {.holepunch_session = remote, .ps5 = ps5 != 0, .auto_regist = true};
    memcpy(info.psn_account_id, account, sizeof(info.psn_account_id));
    ChiakiSession session;
    int err = chiaki_session_init(&session, &info, &quiet);
    if(err) return err;
    AutoRegistration result = {.host = host};
    chiaki_session_set_event_cb(&session, receive_registration, &result);
    err = chiaki_session_start(&session);
    if(!err) {
        chiaki_session_join(&session);
        if(!result.registered) err = CHIAKI_ERR_INVALID_RESPONSE;
    }
    chiaki_session_fini(&session);
    return err;
}

API ChiakiHolepunchSession wpf_remote_new(const char *token, int force, int ports, int sockets)
{
    ChiakiHolepunchSession session = chiaki_holepunch_session_init(token, &quiet);
    if(session) {
        chiaki_holepunch_session_force_port_guessing(session, force != 0);
        chiaki_holepunch_session_set_port_guessing_ports(session, ports);
        chiaki_holepunch_session_set_port_guessing_socks(session, sockets);
    }
    return session;
}
API void wpf_remote_free(ChiakiHolepunchSession session) { chiaki_holepunch_session_fini(session); }
API void wpf_remote_cancel(ChiakiHolepunchSession session) { chiaki_holepunch_main_thread_cancel(session, true); }
API int wpf_remote_connect(ChiakiHolepunchSession session, const uint8_t *uid, int ps5, void (*stage)(int))
{
    stage(0);
    int err = chiaki_holepunch_upnp_discover(session);
    if(!err) { stage(1); err = chiaki_holepunch_session_create(session); }
    if(!err) err = holepunch_session_create_offer(session);
    if(!err) {
        stage(2);
        err = chiaki_holepunch_session_start(session, uid, ps5 ? CHIAKI_HOLEPUNCH_CONSOLE_TYPE_PS5 : CHIAKI_HOLEPUNCH_CONSOLE_TYPE_PS4);
    }
    if(!err) { stage(3); err = chiaki_holepunch_session_punch_hole(session, CHIAKI_HOLEPUNCH_PORT_TYPE_CTRL); }
    if(err == CHIAKI_ERR_HOST_DOWN) stage(4);
    if(err == CHIAKI_ERR_HOST_UNREACH) stage(5);
    return err;
}
