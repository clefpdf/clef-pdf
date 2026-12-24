using System;
using System.IO;
using System.Text;
using System.Threading;
using Clef.Pdf.Native;

namespace Clef.Pdf;

/// <summary>
/// Writes a zip file, such as an XPS or Office document. Each part goes to the stream at once, which need not allow seeking. The same parts always give the same file: all
/// have the date 1980-01-01.
/// </summary>
/// <remarks>
/// Calls come from one thread at a time. After a failure of the stream or of the library the file is damaged. Every later call then throws
/// <see cref="InvalidOperationException"/> with the first failure as its inner exception.
/// </remarks>
public sealed unsafe class PackageWriter : IDisposable
{
    private const int Idle = 0;
    private const int InUse = 1;
    private const int Finished = 2;
    private const int Failed = 3;

    private readonly OutputTarget output;
    private readonly ZipHandle zip;

    private int state;
    private Exception? failure;

    /// <summary>Starts a file.</summary>
    /// <param name="output">Receives the file from its current position on. It stays open.</param>
    public PackageWriter(Stream output)
    {
        this.output = new OutputTarget(output);
        NativeError.EnsureLibrary();
        NativeError.Check(NativeMethods.clefw_zip_create(out zip));
        zip.AddMemory(MemoryWatch.Engine);
    }

    /// <summary>Adds a text as UTF-8, compressed.</summary>
    /// <param name="name">Such as "word/document.xml", without a slash at the start. Each name once, which is not checked.</param>
    /// <param name="text">The text.</param>
    public void AddPart(string name, ReadOnlySpan<char> text)
    {
        fixed (char* characters = text)
            Add(name, characters, text.Length, ZipFlags.Utf16);
    }

    /// <summary>Adds a part.</summary>
    /// <param name="name">Such as "word/media/image1.png", without a slash at the start. Each name once, which is not checked.</param>
    /// <param name="data">The content.</param>
    /// <param name="compress">False for what is compressed already, such as images: it then goes to the stream without a copy.</param>
    public void AddPart(string name, ReadOnlySpan<byte> data, bool compress = true)
    {
        fixed (byte* bytes = data)
            Add(name, bytes, data.Length, compress ? 0 : ZipFlags.Refer, compress ? default : data);
    }

    /// <summary>Writes the directory of the file, without which it cannot be read, and flushes the stream. No part can be added afterwards.</summary>
    public void Finish()
    {
        Enter();

        try
        {
            NativeError.Check(NativeMethods.clefw_zip_finish(zip));
            WriteOutput();
            output.Flush();
            Volatile.Write(ref state, Finished);
        }
        catch (Exception exception)
        {
            Fail(exception);
            throw;
        }
    }

    /// <summary>Frees the memory. Without <see cref="Finish"/> before, what the stream has is not a complete file.</summary>
    public void Dispose() => zip.Dispose();

    /// <param name="name">Of the part.</param>
    /// <param name="data">Its content.</param>
    /// <param name="length">In units of the content.</param>
    /// <param name="flags">What the content is.</param>
    /// <param name="rest">What belongs behind the output.</param>
    private void Add(string name, void* data, int length, ZipFlags flags, ReadOnlySpan<byte> rest = default)
    {
        Check.NotNull(name, nameof(name));
        var utf8 = Encoding.UTF8.GetBytes(name);

        if (utf8.Length is 0 or > ushort.MaxValue || name[0] == '/')
            throw new ArgumentException("The name of a part has no slash at its start, and from 1 to 65535 bytes.", nameof(name));

        Enter();

        try
        {
            fixed (byte* bytes = utf8)
                NativeError.Check(NativeMethods.clefw_zip_add(zip, bytes, (uint)utf8.Length, data, (uint)length, flags));

            WriteOutput();

            if (!rest.IsEmpty)
                output.Write(rest);

            Volatile.Write(ref state, Idle);
        }
        catch (Exception exception)
        {
            Fail(exception);
            throw;
        }
    }

    private void WriteOutput()
    {
        NativeError.Check(NativeMethods.clefw_zip_output(zip, out var data, out var length));

        // The stream runs code of others, which might dispose the writer.
        using var view = new NativeView(zip, data, length);
        output.Write(view.Span);
    }

    // ---- One call at a time ----

    private void Enter()
    {
        if (zip.IsClosed)
            throw new ObjectDisposedException(nameof(PackageWriter));

        var seen = Interlocked.CompareExchange(ref state, InUse, Idle);

        if (seen != Idle)
        {
            throw seen switch
            {
                Finished => new InvalidOperationException("The file is finished."),
                Failed => new InvalidOperationException("The file failed earlier: " + failure?.Message, failure),
                _ => new InvalidOperationException("Another call on this PackageWriter is still running: from another thread, or from inside of the output stream."),
            };
        }
    }

    private void Fail(Exception exception)
    {
        failure = exception;
        Volatile.Write(ref state, Failed);
    }
}
