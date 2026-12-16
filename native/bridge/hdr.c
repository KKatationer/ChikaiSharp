// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL
#define COBJMACROS
#include <libplacebo/d3d11.h>
#include <libavutil/hwcontext_d3d11va.h>
#include <libplacebo/renderer.h>
#include <libplacebo/options.h>
#include <libplacebo/shaders/custom.h>
#include <libplacebo/utils/libav.h>
#include <math.h>
#include <libplacebo/utils/frame_queue.h>

#define API __declspec(dllexport)
typedef struct {
    HWND window;
    pl_d3d11 device;
    AVBufferRef *decode_device;
    uint64_t direct_frames, upload_frames;
    pl_swapchain chain;
    pl_renderer renderer;
    pl_options options;
    bool hdr, started;
    pl_queue queue;
    const struct pl_filter_config *mixer;
    double base_time, base_pts, last_pts, duration, queue_depth_average;
    int upscale_mode, target_prim, target_trc, target_peak, target_contrast;
    const struct pl_hook *hooks[3];
    pl_tex textures[4];
} HdrSurface;

extern AVFrame *wpf_take_video_frame(void *player, double *pts, double *duration);

API void wpf_hdr_free(HdrSurface *s)
{
    if(s->device) {
        pl_queue_destroy(&s->queue);
        for(int i = 0; i < 4; i++) pl_tex_destroy(s->device->gpu, &s->textures[i]);
        for(int i = 0; i < 3; ++i) pl_mpv_user_shader_destroy(&s->hooks[i]);
        pl_options_free(&s->options);
        pl_renderer_destroy(&s->renderer);
        pl_swapchain_destroy(&s->chain);
        pl_d3d11_destroy(&s->device);
    }
    av_buffer_unref(&s->decode_device);
    free(s);
}

API HdrSurface *wpf_hdr_new(HWND window, int hdr, int share_device)
{
    HdrSurface *s = calloc(1, sizeof(*s));
    if(!s) return NULL;
    s->window = window;
    s->hdr = hdr != 0;
    if(share_device && av_hwdevice_ctx_create(&s->decode_device, AV_HWDEVICE_TYPE_D3D11VA, NULL, NULL, 0) >= 0) {
        AVHWDeviceContext *context = (AVHWDeviceContext *)s->decode_device->data;
        AVD3D11VADeviceContext *d3d = context->hwctx;
        d3d->BindFlags |= D3D11_BIND_SHADER_RESOURCE;
        s->device = pl_d3d11_create(NULL, pl_d3d11_params(.device = d3d->device));
    }
    if(!s->device) {
        av_buffer_unref(&s->decode_device);
        s->device = pl_d3d11_create(NULL, NULL);
    }
    if(s->device) {
        s->chain = pl_d3d11_create_swapchain(s->device, pl_d3d11_swapchain_params(.window = window, .color_bits = 10));
        s->renderer = pl_renderer_create(NULL, s->device->gpu);
        s->options = pl_options_alloc(NULL);
    }
    if(!s->chain || !s->renderer || !s->options) { wpf_hdr_free(s); return NULL; }
    pl_options_reset(s->options, &pl_render_high_quality_params);
    if(s->hdr) pl_swapchain_colorspace_hint(s->chain, &pl_color_space_hdr10);
    return s;
}

static void apply_target(const HdrSurface *s, struct pl_color_space *color)
{
    if(s->target_prim) {
        color->primaries = s->target_prim;
        color->hdr.prim = *pl_raw_primaries_get(color->primaries);
    }
    if(s->target_trc) color->transfer = s->target_trc;
    if(s->target_peak) color->hdr.max_luma = s->target_peak;
    if(s->target_contrast == -1) color->hdr.min_luma = 1e-7f;
    if(s->target_contrast > 0) {
        float peak;
        pl_color_space_nominal_luma_ex(pl_nominal_luma_params(.color = color, .metadata = PL_HDR_METADATA_HDR10,
            .scaling = PL_HDR_NITS, .out_max = &peak));
        color->hdr.min_luma = peak / s->target_contrast;
    }
}

API int wpf_device_lost(HdrSurface *s)
{
    return FAILED(ID3D11Device_GetDeviceRemovedReason(s->device->device));
}

API int wpf_rebuild_swapchain(HdrSurface *s)
{
    if(wpf_device_lost(s)) return 0;
    pl_swapchain_destroy(&s->chain);
    s->chain = pl_d3d11_create_swapchain(s->device, pl_d3d11_swapchain_params(.window = s->window, .color_bits = 10));
    if(!s->chain) return 0;
    struct pl_color_space hint = s->hdr ? pl_color_space_hdr10 : pl_color_space_srgb;
    apply_target(s, &hint);
    pl_swapchain_colorspace_hint(s->chain, &hint);
    return 1;
}

API void wpf_display_target(HdrSurface *s, int prim, int trc, int peak, int contrast)
{
    s->target_prim = prim > 0 && prim < PL_COLOR_PRIM_COUNT ? prim : 0;
    s->target_trc = trc > 0 && trc < PL_COLOR_TRC_COUNT ? trc : 0;
    s->target_peak = peak;
    s->target_contrast = contrast;
    struct pl_color_space hint = s->hdr ? pl_color_space_hdr10 : pl_color_space_srgb;
    apply_target(s, &hint);
    pl_swapchain_colorspace_hint(s->chain, &hint);
}

API void wpf_render_preset(HdrSurface *s, const char *preset)
{
    const struct pl_render_params *params = &pl_render_high_quality_params;
    if(!strcmp(preset, "fast")) params = &pl_render_fast_params;
    if(!strcmp(preset, "default") || !strcmp(preset, "custom")) params = &pl_render_default_params;
    s->upscale_mode = !strcmp(preset, "high_quality_spatial") ? 2 :
                      !strcmp(preset, "high_quality_advanced_spatial") ? 3 : 0;
    pl_options_reset(s->options, params);
}
static int spatial_filter(const char *value)
{
    if(!strcmp(value, "fsr")) return 1;
    if(!strcmp(value, "fsrcnnx_x2_8_0_4_1")) return 2;
    if(!strcmp(value, "fsrcnnx_x2_16_0_4_1")) return 3;
    return 0;
}

API int wpf_render_option(HdrSurface *s, const char *key, const char *value)
{
    int filter = spatial_filter(value);
    if(!strcmp(key, "upscaler")) {
        if(s) s->upscale_mode = filter;
        if(filter) return 1;
    }
    // libplacebo lists the box kernel separately from its named downscaler presets.
    if(!strcmp(value, "box") && (!strcmp(key, "downscaler") || !strcmp(key, "plane_downscaler"))) {
        if(!s) return 1;
        const char *kernel = !strcmp(key, "downscaler") ? "downscaler_kernel" : "plane_downscaler_kernel";
        return pl_options_set_str(s->options, key, "custom") && pl_options_set_str(s->options, kernel, "box");
    }
    if(s) return pl_options_set_str(s->options, key, value);
    pl_options trial = pl_options_alloc(NULL);
    if(!trial) return 0;
    bool valid = pl_options_set_str(trial, key, value);
    pl_options_free(&trial);
    return valid;
}
API void wpf_render_shader(HdrSurface *s, int index, const uint8_t *text, int size)
{
    if(index >= 0 && index < 3 && !s->hooks[index])
        s->hooks[index] = pl_mpv_user_shader_parse(s->device->gpu, (const char *)text, size);
}

API AVBufferRef *wpf_decode_device(HdrSurface *s)
{
    return s ? s->decode_device : NULL;
}

API void wpf_render_counts(HdrSurface *s, uint64_t *direct, uint64_t *upload)
{
    *direct = s->direct_frames;
    *upload = s->upload_frames;
}

static int draw(HdrSurface *s, struct pl_frame input, const struct pl_frame_mix *mix, int mode, double zoom)
{
    if(s->hdr) pl_color_space_merge(&input.color, &pl_color_space_hdr10);
    double width = fabs(input.crop.x1 - input.crop.x0), height = fabs(input.crop.y1 - input.crop.y0);
    if(width <= 0 || height <= 0) return -1;
    RECT client;
    GetClientRect(s->window, &client);
    int w = client.right, h = client.bottom;
    struct pl_swapchain_frame swap;
    bool ok = false;
    if(!w || !h || IsIconic(GetAncestor(s->window, GA_ROOT))) return 0;
    if(!pl_swapchain_resize(s->chain, &w, &h) || !pl_swapchain_start_frame(s->chain, &swap)) {
        return -1;
    }
    {
        struct pl_frame output;
        pl_frame_from_swapchain(&output, &swap);
        apply_target(s, &output.color);
        if(mode != 1) {
            double sx = w / width, sy = h / height;
            double scale = mode == 0 ? fmin(sx, sy) : zoom == -1 ? fmax(sx, sy) : exp2(zoom);
            float dw = (float)(width * scale), dh = (float)(height * scale);
            output.crop = (pl_rect2df){(w-dw)/2, (h-dh)/2, (w+dw)/2, (h+dh)/2};
            if(swap.flipped) { float top = output.crop.y0; output.crop.y0 = output.crop.y1; output.crop.y1 = top; }
        }
        struct pl_render_params params = s->options->params;
        double scale = fabs(output.crop.x1 - output.crop.x0) / width;
        if(s->upscale_mode && scale > 1.0) {
            int index = scale < 1.2 ? 0 : s->upscale_mode - 1;
            if(s->hooks[index]) { params.hooks = &s->hooks[index]; params.num_hooks = 1; }
        }
        if(mix) params.frame_mixer = s->mixer;
        ok = mix ? pl_render_image_mix(s->renderer, mix, &output, &params) : pl_render_image(s->renderer, &input, &output, &params);
        if(pl_swapchain_submit_frame(s->chain)) pl_swapchain_swap_buffers(s->chain);
        else ok = false;
    }
    return ok ? 1 : -1;
}

static bool wrap_planes(HdrSurface *s, AVFrame *frame, struct pl_frame *input)
{
    if(frame->format != AV_PIX_FMT_D3D11 || !s->decode_device || !frame->hw_frames_ctx) return false;
    AVHWFramesContext *pool = (AVHWFramesContext *)frame->hw_frames_ctx->data;
    if(pool->device_ctx != (AVHWDeviceContext *)s->decode_device->data) return false;
    ID3D11Texture2D *texture = (ID3D11Texture2D *)frame->data[0];
    D3D11_TEXTURE2D_DESC desc;
    ID3D11Texture2D_GetDesc(texture, &desc);
    bool ten_bit = desc.Format == DXGI_FORMAT_P010;
    if(!(desc.BindFlags & D3D11_BIND_SHADER_RESOURCE) || (!ten_bit && desc.Format != DXGI_FORMAT_NV12)) return false;

    pl_frame_from_avframe(input, frame);
    input->repr.bits = (struct pl_bit_encoding){.sample_depth = ten_bit ? 16 : 8,
        .color_depth = ten_bit ? 10 : 8, .bit_shift = ten_bit ? 6 : 0};
    input->crop = (pl_rect2df){frame->crop_left, frame->crop_top, frame->width - frame->crop_right, frame->height - frame->crop_bottom};
    for(int plane = 0; plane < 2; plane++) {
        DXGI_FORMAT format = plane ? (ten_bit ? DXGI_FORMAT_R16G16_UNORM : DXGI_FORMAT_R8G8_UNORM)
                                   : (ten_bit ? DXGI_FORMAT_R16_UNORM : DXGI_FORMAT_R8_UNORM);
        input->planes[plane].texture = pl_d3d11_wrap(s->device->gpu, pl_d3d11_wrap_params(
            .tex = (ID3D11Resource *)texture, .array_slice = (int)(intptr_t)frame->data[1],
            .fmt = format, .w = desc.Width >> plane, .h = desc.Height >> plane));
        if(!input->planes[plane].texture || !input->planes[plane].texture->params.sampleable) {
            for(int i = 0; i <= plane; i++) pl_tex_destroy(s->device->gpu, &input->planes[i].texture);
            return false;
        }
    }
    return true;
}

static AVD3D11VADeviceContext *shared_context(HdrSurface *s)
{
    return s->decode_device ? ((AVHWDeviceContext *)s->decode_device->data)->hwctx : NULL;
}

static bool download(AVFrame **frame)
{
    if(!(*frame)->hw_frames_ctx) return true;
    AVFrame *sw = av_frame_alloc();
    if(!sw || av_hwframe_transfer_data(sw, *frame, 0) < 0 || av_frame_copy_props(sw, *frame) < 0) {
        av_frame_free(&sw);
        return false;
    }
    av_frame_free(frame);
    *frame = sw;
    return true;
}

typedef struct { HdrSurface *surface; AVFrame *frame; bool direct; } QueuedFrame;

static void discard_frame(const struct pl_source_frame *src)
{
    QueuedFrame *q = src->frame_data;
    av_frame_free(&q->frame);
    free(q);
}

static bool map_frame(pl_gpu gpu, pl_tex *tex, const struct pl_source_frame *src, struct pl_frame *input)
{
    QueuedFrame *q = src->frame_data;
    q->direct = wrap_planes(q->surface, q->frame, input);
    if(!q->direct && (!download(&q->frame) || !pl_map_avframe_ex(gpu, input, pl_avframe_params(.frame = q->frame, .tex = tex)))) {
        discard_frame(src);
        return false;
    }
    if(q->surface->hdr) pl_color_space_merge(&input->color, &pl_color_space_hdr10);
    if(q->direct) q->surface->direct_frames++;
    else q->surface->upload_frames++;
    return true;
}

static void unmap_frame(pl_gpu gpu, struct pl_frame *input, const struct pl_source_frame *src)
{
    QueuedFrame *q = src->frame_data;
    if(q->direct) {
        for(int i = 0; i < 2; ++i) pl_tex_destroy(gpu, &input->planes[i].texture);
    } else pl_unmap_avframe(gpu, input);
    discard_frame(src);
}

API void wpf_queue_reset(HdrSurface *s)
{
    if(s && s->queue) {
        pl_queue_reset(s->queue);
        s->queue_depth_average = 0;
        s->started = false;
    }
}

API double wpf_queue_depth_average(const HdrSurface *s)
{
    return s ? s->queue_depth_average : 0;
}

API void wpf_queue_setup(HdrSurface *s, const char *mixer)
{
    s->queue = pl_queue_create(s->device->gpu);
    s->mixer = pl_find_filter_config(mixer, PL_FILTER_FRAME_MIXING);
}

static double seconds(void)
{
    LARGE_INTEGER tick, frequency;
    QueryPerformanceFrequency(&frequency);
    QueryPerformanceCounter(&tick);
    return (double)tick.QuadPart / frequency.QuadPart;
}

API int wpf_queue_push(HdrSurface *s, void *player)
{
    double pts, duration;
    AVFrame *frame = wpf_take_video_frame(player, &pts, &duration);
    if(!frame) return 0;
    QueuedFrame *q = calloc(1, sizeof(*q));
    if(!q) { av_frame_free(&frame); return -1; }
    q->frame = frame;
    q->surface = s;
    double now = seconds();
    if(!s->started || pts <= s->last_pts || pts - s->last_pts > 0.5 ||
       fabs((pts - s->base_pts) - (now - s->base_time)) > 0.25 || pl_queue_num_frames(s->queue) >= 12) {
        wpf_queue_reset(s);
        s->base_time = now;
        s->base_pts = pts;
        s->started = true;
    }
    s->last_pts = pts;
    s->duration = duration > 0 && duration < 0.2 ? duration : 1.0/60;
    pl_queue_push(s->queue, &(struct pl_source_frame){
        .pts = pts - s->base_pts, .duration = s->duration, .frame_data = q,
        .map = map_frame, .unmap = unmap_frame, .discard = discard_frame
    });
    return 1;
}

API int wpf_queue_present(HdrSurface *s, int mode, double zoom, double display_interval)
{
    if(!s->started) return 0;
    struct pl_render_params params = s->options->params;
    params.frame_mixer = s->mixer;
    double radius = pl_frame_mix_radius(&params);
    double target = fmax(0, seconds() - s->base_time - s->duration * fmax(1, ceil(radius)));
    if(target > s->last_pts - s->base_pts + s->duration) return 0;
    struct pl_frame_mix mix = {0};
    AVD3D11VADeviceContext *device = shared_context(s);
    if(device) device->lock(device->lock_ctx);
    enum pl_queue_status status = pl_queue_update(s->queue, &mix, pl_queue_params(
        .pts = target, .radius = radius, .vsync_duration = display_interval));
    // Match the Qt renderer's exponential average over presentation samples.
    s->queue_depth_average += 0.15 * (pl_queue_num_frames(s->queue) - s->queue_depth_average);
    int result = status == PL_QUEUE_ERR ? -1 : 0;
    if(status != PL_QUEUE_ERR && mix.num_frames) {
        const struct pl_frame *ref = pl_frame_mix_current(&mix);
        if(!ref) ref = mix.frames[0];
        result = draw(s, *ref, s->mixer ? &mix : NULL, mode, zoom);
    }
    if(device) device->unlock(device->lock_ctx);
    return result;
}

API int wpf_hdr_present(HdrSurface *s, void *player, int mode, double zoom)
{
    AVFrame *frame = wpf_take_video_frame(player, NULL, NULL);
    if(!frame) return 0;
    AVD3D11VADeviceContext *device = shared_context(s);
    if(device) device->lock(device->lock_ctx);
    struct pl_frame input;
    int result = -1;
    if(wrap_planes(s, frame, &input)) {
        result = draw(s, input, NULL, mode, zoom);
        for(int i = 0; i < 2; i++) pl_tex_destroy(s->device->gpu, &input.planes[i].texture);
        if(result > 0) s->direct_frames++;
    } else if(download(&frame) && pl_map_avframe_ex(s->device->gpu, &input, pl_avframe_params(.frame = frame, .tex = s->textures))) {
        result = draw(s, input, NULL, mode, zoom);
        pl_unmap_avframe(s->device->gpu, &input);
        if(result > 0) s->upload_frames++;
    }
    if(device) device->unlock(device->lock_ctx);
    av_frame_free(&frame);
    return result;
}
