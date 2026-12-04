// The Text Engine's C side: FreeType rasterizes, HarfBuzz shapes, both on the same font bytes and
// the same variation coordinates. Compiled to a wasi-sdk reactor by scripts/build-wasm.sh.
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

static int32_t* shape_out;
static uint32_t shape_cap;
static uint8_t* raster_out;
static uint32_t raster_cap;

static void* grow(void* buffer, uint32_t* cap, uint32_t need) {
  if (need <= *cap) return buffer;
  uint32_t next = *cap ? *cap : 256;
  while (next < need) next *= 2;
  *cap = next;
  return realloc(buffer, next);
}

ITX_API void* EXPORT(itx_alloc)(uint32_t n) { return malloc(n); }
ITX_API void EXPORT(itx_free)(void* p) { free(p); }

ITX_API const char* EXPORT(itx_version)(void) {
  return "freetype " ITX_STR(FREETYPE_MAJOR) "." ITX_STR(FREETYPE_MINOR) "." ITX_STR(
      FREETYPE_PATCH) "; harfbuzz " HB_VERSION_STRING;
}

// Takes ownership of `bytes` (from itx_alloc); they live as long as the module. -1 if unreadable.
ITX_API int EXPORT(itx_face_load)(const uint8_t* bytes, uint32_t len, uint32_t index, uint32_t hinting) {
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
  faces = realloc(faces, sizeof(Face) * (face_count + 1));
  hb_blob_t* blob =
      hb_blob_create((const char*)bytes, len, HB_MEMORY_MODE_READONLY, NULL, NULL);
  faces[face_count] = (Face){bytes, len, index, hinting, hb_face_create(blob, index), wght, opsz};
  hb_blob_destroy(blob);
  return face_count++;
}

static float clamp_to(Range r, float v) {
  if (r.max < r.min) return 0;
  return v < r.min ? r.min : v > r.max ? r.max : v;
}

// The instance of `face` at wght and opsz, each clamped to the font's axis range; an axis the font
// lacks is ignored. Instances are cached, so arguments that clamp alike return the same id.
ITX_API int EXPORT(itx_instance)(int face, float wght, float opsz) {
  if (face < 0 || face >= face_count) return -1;
  Face* f = &faces[face];
  wght = clamp_to(f->wght, wght);
  opsz = clamp_to(f->opsz, opsz);
  for (int i = 0; i < instance_count; i++) {
    Instance* it = &instances[i];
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

  instances = realloc(instances, sizeof(Instance) * (instance_count + 1));
  instances[instance_count] = (Instance){face, wght, opsz, ft, hb, 0};
  return instance_count++;
}

// The glyphs go to itx_shape_buffer(): per glyph {glyphId, cluster, xAdvance, xOffset, yOffset} as
// int32 font units. `features` is comma separated ("tnum,-calt"); `script` is an ISO 15924 tag
// (0 guesses it from the text); clusters are UTF-16 indices into `utf16`.
ITX_API int EXPORT(itx_shape)(int inst, const uint16_t* utf16, uint32_t len, const char* features,
                      uint32_t script, const char* lang) {
  if (inst < 0 || inst >= instance_count) return -1;
  hb_buffer_t* buffer = hb_buffer_create();
  hb_buffer_add_utf16(buffer, utf16, (int)len, 0, (int)len);
  if (script) hb_buffer_set_script(buffer, (hb_script_t)script);
  hb_buffer_set_language(buffer, hb_language_from_string(lang, -1));
  hb_buffer_guess_segment_properties(buffer);

  hb_feature_t parsed[32];
  unsigned count = 0;
  for (const char* at = features; *at && count < 32;) {
    const char* end = strchr(at, ',');
    int n = end ? (int)(end - at) : (int)strlen(at);
    if (n > 0 && hb_feature_from_string(at, n, &parsed[count])) count++;
    at += n + (end ? 1 : 0);
  }
  hb_shape(instances[inst].hb, buffer, parsed, count);

  unsigned glyphs;
  hb_glyph_info_t* info = hb_buffer_get_glyph_infos(buffer, &glyphs);
  hb_glyph_position_t* pos = hb_buffer_get_glyph_positions(buffer, NULL);
  shape_out = grow(shape_out, &shape_cap, glyphs * 5 * sizeof(int32_t));
  for (unsigned g = 0; g < glyphs; g++) {
    int32_t* out = &shape_out[g * 5];
    out[0] = (int32_t)info[g].codepoint;
    out[1] = (int32_t)info[g].cluster;
    out[2] = pos[g].x_advance;
    out[3] = pos[g].x_offset;
    out[4] = pos[g].y_offset;
  }
  hb_buffer_destroy(buffer);
  return (int)glyphs;
}

ITX_API const int32_t* EXPORT(itx_shape_buffer)(void) { return shape_out; }

// The nominal glyph of the code point, 0 when the font has none.
ITX_API int EXPORT(itx_glyph_for)(int inst, uint32_t code_point) {
  hb_codepoint_t glyph = 0;
  if (inst < 0 || inst >= instance_count) return 0;
  hb_font_get_nominal_glyph(instances[inst].hb, code_point, &glyph);
  return (int)glyph;
}

// The Unicode Script of the code point as an ISO 15924 tag (Zyyy Common, Zinh Inherited).
ITX_API uint32_t EXPORT(itx_script)(uint32_t code_point) {
  return (uint32_t)hb_unicode_script(hb_unicode_funcs_get_default(), code_point);
}

// upem, ascender, descender (negative below the baseline), lineGap, xHeight, capHeight.
ITX_API void EXPORT(itx_metrics)(int inst, int32_t* out) {
  if (inst < 0 || inst >= instance_count) return;
  hb_font_t* hb = instances[inst].hb;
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
  if (inst < 0 || inst >= instance_count) return NULL;
  Instance* it = &instances[inst];
  if (it->size26_6 != size26_6) {
    if (FT_Set_Char_Size(it->ft, 0, size26_6, 72, 72)) return NULL;
    it->size26_6 = size26_6;
  }
  FT_Int32 load = faces[it->face].hinting ? FT_LOAD_TARGET_LIGHT : FT_LOAD_NO_HINTING;
  if (FT_Load_Glyph(it->ft, glyph_id, load | FT_LOAD_NO_BITMAP)) return NULL;
  FT_GlyphSlot slot = it->ft->glyph;
  if (slot->format == FT_GLYPH_FORMAT_OUTLINE) FT_Outline_Translate(&slot->outline, bin * 16, 0);
  if (FT_Render_Glyph(slot, FT_RENDER_MODE_NORMAL)) return NULL;

  FT_Bitmap* bitmap = &slot->bitmap;
  uint32_t w = bitmap->width, h = bitmap->rows;
  raster_out = grow(raster_out, &raster_cap, 16 + w * h);
  int32_t header[4] = {(int32_t)w, (int32_t)h, slot->bitmap_left, slot->bitmap_top};
  memcpy(raster_out, header, 16);
  for (uint32_t y = 0; y < h; y++) {
    memcpy(raster_out + 16 + y * w, bitmap->buffer + (int)y * bitmap->pitch, w);
  }
  return raster_out;
}
