// The Text Engine's C side: FreeType rasterizes, HarfBuzz shapes, both on the same font bytes and
// the same variation coordinates. Compiled to a standalone WASM module (Emscripten) by IcicleEngine/Scripts/BuildTextWasm.sh.
#include <stdint.h>
#include <stdlib.h>
#include <string.h>

#include <ft2build.h>
#include FT_FREETYPE_H
#include FT_MULTIPLE_MASTERS_H
#include FT_OUTLINE_H

#include <hb.h>
#include <hb-ot.h>

#if defined(__wasm__)
#define ITX_API
#define EXPORT(name) __attribute__((export_name(#name))) name
#elif defined(_WIN32)
#define ITX_API __declspec(dllexport)
#define EXPORT(name) name
#else
#define ITX_API __attribute__((visibility("default")))
#define EXPORT(name) name
#endif

#define ITX_STR2(x) #x
#define ITX_STR(x) ITX_STR2(x)

typedef struct {
  float min, max; // max < min when the font lacks the axis
} Range;

typedef struct {
  const uint8_t* bytes;
  uint32_t len;
  uint32_t index;
  uint32_t hinting; // 0 = none, 1 = light
  hb_face_t* hb;
  Range wght, opsz;
} Face;

typedef struct {
  int face;
  float wght;
  float opsz;
  FT_Face ft;
  hb_font_t* hb;
  uint32_t size26_6; // the char size `ft` is set to, 0 before the first raster
} Instance;

static FT_Library library;
static Face* faces;
static int face_count;
static Instance* instances;
static int instance_count;

static hb_buffer_t* shape_buf;
static int32_t* shape_out;
static size_t shape_cap;
static uint8_t* raster_out;
static size_t raster_cap;

#define ITX_MAX_BUFFER_BYTES ((size_t)256u * 1024u * 1024u)
#define ITX_MAX_SIZE_26_6    (4096u * 64u)
#define ITX_MAX_SUBPIXEL_BIN 15u

static Instance* get_instance(int inst) {
  if (inst < 0 || inst >= instance_count || instances[inst].face < 0) return NULL;
  return &instances[inst];
}

static void* grow(void* buffer, size_t* cap, size_t need) {
  if (need > ITX_MAX_BUFFER_BYTES) return NULL;
  if (need <= *cap) return buffer;
  size_t next = *cap ? *cap : 256u;
  while (next < need) {
    if (next >= ITX_MAX_BUFFER_BYTES / 2u) {
      next = ITX_MAX_BUFFER_BYTES;
      break;
    }
    next *= 2u;
  }
  if (next < need) return NULL;
  void* grown = realloc(buffer, next);
  if (!grown) return NULL;
  *cap = next;
  return grown;
}

ITX_API void* EXPORT(itx_alloc)(uint32_t n) { return malloc(n); }
ITX_API void EXPORT(itx_free)(void* p) { free(p); }

ITX_API const char* EXPORT(itx_version)(void) {
  return "freetype " ITX_STR(FREETYPE_MAJOR) "." ITX_STR(FREETYPE_MINOR) "." ITX_STR(
      FREETYPE_PATCH) "; harfbuzz " HB_VERSION_STRING;
}

// Takes ownership of `bytes` (from itx_alloc) until `itx_face_unload`. -1 if unreadable.
ITX_API int EXPORT(itx_face_load)(const uint8_t* bytes, uint32_t len, uint32_t index, uint32_t hinting) {
  if (!bytes || len == 0 || len > (uint32_t)INT32_MAX || index > (uint32_t)INT32_MAX) return -1;
  if (!library && FT_Init_FreeType(&library)) return -1;
  FT_Face probe;
  if (FT_New_Memory_Face(library, bytes, (FT_Long)len, (FT_Long)index, &probe)) return -1;
  Range wght = {1, 0}, opsz = {1, 0};
  FT_MM_Var* mm;
  if (FT_HAS_MULTIPLE_MASTERS(probe) && !FT_Get_MM_Var(probe, &mm)) {
    for (unsigned a = 0; a < mm->num_axis; a++) {
      FT_Var_Axis* axis = &mm->axis[a];
      Range r = {axis->minimum / 65536.0f, axis->maximum / 65536.0f};
      if (axis->tag == FT_MAKE_TAG('w', 'g', 'h', 't')) wght = r;
      if (axis->tag == FT_MAKE_TAG('o', 'p', 's', 'z')) opsz = r;
    }
    FT_Done_MM_Var(library, mm);
  }
  FT_Done_Face(probe);
  int slot = -1;
  for (int i = 0; i < face_count; i++) {
    if (!faces[i].bytes) {
      slot = i;
      break;
    }
  }
  if (slot < 0) {
    Face* grown = realloc(faces, sizeof(Face) * (size_t)(face_count + 1));
    if (!grown) return -1;
    faces = grown;
    slot = face_count++;
  }
  hb_blob_t* blob =
      hb_blob_create((const char*)bytes, len, HB_MEMORY_MODE_READONLY, NULL, NULL);
  faces[slot] = (Face){bytes, len, index, hinting, hb_face_create(blob, index), wght, opsz};
  hb_blob_destroy(blob);
  return slot;
}

// Frees `handle`, all variation instances derived from it, and its owned font bytes. 0 on success, -1 if invalid.
ITX_API int32_t EXPORT(itx_face_unload)(int32_t handle) {
  if (handle < 0 || handle >= face_count || !faces[handle].bytes) return -1;
  for (int i = 0; i < instance_count; i++) {
    if (instances[i].face == handle) {
      if (instances[i].hb) hb_font_destroy(instances[i].hb);
      if (instances[i].ft) FT_Done_Face(instances[i].ft);
      instances[i] = (Instance){.face = -1};
    }
  }
  Face* f = &faces[handle];
  if (f->hb) hb_face_destroy(f->hb);
  free((void*)f->bytes);
  *f = (Face){0};
  return 0;
}

static float clamp_to(Range r, float v) {
  if (r.max < r.min) return 0;
  return v < r.min ? r.min : v > r.max ? r.max : v;
}

// The instance of `face` at wght and opsz, each clamped to the font's axis range; an axis the font
// lacks is ignored. Instances are cached, so arguments that clamp alike return the same id.
ITX_API int EXPORT(itx_instance)(int face, float wght, float opsz) {
  if (face < 0 || face >= face_count || !faces[face].bytes) return -1;
  Face* f = &faces[face];
  wght = clamp_to(f->wght, wght);
  opsz = clamp_to(f->opsz, opsz);
  int free_slot = -1;
  for (int i = 0; i < instance_count; i++) {
    Instance* it = &instances[i];
    if (it->face < 0) {
      if (free_slot < 0) free_slot = i;
      continue;
    }
    if (it->face == face && it->wght == wght && it->opsz == opsz) return i;
  }
  FT_Face ft;
  if (FT_New_Memory_Face(library, f->bytes, (FT_Long)f->len, (FT_Long)f->index, &ft)) return -1;
  hb_font_t* hb = hb_font_create(f->hb);
  unsigned upem = hb_face_get_upem(f->hb);
  hb_font_set_scale(hb, (int)upem, (int)upem);

  FT_MM_Var* mm;
  if (FT_HAS_MULTIPLE_MASTERS(ft) && !FT_Get_MM_Var(ft, &mm)) {
    FT_Fixed coords[16];
    float design[16];
    unsigned n = mm->num_axis < 16 ? mm->num_axis : 16;
    for (unsigned a = 0; a < n; a++) {
      FT_Var_Axis* axis = &mm->axis[a];
      design[a] = axis->tag == FT_MAKE_TAG('w', 'g', 'h', 't')   ? wght
                  : axis->tag == FT_MAKE_TAG('o', 'p', 's', 'z') ? opsz
                                                                 : axis->def / 65536.0f;
      coords[a] = (FT_Fixed)(design[a] * 65536.0f);
    }
    FT_Set_Var_Design_Coordinates(ft, n, coords);
    hb_font_set_var_coords_design(hb, design, n);
    FT_Done_MM_Var(library, mm);
  }

  int slot = free_slot;
  if (slot < 0) {
    Instance* grown = realloc(instances, sizeof(Instance) * (size_t)(instance_count + 1));
    if (!grown) {
      hb_font_destroy(hb);
      FT_Done_Face(ft);
      return -1;
    }
    instances = grown;
    slot = instance_count++;
  }
  instances[slot] = (Instance){face, wght, opsz, ft, hb, 0};
  return slot;
}

static int run_shape(int inst, const uint16_t* utf16, uint32_t len, const char* features,
                     uint32_t script, const char* lang, hb_glyph_info_t** out_info,
                     hb_glyph_position_t** out_pos) {
  Instance* it = get_instance(inst);
  if (!it) return -1;
  if (!shape_buf) {
    shape_buf = hb_buffer_create();
    if (!shape_buf || !hb_buffer_allocation_successful(shape_buf)) {
      if (shape_buf) hb_buffer_destroy(shape_buf);
      shape_buf = NULL;
      return -1;
    }
  } else {
    hb_buffer_reset(shape_buf);
  }
  if ((len > 0 && !utf16) || len > (uint32_t)INT32_MAX) return -1;
  hb_buffer_add_utf16(shape_buf, utf16, (int)len, 0, (int)len);
  if (!hb_buffer_allocation_successful(shape_buf)) return -1;
  if (script) hb_buffer_set_script(shape_buf, (hb_script_t)script);
  hb_buffer_set_language(shape_buf, hb_language_from_string(lang ? lang : "en", -1));
  hb_buffer_guess_segment_properties(shape_buf);

  hb_feature_t parsed[32];
  unsigned count = 0;
  if (features) {
    for (const char* at = features; *at && count < 32;) {
      const char* end = strchr(at, ',');
      int n = end ? (int)(end - at) : (int)strlen(at);
      if (n > 0 && hb_feature_from_string(at, n, &parsed[count])) count++;
      at += n + (end ? 1 : 0);
    }
  }
  hb_shape(it->hb, shape_buf, parsed, count);

  unsigned glyphs = 0;
  *out_info = hb_buffer_get_glyph_infos(shape_buf, &glyphs);
  *out_pos = hb_buffer_get_glyph_positions(shape_buf, NULL);
  if (glyphs > 0 && (!*out_info || !*out_pos)) return -1;
  if (glyphs > (unsigned)INT32_MAX) return -1;
  return (int)glyphs;
}

static void write_glyphs(int32_t* dst, const hb_glyph_info_t* info,
                         const hb_glyph_position_t* pos, unsigned glyphs) {
  for (unsigned g = 0; g < glyphs; g++) {
    int32_t* out = &dst[g * 5];
    out[0] = (int32_t)info[g].codepoint;
    out[1] = (int32_t)info[g].cluster;
    out[2] = pos[g].x_advance;
    out[3] = pos[g].x_offset;
    out[4] = pos[g].y_offset;
  }
}

// The glyphs go to itx_shape_buffer(): per glyph {glyphId, cluster, xAdvance, xOffset, yOffset} as
// int32 font units. `features` is comma separated ("tnum,-calt"); `script` is an ISO 15924 tag
// (0 guesses it from the text); clusters are UTF-16 indices into `utf16`.
ITX_API int EXPORT(itx_shape)(int inst, const uint16_t* utf16, uint32_t len, const char* features,
                              uint32_t script, const char* lang) {
  hb_glyph_info_t* info;
  hb_glyph_position_t* pos;
  int glyphs = run_shape(inst, utf16, len, features, script, lang, &info, &pos);
  if (glyphs <= 0) return glyphs;
  if ((size_t)glyphs > ITX_MAX_BUFFER_BYTES / (5u * sizeof(int32_t))) return -1;
  int32_t* next_out = grow(shape_out, &shape_cap, (size_t)glyphs * 5u * sizeof(int32_t));
  if (!next_out) return -1;
  shape_out = next_out;
  write_glyphs(shape_out, info, pos, (unsigned)glyphs);
  return glyphs;
}

// Writes up to `out_cap` glyphs (5 int32s each) directly into `out`; if `glyphs > out_cap` (or `out`
// is NULL), also stores the full result in `itx_shape_buffer()` to avoid reshaping. Returns count or -1.
ITX_API int EXPORT(itx_shape_into)(int inst, const uint16_t* utf16, uint32_t len,
                                   const char* features, uint32_t script, const char* lang,
                                   int32_t* out, uint32_t out_cap) {
  hb_glyph_info_t* info;
  hb_glyph_position_t* pos;
  int glyphs = run_shape(inst, utf16, len, features, script, lang, &info, &pos);
  if (glyphs <= 0) return glyphs;
  unsigned total = (unsigned)glyphs;
  if (out && out_cap > 0) {
    unsigned n = total < out_cap ? total : out_cap;
    write_glyphs(out, info, pos, n);
  }
  if (!out || total > out_cap) {
    if ((size_t)total > ITX_MAX_BUFFER_BYTES / (5u * sizeof(int32_t))) return -1;
    int32_t* next_out = grow(shape_out, &shape_cap, (size_t)total * 5u * sizeof(int32_t));
    if (!next_out) return -1;
    shape_out = next_out;
    write_glyphs(shape_out, info, pos, total);
  }
  return glyphs;
}

ITX_API const int32_t* EXPORT(itx_shape_buffer)(void) { return shape_out; }

// The nominal glyph of the code point, 0 when the font has none.
ITX_API int EXPORT(itx_glyph_for)(int inst, uint32_t code_point) {
  hb_codepoint_t glyph = 0;
  Instance* it = get_instance(inst);
  if (!it) return 0;
  hb_font_get_nominal_glyph(it->hb, code_point, &glyph);
  return (int)glyph;
}

// The Unicode Script of the code point as an ISO 15924 tag (Zyyy Common, Zinh Inherited).
ITX_API uint32_t EXPORT(itx_script)(uint32_t code_point) {
  return (uint32_t)hb_unicode_script(hb_unicode_funcs_get_default(), code_point);
}

// Batch-computes ISO 15924 scripts (`scripts_out`, optional) and nominal glyph coverage flags
// (`coverage_out`, row-major `[cp * inst_count + inst]`, 1 if covered else 0, optional). 0 on success, -1 on error.
ITX_API int32_t EXPORT(itx_analyze_codepoints)(const uint32_t* codepoints, uint32_t cp_count,
                                               const int32_t* insts, uint32_t inst_count,
                                               uint32_t* scripts_out, uint8_t* coverage_out) {
  if (cp_count > 0 && !codepoints) return -1;
  if (inst_count > 0 && coverage_out && !insts) return -1;
  if (cp_count > 0 && inst_count > 0 &&
      ((size_t)inst_count > SIZE_MAX / (size_t)cp_count ||
       (coverage_out && (size_t)inst_count > ITX_MAX_BUFFER_BYTES / (size_t)cp_count))) {
    return -1;
  }
  hb_unicode_funcs_t* ufuncs = scripts_out ? hb_unicode_funcs_get_default() : NULL;
  for (uint32_t c = 0; c < cp_count; c++) {
    uint32_t cp = codepoints[c];
    if (scripts_out) {
      scripts_out[c] = (uint32_t)hb_unicode_script(ufuncs, cp);
    }
    if (coverage_out && inst_count > 0) {
      uint8_t* row = coverage_out + (size_t)c * inst_count;
      for (uint32_t i = 0; i < inst_count; i++) {
        Instance* it = get_instance(insts[i]);
        hb_codepoint_t glyph = 0;
        if (it) hb_font_get_nominal_glyph(it->hb, cp, &glyph);
        row[i] = glyph != 0 ? 1 : 0;
      }
    }
  }
  return 0;
}

// upem, ascender, descender (negative below the baseline), lineGap, xHeight, capHeight.
ITX_API void EXPORT(itx_metrics)(int inst, int32_t* out) {
  if (!out) return;
  Instance* it = get_instance(inst);
  if (!it) return;
  hb_font_t* hb = it->hb;
  static const hb_ot_metrics_tag_t tags[] = {
      HB_OT_METRICS_TAG_HORIZONTAL_ASCENDER, HB_OT_METRICS_TAG_HORIZONTAL_DESCENDER,
      HB_OT_METRICS_TAG_HORIZONTAL_LINE_GAP, HB_OT_METRICS_TAG_X_HEIGHT,
      HB_OT_METRICS_TAG_CAP_HEIGHT};
  out[0] = (int32_t)hb_face_get_upem(hb_font_get_face(hb));
  for (int i = 0; i < 5; i++) {
    hb_position_t v = 0;
    hb_ot_metrics_get_position(hb, tags[i], &v);
    out[i + 1] = v;
  }
}

// {width, height, left, top} as int32, then width * height bytes of 8-bit coverage, rows from the
// top. `bin` shifts the outline right by bin / 4 px before rendering. NULL on failure.
ITX_API const uint8_t* EXPORT(itx_raster)(int inst, uint32_t glyph_id, uint32_t size26_6, uint32_t bin) {
  Instance* it = get_instance(inst);
  if (!it) return NULL;
  if (size26_6 == 0 || size26_6 > ITX_MAX_SIZE_26_6 || bin > ITX_MAX_SUBPIXEL_BIN) return NULL;
  if (it->size26_6 != size26_6) {
    if (FT_Set_Char_Size(it->ft, 0, (FT_F26Dot6)size26_6, 72, 72)) return NULL;
    it->size26_6 = size26_6;
  }
  FT_Int32 load = faces[it->face].hinting ? FT_LOAD_TARGET_LIGHT : FT_LOAD_NO_HINTING;
  if (FT_Load_Glyph(it->ft, glyph_id, load | FT_LOAD_NO_BITMAP)) return NULL;
  FT_GlyphSlot slot = it->ft->glyph;
  if (slot->format == FT_GLYPH_FORMAT_OUTLINE) FT_Outline_Translate(&slot->outline, (FT_Pos)(bin * 16u), 0);
  if (FT_Render_Glyph(slot, FT_RENDER_MODE_NORMAL)) return NULL;

  FT_Bitmap* bitmap = &slot->bitmap;
  uint32_t w = bitmap->width, h = bitmap->rows;
  if (h > 0 && (size_t)w > (ITX_MAX_BUFFER_BYTES - 16u) / (size_t)h) return NULL;
  size_t need = 16u + (size_t)w * (size_t)h;
  uint8_t* next_raster = grow(raster_out, &raster_cap, need);
  if (!next_raster) return NULL;
  raster_out = next_raster;
  int32_t header[4] = {(int32_t)w, (int32_t)h, slot->bitmap_left, slot->bitmap_top};
  memcpy(raster_out, header, 16);
  if (w > 0 && h > 0 && !bitmap->buffer) return NULL;
  for (uint32_t y = 0; y < h; y++) {
    const uint8_t* src_row = bitmap->pitch >= 0
        ? bitmap->buffer + (size_t)y * (size_t)bitmap->pitch
        : bitmap->buffer + (size_t)(h - 1u - y) * (size_t)(-(ptrdiff_t)bitmap->pitch);
    memcpy(raster_out + 16u + (size_t)y * (size_t)w, src_row, (size_t)w);
  }
  return raster_out;
}
