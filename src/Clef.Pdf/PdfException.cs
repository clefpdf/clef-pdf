using System;

namespace Clef.Pdf;

/// <summary>What went wrong, for <see cref="PdfException"/>.</summary>
public enum PdfError
{
    /// <summary>A fault inside of the library.</summary>
    Internal,

    /// <summary>A font, picture or PDF file that is damaged or of a kind that cannot be used.</summary>
    InvalidData,

    /// <summary>The system refused memory, or one document needs more than 2 GiB of it.</summary>
    OutOfMemory,

    /// <summary>A PDF file of 4 GiB or more, or a page or picture beyond its limit.</summary>
    TooLarge,

    /// <summary>Something that this version or the chosen kind of document does not allow.</summary>
    NotSupported,

    /// <summary>There is no native library for this system, or it does not fit the CPU or this version of the package.</summary>
    PlatformNotSupported,
}

/// <summary>
/// A failure that does not come from a wrong call. Wrong calls give <see cref="ArgumentException"/>, <see cref="InvalidOperationException"/>
/// or <see cref="ObjectDisposedException"/>.
/// </summary>
public sealed class PdfException : Exception
{
    /// <summary>The kind of failure.</summary>
    public PdfError Error { get; }

    /// <summary>Creates an exception.</summary>
    /// <param name="error">The kind of failure.</param>
    /// <param name="message">A sentence for people.</param>
    /// <param name="innerException">The cause, if there is one.</param>
    public PdfException(PdfError error, string message, Exception? innerException = null) : base(message, innerException) => Error = error;
}
