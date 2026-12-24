using System;
using System.Buffers;
using MemoryHandleOfFramework = System.Buffers.MemoryHandle;

namespace Clef.Pdf.Native;

/// <summary>Memory of the library, for code that might dispose the owner meanwhile, such as a stream: it stays until <see cref="Dispose"/>.</summary>
internal readonly unsafe ref struct NativeView
{
    private readonly NativeHandle owner;

    public ReadOnlySpan<byte> Span { get; }

    public NativeView(NativeHandle owner, byte* data, uint length)
    {
        var count = Check.Length(length);
        var added = false;
        owner.DangerousAddRef(ref added);
        this.owner = owner;
        Span = new ReadOnlySpan<byte>(data, count);
    }

    public void Dispose() => owner.DangerousRelease();
}

/// <summary>The same as <see cref="Memory{T}"/>, for asynchronous streams. A stream that still uses it after its write operation has ended gets an exception.</summary>
internal sealed unsafe class NativeMemoryView : MemoryManager<byte>
{
    private readonly NativeHandle owner;
    private readonly HandleUse use;
    private readonly int length;
    private volatile byte* data;

    public NativeMemoryView(NativeHandle owner, byte* data, uint length)
    {
        this.owner = owner;
        this.data = data;
        this.length = Check.Length(length);
        use = new HandleUse(owner);
    }

    public override Span<byte> GetSpan() =>
        data != null ? new Span<byte>(data, length) : throw new ObjectDisposedException(null, "The stream uses memory of the PDF writer after its write operation has ended.");

    public override MemoryHandleOfFramework Pin(int elementIndex = 0)
    {
        if ((uint)elementIndex > (uint)length)
            throw new ArgumentOutOfRangeException(nameof(elementIndex));

        fixed (byte* start = GetSpan())
        {
            // Native memory does not move; what is pinned must only stay alive.
            var added = false;
            owner.DangerousAddRef(ref added);
            return new MemoryHandleOfFramework(start + elementIndex, default, this);
        }
    }

    public override void Unpin() => owner.DangerousRelease();

    protected override void Dispose(bool disposing)
    {
        data = null;

        if (disposing)
            use.Dispose();
    }
}
