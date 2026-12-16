// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL
#pragma once
#include <stdbool.h>
#include <stdint.h>
#include <stddef.h>

typedef struct SpeechProcessor SpeechProcessor;
SpeechProcessor *speech_new(int noise_db, int echo_db);
void speech_free(SpeechProcessor *speech);
void speech_reference(SpeechProcessor *speech, const int16_t *pcm, size_t frames, int channels, uint64_t first);
void speech_capture(SpeechProcessor *speech, int16_t stereo[960], uint64_t first);
void speech_reset(SpeechProcessor *speech);
