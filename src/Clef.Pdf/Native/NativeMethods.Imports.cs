using System.Runtime.InteropServices;

#if NET8_0_OR_GREATER
[assembly: System.Runtime.CompilerServices.DisableRuntimeMarshalling]
#endif

namespace Clef.Pdf.Native;

/// <summary>Every import. For netstandard2.0, which has no LibraryImport, the project makes a list with DllImport of this file.</summary>
internal static unsafe partial class NativeMethods
{
    public const uint AbiVersion = 1;

    private const string Library = "clef_writer";

    // ---- native/include/clef_writer.h ----

    [LibraryImport(Library)]
    public static partial int clefw_init(uint abiVersion);

    [LibraryImport(Library)]
    public static partial int clefw_close(ulong handle);

    [LibraryImport(Library)]
    public static partial uint clefw_last_error(byte* utf8, uint capacity);

    [LibraryImport(Library)]
    public static partial int clefw_create(in WriterOptions options, out WriterHandle writer);

    [LibraryImport(Library)]
    public static partial int clefw_info(WriterHandle writer, InfoKey key, byte* utf8, uint length);

    [LibraryImport(Library)]
    public static partial int clefw_font_face(WriterHandle writer, FaceHandle face, FontFlags flags, uint* glyphs, uint count, out uint font);

    [LibraryImport(Library)]
    public static partial int clefw_image_add(WriterHandle writer, byte* data, uint length, in ImageOptions options, ref ImageResult result);

    [LibraryImport(Library)]
    public static partial int clefw_image_pixels(WriterHandle writer, byte* rgba, uint width, uint height, uint stride, in ImageOptions options, ref ImageResult result);

    [LibraryImport(Library)]
    public static partial int clefw_form_pdf(WriterHandle writer, byte* pdf, uint length, uint page, out uint image, out float width, out float height);

    [LibraryImport(Library)]
    public static partial int clefw_template_reserve(WriterHandle writer, out uint template);

    [LibraryImport(Library)]
    public static partial int clefw_template_fill(WriterHandle writer, uint template, byte* commands, uint length);

    [LibraryImport(Library)]
    public static partial int clefw_page(WriterHandle writer, float width, float height, byte* commands, uint length);

    [LibraryImport(Library)]
    public static partial int clefw_worker_create(WriterHandle writer, out WorkerHandle worker);

    [LibraryImport(Library)]
    public static partial int clefw_worker_page(WorkerHandle worker, float width, float height, byte* commands, uint length, out byte* part, out uint partLength);

    [LibraryImport(Library)]
    public static partial int clefw_worker_template(WorkerHandle worker, uint template, byte* commands, uint length, out byte* part, out uint partLength);

    [LibraryImport(Library)]
    public static partial int clefw_part_add(WriterHandle writer, byte* part, uint length);

    [LibraryImport(Library)]
    public static partial int clefw_finish(WriterHandle writer);

    [LibraryImport(Library)]
    public static partial int clefw_output(WriterHandle writer, out byte* data, out uint length);

    [LibraryImport(Library)]
    public static partial int clefw_render_into(WriterHandle writer, uint page, uint width, uint height, float scale, uint background, byte* pixels, ulong capacity, uint stride);

    [LibraryImport(Library)]
    public static partial int clefw_render_png(WriterHandle writer, uint page, uint width, uint height, float scale, uint background, out byte* png, out uint length);

    [LibraryImport(Library)]
    public static partial int clefw_bookmark(WriterHandle writer, byte* title, uint titleLength, byte* destination, uint destinationLength, uint level);

    // ---- native/include/clef_font.h ----

    [LibraryImport(Library)]
    public static partial int clefw_face_count(byte* data, uint length, out uint count);

    [LibraryImport(Library)]
    public static partial int clefw_face_open(byte* data, uint length, uint index, uint scale, out FaceHandle face);

    [LibraryImport(Library)]
    public static partial int clefw_face_open_read(nint read, nint context, ulong fileLength, uint index, uint scale, out FaceHandle face);

    [LibraryImport(Library)]
    public static partial int clefw_face_check(FaceHandle face);

    [LibraryImport(Library)]
    public static partial int clefw_face_get_info(FaceHandle face, ref FaceInfo info);

    [LibraryImport(Library)]
    public static partial int clefw_face_name(FaceHandle face, FaceName kind, uint index, out char* text, out uint length);

    [LibraryImport(Library)]
    public static partial int clefw_face_data(FaceHandle face, out byte* data, out uint length);

    [LibraryImport(Library)]
    public static partial int clefw_face_glyphs(FaceHandle face, int* codepoints, uint count, uint* glyphs);

    [LibraryImport(Library)]
    public static partial int clefw_face_widths(FaceHandle face, uint* glyphs, uint count, uint* widths);

    [LibraryImport(Library)]
    public static partial int clefw_face_outline(FaceHandle face, BufferHandle buffer, uint glyph, out Outline outline);

    [LibraryImport(Library)]
    public static partial int clefw_face_has_color(FaceHandle face, uint* glyphs, uint count, byte* hasColor);

    [LibraryImport(Library)]
    public static partial int clefw_face_paint(FaceHandle face, BufferHandle buffer, uint glyph, uint foreground, uint gradients, out Painting painting);

    [LibraryImport(Library)]
    public static partial int clefw_face_subset(FaceHandle face, BufferHandle buffer, uint* glyphs, uint count, uint flags, out byte* data, out uint length);

    [LibraryImport(Library)]
    public static partial int clefw_buffer_create(out BufferHandle buffer);

    /// <summary>With the number of the font: see <see cref="NativeHandle.Number"/>.</summary>
    [LibraryImport(Library)]
    public static partial int clefw_shape_text(ulong face, BufferHandle buffer, char* text, uint length, in ShapeOptions options, out TextResult result);

    [LibraryImport(Library)]
    public static partial int clefw_face_sibling(FaceHandle face, uint index, uint scale, out FaceHandle sibling);

    [LibraryImport(Library)]
    public static partial int clefw_face_instance(FaceHandle face, FontAxisValue* axes, uint count, uint scale, out FaceHandle instance);

    [LibraryImport(Library)]
    public static partial int clefw_face_axis(FaceHandle face, uint index, out AxisInfo info);

    [LibraryImport(Library)]
    public static partial int clefw_face_get_metrics(FaceHandle face, float em, ref FaceMetrics metrics);

    [LibraryImport(Library)]
    public static partial int clefw_scan_open(nint read, nint context, ulong fileLength, out ScanHandle scan);

    [LibraryImport(Library)]
    public static partial uint clefw_scan_count(ScanHandle scan);

    [LibraryImport(Library)]
    public static partial int clefw_scan_style(ScanHandle scan, uint face, out FaceStyle style);

    [LibraryImport(Library)]
    public static partial int clefw_scan_name(ScanHandle scan, uint face, FaceName kind, uint index, out char* text, out uint length);

    [LibraryImport(Library)]
    public static partial int clefw_scan_glyph(nint read, nint context, ulong fileLength, uint face, uint codepoint, out uint glyph);

    // ---- native/include/clef_zip.h ----

    [LibraryImport(Library)]
    public static partial int clefw_zip_create(out ZipHandle zip);

    [LibraryImport(Library)]
    public static partial int clefw_zip_add(ZipHandle zip, byte* name, uint nameLength, void* data, uint length, ZipFlags flags);

    [LibraryImport(Library)]
    public static partial int clefw_zip_finish(ZipHandle zip);

    [LibraryImport(Library)]
    public static partial int clefw_zip_output(ZipHandle zip, out byte* data, out uint length);

    // ---- native/include/clef_imaging.h ----

    [LibraryImport(Library)]
    public static partial int clefi_read_info(byte* data, uint length, out ImageFileInfo info);

    [LibraryImport(Library)]
    public static partial int clefi_decode(byte* data, uint length, uint flags, byte* rgba, ulong capacity, out uint width, out uint height);

    [LibraryImport(Library)]
    public static partial int clefi_make_clean(byte* data, uint length, out ResultHandle result, out byte* file, out uint fileLength);

    [LibraryImport(Library)]
    public static partial int clefi_make_jpeg(byte* rgba, uint width, uint height, uint stride, uint quality, out ResultHandle result, out byte* jpeg, out uint length);

    [LibraryImport(Library)]
    public static partial int clefi_make_png(byte* rgba, uint width, uint height, uint stride, out ResultHandle result, out byte* png, out uint length);

    [LibraryImport(Library)]
    public static partial uint clefi_is_opaque(byte* rgba, ulong pixels);

    [LibraryImport(Library)]
    public static partial int clefi_resize(byte* rgba, uint width, uint height, uint filter, byte* result, uint newWidth, uint newHeight);

    [LibraryImport(Library)]
    public static partial int clefi_blur(byte* rgba, uint width, uint height, double sigmaX, double sigmaY, byte* result);

    [LibraryImport(Library)]
    public static partial int clefi_shadow(byte* rgba, uint width, uint height, double sigmaX, double sigmaY, uint style, uint color, byte* result);

    [LibraryImport(Library)]
    public static partial int clefi_convert(byte* pixels, uint width, uint height, ulong stride, uint kind, uint wanted, byte* result);

    [LibraryImport(Library)]
    public static partial int clefi_cover(byte* pixels, ulong count, uint pixel, byte* mask);

    [LibraryImport(Library)]
    public static partial int clefi_keep_changes(byte* before, byte* after, ulong count, uint background);

    [LibraryImport(Library)]
    public static partial int clefi_light_to_alpha(byte* pixels, ulong count);

    [LibraryImport(Library)]
    public static partial int clefi_tile(byte* rgba, uint width, uint height, uint tileX, uint tileY, long left, long top, uint step, byte* result, uint newWidth, uint newHeight);

    [LibraryImport(Library)]
    public static partial int clefi_gradient(in PixelGradient gradient, PdfGradientStop* stops, uint stopCount, byte* result, uint width, uint height);
}
