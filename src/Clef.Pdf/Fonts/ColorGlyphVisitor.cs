using System;
using System.Collections.Generic;
using Clef.Pdf.Native;

namespace Clef.Pdf;

/// <summary>
/// Receives the parts of a glyph with colors of its own, from bottom to top; for output that is not a <see cref="PdfCanvas"/>. See <see cref="PdfFont.VisitColorGlyph"/>.
/// Coordinates are in em, y down, with the origin of the glyph on the baseline at 0, 0. The calls are balanced: each <see cref="Save"/> has its <see cref="Restore"/>.
/// </summary>
public abstract class ColorGlyphVisitor
{
    /// <summary>Keeps the clip for <see cref="Restore"/>.</summary>
    public abstract void Save();

    /// <summary>Brings back the clip of the last <see cref="Save"/> that is still open.</summary>
    public abstract void Restore();

    /// <summary>Limits drawing to the inside of a path, inside of the clip so far.</summary>
    /// <param name="path">Read it during the call; its content changes afterwards.</param>
    /// <param name="rule">What is inside of the path.</param>
    public abstract void ClipPath(PdfPath path, PdfFillRule rule);

    /// <summary>Fills a path.</summary>
    /// <param name="path">Read it during the call; its content changes afterwards.</param>
    /// <param name="fill">Color or gradient.</param>
    /// <param name="rule">What is inside of the path.</param>
    public abstract void FillPath(PdfPath path, in PdfFill fill, PdfFillRule rule);

    /// <summary>Draws a picture. Such a glyph consists of nothing else.</summary>
    /// <param name="file">A PNG file, valid during the call.</param>
    /// <param name="box">The picture is stretched to it.</param>
    /// <param name="opacity">From 0 to 1.</param>
    public abstract void DrawPicture(ReadOnlySpan<byte> file, in PdfRect box, float opacity);

    /// <summary>What follows until <see cref="EndLayer"/> is drawn on a transparent sheet, which is then drawn as a whole, inside of the clip that there is now.</summary>
    /// <param name="opacity">Of the sheet, from 0 to 1.</param>
    /// <param name="blend">How the sheet mixes with what is below.</param>
    /// <param name="bounds">What is outside may be cut off. Null: no limit.</param>
    /// <param name="isolated">False: blend modes inside also see what is below the sheet.</param>
    public abstract void BeginLayer(float opacity, PdfBlendMode blend, PdfRect? bounds, bool isolated);

    /// <summary>What follows until <see cref="EndLayer"/> is not shown; it says where the layer is. At most once in a layer.</summary>
    /// <param name="kind">What of it counts.</param>
    public abstract void BeginMask(PdfMaskKind kind);

    /// <summary>Ends the last <see cref="BeginLayer"/> that is still open, and brings back its clip.</summary>
    public abstract void EndLayer();

    /// <summary>Reads the records of clefw_face_paint.</summary>
    internal unsafe void Visit(byte* records, int length, ReadOnlySpan<byte> picture)
    {
        var path = new PdfPath();
        var gradients = new List<PdfGradient>();

        for (int at = 0, bodyLength; at < length; at += Recording.HeadLength + bodyLength)
        {
            var body = records + at + Recording.HeadLength;
            var integers = (uint*)body;
            var numbers = (float*)body;
            bodyLength = ((int*)(records + at))[1];

            switch (*(Op*)(records + at))
            {
                case Op.Save:
                    Save();
                    break;
                case Op.Restore:
                    Restore();
                    break;
                case Op.Clip:
                    ReadPath(body + 12, integers[1], integers[2]);
                    ClipPath(path, (PdfFillRule)integers[0]);
                    break;
                case Op.Rectangle:
                    path.Clear().AddRectangle(numbers[0], numbers[1], numbers[2], numbers[3]);
                    FillPath(path, new PdfColor(integers[4]), PdfFillRule.NonZero);
                    break;
                case Op.Gradient:
                    gradients.Add(PdfGradient.Read(body));
                    break;
                case Op.Path:
                    // Never with a line or dashes.
                    ReadPath(body + 48, integers[10], integers[11]);
                    var color = new PdfColor(integers[0]);
                    var blend = (PdfBlendMode)integers[2];
                    FillPath(path, integers[1] == 0 ? new PdfFill(color, blend) : new PdfFill(gradients[(int)integers[1] - 1], color.A / 255f, blend),
                        (integers[3] & 4) != 0 ? PdfFillRule.EvenOdd : PdfFillRule.NonZero);
                    break;
                case Op.ImageBlend:
                    DrawPicture(picture, new PdfRect(numbers[1], numbers[2], numbers[3], numbers[4]), integers[5] / 255f);
                    break;
                case Op.Layer:
                    BeginLayer(integers[4] / 255f, (PdfBlendMode)integers[5], (integers[6] & 1) != 0 ? new PdfRect(numbers[0], numbers[1], numbers[2], numbers[3]) : null, (integers[6] & 2) != 0);
                    break;
                case Op.LayerMask:
                    BeginMask((PdfMaskKind)integers[0]);
                    break;
                case Op.LayerEnd:
                    EndLayer();
                    break;
            }
        }

        void ReadPath(byte* from, uint verbCount, uint numberCount) =>
            path.Set(new ReadOnlySpan<PdfPathVerb>(from, (int)verbCount), new ReadOnlySpan<float>(from + ((verbCount + 3) & ~3u), (int)numberCount));
    }
}
