using System;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Clef.Pdf.Native;

/// <summary>Status codes as exceptions, and the first call of the library.</summary>
internal static unsafe class NativeError
{
    private static volatile bool ready;

    /// <summary>Must come before any other native call: on x64 it checks the CPU.</summary>
    public static void EnsureLibrary()
    {
        if (!ready)
            Load();
    }

    private static void Load()
    {
        try
        {
            Check(NativeMethods.clefw_init(NativeMethods.AbiVersion));
            ready = true;
        }
        catch (Exception exception) when (exception is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            throw new PdfException(PdfError.PlatformNotSupported,
                "The native library clef_writer was not found, or it is not for this system. This package currently ships linux-x64 and linux-musl-x64 (64-bit processes).",
                exception);
        }
    }

    /// <summary>For every call of the library.</summary>
    public static void Check(int status)
    {
        if (status != 0)
            Throw((Status)status);
    }

    [DoesNotReturn]
    private static void Throw(Status status) => throw Create(status);

    /// <summary>What the last call on this thread that failed says.</summary>
    public static string LastText()
    {
        const int MaxText = 1024;
        var text = stackalloc byte[MaxText];
        return Encoding.UTF8.GetString(text, (int)NativeMethods.clefw_last_error(text, MaxText));
    }

    /// <summary>For the last call on this thread, which has failed with this status.</summary>
    public static Exception Create(Status status)
    {
        if (status == Status.Handle)
            return new ObjectDisposedException(null, "The object is disposed.");

        var text = LastText();
        var error = status switch
        {
            Status.Memory => PdfError.OutOfMemory,
            Status.Format => PdfError.InvalidData,
            Status.Limit => PdfError.TooLarge,
            Status.Unsupported => PdfError.NotSupported,
            Status.Cpu or Status.Version => PdfError.PlatformNotSupported,
            _ => PdfError.Internal,
        };

        if (text.Length == 0)
            text = "no details";

        return new PdfException(error, error switch
        {
            PdfError.Internal => $"The PDF library failed ({status}): {text}",
            PdfError.OutOfMemory => $"Not enough memory: {text}",
            _ => char.ToUpperInvariant(text[0]) + text.Substring(1),
        });
    }
}
