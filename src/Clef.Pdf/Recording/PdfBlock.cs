using System;

namespace Clef.Pdf;

/// <summary>
/// A piece of content that can be moved: a table row that may go to the next page, a header that every page repeats. It is drawn like a page, with its
/// origin at 0, 0, and copied to its place by <see cref="PdfCanvas.DrawBlock(PdfBlock, float, float)"/>. It is not tied to a page and can be drawn any number of times.
/// </summary>
public sealed class PdfBlock : PdfCanvas, IDisposable
{
    internal PdfBlock(Document document) : base(document)
    {
    }

    /// <summary>Makes it empty again and keeps its memory. Marks can no longer be used.</summary>
    public void Clear()
    {
        EnterWithoutGlyphs().Reset();
        Exit();
    }

    /// <summary>Gives the memory back to the document.</summary>
    public void Dispose() => TryDiscard();
}
