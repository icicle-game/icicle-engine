#include <wasm_simd128.h>
extern "C" __attribute__((export_name("f"))) v128_t f(v128_t a){ return wasm_f32x4_demote_f64x2_zero(a); }
extern "C" __attribute__((export_name("g"))) v128_t g(v128_t a, v128_t b){ v128_t x=wasm_f32x4_demote_f64x2_zero(a), y=wasm_f32x4_demote_f64x2_zero(b); return wasm_i32x4_shuffle(x,y,0,1,4,5);}
extern "C" __attribute__((export_name("g2"))) v128_t g2(v128_t a, v128_t b){ v128_t x=wasm_f32x4_demote_f64x2_zero(a), y=wasm_f32x4_demote_f64x2_zero(b); __asm__("":"+r"(x),"+r"(y)); return wasm_i32x4_shuffle(x,y,0,1,4,5);}
