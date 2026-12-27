#pragma once
#include "port.h"

void r_init(uint32_t backbuffer);
void r_set_render_target(uint32_t surface);
void r_set_transform(uint32_t type, uint32_t addr);
void r_get_transform(uint32_t type, uint32_t addr);
void r_set_render_state(uint32_t s, uint32_t v);
uint32_t r_get_render_state(uint32_t s);
void r_set_tss(uint32_t stage, uint32_t type, uint32_t v);
uint32_t r_get_tss(uint32_t stage, uint32_t type);
void r_set_sampler(uint32_t sampler, uint32_t type, uint32_t v);
uint32_t r_get_sampler(uint32_t sampler, uint32_t type);
void r_set_texture(uint32_t stage, uint32_t tex);
uint32_t r_get_texture(uint32_t stage);
void r_set_stream(uint32_t vb, uint32_t offset, uint32_t stride);
void r_set_indices(uint32_t ib);
void r_set_fvf(uint32_t fvf);
void r_set_viewport(uint32_t vp);
void r_get_viewport(uint32_t vp);
void r_draw(uint32_t prim, uint32_t start, uint32_t count);
void r_draw_up(uint32_t prim, uint32_t count, uint32_t data, uint32_t stride);
void r_draw_indexed(uint32_t prim, int32_t base_vertex, uint32_t start_index, uint32_t count);
void r_draw_indexed_up(uint32_t prim, uint32_t count, uint32_t indices, uint32_t idx_fmt, uint32_t data, uint32_t stride);
void r_clear(uint32_t count, uint32_t rects, uint32_t flags, uint32_t color, float z);
void r_dump_bmp(uint32_t surface, const char* path);
void r_stats(void);
void r_set_light(uint32_t index, uint32_t light);
void r_get_light(uint32_t index, uint32_t light);
void r_light_enable(uint32_t index, uint32_t on);
uint32_t r_light_enabled(uint32_t index);
void r_set_material(uint32_t material);
void r_get_material(uint32_t material);
int r_gl_present(void);
void r_read_back(uint32_t surface);
void r_preload(uint32_t tex);
/* The renderer forgets a texture or buffer hle_d3d9.c freed, whose address a new object may get. */
void r_forget(uint32_t id);
/* Whether the device state refers to the object: the live state (saved 0), or a saved copy, only through the bytes
   its mask lets a state block restore (mask 0: all of them). */
int r_refers(const uint8_t* saved, const uint8_t* mask, uint32_t obj);
void r_reset(uint32_t backbuffer);
void r_set_depth(int present);
void r_set_scissor(uint32_t rect);
void r_get_scissor(uint32_t rect);
uint32_t r_get_fvf(void);
void r_get_stream(uint32_t* vb, uint32_t* offset, uint32_t* stride);
uint32_t r_get_indices(void);
uint32_t r_state_size(void);
void r_state_save(uint8_t* out);
void r_state_load(const uint8_t* in, const uint8_t* mask);
void r_state_mask(int type, uint8_t* mask);
void r_process_vertices(uint32_t start, uint32_t count, uint32_t dst, uint32_t dst_fvf, uint32_t dst_stride);
void r_write_back(uint32_t surface);
int r_on_gpu(uint32_t surface);
void r_fill(uint32_t color, int x, int y, int w, int h);
void r_texture_lod(uint32_t tex, uint32_t lod);
uint32_t r_texel(uint32_t surface, uint32_t x, uint32_t y);
void r_prof_frame(void);
void r_dump_next_frame(void);
void r_toggle_profile(void);
