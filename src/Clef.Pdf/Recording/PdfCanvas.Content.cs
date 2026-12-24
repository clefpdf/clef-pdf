using System;
using System.Numerics;
using System.Text;
using Clef.Pdf.Native;

namespace Clef.Pdf;

public abstract unsafe partial class PdfCanvas
{
    // ---- Images ----

    /// <summary>Draws the stored pixels of an image, stretched to a box.</summary>
    /// <param name="image">From this document. Its <see cref="PdfImage.Orientation"/> is not applied.</param>
    /// <param name="x">The left side.</param>
    /// <param name="y">The top side, where the first row is.</param>
    /// <param name="width">The width.</param>
    /// <param name="height">The height.</param>
    /// <param name="opacity">From 0 to 1.</param>
    /// <param name="blend">How it mixes with what is below.</param>
    public void DrawImage(PdfImage image, float x, float y, float width, float height, float opacity = 1, PdfBlendMode blend = PdfBlendMode.Normal)
    {
        var alpha = CheckImage(image, x, y, width, height, opacity, blend);
        var r = Enter();

        try
        {
            AddImage(r, image, new PdfRect(x, y, width, height), alpha, blend);
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Draws an image the way the camera was held (<see cref="PdfImage.Orientation"/>), stretched to a box.</summary>
    /// <param name="image">From this document. <see cref="PdfImage.DisplayWidth"/> and <see cref="PdfImage.DisplayHeight"/> have its proportions.</param>
    /// <param name="x">The left side.</param>
    /// <param name="y">The top side.</param>
    /// <param name="width">The width.</param>
    /// <param name="height">The height.</param>
    /// <param name="opacity">From 0 to 1.</param>
    /// <param name="blend">How it mixes with what is below.</param>
    public void DrawImageUpright(PdfImage image, float x, float y, float width, float height, float opacity = 1, PdfBlendMode blend = PdfBlendMode.Normal)
    {
        var alpha = CheckImage(image, x, y, width, height, opacity, blend);
        var r = Enter();

        try
        {
            if (image.Orientation == 1)
            {
                AddImage(r, image, new PdfRect(x, y, width, height), alpha, blend);
                return;
            }

            var before = r.Current;
            SetMatrix(r, image.GetPlacement(x, y, width, height));

            try
            {
                AddImage(r, image, new PdfRect(0, 0, 1, 1), alpha, blend);
            }
            finally
            {
                r.SetCurrent(before);
            }
        }
        finally
        {
            Exit();
        }
    }

    private uint CheckImage(PdfImage image, float x, float y, float width, float height, float opacity, PdfBlendMode blend)
    {
        Check.NotNull(image, nameof(image));

        if (!ReferenceEquals(image.Document, Document))
            throw new ArgumentException("The image belongs to another document.", nameof(image));

        if (image.IsRemoved)
            throw new ObjectDisposedException(nameof(PdfImage), "The image was removed.");

        if (!Check.IsFinite(x, y, width, height))
            Check.NotFinite();

        PdfFill.CheckBlend(blend);
        return Check.Opacity(opacity);
    }

    private static void AddImage(Recording r, PdfImage image, in PdfRect box, uint alpha, PdfBlendMode blend)
    {
        var plain = alpha == 255 && blend == PdfBlendMode.Normal;
        var body = r.Add(plain ? Op.Image : Op.ImageBlend, plain ? 20 : 28);
        *(uint*)body = image.Number;
        WriteBox(body + 4, box);

        if (!plain)
        {
            ((uint*)body)[5] = alpha;
            ((uint*)body)[6] = (uint)blend;
        }
    }

    // ---- Templates ----

    /// <summary>Shows a template, which may still be empty.</summary>
    /// <param name="template">From this document.</param>
    /// <param name="x">Where its origin goes.</param>
    /// <param name="y">Where its origin goes.</param>
    public void DrawTemplate(PdfTemplate template, float x, float y)
    {
        CheckTemplate(template);

        if (!Check.IsFinite(x, y))
            Check.NotFinite();

        var r = Enter();

        try
        {
            AddTemplate(r, template, x, y);
        }
        finally
        {
            Exit();
        }
    }

    /// <summary>Shows a template, which may still be empty.</summary>
    /// <param name="template">From this document.</param>
    /// <param name="matrix">From its coordinates to the current ones.</param>
    public void DrawTemplate(PdfTemplate template, in Matrix3x2 matrix)
    {
        CheckTemplate(template);
        var r = Enter();

        try
        {
            var before = r.Current;
            SetMatrix(r, matrix);

            try
            {
                AddTemplate(r, template, 0, 0);
            }
            finally
            {
                r.SetCurrent(before);
            }
        }
        finally
        {
            Exit();
        }
    }

    private void CheckTemplate(PdfTemplate template)
    {
        Check.NotNull(template, nameof(template));

        if (!ReferenceEquals(template.Document, Document))
            throw new ArgumentException("The template belongs to another document.", nameof(template));

        CheckNested(template.Number);
    }

    /// <summary>A template may only show those that were made before it, so none contains itself.</summary>
    /// <param name="number">Of the last one that would be inside.</param>
    private protected virtual void CheckNested(uint number)
    {
    }

    private static void AddTemplate(Recording r, PdfTemplate template, float x, float y)
    {
        var body = r.Add(Op.Template, 12);
        *(uint*)body = template.Number;
        ((float*)body)[1] = x;
        ((float*)body)[2] = y;
        r.AddedTemplate(template.Number);
    }

    // ---- Blocks ----

    /// <summary>Copies what was drawn on a block to a place of this canvas, with its links and destinations.</summary>
    /// <param name="block">From the same document. It stays as it is, and several threads can draw it at the same time.</param>
    /// <param name="x">Where its origin goes.</param>
    /// <param name="y">Where its origin goes.</param>
    public void DrawBlock(PdfBlock block, float x, float y) => DrawBlock(block, Matrix3x2.CreateTranslation(x, y));

    /// <summary>Copies what was drawn on a block to a place of this canvas, with its links and destinations.</summary>
    /// <param name="block">From the same document. It stays as it is, and several threads can draw it at the same time.</param>
    /// <param name="matrix">From its coordinates to the current ones.</param>
    public void DrawBlock(PdfBlock block, in Matrix3x2 matrix) => AddBlock(block, matrix, default);

    /// <summary>
    /// Copies what was drawn on a block to the place of a mark, below everything that was drawn since: a background whose size is known only when its content is drawn. The
    /// result is the same as if <see cref="DrawBlock(PdfBlock, float, float)"/> had been called right after <see cref="Mark"/>.
    /// </summary>
    /// <remarks>What is current now stays: matrix, clip, layers and other marks. <see cref="RollBack"/> to this mark or an earlier one takes the block back too. A second block
    /// at the same mark goes below the first.</remarks>
    /// <param name="mark">From <see cref="Mark"/> of this canvas. The matrix, clip and layer are those that were current there, also if they have ended since.</param>
    /// <param name="block">From the same document. It stays as it is, and several threads can draw it at the same time.</param>
    /// <param name="x">Where its origin goes.</param>
    /// <param name="y">Where its origin goes.</param>
    public void InsertBlock(PdfMark mark, PdfBlock block, float x, float y)
    {
        CheckMark(mark);
        AddBlock(block, Matrix3x2.CreateTranslation(x, y), mark);
    }

    /// <param name="block">The block.</param>
    /// <param name="matrix">From its coordinates to the current ones, or to those at the mark.</param>
    /// <param name="mark">Of this canvas, or the default value for the end of the recording.</param>
    private void AddBlock(PdfBlock block, in Matrix3x2 matrix, PdfMark mark)
    {
        Check.NotNull(block, nameof(block));

        if (!ReferenceEquals(block.Document, Document))
            throw new ArgumentException("The block belongs to another document.", nameof(block));

        if (ReferenceEquals(block, this))
            throw new ArgumentException("A block cannot be drawn on itself.", nameof(block));

        if (!Check.IsFinite(matrix))
            Check.NotFinite();

        PdfCanvas other = block;
        var content = other.EnterShared();

        try
        {
            if (content.HasLinks)
                CheckLinks();

            CheckNested(content.HighestTemplate);
            var r = Enter();

            try
            {
                var isInserted = mark.Canvas != null;

                if (isInserted)
                    CheckMark(r, mark);

                var place = matrix * (isInserted ? r.CurrentAt(mark.Index) : r.Current);

                if (!Check.IsFinite(place))
                    Check.NotFinite();

                if (isInserted)
                    r.Insert(mark.Index, content, place);
                else
                    r.Append(content, place);
            }
            finally
            {
                Exit();
            }
        }
        finally
        {
            other.ExitShared();
        }
    }

    private static void SetMatrix(Recording r, in Matrix3x2 matrix)
    {
        var next = matrix * r.Current;

        if (!Check.IsFinite(next))
            Check.NotFinite();

        r.SetCurrent(next);
    }

    // ---- Links ----

    /// <summary>Makes an area that opens an address.</summary>
    /// <param name="area">Moves with the matrix. The clip has no effect.</param>
    /// <param name="uri">The address, such as "https://example.com/".</param>
    public void LinkToUri(in PdfRect area, ReadOnlySpan<char> uri) => AddLink(Op.LinkUri, area, uri);

    /// <summary>Makes an area that jumps to a destination on any page, earlier or later.</summary>
    /// <param name="area">Moves with the matrix. The clip has no effect.</param>
    /// <param name="name">The name given to <see cref="AddDestination"/>.</param>
    public void LinkToDestination(in PdfRect area, ReadOnlySpan<char> name) => AddLink(Op.LinkDestination, area, name);

    /// <summary>Gives a place a name, for links and for addresses that end with #name. The last one with a name counts.</summary>
    /// <param name="name">The name.</param>
    /// <param name="x">The place.</param>
    /// <param name="y">The place; a viewer shows it at the top.</param>
    public void AddDestination(ReadOnlySpan<char> name, float x, float y)
    {
        if (!Check.IsFinite(x, y))
            Check.NotFinite();

        AddNamed(Op.Destination, new PdfRect(x, y, 0, 0), 12, name);
    }

    private void AddLink(Op op, in PdfRect area, ReadOnlySpan<char> text)
    {
        if (!area.IsFinite)
            Check.NotFinite();

        AddNamed(op, area, 20, text);
    }

    /// <summary>Two or four numbers, the length of the text, the text in UTF-8.</summary>
    private void AddNamed(Op op, in PdfRect place, int headLength, ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
            throw new ArgumentException("A link or destination needs a text.");

        CheckLinks();
        var r = Enter();

        try
        {
            fixed (char* characters = text)
            {
                // Half surrogates become U+FFFD.
                var length = Encoding.UTF8.GetByteCount(characters, text.Length);
                var body = r.Add(op, Check.Length(headLength + 4L + length) - 4 + (-length & 3));

                if (headLength == 20)
                {
                    WriteBox(body, place);
                }
                else
                {
                    ((float*)body)[0] = place.X;
                    ((float*)body)[1] = place.Y;
                }

                ((uint*)(body + headLength))[-1] = (uint)length;
                ((uint*)(body + headLength + ((length + 3) & ~3)))[-1] = 0;
                Encoding.UTF8.GetBytes(characters, text.Length, body + headLength, length);
                r.AddedLink();
            }
        }
        finally
        {
            Exit();
        }
    }

    private protected virtual void CheckLinks()
    {
    }
}
