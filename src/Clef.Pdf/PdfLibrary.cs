using Clef.Pdf.Native;

namespace Clef.Pdf;

/// <summary>The native library that everything here is built on.</summary>
public static class PdfLibrary
{
    /// <summary>Loads it, if that has not happened yet. Not needed before other calls: for programs that want to know at their start whether it works on this computer.</summary>
    /// <exception cref="PdfException"><see cref="PdfError.PlatformNotSupported"/>: it was not found, is not for this system, or needs a newer processor.</exception>
    public static void Load() => NativeError.EnsureLibrary();
}
