using System.Reflection;
using System.Runtime.InteropServices;
using Icicle.Native;

namespace Icicle.WebGpu.Native;

internal static unsafe partial class NativeBindings
{
    private const string LibraryName = "icicle_webgpu";

    static NativeBindings()
    {
        NativeLibrary.SetDllImportResolver(typeof(NativeBindings).Assembly, ResolveLibrary);
    }

    private static nint ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, LibraryName, StringComparison.Ordinal))
            return 0;
        return NativeLibSearch.Load(LibraryName, "ICICLE_WEBGPU_LIB", "webgpu-node");
    }

    /// <summary>Copies a C++ thread_local UTF-8 string immediately without freeing the native buffer.</summary>
    internal static string ReadTlsString(nint ptr) =>
        ptr == 0 ? string.Empty : Marshal.PtrToStringUTF8(ptr) ?? string.Empty;

    // --- Error / Instance / Adapter (6) ---

    [LibraryImport(LibraryName)]
    internal static partial nint icicle_wgpu_last_error();

    [LibraryImport(LibraryName)]
    internal static partial ulong icicle_wgpu_create_instance();

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_instance_release(ulong inst);

    [LibraryImport(LibraryName)]
    internal static partial nint icicle_wgpu_request_adapter(ulong inst, int forceFallback, int powerPref);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_adapter_release(ulong adapter);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint icicle_wgpu_adapter_request_device(ulong adapter, string descJson);

    // --- Device / Async / Error Scopes (11) ---

    [LibraryImport(LibraryName)]
    internal static partial int icicle_wgpu_device_poll(ulong device, int wait);

    [LibraryImport(LibraryName)]
    internal static partial int icicle_wgpu_device_has_pending_events(ulong state);

    [LibraryImport(LibraryName)]
    internal static partial nint icicle_wgpu_device_drain_errors(ulong state);

    [LibraryImport(LibraryName)]
    internal static partial nint icicle_wgpu_device_poll_lost(ulong state);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_device_destroy(ulong device, ulong state);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_device_release(ulong device, ulong state);

    [LibraryImport(LibraryName)]
    internal static partial nint icicle_wgpu_device_get_vulkan_handles(ulong device, ulong state);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void icicle_wgpu_device_push_error_scope(ulong device, string filterStr);

    [LibraryImport(LibraryName)]
    internal static partial ulong icicle_wgpu_device_pop_error_scope(ulong device);

    [LibraryImport(LibraryName)]
    internal static partial int icicle_wgpu_async_status(ulong op);

    [LibraryImport(LibraryName)]
    internal static partial nint icicle_wgpu_async_poll(ulong op);

    // --- Buffer (6) ---

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial ulong icicle_wgpu_device_create_buffer(
        ulong dev, ulong size, ulong usage, int mappedAtCreation, string label);

    [LibraryImport(LibraryName)]
    internal static partial ulong icicle_wgpu_buffer_map_async(
        ulong buf, ulong mode, ulong offset, ulong size);

    [LibraryImport(LibraryName)]
    internal static partial void* icicle_wgpu_buffer_get_mapped_range(
        ulong buf, ulong offset, ulong size, int isReadOnly);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_buffer_unmap(ulong buf);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_buffer_destroy(ulong buf);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_buffer_release(ulong buf);

    // --- Texture & View (8) ---

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial ulong icicle_wgpu_device_create_texture(ulong dev, string descJson);

    [LibraryImport(LibraryName)]
    internal static partial ulong icicle_wgpu_texture_create_view_default(ulong tex);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial ulong icicle_wgpu_texture_create_view_bin(
        ulong tex,
        string? fmt,
        string? dim,
        uint baseMip,
        uint mipCount,
        uint baseLayer,
        uint layerCount,
        uint aspectCode,
        ulong usage,
        string? label);

    [LibraryImport(LibraryName)]
    internal static partial ulong icicle_wgpu_texture_get_vulkan_image(ulong tex);

    [LibraryImport(LibraryName)]
    internal static partial ulong icicle_wgpu_texture_view_get_vulkan_image_view(ulong view);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_texture_destroy(ulong tex);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_texture_release(ulong tex);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_texture_view_release(ulong view);

    // --- Sampler (2) ---

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial ulong icicle_wgpu_device_create_sampler(ulong dev, string descJson);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_sampler_release(ulong sampler);

    // --- BindGroup / Layout (6) ---

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial ulong icicle_wgpu_device_create_bind_group_layout(ulong dev, string descJson);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_bgl_release(ulong bgl);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial ulong icicle_wgpu_device_create_pipeline_layout(
        ulong dev, uint count, ulong* bgls, string label);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_pipeline_layout_release(ulong pl);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial ulong icicle_wgpu_device_create_bind_group_bin(
        ulong dev, ulong layout, uint entryCount, ulong* packed, string? label);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_bg_release(ulong bg);

    // --- Shaders & Pipelines (8) ---

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial ulong icicle_wgpu_device_create_shader_module(ulong dev, string code, string label);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_shader_module_release(ulong sm);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial ulong icicle_wgpu_device_create_compute_pipeline(ulong dev, string descJson);

    [LibraryImport(LibraryName)]
    internal static partial ulong icicle_wgpu_compute_pipeline_get_bgl(ulong pipe, uint index);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_compute_pipeline_release(ulong pipe);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial ulong icicle_wgpu_device_create_render_pipeline(ulong dev, string descJson);

    [LibraryImport(LibraryName)]
    internal static partial ulong icicle_wgpu_render_pipeline_get_bgl(ulong pipe, uint index);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_render_pipeline_release(ulong pipe);

    // --- QuerySet (3) ---

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial ulong icicle_wgpu_device_create_query_set(
        ulong dev, string typeStr, uint count, string label);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_query_set_destroy(ulong qs);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_query_set_release(ulong qs);

    // --- Queue (5) ---

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_queue_write_buffer(
        ulong q, ulong buf, ulong off, void* data, ulong size);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void icicle_wgpu_queue_write_texture(
        ulong q,
        ulong tex,
        uint mip,
        uint ox,
        uint oy,
        uint oz,
        string aspect,
        void* data,
        ulong dataSize,
        ulong off,
        uint bpr,
        uint rpi,
        uint w,
        uint h,
        uint d);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_queue_submit(ulong q, uint count, ulong* cmdBufs);

    [LibraryImport(LibraryName)]
    internal static partial ulong icicle_wgpu_queue_on_submitted_work_done(ulong q);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_queue_release(ulong q);

    // --- CommandEncoder & CommandBuffer (16) ---

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial ulong icicle_wgpu_device_create_command_encoder(ulong dev, string label);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial ulong icicle_wgpu_encoder_begin_render_pass_bin(ulong enc, byte* buf, string? label);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial ulong icicle_wgpu_encoder_begin_compute_pass(
        ulong enc, string label, ulong tsQs, uint tsBegin, uint tsEnd);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_encoder_copy_buffer_to_buffer(
        ulong enc, ulong src, ulong srcOff, ulong dst, ulong dstOff, ulong size);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void icicle_wgpu_encoder_copy_buffer_to_texture(
        ulong enc,
        ulong buf,
        ulong off,
        uint bpr,
        uint rpi,
        ulong tex,
        uint mip,
        uint ox,
        uint oy,
        uint oz,
        string aspect,
        uint w,
        uint h,
        uint d);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void icicle_wgpu_encoder_copy_texture_to_buffer(
        ulong enc,
        ulong tex,
        uint mip,
        uint ox,
        uint oy,
        uint oz,
        string aspect,
        ulong buf,
        ulong off,
        uint bpr,
        uint rpi,
        uint w,
        uint h,
        uint d);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void icicle_wgpu_encoder_copy_texture_to_texture(
        ulong enc,
        ulong sTex,
        uint sMip,
        uint sx,
        uint sy,
        uint sz,
        string sAspect,
        ulong dTex,
        uint dMip,
        uint dx,
        uint dy,
        uint dz,
        string dAspect,
        uint w,
        uint h,
        uint d);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_encoder_clear_buffer(ulong enc, ulong buf, ulong off, ulong size);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_encoder_resolve_query_set(
        ulong enc, ulong qs, uint first, uint count, ulong dst, ulong dstOff);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_encoder_transition_textures(
        ulong enc, uint readCount, ulong* reads, uint writeCount, ulong* writes);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void icicle_wgpu_encoder_push_debug_group(ulong enc, string label);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_encoder_pop_debug_group(ulong enc);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void icicle_wgpu_encoder_insert_debug_marker(ulong enc, string label);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial ulong icicle_wgpu_encoder_finish(ulong enc, string label);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_encoder_release(ulong enc);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_command_buffer_release(ulong cb);

    // --- ComputePassEncoder (6) ---

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_compute_pass_set_pipeline(ulong pass, ulong pipe);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_compute_pass_set_bind_group(
        ulong pass, uint idx, ulong bg, uint dynCount, uint* dynOffsets);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_compute_pass_dispatch(ulong pass, uint x, uint y, uint z);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_compute_pass_dispatch_indirect(ulong pass, ulong buf, ulong off);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_compute_pass_end(ulong pass);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_compute_pass_release(ulong pass);

    // --- RenderPassEncoder (19) ---

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_render_pass_set_pipeline(ulong pass, ulong pipe);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_render_pass_set_bind_group(
        ulong pass, uint idx, ulong bg, uint dynCount, uint* dynOffsets);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_render_pass_set_vertex_buffer(
        ulong pass, uint slot, ulong buf, ulong off, ulong size);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void icicle_wgpu_render_pass_set_index_buffer(
        ulong pass, ulong buf, string fmt, ulong off, ulong size);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_render_pass_set_viewport(
        ulong pass, float x, float y, float w, float h, float minD, float maxD);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_render_pass_set_scissor_rect(
        ulong pass, uint x, uint y, uint w, uint h);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_render_pass_set_blend_constant(
        ulong pass, double r, double g, double b, double a);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_render_pass_set_stencil_reference(ulong pass, uint reference);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_render_pass_draw(
        ulong pass, uint vc, uint ic, uint fv, uint fi);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_render_pass_draw_indexed(
        ulong pass, uint ic, uint instc, uint fi, int bv, uint finst);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_render_pass_draw_indirect(ulong pass, ulong buf, ulong off);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_render_pass_draw_indexed_indirect(ulong pass, ulong buf, ulong off);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_render_pass_multi_draw_indirect(
        ulong pass, ulong buf, ulong off, uint maxCount, ulong countBuf, ulong countOff);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_render_pass_multi_draw_indexed_indirect(
        ulong pass, ulong buf, ulong off, uint maxCount, ulong countBuf, ulong countOff);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_render_pass_execute_bundles(ulong pass, uint count, ulong* bundles);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_render_pass_begin_occlusion_query(ulong pass, uint idx);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_render_pass_end_occlusion_query(ulong pass);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_render_pass_end(ulong pass);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_render_pass_release(ulong pass);

    // --- RenderBundleEncoder & RenderBundle (10) ---

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial ulong icicle_wgpu_device_create_render_bundle_encoder(ulong dev, string descJson);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_rbe_set_pipeline(ulong rbe, ulong pipe);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_rbe_set_bind_group(
        ulong rbe, uint idx, ulong bg, uint dynCount, uint* dynOffsets);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_rbe_set_vertex_buffer(
        ulong rbe, uint slot, ulong buf, ulong off, ulong size);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial void icicle_wgpu_rbe_set_index_buffer(
        ulong rbe, ulong buf, string fmt, ulong off, ulong size);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_rbe_draw(ulong rbe, uint vc, uint ic, uint fv, uint fi);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_rbe_draw_indexed(
        ulong rbe, uint ic, uint instc, uint fi, int bv, uint finst);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial ulong icicle_wgpu_rbe_finish(ulong rbe, string label);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_rbe_release(ulong rbe);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_rb_release(ulong rb);

    // --- Surface (6) ---

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial ulong icicle_wgpu_create_surface(
        ulong inst, string kind, string displayHex, string windowHex);

    [LibraryImport(LibraryName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int icicle_wgpu_surface_configure(
        ulong surfState,
        ulong dev,
        ulong devState,
        string fmt,
        ulong usage,
        uint w,
        uint h,
        string presentMode,
        string viewFormatsJson);

    [LibraryImport(LibraryName)]
    internal static partial nint icicle_wgpu_surface_get_current_texture(ulong surfState);

    [LibraryImport(LibraryName)]
    internal static partial int icicle_wgpu_surface_present(ulong surfState);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_surface_unconfigure(ulong surfState);

    [LibraryImport(LibraryName)]
    internal static partial void icicle_wgpu_surface_destroy(ulong surfState);
}
