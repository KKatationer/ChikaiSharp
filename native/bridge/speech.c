// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL
#include "speech.h"
#include <windows.h>
#include <speex/speex_echo.h>
#include <speex/speex_preprocess.h>
#include <stdlib.h>

enum { FRAME = 480, HISTORY = 48000 };
struct SpeechProcessor {
    SpeexEchoState *echo;
    SpeexPreprocessState *filter;
    SRWLOCK lock;
    uint64_t begin, end;
    int16_t reference[HISTORY];
};

void speech_free(SpeechProcessor *s)
{
    if(!s) return;
    if(s->filter) speex_preprocess_state_destroy(s->filter);
    if(s->echo) speex_echo_state_destroy(s->echo);
    free(s);
}

SpeechProcessor *speech_new(int noise_db, int echo_db)
{
    SpeechProcessor *s = calloc(1, sizeof(*s));
    if(!s) return NULL;
    int rate = 48000;
    s->echo = speex_echo_state_init(FRAME, 10 * FRAME);
    s->filter = speex_preprocess_state_init(FRAME, rate);
    if(!s->echo || !s->filter) { speech_free(s); return NULL; }
    InitializeSRWLock(&s->lock);
    speex_echo_ctl(s->echo, SPEEX_ECHO_SET_SAMPLING_RATE, &rate);
    speex_preprocess_ctl(s->filter, SPEEX_PREPROCESS_SET_ECHO_STATE, s->echo);
    speex_preprocess_ctl(s->filter, SPEEX_PREPROCESS_SET_NOISE_SUPPRESS, &noise_db);
    speex_preprocess_ctl(s->filter, SPEEX_PREPROCESS_SET_ECHO_SUPPRESS, &echo_db);
    return s;
}

// Positions are 48 kHz sample times on the same clock as the capture callback.
void speech_reference(SpeechProcessor *s, const int16_t *pcm, size_t frames, int channels, uint64_t first)
{
    if(!s || channels < 1) return;
    AcquireSRWLockExclusive(&s->lock);
    if(first < s->begin || first > s->end + FRAME) s->begin = first;
    for(uint64_t i = s->end; i < first && i >= s->begin; ++i)
        s->reference[i % HISTORY] = 0;
    for(size_t i = 0; i < frames; ++i) {
        int sum = 0;
        for(int j = 0; j < channels; ++j) sum += *pcm++;
        s->reference[(first + i) % HISTORY] = sum / channels;
    }
    s->end = first + frames;
    if(s->end - s->begin > HISTORY) s->begin = s->end - HISTORY;
    ReleaseSRWLockExclusive(&s->lock);
}

void speech_reset(SpeechProcessor *s)
{
    if(!s) return;
    speex_echo_state_reset(s->echo);
    AcquireSRWLockExclusive(&s->lock);
    s->begin = s->end = 0;
    ReleaseSRWLockExclusive(&s->lock);
}

void speech_capture(SpeechProcessor *s, int16_t stereo[960], uint64_t first)
{
    if(!s) return;
    int16_t mic[FRAME], reference[FRAME], output[FRAME];
    AcquireSRWLockShared(&s->lock);
    for(int i = 0; i < FRAME; ++i) {
        mic[i] = (stereo[i*2] + stereo[i*2+1]) / 2;
        uint64_t t = first + i;
        reference[i] = t >= s->begin && t < s->end ? s->reference[t % HISTORY] : 0;
    }
    ReleaseSRWLockShared(&s->lock);
    speex_echo_cancellation(s->echo, mic, reference, output);
    speex_preprocess_run(s->filter, output);
    for(int i = 0; i < FRAME; ++i) stereo[i*2] = stereo[i*2+1] = output[i];
}
