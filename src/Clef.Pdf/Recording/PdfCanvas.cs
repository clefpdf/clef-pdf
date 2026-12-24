using System;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using Clef.Pdf.Native;

namespace Clef.Pdf;

/// <summary>A place in the recording of a canvas, from <see cref="PdfCanvas.Mark"/>.</summary>
public readonly struct PdfMark
{
    internal readonly PdfCanvas? Canvas;
    internal readonly int Index;
    internal readonly int Serial;

    internal PdfMark(PdfCanvas canvas, int index, int serial)
    {
        Canvas = canvas;
        Index = index;
        Serial = serial;
    }
}

/// <summary>
/// Records what is drawn on a page, block or template. Units are points, the origin is top left, and y goes down. Any thread may draw, but
/// only one at a time.
/// </summary>
/// <remarks>
/// Drawing writes into native memory that belongs to the document and is used again for the next page. It allocates no managed memory. A
/// wrong call throws an exception and leaves the recording as it was.
/// </remarks>
public abstract partial class PdfCanvas
{
    // A positive number is the count of threads that copy this block at the moment.
    private const int Idle = 0;
    private const int InUse = -1;

    /// <summary>Glyphs that <see cref="AddGlyphs"/> has handed out are not in the recording yet.</summary>
    private const int GlyphsOpen = -2;

    // From here on it is closed.
    private const int Finished = -3;
    private const int Discarded = -4;
    private const int ClosedWithDocument = -5;

    private int state;
    private Recording? recording;

    private protected PdfCanvas(Document document)
    {
        Document = document;
        document.Open(this);
    }

    /// <summary>For <see cref="Clef.Pdf.Document"/> only.</summary>
    internal void Take(Recording first) => recording = first;

    internal Document Document { get; }

    /// <summary>It can still be drawn on.</summary>
    internal bool IsOpen => Volatile.Read(ref state) > Finished;

    /// <summary>For tests.</summary>
    internal unsafe byte[] Records => new ReadOnlySpan<byte>(recording!.Start, recording.Length).ToArray();

    /// <summary>For <see cref="Clef.Pdf.Document"/> only.</summary>
    internal int IndexInDocument { get; set; }

    // ---- One user at a time ----

    /// <summary>Takes the recording for this thread until <see cref="Exit"/>. All drawing passes here once.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private protected Recording Enter()
    {
        if (Interlocked.CompareExchange(ref state, InUse, Idle) != Idle)
            EnterSlowly(keepGlyphs: true);

        return recording!;
    }

    /// <summary>The same, but glyphs that <see cref="AddGlyphs"/> has handed out are dropped.</summary>
    private protected Recording EnterWithoutGlyphs()
    {
        if (Interlocked.CompareExchange(ref state, InUse, Idle) != Idle)
            EnterSlowly(keepGlyphs: false);

        return recording!;
    }

    // Also keeps this object, and with it the native memory, alive until here.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private protected void Exit() => Volatile.Write(ref state, Idle);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EnterSlowly(bool keepGlyphs)
    {
        if (Interlocked.CompareExchange(ref state, InUse, GlyphsOpen) != GlyphsOpen)
        {
            ThrowUnusable(Volatile.Read(ref state));
            return;
        }

        try
        {
            CloseGlyphs(recording!, keepGlyphs);
        }
        catch
        {
            Exit();
            throw;
        }
    }

    [DoesNotReturn]
    private void ThrowUnusable(int seen)
    {
        var name = GetType().Name;

        throw seen switch
        {
            Finished => new InvalidOperationException($"This {name} is finished. What is drawn on it now would be lost."),
            Discarded => new ObjectDisposedException(name),
            ClosedWithDocument => new ObjectDisposedException(name, "The document is finished or disposed."),
            _ => new InvalidOperationException($"Two threads use the same {name} at the same time, or a handler draws on it while it is being used."),
        };
    }

    /// <summary>For reading; several threads may do that at the same time.</summary>
    private Recording EnterShared()
    {
        while (true)
        {
            var seen = Volatile.Read(ref state);

            if (seen >= 0)
            {
                if (Interlocked.CompareExchange(ref state, seen + 1, seen) == seen)
                    return recording!;
            }
            else if (seen == GlyphsOpen)
            {
                Enter();
                Exit();
            }
            else
            {
                ThrowUnusable(seen);
            }
        }
    }

    private void ExitShared() => Interlocked.Decrement(ref state);

    /// <summary>Takes the recording away for good. The caller has it from <see cref="Enter"/>.</summary>
    /// <param name="newState">Why the canvas cannot be used any more.</param>
    /// <param name="rest">The recording, unless somebody else has it now.</param>
    private void Leave(int newState, Recording? rest)
    {
        recording = null;
        Volatile.Write(ref state, newState);
        Document.Close(this);

        if (rest != null)
            Document.Return(rest);

        Left();
    }

    /// <summary>The canvas is finished or discarded.</summary>
    private protected virtual void Left()
    {
    }

    /// <summary>Ends the recording and delivers it. If that fails before the recording was changed, the canvas is as before.</summary>
    private protected void HandOver()
    {
        Recording? content = Enter();

        try
        {
            content.Close();
            Deliver(ref content);
        }
        catch
        {
            if (content is { IsConsumed: false })
                Exit();
            else
                Leave(Discarded, content);

            throw;
        }

        Leave(Finished, content);
    }

    /// <summary>Puts the content into the file.</summary>
    /// <param name="content">Becomes null when somebody else has it from now on.</param>
    private protected virtual void Deliver(ref Recording? content) => throw new NotSupportedException();

    /// <summary>Returns false when it is finished or discarded already.</summary>
    private protected bool TryDiscard()
    {
        if (Volatile.Read(ref state) is Finished or Discarded or ClosedWithDocument)
            return false;

        Leave(Discarded, EnterWithoutGlyphs());
        return true;
    }

    /// <summary>When another thread is drawing right now, the memory is left to the garbage collector.</summary>
    internal void CloseWithDocument()
    {
        if (Interlocked.CompareExchange(ref state, ClosedWithDocument, Idle) == Idle || Interlocked.CompareExchange(ref state, ClosedWithDocument, GlyphsOpen) == GlyphsOpen)
        {
            recording!.Dispose();
            recording = null;
        }
    }

    // ---- State ----

    /// <summary>Keeps the matrix and the clip for <see cref="Restore"/>.</summary>
    /// <returns>The number for <see cref="RestoreTo"/>.</returns>
    public int Save()
    {
        var r = Enter();

        try
        {
            var depth = r.Depth;
            r.Save();
            return depth;
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Brings back the matrix and the clip of the last <see cref="Save"/>. What is still saved at the end of a page, block or layer ends with it.</summary>
    /// <exception cref="InvalidOperationException">There is no Save, or a layer has begun since.</exception>
    public void Restore()
    {
        var r = Enter();

        try
        {
            r.Restore();
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Brings back the matrix and the clip of an earlier <see cref="Save"/>, whatever has been saved since.</summary>
    /// <param name="depth">The number that Save returned.</param>
    /// <exception cref="InvalidOperationException">A layer has begun since.</exception>
    public void RestoreTo(int depth)
    {
        if (depth < 0)
            throw new ArgumentOutOfRangeException(nameof(depth));

        var r = Enter();

        try
        {
            r.RestoreTo(depth);
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Moves, scales, turns or skews what is drawn from now on. The matrix applies before those given earlier.</summary>
    /// <param name="matrix">From the new coordinates to the current ones.</param>
    public void Transform(in Matrix3x2 matrix)
    {
        var r = Enter();

        try
        {
            var next = matrix * r.Current;

            if (!Check.IsFinite(next))
                Check.NotFinite();

            r.SetCurrent(next);
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Moves what is drawn from now on.</summary>
    /// <param name="x">To the right.</param>
    /// <param name="y">Down.</param>
    public void Translate(float x, float y) => Transform(Matrix3x2.CreateTranslation(x, y));

    /// <summary>
    /// The product of all matrices in use: from the coordinates of drawing to those of the page, block or template. Setting it replaces them; the clip stays where it is.
    /// </summary>
    public Matrix3x2 CurrentTransform
    {
        get
        {
            var current = Enter().Current;
            Exit();
            return current;
        }
        set
        {
            if (!Check.IsFinite(value))
                Check.NotFinite();

            Enter().SetCurrent(value);
            Exit();
        }
    }

    /// <summary>Whether nothing has been drawn. Matrices alone do not count.</summary>
    public bool IsEmpty
    {
        get
        {
            var empty = Enter().Length == 0;
            Exit();
            return empty;
        }
    }

    // ---- Clip ----

    /// <summary>Limits drawing to a rectangle, inside of the clip so far. <see cref="Restore"/> ends it.</summary>
    /// <param name="rectangle">Moves with the matrix that is current now.</param>
    public unsafe void ClipRectangle(in PdfRect rectangle)
    {
        if (!rectangle.IsFinite || !Check.IsFinite(rectangle.Right, rectangle.Bottom))
            Check.NotFinite();

        var r = Enter();

        try
        {
            var body = (uint*)r.AddClip(52);
            body[0] = (uint)PdfFillRule.NonZero;
            body[1] = 5;
            body[2] = 8;
            body[3] = (uint)PdfPathVerb.Move | (uint)PdfPathVerb.Line << 8 | (uint)PdfPathVerb.Line << 16 | (uint)PdfPathVerb.Line << 24;
            body[4] = (uint)PdfPathVerb.Close;
            var numbers = (float*)(body + 5);
            numbers[0] = numbers[6] = rectangle.X;
            numbers[1] = numbers[3] = rectangle.Y;
            numbers[2] = numbers[4] = rectangle.Right;
            numbers[5] = numbers[7] = rectangle.Bottom;
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Limits drawing to the inside of a path, inside of the clip so far. <see cref="Restore"/> ends it.</summary>
    /// <param name="path">Moves with the matrix that is current now. An empty path leaves nothing to draw on.</param>
    /// <param name="rule">What is inside of the path.</param>
    public unsafe void ClipPath(PdfPath path, PdfFillRule rule = PdfFillRule.NonZero)
    {
        Check.NotNull(path, nameof(path));
        CheckRule(rule);
        var verbs = path.Verbs;
        var numbers = path.Numbers;
        var r = Enter();

        try
        {
            var body = r.AddClip(Check.Length(12 + PathLength(verbs, numbers)));
            ((uint*)body)[0] = (uint)rule;
            ((uint*)body)[1] = (uint)verbs.Length;
            ((uint*)body)[2] = (uint)numbers.Length;
            WritePath(body + 12, verbs, numbers);
        }
        finally
        {
            Exit();
        }
    }

    // ---- Layers ----

    /// <summary>
    /// What follows is drawn on a transparent sheet, and <see cref="EndLayer"/> puts the sheet on the page as a whole. So overlapping shapes do
    /// not show through each other. The end also brings back the matrix and the clip.
    /// </summary>
    /// <param name="opacity">Of the sheet, from 0 to 1.</param>
    /// <param name="blend">How the sheet mixes with what is below.</param>
    /// <param name="bounds">What is outside may be cut off. Null: no limit.</param>
    /// <param name="isolated">False: blend modes inside also see what is below the sheet.</param>
    public unsafe void BeginLayer(float opacity = 1, PdfBlendMode blend = PdfBlendMode.Normal, PdfRect? bounds = null, bool isolated = true)
    {
        var alpha = Check.Opacity(opacity);
        PdfFill.CheckBlend(blend);
        var box = bounds.GetValueOrDefault();

        if (bounds.HasValue && (!box.IsFinite || !Check.IsFinite(box.Right, box.Bottom)))
            Check.NotFinite();

        var r = Enter();

        try
        {
            var body = r.BeginLayer();
            WriteBox(body, box);
            ((uint*)body)[4] = alpha;
            ((uint*)body)[5] = (uint)blend;
            ((uint*)body)[6] = (bounds.HasValue ? 1u : 0) | (isolated ? 2u : 0);
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>
    /// What follows until <see cref="EndLayer"/> is not shown; it says where the layer is. Once in a layer, after its content. Starts with the matrix
    /// and clip of <see cref="BeginLayer"/>.
    /// </summary>
    /// <param name="kind">How the mask is read.</param>
    public void BeginMask(PdfMaskKind kind = PdfMaskKind.Alpha)
    {
        if ((uint)kind > 1)
            throw new ArgumentOutOfRangeException(nameof(kind));

        var r = Enter();

        try
        {
            r.BeginMask(kind);
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Ends the layer, and everything that was saved inside of it.</summary>
    public void EndLayer()
    {
        var r = Enter();

        try
        {
            r.EndLayer();
        }
        finally
        {
            Exit();
        }
    }

    // ---- Marks ----

    /// <summary>
    /// Remembers the recording as it is now, for <see cref="RollBack"/>. Costs a few numbers and copies nothing, so it can be used for every
    /// line or row that may turn out not to fit.
    /// </summary>
    public PdfMark Mark()
    {
        var r = Enter();

        try
        {
            var (index, serial) = r.Mark();
            return new PdfMark(this, index, serial);
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>
    /// Takes back everything since a mark: what was drawn, matrix, clip, layers, links. The file is then the same as if it had never been drawn. The
    /// mark can be used again; later marks cannot.
    /// </summary>
    /// <param name="mark">From <see cref="Mark"/> of this canvas.</param>
    public void RollBack(PdfMark mark)
    {
        CheckMark(mark);
        var r = EnterWithoutGlyphs();

        try
        {
            CheckMark(r, mark);
            r.RollBack(mark.Index);
        }
        finally
        {
            Exit();
        }
    }

    private void CheckMark(PdfMark mark)
    {
        if (!ReferenceEquals(mark.Canvas, this))
            throw new ArgumentException("The mark is from another page or block.", nameof(mark));
    }

    private static void CheckMark(Recording r, PdfMark mark)
    {
        if (!r.HasMark(mark.Index, mark.Serial))
            throw new InvalidOperationException("The mark does not exist any more: the canvas was cleared, or rolled back to an earlier mark.");
    }

    // ---- Records ----

    private static void CheckRule(PdfFillRule rule)
    {
        if ((uint)rule > 1)
            throw new ArgumentOutOfRangeException(nameof(rule));
    }

    private static unsafe void WriteBox(byte* body, in PdfRect box)
    {
        var numbers = (float*)body;
        numbers[0] = box.X;
        numbers[1] = box.Y;
        numbers[2] = box.Width;
        numbers[3] = box.Height;
    }

    private static long PathLength(ReadOnlySpan<PdfPathVerb> verbs, ReadOnlySpan<float> numbers) => ((verbs.Length + 3L) & ~3L) + 4L * numbers.Length;

    private static unsafe void WritePath(byte* body, ReadOnlySpan<PdfPathVerb> verbs, ReadOnlySpan<float> numbers)
    {
        var padded = (verbs.Length + 3) & ~3;

        if (padded > 0)
            ((uint*)(body + padded))[-1] = 0;

        verbs.CopyTo(new Span<PdfPathVerb>(body, verbs.Length));
        numbers.CopyTo(new Span<float>(body + padded, numbers.Length));
    }
}
