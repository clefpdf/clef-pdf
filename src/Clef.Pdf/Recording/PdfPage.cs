using System;

namespace Clef.Pdf;

/// <summary>A writer or renderer, for its pages and templates.</summary>
internal interface IPageOwner
{
    /// <summary>Takes the content of a page. When it throws, the page is lost if <see cref="Recording.IsConsumed"/>, else nothing has happened.</summary>
    /// <param name="page">The page.</param>
    /// <param name="content">Becomes null when the owner keeps it.</param>
    void Add(PdfPage page, ref Recording? content);

    /// <summary>The page is finished or discarded.</summary>
    void Closed(PdfPage page);

    /// <summary>The same as <see cref="Add"/>, for a template.</summary>
    void Fill(PdfTemplate template, ref Recording? content);
}

/// <summary>
/// A page that is being drawn, from <see cref="PdfWriter.BeginPage"/> or <see cref="PageRenderer.BeginPage"/>. Several pages of a document may be open at the same time;
/// their order in the file is that of <see cref="Finish"/>.
/// </summary>
public sealed class PdfPage : PdfCanvas
{
    private readonly IPageOwner owner;
    private float width, height;

    /// <summary>
    /// The width in points. It can be changed until the page is finished, also after something was drawn: nothing moves, and what lies outside at the end is not seen.
    /// </summary>
    public float Width
    {
        get => width;
        set => SetSize(value, height);
    }

    /// <summary>The height in points. Can be changed like <see cref="Width"/>, for a page that becomes as high as its content.</summary>
    public float Height
    {
        get => height;
        set => SetSize(width, value);
    }

    internal PdfPage(Document document, IPageOwner owner, float width, float height) : base(document)
    {
        this.owner = owner;
        (this.width, this.height) = (width, height);
    }

    private void SetSize(float newWidth, float newHeight)
    {
        PdfWriter.CheckSize(newWidth, newHeight, Document.IsPdfA);
        Enter();
        (width, height) = (newWidth, newHeight);
        Exit();
    }

    /// <summary>
    /// Adds the page to the file as the next one. The object cannot be used any more. Counts as a call on the <see cref="PdfWriter"/>.
    /// </summary>
    /// <remarks>With <see cref="PdfWriterOptions.MaxParallelism"/> above 1, it may also throw the failure of an earlier page.</remarks>
    /// <exception cref="InvalidOperationException">A layer is still open, or the page is from a <see cref="PageRenderer"/>.</exception>
    public void Finish()
    {
        if (owner is PageRenderer)
            throw new InvalidOperationException("A page of a PageRenderer is finished by Render.");

        HandOver();
    }

    /// <summary>Drops the page. Nothing happens when it is finished or discarded already.</summary>
    public void Discard() => TryDiscard();

    /// <summary>Gives the recording to the owner.</summary>
    internal new void HandOver() => base.HandOver();

    private protected override void Deliver(ref Recording? content) => owner.Add(this, ref content);

    private protected override void Left() => owner.Closed(this);
}
