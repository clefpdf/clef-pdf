using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Clef.Pdf.Native;

namespace Clef.Pdf;

/// <summary>Where the file goes. Nothing is copied, except for a stream on netstandard2.0, which knows arrays only.</summary>
internal sealed class OutputTarget
{
#if !NET8_0_OR_GREATER
    private const int ChunkLength = 1 << 16;
#endif

    private readonly Stream? stream;
    private readonly IBufferWriter<byte>? buffer;

    public OutputTarget(Stream stream)
    {
        Check.NotNull(stream, nameof(stream));

        if (!stream.CanWrite)
            throw new ArgumentException("The stream cannot be written to.", nameof(stream));

        this.stream = stream;
    }

    public OutputTarget(IBufferWriter<byte> buffer)
    {
        Check.NotNull(buffer, nameof(buffer));
        this.buffer = buffer;
    }

    public void Write(ReadOnlySpan<byte> bytes)
    {
        if (buffer != null)
        {
            buffer.Write(bytes);
            return;
        }

#if NET8_0_OR_GREATER
        stream!.Write(bytes);
#else
        var chunk = ArrayPool<byte>.Shared.Rent(ChunkLength);

        try
        {
            for (; bytes.Length > 0; bytes = bytes.Slice(Math.Min(chunk.Length, bytes.Length)))
            {
                var part = bytes.Slice(0, Math.Min(chunk.Length, bytes.Length));
                part.CopyTo(chunk);
                stream!.Write(chunk, 0, part.Length);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
#endif
    }

    public void Flush() => stream?.Flush();

    public async Task WriteAsync(NativeMemoryView view, CancellationToken cancellation)
    {
        if (buffer != null)
        {
            buffer.Write(view.GetSpan());
            return;
        }

#if NET8_0_OR_GREATER
        await stream!.WriteAsync(view.Memory, cancellation).ConfigureAwait(false);
#else
        var chunk = ArrayPool<byte>.Shared.Rent(ChunkLength);

        try
        {
            for (int at = 0, length; at < view.Memory.Length; at += length)
            {
                length = Math.Min(chunk.Length, view.Memory.Length - at);
                view.GetSpan().Slice(at, length).CopyTo(chunk);
                await stream!.WriteAsync(chunk, 0, length, cancellation).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
#endif
    }

    public Task FlushAsync(CancellationToken cancellation) => stream?.FlushAsync(cancellation) ?? Task.CompletedTask;

    public void Dispose() => stream?.Dispose();

#if NET8_0_OR_GREATER
    public ValueTask DisposeAsync() => stream?.DisposeAsync() ?? default;
#endif
}
