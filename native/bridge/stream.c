// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL
#include <chiaki/session.h>
#include <chiaki/videoreceiver.h>
#include <chiaki/opusdecoder.h>
#include <chiaki/opusencoder.h>
#include <chiaki/orientation.h>
#include <chiaki/ffmpegdecoder.h>
#include <libswscale/swscale.h>
#include <libavutil/avstring.h>
#include <libavutil/mem.h>
#include <SDL.h>
#include <opus/opus.h>
#include "speech.h"

#define API __declspec(dllexport)
typedef struct {
    SRWLOCK lock;
    CONDITION_VARIABLE changed;
    SDL_Thread *thread;
    Uint8 *data;
    size_t capacity, head, used;
    Uint64 end_sample;
    bool stopping;
} AudioRing;

typedef void (*StatusCallback)(int type, const char *detail);
typedef struct {
    ChiakiSession session;
    SRWLOCK frame_lock;
    SRWLOCK pad_lock;
    int8_t finger_ids[2];
    ChiakiControllerTouch pointer[2];
    uint8_t next_touch_id;
    ChiakiDualSenseEffectIntensity rumble_strength, trigger_strength;
    SDL_AudioDeviceID haptics;
    SDL_AudioStream *haptics_converter;
    ChiakiOrientationTracker motion;
    ChiakiAccelNewZero accel_zero, real_accel;
    Uint16 rumble_packets[6];
    unsigned rumble_count;
    Uint64 rumble_tick;
    bool fallback_rumbling;
    ChiakiLog log;
    ChiakiFfmpegDecoder video;
    ChiakiOpusDecoder audio;
    SDL_AudioDeviceID device;
    SDL_AudioDeviceID microphone;
    ChiakiOpusEncoder encoder;
    AudioRing capture, playback;
    OpusDecoder *plc_decoder;
    size_t plc_state_bytes, late_bytes;
    int plc_available;
    bool plc_ready, smooth_resume;
    int16_t plc_pcm[480 * 2], last_output[2];
    SpeechProcessor *speech;
    int playback_period, playback_rate;
    bool mic_connected;
    SDL_GameController *pad;
    Uint64 next_pad_scan, next_haptics_scan;
    size_t haptics_retry;
    float haptic_gain, rumble_gain;
    bool mic_enabled, previous_mic;
    bool has_trigger, has_led, has_index;
    ChiakiTriggerEffectsEvent last_trigger;
    uint8_t led[3], player_index;
    int channels;
    int buffer_bytes;
    struct SwsContext *scaler;
    StatusCallback status;
    volatile LONG has_frame;
    uint64_t lost_frames, replaced_frames, pending_since;
    volatile LONG volume;
    double pending_pts, pending_duration;
    AVFrame *pending;
    char output_name[];
} Player;

static bool sony_dualsense(Uint16 vendor, Uint16 product)
{
    return vendor == 0x054c && (product == 0x0ce6 || product == 0x0df2);
}

static bool is_dualsense(SDL_GameController *pad)
{
    return pad && sony_dualsense(SDL_GameControllerGetVendor(pad), SDL_GameControllerGetProduct(pad));
}

static uint8_t effect_intensity(Player *p)
{
    uint8_t trigger = p->trigger_strength == Weak ? 0x90 : p->trigger_strength == Medium ? 0x60 :
                      p->trigger_strength == Off ? 0xf0 : 0;
    uint8_t rumble = p->rumble_strength == Weak ? 3 : p->rumble_strength == Medium ? 2 :
                     p->rumble_strength == Off ? 15 : 0;
    return trigger | rumble;
}

static void console_rumble(Player *p, uint8_t left, uint8_t right)
{
    if(!is_dualsense(p->pad)) {
        unsigned scale = p->rumble_strength == Off ? 0 : p->rumble_strength == Weak ? 85 :
                         p->rumble_strength == Medium ? 128 : 256;
        SDL_GameControllerRumble(p->pad, left * scale, right * scale, 5000);
        return;
    }
    uint8_t report[47] = {0};
    Uint16 firmware = SDL_GameControllerGetFirmwareVersion(p->pad);
    bool legacy = SDL_GameControllerGetProduct(p->pad) == 0x0ce6 && firmware && firmware < 0x0224;
    report[0] = legacy ? 3 : 2;
    report[1] = 0x40;
    report[2] = legacy ? right >> 1 : right;
    report[3] = legacy ? left >> 1 : left;
    report[36] = effect_intensity(p);
    report[38] = legacy ? 0 : 4;
    SDL_GameControllerSendEffect(p->pad, report, sizeof(report));
}

static void set_mute_light(Player *p, bool muted)
{
    if(!is_dualsense(p->pad)) return;
    uint8_t report[47] = {0};
    report[1] = 0x03;
    report[8] = muted ? 1 : 0;
    report[9] = muted ? 8 : 0;
    SDL_GameControllerSendEffect(p->pad, report, sizeof(report));
}

// SDL's DualSense effects report has two 11-byte trigger blocks at offsets 10 and 21.
static void set_triggers(Player *p, const ChiakiTriggerEffectsEvent *effects)
{
    if(!is_dualsense(p->pad)) return;
    uint8_t report[47] = {0};
    report[0] = 0x0c;
    report[1] = 0x40;
    report[36] = effect_intensity(p);
    report[10] = effects ? effects->type_right : 0x05;
    report[21] = effects ? effects->type_left : 0x05;
    if(effects) {
        memcpy(report + 11, effects->right, 10);
        memcpy(report + 22, effects->left, 10);
    }
    SDL_GameControllerSendEffect(p->pad, report, sizeof(report));
}

static void clear_fallback(Player *p)
{
    if(p->fallback_rumbling && p->pad) console_rumble(p, 0, 0);
    p->rumble_count = 0;
    p->rumble_tick = 0;
    p->fallback_rumbling = false;
}

static void flush_fallback(Player *p, Uint64 now)
{
    if(!p->rumble_tick || now < p->rumble_tick) return;
    unsigned count = SDL_min(p->rumble_count, 3), sum = 0;
    for(unsigned i = 0; i < count; ++i) sum += p->rumble_packets[i];
    p->rumble_count -= count;
    memmove(p->rumble_packets, p->rumble_packets + count, p->rumble_count * sizeof(Uint16));
    Uint16 strength = sum / 3;
    if(strength || p->fallback_rumbling) console_rumble(p, strength >> 8, strength >> 8);
    p->fallback_rumbling = strength != 0;
    p->rumble_tick = strength || p->rumble_count ? now + 30 - (now - p->rumble_tick) % 30 : 0;
}

static void close_haptics(Player *p)
{
    if(p->haptics) { SDL_CloseAudioDevice(p->haptics); p->haptics = 0; }
    if(p->haptics_converter) { SDL_FreeAudioStream(p->haptics_converter); p->haptics_converter = NULL; }
}

static void close_pad(Player *p)
{
    clear_fallback(p);
    close_haptics(p);
    if(p->pad) {
        set_triggers(p, NULL);
        set_mute_light(p, false);
        console_rumble(p, 0, 0);
        SDL_GameControllerRumble(p->pad, 0, 0, 0);
        SDL_GameControllerClose(p->pad);
        p->pad = NULL;
    }
}

static bool haptics_device_name(const char *name)
{
    return name && (strstr(name, "DualSense") || strstr(name, "Wireless Controller"));
}

static void open_haptics(Player *p)
{
    if(!is_dualsense(p->pad)) return;
    SDL_AudioSpec spec = {.freq = 48000, .format = AUDIO_S16SYS, .channels = 4, .samples = 480};
    int count = SDL_GetNumAudioDevices(0);
    for(int i = 0; i < count; ++i) {
        const char *name = SDL_GetAudioDeviceName(i, 0);
        if(!haptics_device_name(name)) continue;
        p->haptics = SDL_OpenAudioDevice(name, 0, &spec, NULL, 0);
        if(p->haptics) {
            p->haptics_converter = SDL_NewAudioStream(AUDIO_S16SYS, 4, 3000, AUDIO_S16SYS, 4, 48000);
            if(p->haptics_converter) { clear_fallback(p); SDL_PauseAudioDevice(p->haptics, 0); }
            else { SDL_CloseAudioDevice(p->haptics); p->haptics = 0; }
            return;
        }
    }
}

static void haptics_audio_event(Player *p, const SDL_AudioDeviceEvent *event)
{
    if(event->iscapture) return;
    if(event->type == SDL_AUDIODEVICEREMOVED) {
        if(!p->haptics || p->haptics != event->which) return;
        close_haptics(p);
    } else if(p->haptics || !haptics_device_name(SDL_GetAudioDeviceName(event->which, 0))) {
        return;
    }
    p->haptics_retry = 0;
    p->next_haptics_scan = 0;
}

static void retry_haptics(Player *p, Uint64 now)
{
    static const Uint32 delays[] = {500, 1000, 1000, 2000, 2000, 4000, 4000};
    if(p->haptics || now < p->next_haptics_scan || !is_dualsense(p->pad)) return;
    open_haptics(p);
    if(p->haptics) return;
    SDL_JoystickPowerLevel power = SDL_JoystickCurrentPowerLevel(SDL_GameControllerGetJoystick(p->pad));
    bool on_battery = power >= SDL_JOYSTICK_POWER_EMPTY && power <= SDL_JOYSTICK_POWER_FULL;
    if(!on_battery && p->haptics_retry < SDL_arraysize(delays))
        p->next_haptics_scan = now + delays[p->haptics_retry++];
    else
        p->next_haptics_scan = UINT64_MAX; // A device-added event starts a new retry sequence.
}

static Uint16 rumble_amplitude(unsigned sum, float gain)
{
    unsigned amplitude = 2 * sum / 30;
    if(amplitude <= 100 || gain <= 0) return 0;
    Uint16 scaled = (Uint16)SDL_min(amplitude * gain, 65535.0f);
    return scaled ? SDL_max(scaled, 512) : 0;
}

static void haptic_frame(uint8_t *buf, size_t size, void *user)
{
    Player *p = user;
    if(size != 120) return;
    AcquireSRWLockExclusive(&p->pad_lock);
    if(!is_dualsense(p->pad) || p->rumble_strength == Off) {
        ReleaseSRWLockExclusive(&p->pad_lock);
        return;
    }
    if(p->haptics) {
        int16_t quad[30][4] = {0};
        for(int i = 0; i < 30; ++i) {
            for(int side = 0; side < 2; ++side) {
                int16_t sample;
                memcpy(&sample, buf + i * 4 + side * 2, sizeof(sample));
                quad[i][2 + side] = (int16_t)SDL_clamp(sample * p->haptic_gain, -32768, 32767);
            }
        }
        SDL_AudioStreamPut(p->haptics_converter, quad, sizeof(quad));
        if(SDL_GetQueuedAudioSize(p->haptics) > 480 * 4 * 2 * 6) SDL_ClearQueuedAudio(p->haptics);
        int16_t output[480 * 4];
        int bytes;
        while((bytes = SDL_AudioStreamGet(p->haptics_converter, output, sizeof(output))) > 0)
            SDL_QueueAudio(p->haptics, output, bytes);
    } else if(p->rumble_gain > 0) {
        unsigned sum[2] = {0};
        for(int i = 0; i < 60; ++i) {
            int16_t sample;
            memcpy(&sample, buf + i * 2, sizeof(sample));
            sum[i % 2] += abs((int)sample);
        }
        Uint16 left = rumble_amplitude(sum[0], p->rumble_gain);
        Uint16 right = rumble_amplitude(sum[1], p->rumble_gain);
        if(left || right) {
            if(p->rumble_count == SDL_arraysize(p->rumble_packets)) {
                --p->rumble_count;
                memmove(p->rumble_packets, p->rumble_packets + 1, p->rumble_count * sizeof(Uint16));
            }
            p->rumble_packets[p->rumble_count++] = SDL_max(left, right);
            if(!p->rumble_tick) p->rumble_tick = SDL_GetTicks64() + 30;
        }
    }
    ReleaseSRWLockExclusive(&p->pad_lock);
}

static void sensor_sample(Player *p, const SDL_ControllerSensorEvent *event)
{
    ChiakiOrientationTracker *m = &p->motion;
    uint32_t timestamp = event->timestamp * 1000u;
    if(event->sensor == SDL_SENSOR_ACCEL) {
        ChiakiAccelNewZero *a = &p->real_accel;
        chiaki_accel_new_zero_set_active(a, event->data[0] / SDL_STANDARD_GRAVITY,
            event->data[1] / SDL_STANDARD_GRAVITY, event->data[2] / SDL_STANDARD_GRAVITY, true);
        chiaki_orientation_tracker_update(m, m->gyro_x, m->gyro_y, m->gyro_z,
            a->accel_x, a->accel_y, a->accel_z, &p->accel_zero, false, timestamp);
    } else if(event->sensor == SDL_SENSOR_GYRO) {
        chiaki_orientation_tracker_update(m, event->data[0], event->data[1], event->data[2],
            m->accel_x, m->accel_y, m->accel_z, &p->accel_zero, true, timestamp);
    }
}

static void reset_motion(Player *p)
{
    ChiakiOrientationTracker old = p->motion;
    ChiakiAccelNewZero *a = &p->real_accel;
    chiaki_accel_new_zero_set_active(&p->accel_zero, a->accel_x, a->accel_y, a->accel_z, false);
    chiaki_orientation_tracker_init(&p->motion);
    chiaki_orientation_tracker_update(&p->motion, old.gyro_x, old.gyro_y, old.gyro_z,
        a->accel_x, a->accel_y, a->accel_z, &p->accel_zero, false, old.timestamp);
}

static void status_event(ChiakiEvent *event, void *user)
{
    Player *p = user;
    switch(event->type) {
    case CHIAKI_EVENT_RUMBLE:
    case CHIAKI_EVENT_LED_COLOR:
    case CHIAKI_EVENT_TRIGGER_EFFECTS:
    case CHIAKI_EVENT_TRIGGER_INTENSITY:
    case CHIAKI_EVENT_PLAYER_INDEX:
    case CHIAKI_EVENT_HAPTIC_INTENSITY:
    case CHIAKI_EVENT_MOTION_RESET:
        AcquireSRWLockExclusive(&p->pad_lock);
        if(event->type == CHIAKI_EVENT_HAPTIC_INTENSITY) {
            p->rumble_strength = event->intensity;
            if(p->pad) {
                if(p->rumble_strength == Off) {
                    clear_fallback(p);
                    console_rumble(p, 0, 0);
                    if(p->haptics) {
                        SDL_AudioStreamClear(p->haptics_converter);
                        SDL_ClearQueuedAudio(p->haptics);
                    }
                }
                set_triggers(p, p->has_trigger && p->trigger_strength != Off ? &p->last_trigger : NULL);
            }
        }
        if(event->type == CHIAKI_EVENT_TRIGGER_INTENSITY) {
            p->trigger_strength = event->intensity;
            set_triggers(p, p->has_trigger && p->trigger_strength != Off ? &p->last_trigger : NULL);
        }
        if(event->type == CHIAKI_EVENT_TRIGGER_EFFECTS) {
            p->last_trigger = event->trigger_effects;
            p->has_trigger = true;
            if(p->trigger_strength != Off) set_triggers(p, &p->last_trigger);
        }
        if(event->type == CHIAKI_EVENT_LED_COLOR) {
            memcpy(p->led, event->led_state, sizeof(p->led));
            p->has_led = true;
        }
        if(event->type == CHIAKI_EVENT_PLAYER_INDEX) {
            p->player_index = event->player_index;
            p->has_index = true;
        }
        if(event->type == CHIAKI_EVENT_MOTION_RESET && p->pad) reset_motion(p);
        if(p->pad) {
            if(event->type == CHIAKI_EVENT_RUMBLE) {
                if(p->rumble_strength != Off) console_rumble(p, event->rumble.left, event->rumble.right);
            } else if(event->type == CHIAKI_EVENT_LED_COLOR)
                SDL_GameControllerSetLED(p->pad, event->led_state[0], event->led_state[1], event->led_state[2]);
            else if(event->type == CHIAKI_EVENT_PLAYER_INDEX)
                SDL_GameControllerSetPlayerIndex(p->pad, event->player_index);
        }
        ReleaseSRWLockExclusive(&p->pad_lock);
        break;
    case CHIAKI_EVENT_VIDEO_FEC_FAILURE:
        if(!event->video_fec_failure.idr_request_sent) {
            ChiakiErrorCode err = chiaki_session_request_idr(&p->session);
            if(err == CHIAKI_ERR_SUCCESS && p->session.stream_connection.video_receiver)
                chiaki_video_receiver_set_waiting_for_idr(p->session.stream_connection.video_receiver, true);
            else if(err != CHIAKI_ERR_SUCCESS)
                CHIAKI_LOGW(&p->log, "IDR retry failed: %s", chiaki_error_string(err));
        }
        break;
    case CHIAKI_EVENT_HOLEPUNCH: p->status(event->data_holepunch.finished ? 13 : 12, NULL); break;
    case CHIAKI_EVENT_CONNECTED: p->status(1, NULL); break;
    case CHIAKI_EVENT_LOGIN_PIN_REQUEST: p->status(2, event->login_pin_request.pin_incorrect ? "incorrect" : NULL); break;
    case CHIAKI_EVENT_QUIT: {
        ChiakiQuitReason reason = event->quit.reason;
        bool startup_failure = reason == CHIAKI_QUIT_REASON_SESSION_REQUEST_CONNECTION_REFUSED
                            || reason == CHIAKI_QUIT_REASON_SESSION_REQUEST_UNKNOWN;
        int kind = reason == CHIAKI_QUIT_REASON_SESSION_REQUEST_RP_IN_USE ? 10 : startup_failure ? 5 : chiaki_quit_reason_is_error(reason) ? 3 : 14;
        const char *category = chiaki_quit_reason_string(reason);
        const char *extra = event->quit.reason_str;
        char *message = kind != 14 && extra && *extra ? av_asprintf("%s\n%s", category, extra) : NULL;
        p->status(kind, message ? message : category);
        av_free(message);
        break;
    }
    default: break;
    }
}

static void display_changed(void *user, bool restricted)
{
    Player *p = user;
    p->status(restricted ? 8 : 9, NULL);
}

static void frame_available(ChiakiFfmpegDecoder *decoder, void *user)
{
    // Drain the decoder on its delivery thread, retaining only the latest frame for WPF.
    Player *p = user;
    int32_t lost = 0;
    ChiakiFfmpegFrame next = chiaki_ffmpeg_decoder_pull_frame(decoder, &lost);
    if(!next.frame) return;
    AcquireSRWLockExclusive(&p->frame_lock);
    if(lost > 0) p->lost_frames += lost;
    bool notify = !p->pending;
    if(p->pending) p->replaced_frames++;
    p->pending_since = GetTickCount64();
    av_frame_free(&p->pending);
    p->pending = next.frame;
    p->pending_pts = next.pts;
    p->pending_duration = next.duration;
    InterlockedExchange(&p->has_frame, 1);
    ReleaseSRWLockExclusive(&p->frame_lock);
    if(notify && p->status) p->status(11, NULL);
}

API double wpf_bitrate(Player *p) { return p->session.stream_connection.measured_bitrate; }

API double wpf_interval_loss(Player *p)
{
    return 100.0 * chiaki_packet_stats_last_interval_loss(&p->session.stream_connection.packet_stats);
}

API double wpf_statistics(Player *p, uint64_t *lost_frames, uint64_t *replaced, int *pending, uint64_t *age_ms)
{
    uint64_t received, lost;
    chiaki_packet_stats_get(&p->session.stream_connection.packet_stats, false, &received, &lost);
    AcquireSRWLockShared(&p->frame_lock);
    *lost_frames = p->lost_frames;
    *replaced = p->replaced_frames;
    *pending = p->pending != NULL;
    *age_ms = p->pending ? GetTickCount64() - p->pending_since : 0;
    ReleaseSRWLockShared(&p->frame_lock);
    return received + lost ? 100.0 * lost / (received + lost) : 0.0;
}

static bool codec_has_device(enum AVCodecID id, enum AVHWDeviceType type)
{
    const AVCodec *codec = avcodec_find_decoder(id);
    if(!codec) return false;
    const AVCodecHWConfig *config;
    for(int i = 0; (config = avcodec_get_hw_config(codec, i)); ++i)
        if(config->device_type == type && (config->methods & AV_CODEC_HW_CONFIG_METHOD_HW_DEVICE_CTX)) return true;
    return false;
}

API void wpf_decoders(void (*found)(const char *name))
{
    enum AVHWDeviceType type = AV_HWDEVICE_TYPE_NONE;
    while((type = av_hwdevice_iterate_types(type)) != AV_HWDEVICE_TYPE_NONE) {
        if(type != AV_HWDEVICE_TYPE_D3D11VA && type != AV_HWDEVICE_TYPE_DXVA2 &&
           type != AV_HWDEVICE_TYPE_CUDA && type != AV_HWDEVICE_TYPE_VULKAN) continue;
        if(!codec_has_device(AV_CODEC_ID_HEVC, type) || !codec_has_device(AV_CODEC_ID_H264, type)) continue;
        AVBufferRef *device = NULL;
        int err = av_hwdevice_ctx_create(&device, type, NULL, NULL, 0);
        av_buffer_unref(&device);
        if(err >= 0) found(av_hwdevice_get_type_name(type));
    }
}

API void wpf_audio_devices(int capture, void (*found)(const char *name))
{
    SDL_SetMainReady();
    if(SDL_InitSubSystem(SDL_INIT_AUDIO) < 0) return;
    int count = SDL_GetNumAudioDevices(capture);
    for(int i = 0; i < count; ++i) {
        const char *name = SDL_GetAudioDeviceName(i, capture);
        if(name && *name) found(name);
    }
    SDL_QuitSubSystem(SDL_INIT_AUDIO);
}

// Caller owns the ring lock.
static void ring_push(AudioRing *q, const Uint8 *src, size_t n)
{
    if(n > q->capacity) { src += n - q->capacity; n = q->capacity; }
    size_t tail = (q->head + q->used) % q->capacity;
    size_t first = SDL_min(n, q->capacity - tail);
    memcpy(q->data + tail, src, first);
    memcpy(q->data, src + first, n - first);
    if(q->used + n > q->capacity) q->head = (tail + n) % q->capacity;
    q->used = SDL_min(q->used + n, q->capacity);
    q->end_sample = SDL_GetTicks64() * 48;
}

// The consumer holds q->lock while removing whole PCM sample frames.
static void ring_take(AudioRing *q, Uint8 *out, size_t n)
{
    size_t first = SDL_min(n, q->capacity - q->head);
    memcpy(out, q->data + q->head, first);
    memcpy(out + first, q->data, n - first);
    q->head = (q->head + n) % q->capacity;
    q->used -= n;
}

static bool start_audio_worker(AudioRing *q, size_t capacity, SDL_ThreadFunction fn, Player *p, const char *name)
{
    if(q->thread) return true;
    q->data = SDL_malloc(capacity);
    if(!q->data) return false;
    q->capacity = capacity;
    q->stopping = false;
    q->head = q->used = 0;
    q->thread = SDL_CreateThread(fn, name, p);
    if(!q->thread) { SDL_free(q->data); q->data = NULL; }
    return q->thread != NULL;
}

static void stop_audio_worker(AudioRing *q)
{
    if(!q->thread) return;
    AcquireSRWLockExclusive(&q->lock);
    q->stopping = true;
    WakeConditionVariable(&q->changed);
    ReleaseSRWLockExclusive(&q->lock);
    SDL_WaitThread(q->thread, NULL);
    q->thread = NULL;
    SDL_free(q->data);
    q->data = NULL;
}

// Opus PLC accepts whole codec intervals. Keep unused samples for the next SDL callback.
static void conceal_audio(Player *p, int16_t *out, size_t frames)
{
    int block = p->playback_rate / 100;
    while(frames > 0) {
        if(!p->plc_available) {
            if(!p->plc_ready || opus_decode(p->plc_decoder, NULL, 0, p->plc_pcm, block, 0) != block) {
                memset(out, 0, frames * p->channels * sizeof(*out));
                return;
            }
            p->plc_available = block;
        }
        size_t take = SDL_min(frames, (size_t)p->plc_available);
        memcpy(out, p->plc_pcm + (block - p->plc_available) * p->channels,
               take * p->channels * sizeof(*out));
        out += take * p->channels;
        p->plc_available -= (int)take;
        frames -= take;
    }
}

static void smooth_resume(Player *p, int16_t *pcm, size_t frames)
{
    int ramp = (int)SDL_min(frames, (size_t)p->playback_rate / 400);
    for(int i = 0; i < ramp; ++i)
        for(int ch = 0; ch < p->channels; ++ch) {
            int index = i * p->channels + ch;
            pcm[index] = (int16_t)((pcm[index] * (i + 1) + p->last_output[ch] * (ramp - i - 1)) / ramp);
        }
}

static void SDLCALL play_audio(void *user, Uint8 *pcm, int length)
{
    Player *p = user;
    AudioRing *q = &p->playback;
    size_t frame_bytes = p->channels * sizeof(int16_t);
    AcquireSRWLockExclusive(&q->lock);
    size_t n = SDL_min(q->used, (size_t)length);
    n -= n % frame_bytes;
    ring_take(q, pcm, n);
    int16_t *output = (int16_t *)pcm;
    if(n && p->smooth_resume) {
        smooth_resume(p, output, n / frame_bytes);
        p->smooth_resume = false;
    }
    if(n < (size_t)length) {
        size_t missing = (size_t)length - n;
        conceal_audio(p, (int16_t *)(pcm + n), missing / frame_bytes);
        if(p->plc_ready)
            p->late_bytes = SDL_min(q->capacity, p->late_bytes + missing);
        p->smooth_resume = true;
    }
    if((size_t)length >= frame_bytes)
        memcpy(p->last_output, pcm + length - frame_bytes, frame_bytes);
    ReleaseSRWLockExclusive(&q->lock);
    int volume = InterlockedCompareExchange(&p->volume, 0, 0);
    if(volume < SDL_MIX_MAXVOLUME)
        for(size_t i = 0; i < (size_t)length / sizeof(*output); ++i)
            output[i] = (int16_t)(output[i] * volume / SDL_MIX_MAXVOLUME);
    if(p->playback_rate == 48000)
        speech_reference(p->speech, (const int16_t *)pcm, length / frame_bytes,
                         p->channels, SDL_GetTicks64() * 48 + p->playback_period);
}

static void close_playback(Player *p)
{
    if(p->device) SDL_CloseAudioDevice(p->device);
    p->device = 0;
    SDL_free(p->plc_decoder);
    p->plc_decoder = NULL;
    p->plc_ready = p->smooth_resume = false;
    p->plc_available = 0;
    p->late_bytes = 0;
    memset(p->last_output, 0, sizeof(p->last_output));
    SDL_free(p->playback.data);
    p->playback.data = NULL;
    p->playback.head = p->playback.used = 0;
}

static void audio_format(uint32_t channels, uint32_t rate, void *user)
{
    Player *p = user;
    close_playback(p);
    SDL_AudioSpec spec = {
        .freq = (int)rate, .format = AUDIO_S16SYS, .channels = channels,
        .samples = 512, .callback = play_audio, .userdata = p
    };
    p->channels = channels;
    p->playback_rate = rate;
    p->status(7, NULL);
    const char *name = p->output_name[0] ? p->output_name : NULL;
    SDL_AudioSpec obtained;
    p->device = SDL_OpenAudioDevice(name, 0, &spec, &obtained, SDL_AUDIO_ALLOW_SAMPLES_CHANGE);
    if(!p->device && name) {
        p->device = SDL_OpenAudioDevice(NULL, 0, &spec, &obtained, SDL_AUDIO_ALLOW_SAMPLES_CHANGE);
        if(p->device) p->status(6, name);
    }
    if(!p->device) {
        p->status(4, SDL_GetError());
        return;
    }

    // Settings use bytes of 48 kHz stereo S16. Leave room for a device period
    // and an incoming 10 ms packet when their boundaries do not coincide.
    size_t frames = (uint64_t)p->buffer_bytes * rate / (48000 * 4);
    frames = SDL_max(frames, obtained.samples + rate / 100);
    p->playback_period = obtained.samples;
    p->playback.capacity = frames * channels * sizeof(int16_t);
    p->playback.data = SDL_malloc(p->playback.capacity);
    // A private snapshot lets playback extrapolate without advancing the network decoder.
    p->plc_state_bytes = opus_decoder_get_size(channels);
    p->plc_decoder = SDL_malloc(p->plc_state_bytes);
    if(!p->playback.data || !p->plc_decoder) {
        close_playback(p);
        p->status(4, "Could not allocate playback buffer");
        return;
    }
    SDL_PauseAudioDevice(p->device, 0);
}

static int SDLCALL capture_worker(void *user)
{
    Player *p = user;
    AudioRing *q = &p->capture;
    int16_t frame[480 * 2];
    AcquireSRWLockExclusive(&q->lock);
    while(!q->stopping) {
        if(q->used < sizeof(frame)) { SleepConditionVariableSRW(&q->changed, &q->lock, INFINITE, 0); continue; }
        size_t delay = q->used / 4;
        uint64_t first = q->end_sample >= delay ? q->end_sample - delay : 0;
        ring_take(q, (Uint8 *)frame, sizeof(frame));
        ReleaseSRWLockExclusive(&q->lock);
        speech_capture(p->speech, frame, first);
        ChiakiStreamConnection *connection = &p->session.stream_connection;
        chiaki_mutex_lock(&connection->feedback_sender_mutex);
        if(connection->feedback_sender_active) chiaki_opus_encoder_frame(frame, &p->encoder);
        chiaki_mutex_unlock(&connection->feedback_sender_mutex);
        AcquireSRWLockExclusive(&q->lock);
    }
    ReleaseSRWLockExclusive(&q->lock);
    return 0;
}

static void capture_audio(void *user, Uint8 *pcm, int length)
{
    Player *p = user;
    if(length <= 0) return;
    AcquireSRWLockExclusive(&p->capture.lock);
    ring_push(&p->capture, pcm, (size_t)length);
    WakeConditionVariable(&p->capture.changed);
    ReleaseSRWLockExclusive(&p->capture.lock);
}

API int wpf_microphone(Player *p, int enable, const char *name)
{
    if(!enable && !p->microphone) return CHIAKI_ERR_SUCCESS;
    if(!p->microphone) {
        SDL_AudioSpec spec = {.freq = 48000, .format = AUDIO_S16SYS, .channels = 2,
                              .samples = (Uint16)(p->buffer_bytes / (2 * sizeof(int16_t))), .callback = capture_audio, .userdata = p};
        p->microphone = SDL_OpenAudioDevice(*name ? name : NULL, 1, &spec, NULL, 0);
        if(!p->microphone && *name) p->microphone = SDL_OpenAudioDevice(NULL, 1, &spec, NULL, 0);
        if(!p->microphone) { p->status(4, SDL_GetError()); return CHIAKI_ERR_UNINITIALIZED; }
    }
    if(!p->encoder.opus_encoder) {
        ChiakiAudioHeader header;
        chiaki_audio_header_set(&header, 2, 16, 48000, 480);
        chiaki_opus_encoder_header(&header, &p->encoder, &p->session);
        if(!p->encoder.opus_encoder) return CHIAKI_ERR_UNINITIALIZED;
    }
    if(!p->mic_connected) {
        int err = chiaki_session_connect_microphone(&p->session);
        if(err) return err;
        p->mic_connected = true;
    }
    if(!enable) {
        SDL_PauseAudioDevice(p->microphone, 1);
        stop_audio_worker(&p->capture);
        speech_reset(p->speech);
    }
    if(enable && !start_audio_worker(&p->capture, 8u * p->buffer_bytes, capture_worker, p, "Microphone"))
        return CHIAKI_ERR_MEMORY;
    int err = chiaki_session_toggle_microphone(&p->session, enable != 0);
    if(!err && enable) SDL_PauseAudioDevice(p->microphone, 0);
    if(!err || !enable) {
        AcquireSRWLockExclusive(&p->pad_lock);
        p->mic_enabled = enable != 0;
        set_mute_light(p, !p->mic_enabled);
        ReleaseSRWLockExclusive(&p->pad_lock);
    }
    return err;
}

API void wpf_set_volume(Player *p, int volume)
{
    InterlockedExchange(&p->volume, SDL_clamp(volume, 0, SDL_MIX_MAXVOLUME));
}

static void audio_frame(int16_t *buf, size_t samples, void *user)
{
    Player *p = user;
    if(!p->device) return;
    AudioRing *q = &p->playback;
    size_t frame_bytes = p->channels * sizeof(int16_t);
    size_t bytes = samples * frame_bytes;
    size_t reserve = (p->playback_period + samples) * frame_bytes;
    AcquireSRWLockExclusive(&q->lock);
    // Retire audio already represented by PLC only when a burst has replenished the queue.
    if(p->late_bytes && q->used + bytes > reserve) {
        size_t skip = SDL_min(p->late_bytes, SDL_min(q->used, q->used + bytes - reserve));
        q->head = (q->head + skip) % q->capacity;
        q->used -= skip;
        p->late_bytes -= skip;
        if(skip) p->smooth_resume = true;
    }
    if(q->used + bytes > q->capacity) p->smooth_resume = true;
    ring_push(q, (Uint8 *)buf, bytes);
    memcpy(p->plc_decoder, p->audio.opus_decoder, p->plc_state_bytes);
    p->plc_available = 0;
    p->plc_ready = true;
    ReleaseSRWLockExclusive(&q->lock);
}

API int wpf_stream_open(const char *host, int ps5, const uint8_t *reg, const uint8_t *key,
                        int resolution, int fps, int bitrate, int codec, int volume, int buffer_bytes, int disabled, const char *output_name, const char *decoder, int request_idr, float loss, AVBufferRef *decode_device,
                        int speech, int noise_db, int echo_db, ChiakiHolepunchSession remote, const uint8_t *account, StatusCallback status, ChiakiLogCb log_cb, int log_mask, Player **handle)
{
    *handle = NULL;
    size_t name_size = strlen(output_name) + 1;
    Player *p = calloc(1, sizeof(*p) + name_size);
    if(!p) {
        if(remote) chiaki_holepunch_session_fini(remote);
        return CHIAKI_ERR_MEMORY;
    }
    InitializeSRWLock(&p->frame_lock);
    InitializeSRWLock(&p->pad_lock);
    p->rumble_strength = p->trigger_strength = Strong;
    p->finger_ids[0] = p->finger_ids[1] = -1;
    p->pointer[0].id = p->pointer[1].id = -1;
    memcpy(p->output_name, output_name, name_size);
    p->status = status;
    chiaki_log_init(&p->log, log_mask, log_cb, NULL);
    if(speech) {
        p->speech = speech_new(-SDL_clamp(noise_db, 0, 60), -SDL_clamp(echo_db, 0, 60));
        if(!p->speech) status(4, "SpeexDSP initialization failed");
    }
    p->buffer_bytes = buffer_bytes >= 1920 && buffer_bytes <= 19200 ? buffer_bytes : 9600;
    wpf_set_volume(p, volume);
    ChiakiConnectInfo info = {.ps5 = ps5 != 0, .host = host, .video_profile_auto_downgrade = true, .enable_dualsense = true,
        .audio_video_disabled = (ChiakiDisableAudioVideo)(disabled & 3), .enable_idr_on_fec_failure = request_idr != 0, .packet_loss_max = loss};
    info.holepunch_session = remote;
    memcpy(info.psn_account_id, account, sizeof(info.psn_account_id));
    memcpy(info.regist_key, reg, sizeof(info.regist_key));
    memcpy(info.morning, key, sizeof(info.morning));
    chiaki_connect_video_profile_preset(&info.video_profile, resolution, fps);
    info.video_profile.codec = codec;
    if(bitrate > 0) info.video_profile.bitrate = bitrate;

    int err = chiaki_session_init(&p->session, &info, &p->log);
    if(err) goto free_player;
    const char *hardware = strcmp(decoder, "auto") == 0 ? "d3d11va" : decoder;
    if(!*hardware || strcmp(hardware, "none") == 0) hardware = NULL;
    err = chiaki_ffmpeg_decoder_init(&p->video, &p->log, codec, fps, hardware, decode_device, frame_available, p);
    if(err && hardware)
        err = chiaki_ffmpeg_decoder_init(&p->video, &p->log, codec, fps, NULL, NULL, frame_available, p);
    if(err) goto free_session;
    SDL_SetMainReady();
    SDL_SetHint(SDL_HINT_JOYSTICK_HIDAPI_PS5_RUMBLE, "1");
    SDL_SetHint(SDL_HINT_JOYSTICK_ALLOW_BACKGROUND_EVENTS, "1");
    if(SDL_InitSubSystem(SDL_INIT_AUDIO | SDL_INIT_GAMECONTROLLER) < 0) {
        err = CHIAKI_ERR_UNINITIALIZED;
        goto free_video;
    }
    chiaki_opus_encoder_init(&p->encoder, &p->log);
    chiaki_opus_decoder_init(&p->audio, &p->log);
    chiaki_opus_decoder_set_cb(&p->audio, audio_format, audio_frame, p);
    ChiakiAudioSink sink;
    chiaki_opus_decoder_get_sink(&p->audio, &sink);
    chiaki_session_set_audio_sink(&p->session, &sink);
    ChiakiAudioSink haptic_sink = {.user = p, .frame_cb = haptic_frame};
    chiaki_session_set_haptics_sink(&p->session, &haptic_sink);
    chiaki_session_set_video_sample_cb(&p->session, chiaki_ffmpeg_decoder_video_sample_cb, &p->video);
    ChiakiCtrlDisplaySink display = {.user = p, .cantdisplay_cb = display_changed};
    chiaki_session_ctrl_set_display_sink(&p->session, &display);
    chiaki_session_set_event_cb(&p->session, status_event, p);
    err = chiaki_session_start(&p->session);
    if(!err) { *handle = p; return 0; }
    chiaki_opus_decoder_fini(&p->audio);
    SDL_QuitSubSystem(SDL_INIT_AUDIO | SDL_INIT_GAMECONTROLLER);
free_video:
    chiaki_ffmpeg_decoder_fini(&p->video);
free_session:
    chiaki_session_fini(&p->session);
free_player:
    speech_free(p->speech);
    free(p);
    return err;
}

AVFrame *wpf_take_video_frame(void *player, double *pts, double *duration)
{
    Player *p = player;
    AcquireSRWLockExclusive(&p->frame_lock);
    AVFrame *frame = p->pending;
    if(pts) *pts = p->pending_pts;
    if(duration) *duration = p->pending_duration;
    p->pending = NULL;
    InterlockedExchange(&p->has_frame, 0);
    ReleaseSRWLockExclusive(&p->frame_lock);
    return frame;
}

// Called only on the WPF dispatcher. A size mismatch returns dimensions for bitmap allocation.
API int wpf_frame(Player *p, uint8_t *dest, int width, int height, int stride, int *actual_w, int *actual_h)
{
    if(!InterlockedCompareExchange(&p->has_frame, 0, 0)) return 0;
    AcquireSRWLockExclusive(&p->frame_lock);
    AVFrame *frame = p->pending;
    *actual_w = frame->width;
    *actual_h = frame->height;
    if(!dest || width != frame->width || height != frame->height || stride < width * 4) {
        ReleaseSRWLockExclusive(&p->frame_lock);
        return 2;
    }
    p->pending = NULL;
    InterlockedExchange(&p->has_frame, 0);
    ReleaseSRWLockExclusive(&p->frame_lock);
    if(frame->hw_frames_ctx) {
        AVFrame *software = av_frame_alloc();
        if(!software || av_hwframe_transfer_data(software, frame, 0) < 0) {
            av_frame_free(&software);
            av_frame_free(&frame);
            return 0;
        }
        av_frame_free(&frame);
        frame = software;
    }
    p->scaler = sws_getCachedContext(p->scaler, width, height, frame->format, width, height,
            AV_PIX_FMT_BGRA, SWS_BILINEAR, NULL, NULL, NULL);
    uint8_t *planes[4] = {dest};
    int strides[4] = {stride};
    int lines = p->scaler ? sws_scale(p->scaler, (const uint8_t *const *)frame->data, frame->linesize, 0, height, planes, strides) : 0;
    av_frame_free(&frame);
    return lines == height ? 1 : 0;
}

API void wpf_pointer(Player *p, int slot, int down, float x, float y)
{
    if(slot < 0 || slot >= 2) return;
    ChiakiControllerTouch *touch = &p->pointer[slot];
    if(!down) { touch->id = -1; return; }
    if(touch->id < 0) {
        touch->id = p->next_touch_id;
        p->next_touch_id = (p->next_touch_id + 1) & 0x7f;
    }
    touch->x = SDL_clamp(x, 0, 1) * (p->session.connect_info.ps5 ? 1919 : 1920);
    touch->y = SDL_clamp(y, 0, 1) * (p->session.connect_info.ps5 ? 1079 : 942);
}

API void wpf_pad_options(Player *p, float haptic_gain, float rumble_gain)
{
    AcquireSRWLockExclusive(&p->pad_lock);
    p->haptic_gain = haptic_gain;
    p->rumble_gain = rumble_gain;
    if(rumble_gain <= 0) clear_fallback(p);
    ReleaseSRWLockExclusive(&p->pad_lock);
}

// Focus 1 sends gameplay, 3 allows background gameplay.
API uint32_t wpf_input(Player *p, int touchpad_pressed, int focus)
{
    ChiakiControllerState state;
    chiaki_controller_state_set_idle(&state);
    bool active = focus == 1 || focus == 3;
    uint32_t actions = 0;
    if(focus == 1 && touchpad_pressed)
        state.buttons |= CHIAKI_CONTROLLER_BUTTON_TOUCHPAD;
    SDL_PumpEvents();
    AcquireSRWLockExclusive(&p->pad_lock);
    SDL_Event event;
    while(SDL_PeepEvents(&event, 1, SDL_GETEVENT, SDL_FIRSTEVENT, SDL_LASTEVENT) > 0) {
        if(event.type == SDL_AUDIODEVICEADDED || event.type == SDL_AUDIODEVICEREMOVED)
            haptics_audio_event(p, &event.adevice);
        else if(event.type == SDL_CONTROLLERSENSORUPDATE && p->pad &&
                event.csensor.which == SDL_JoystickInstanceID(SDL_GameControllerGetJoystick(p->pad)))
            sensor_sample(p, &event.csensor);
        else if(event.type == SDL_DROPFILE || event.type == SDL_DROPTEXT)
            SDL_free(event.drop.file);
    }
    if(p->pad && !SDL_GameControllerGetAttached(p->pad)) {
        close_pad(p);
        p->next_pad_scan = 0;
        p->finger_ids[0] = p->finger_ids[1] = -1;
    }
    Uint64 now = SDL_GetTicks64();
    if(!is_dualsense(p->pad) && now >= p->next_pad_scan) {
        p->next_pad_scan = now + 500;
        int selected = -1;
        for(int i = 0; i < SDL_NumJoysticks(); ++i) {
            if(!SDL_IsGameController(i)) continue;
            if(sony_dualsense(SDL_JoystickGetDeviceVendor(i), SDL_JoystickGetDeviceProduct(i))) { selected = i; break; }
            if(!p->pad && selected < 0) selected = i;
        }
        if(selected >= 0) {
            SDL_GameController *next = SDL_GameControllerOpen(selected);
            if(next) {
                close_pad(p);
                p->pad = next;
                p->previous_mic = false;
                p->finger_ids[0] = p->finger_ids[1] = -1;
                set_mute_light(p, !p->mic_enabled);
                if(p->has_trigger && p->trigger_strength != Off) set_triggers(p, &p->last_trigger);
                if(p->has_led) SDL_GameControllerSetLED(p->pad, p->led[0], p->led[1], p->led[2]);
                if(p->has_index) SDL_GameControllerSetPlayerIndex(p->pad, p->player_index);
                p->haptics_retry = 0;
                p->next_haptics_scan = now + 1000;
                chiaki_orientation_tracker_init(&p->motion);
                chiaki_accel_new_zero_set_inactive(&p->accel_zero, false);
                chiaki_accel_new_zero_set_inactive(&p->real_accel, true);
                if(SDL_GameControllerHasSensor(p->pad, SDL_SENSOR_GYRO))
                    SDL_GameControllerSetSensorEnabled(p->pad, SDL_SENSOR_GYRO, SDL_TRUE);
                if(SDL_GameControllerHasSensor(p->pad, SDL_SENSOR_ACCEL))
                    SDL_GameControllerSetSensorEnabled(p->pad, SDL_SENSOR_ACCEL, SDL_TRUE);
            }
        }
    }
    retry_haptics(p, now);
    flush_fallback(p, now);
    if(p->pad) {
        static const SDL_GameControllerButton map[] = {
            SDL_CONTROLLER_BUTTON_A, SDL_CONTROLLER_BUTTON_B, SDL_CONTROLLER_BUTTON_X, SDL_CONTROLLER_BUTTON_Y,
            SDL_CONTROLLER_BUTTON_DPAD_LEFT, SDL_CONTROLLER_BUTTON_DPAD_RIGHT, SDL_CONTROLLER_BUTTON_DPAD_UP, SDL_CONTROLLER_BUTTON_DPAD_DOWN,
            SDL_CONTROLLER_BUTTON_LEFTSHOULDER, SDL_CONTROLLER_BUTTON_RIGHTSHOULDER, SDL_CONTROLLER_BUTTON_LEFTSTICK, SDL_CONTROLLER_BUTTON_RIGHTSTICK,
            SDL_CONTROLLER_BUTTON_START, SDL_CONTROLLER_BUTTON_BACK, SDL_CONTROLLER_BUTTON_TOUCHPAD, SDL_CONTROLLER_BUTTON_GUIDE
        };
        uint32_t buttons = 0;
        for(unsigned i = 0; i < sizeof(map) / sizeof(map[0]); ++i)
            if(SDL_GameControllerGetButton(p->pad, map[i])) buttons |= 1u << i;
        bool mic = is_dualsense(p->pad) && SDL_GameControllerGetButton(p->pad, SDL_CONTROLLER_BUTTON_MISC1);
        if(focus == 1 && mic && !p->previous_mic) actions |= (1u << 16);
        p->previous_mic = mic;
        if(active) state.buttons |= buttons;
    }
    if(active && p->pad) {
        state.left_x = SDL_GameControllerGetAxis(p->pad, SDL_CONTROLLER_AXIS_LEFTX);
        state.left_y = SDL_GameControllerGetAxis(p->pad, SDL_CONTROLLER_AXIS_LEFTY);
        state.right_x = SDL_GameControllerGetAxis(p->pad, SDL_CONTROLLER_AXIS_RIGHTX);
        state.right_y = SDL_GameControllerGetAxis(p->pad, SDL_CONTROLLER_AXIS_RIGHTY);
        state.l2_state = SDL_GameControllerGetAxis(p->pad, SDL_CONTROLLER_AXIS_TRIGGERLEFT) >> 7;
        state.r2_state = SDL_GameControllerGetAxis(p->pad, SDL_CONTROLLER_AXIS_TRIGGERRIGHT) >> 7;
    }
    if(active && p->pad) {
        int fingers = SDL_GameControllerGetNumTouchpadFingers(p->pad, 0);
        for(int i = 0; i < 2; ++i) {
            Uint8 down = 0;
            float x, y, pressure;
            if(i < fingers && SDL_GameControllerGetTouchpadFinger(p->pad, 0, i, &down, &x, &y, &pressure) == 0 && down) {
                if(p->finger_ids[i] < 0) {
                    p->finger_ids[i] = p->next_touch_id;
                    p->next_touch_id = (p->next_touch_id + 1) & 0x7f;
                }
                state.touches[i].id = p->finger_ids[i];
                state.touches[i].x = SDL_clamp(x, 0, 1) * (p->session.connect_info.ps5 ? 1919 : 1920);
                state.touches[i].y = SDL_clamp(y, 0, 1) * (p->session.connect_info.ps5 ? 1079 : 942);
            } else p->finger_ids[i] = -1;
        }
        if(p->motion.sample_index) chiaki_orientation_tracker_apply_to_controller_state(&p->motion, &state);
    } else p->finger_ids[0] = p->finger_ids[1] = -1;
    ReleaseSRWLockExclusive(&p->pad_lock);
    for(int i = 0; i < 2; ++i) {
        if(!active) p->pointer[i].id = -1;
        else if(p->pointer[i].id >= 0) state.touches[i] = p->pointer[i];
    }
    chiaki_session_set_controller_state(&p->session, &state);
    return actions;
}
API int wpf_login(Player *p, const char *pin) { return chiaki_session_set_login_pin(&p->session, (const uint8_t *)pin, strlen(pin)); }
API int wpf_sleep(Player *p) { return chiaki_session_goto_bed(&p->session); }
API int wpf_home(Player *p) { return chiaki_session_go_home(&p->session); }
API void wpf_stream_close(Player *p)
{
    if(p->microphone) SDL_CloseAudioDevice(p->microphone);
    stop_audio_worker(&p->capture);
    chiaki_session_stop(&p->session);
    chiaki_session_join(&p->session);
    close_playback(p);
    chiaki_opus_encoder_fini(&p->encoder);
    chiaki_session_fini(&p->session);
    chiaki_ffmpeg_decoder_fini(&p->video);
    chiaki_opus_decoder_fini(&p->audio);
    close_pad(p);
    SDL_QuitSubSystem(SDL_INIT_AUDIO | SDL_INIT_GAMECONTROLLER);
    sws_freeContext(p->scaler);
    av_frame_free(&p->pending);
    speech_free(p->speech);
    free(p);
}
