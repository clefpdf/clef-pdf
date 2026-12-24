using System;
using System.Text;
using Clef.Pdf.Native;

namespace Clef.Pdf;

/// <summary>
/// Shapes texts for one thread at a time. The library splits a text into runs of one direction and one script, and gives them to HarfBuzz. It keeps its memory, and the
/// fonts that were used last.
/// </summary>
internal sealed unsafe class RunShaper : IDisposable
{
    private readonly BufferHandle buffer = BufferHandle.Create();

    public bool IsDisposed => buffer.IsClosed;

    public void Dispose() => buffer.Dispose();

    /// <summary>The result belongs to this object, until its next call.</summary>
    public TextResult Shape(PdfFont font, ReadOnlySpan<char> text, in ShapingOptions options)
    {
        if ((uint)options.Direction > 2)
            throw new ArgumentOutOfRangeException(nameof(options), "There is no such direction.");

        var language = options.Language is null ? [] : Encoding.UTF8.GetBytes(options.Language);

        fixed (char* characters = text)
        fixed (byte* languagePointer = language)
        fixed (FontFeature* features = options.Features.Span)
        {
            var native = new ShapeOptions
            {
                Size = (uint)sizeof(ShapeOptions),
                Flags = options.IsSingleRun ? ShapeOptions.SingleRun : 0,
                Direction = (uint)options.Direction,
                Script = options.Script is null ? 0 : ShapingOptions.ParseTag(options.Script, nameof(options)),
                Language = languagePointer,
                LanguageLength = (uint)language.Length,
                Features = features,
                FeatureCount = (uint)options.Features.Length,
            };

            // The number, because many threads shape with the same font.
            NativeError.Check(NativeMethods.clefw_shape_text(font.Face.Number, buffer, characters, (uint)text.Length, native, out var result));
            GC.KeepAlive(font);
            return result;
        }
    }

    /// <summary>Tabs and line breaks. Fonts have no glyphs for them, and the library shows them as spaces.</summary>
    public static bool IsBlank(char c) => c is >= '\t' and <= '\r' or '\u0085' or '\u2028' or '\u2029';
}
