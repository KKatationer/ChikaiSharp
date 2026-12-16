// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL
#pragma once

#include <curl/curl.h>

#ifdef _WIN32
#define CHIAKI_CURL_ROOT_OPTIONS CURLSSLOPT_NATIVE_CA
#else
#define CHIAKI_CURL_ROOT_OPTIONS 0L
#endif

static inline CURL *chiaki_curl_init(void)
{
    CURL *curl = curl_easy_init();
#ifdef _WIN32
    // The portable Windows runtime uses the system roots for both TLS hops.
    if(curl && (curl_easy_setopt(curl, CURLOPT_SSL_OPTIONS, CHIAKI_CURL_ROOT_OPTIONS) != CURLE_OK ||
                curl_easy_setopt(curl, CURLOPT_PROXY_SSL_OPTIONS, CHIAKI_CURL_ROOT_OPTIONS) != CURLE_OK ||
                curl_easy_setopt(curl, CURLOPT_CAINFO, NULL) != CURLE_OK ||
                curl_easy_setopt(curl, CURLOPT_PROXY_CAINFO, NULL) != CURLE_OK))
    {
        curl_easy_cleanup(curl);
        return NULL;
    }
#endif
    return curl;
}
