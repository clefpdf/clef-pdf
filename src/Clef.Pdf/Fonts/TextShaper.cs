using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Clef.Pdf.Native;

namespace Clef.Pdf;

/// <summary>A glyph of a shaped text.</summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct ShapedGlyph
{
    // The layout of clefw_shaped_glyph.
    private readonly uint id;
    private readonly int cluster;
    private readonly int xAdvance;
    private readonly int yAdvance;
    private readonly int xOffset;
    private readonly int yOffset;

    /// <summary>The glyph id. A damaged font can name glyphs that it does not have.</summary>
    public uint Id => id;

    /// <summary>The first UTF-16 unit of the text that it belongs to. Glyphs with the same number belong together.</summary>
    public int Cluster => cluster;

    /// <summary>The width, in 1/<see cref="PdfFont.ShapingScale"/> em.</summary>
    public int XAdvance => xAdvance;

    /// <summary>0 for horizontal text.</summary>
    public int YAdvance => yAdvance;

    /// <summary>How far it is moved to the right.</summary>
    public int XOffset => xOffset;

    /// <summary>How far it is moved up.</summary>
    public int YOffset => yOffset;
}

/// <summary>
/// Turns text into glyphs with HarfBuzz: ligatures, kerning, joined letters. Used by one thread at a time; make one for each thread and keep
/// it, because it keeps its working memory.
/// </summary>
/// <remarks>
/// A text may mix directions and scripts: Latin words and numbers inside of Arabic run from left to right (UAX 9), and each script is shaped by its own rules. The
/// shaper keeps the last few fonts in memory that it has used, also when they are disposed.
/// </remarks>
public sealed unsafe class TextShaper : IDisposable
{
    private readonly RunShaper runs;

    // Copies for ShapedText.Glyphs. Managed memory, because a span may live longer than the result it shows.
    private ShapedGlyph[] copies = [];
    private int copiedVersion;
    private TextPiece[] pieces = [];

    private int version;
    private int inUse;

    /// <summary>Creates a shaper.</summary>
    public TextShaper()
    {
        NativeError.EnsureLibrary();
        runs = new RunShaper();
    }

    /// <summary>Shapes a text. Tabs and line breaks in it are shown as spaces.</summary>
    /// <param name="font">The font.</param>
    /// <param name="text">The text.</param>
    /// <param name="options">Direction, language, features.</param>
    /// <returns>A view of the shaper's memory. After the next call with this shaper, using it throws an exception.</returns>
    public ShapedText Shape(PdfFont font, ReadOnlySpan<char> text, scoped in ShapingOptions options = default)
    {
        Check.NotNull(font, nameof(font));
        Enter();

        try
        {
            version++;
            return new ShapedText(this, version, font, text, runs.Shape(font, text, options));
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Frees the memory. Results can no longer be used.</summary>
    public void Dispose()
    {
        for (;;)
        {
            var current = Volatile.Read(ref inUse);
            if (current == -1)
                return;
            if (current != 0)
                ThrowInUse();
            if (Interlocked.CompareExchange(ref inUse, -1, 0) == 0)
                break;
        }

        version++;
        runs.Dispose();
    }

    // ---- For ShapedText ----

    /// <summary>Keeps the result valid until <see cref="Exit"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Enter(int resultVersion)
    {
        var previous = Interlocked.CompareExchange(ref inUse, 1, 0);
        if (previous != 0)
        {
            if (previous == -1)
                ThrowOld();
            ThrowInUse();
        }

        if (resultVersion != version || runs.IsDisposed)
            ThrowOld();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Exit() => Volatile.Write(ref inUse, 0);

    internal bool IsCurrent(int resultVersion) => resultVersion == version;

    /// <summary>The caller has called <see cref="Enter(int)"/>.</summary>
    internal ReadOnlySpan<ShapedGlyph> Copy(scoped in GlyphRun run)
    {
        if (copiedVersion != version)
        {
            if (copies.Length < run.Count)
                copies = new ShapedGlyph[Math.Max(run.Count, copies.Length * 2)];

            foreach (ref readonly var piece in run.Arrange(0, run.Count, 0, 0, ref pieces))
            {
                for (var i = piece.Start; i < piece.End; i++)
                    copies[piece.IsRightToLeft ? piece.Before + piece.End - 1 - i : piece.Before + i - piece.Start] = *run.At(i);
            }

            copiedVersion = version;
        }

        return copies.AsSpan(0, run.Count);
    }

    private void Enter()
    {
        var previous = Interlocked.CompareExchange(ref inUse, 1, 0);
        if (previous != 0)
        {
            if (previous == -1)
                throw new ObjectDisposedException(nameof(TextShaper));
            ThrowInUse();
        }

        if (runs.IsDisposed)
        {
            Exit();
            throw new ObjectDisposedException(nameof(TextShaper));
        }
    }

    private static void ThrowInUse() => throw new InvalidOperationException("Two threads use the same TextShaper at the same time. Make one for each thread.");

    private void ThrowOld()
    {
        Exit();

        if (runs.IsDisposed)
            throw new ObjectDisposedException(nameof(TextShaper));

        throw new InvalidOperationException("This ShapedText is out of date: its TextShaper has shaped another text since.");
    }
}
