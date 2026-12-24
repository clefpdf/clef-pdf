using System;

namespace Clef.Pdf;

/// <summary>Content that is written once and shown on any number of pages, before or after it is filled: the 12 of "page 3 of 12", a logo, a letterhead.</summary>
/// <remarks>
/// It may show templates that were made before it, up to 8 inside each other, and no links or destinations. A template that is shown somewhere must be filled before the
/// document is finished. It takes no memory for its content until <see cref="Content"/> is used, so there can be one for each page.
/// </remarks>
public sealed class PdfTemplate
{
    private readonly IPageOwner owner;
    private readonly object gate = new();
    private TemplateCanvas? content;

    internal PdfTemplate(Document document, IPageOwner owner, uint number)
    {
        Document = document;
        this.owner = owner;
        Number = number;
    }

    internal Document Document { get; }

    /// <summary>In TEMPLATE records.</summary>
    internal uint Number { get; }

    /// <summary>What it shows. The origin is the point that is given when the template is drawn; what is farther from it than 32,000 points is cut off.</summary>
    public PdfCanvas Content => Canvas;

    private TemplateCanvas Canvas
    {
        get
        {
            lock (gate)
                return content ??= new TemplateCanvas(this);
        }
    }

    /// <summary>Ends the content. It cannot be changed any more. Counts as a call on the <see cref="PdfWriter"/>.</summary>
    /// <remarks>With <see cref="PdfWriterOptions.MaxParallelism"/> above 1, it may also throw the failure of an earlier page.</remarks>
    public void Finish() => Canvas.Finish();

    /// <summary>Takes the content of a block, after what was drawn on <see cref="Content"/>, and ends the content.</summary>
    /// <param name="block">From the same document. It stays as it is.</param>
    public void Finish(PdfBlock block)
    {
        var canvas = Canvas;
        var mark = canvas.Mark();
        canvas.DrawBlock(block, 0, 0);

        try
        {
            canvas.Finish();
        }
        catch when (canvas.IsOpen)
        {
            // Otherwise another try would draw the block twice.
            canvas.RollBack(mark);
            throw;
        }
    }

    private sealed class TemplateCanvas(PdfTemplate template) : PdfCanvas(template.Document)
    {
        public void Finish() => HandOver();

        private protected override void Deliver(ref Recording? content) => template.owner.Fill(template, ref content);

        private protected override void CheckNested(uint number)
        {
            if (number >= template.Number)
                throw new ArgumentException("A template can only show templates that were created before it.");
        }

        private protected override void CheckLinks() => throw new InvalidOperationException("A template cannot have links or destinations. Put them on the pages.");
    }
}
