using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Clef.Pdf.Native;

/// <summary>
/// An object of the library, by its number. An import that takes one keeps it open during the call, also when another thread disposes it or the finalizer runs.
/// </summary>
internal abstract class NativeHandle() : SafeHandle(default, ownsHandle: true)
{
    private long memory;

    public sealed override bool IsInvalid => handle == default;

    /// <summary>
    /// For calls of many threads with the same font: as an argument, the handle would make them wait for each other. The library refuses the number of a closed object. The
    /// caller keeps the owner alive.
    /// </summary>
    public ulong Number => (ulong)handle;

    /// <summary>What the object holds, for <see cref="MemoryWatch"/>. Before anyone else has the handle.</summary>
    public void AddMemory(long bytes)
    {
        memory += bytes;
        MemoryWatch.Add(bytes);
    }

    protected sealed override bool ReleaseHandle()
    {
        MemoryWatch.Add(-memory);
        return NativeMethods.clefw_close((ulong)handle) == 0;
    }
}

/// <summary>A document.</summary>
internal sealed class WriterHandle : NativeHandle;

/// <summary>Makes pages of a document on another thread. It may outlive its writer.</summary>
internal sealed class WorkerHandle : NativeHandle;

/// <summary>A font.</summary>
internal sealed class FaceHandle : NativeHandle;

/// <summary>Names and styles in a font file.</summary>
internal sealed class ScanHandle : NativeHandle;

/// <summary>A file that the library has made.</summary>
internal sealed class ResultHandle : NativeHandle;

/// <summary>A zip file that is being written.</summary>
internal sealed class ZipHandle : NativeHandle;

/// <summary>Results and working memory of shaping, outlines and subsets.</summary>
internal sealed class BufferHandle : NativeHandle
{
    public static BufferHandle Create()
    {
        NativeError.Check(NativeMethods.clefw_buffer_create(out var buffer));
        return buffer;
    }
}

/// <summary>Memory for recording, from the C heap. It is our own, so it has an address and no number, and it can grow. The caller sees to it that nobody uses the old address.</summary>
internal sealed unsafe class MemoryHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public int Capacity { get; private set; }

    public byte* Pointer => (byte*)handle;

    public MemoryHandle(int capacity) : base(ownsHandle: true) => Resize(capacity);

    /// <summary>Keeps the content. After an <see cref="OutOfMemoryException"/> everything is as before.</summary>
    public void Resize(int capacity)
    {
#if NET8_0_OR_GREATER
        SetHandle((nint)NativeMemory.Realloc((void*)handle, (nuint)capacity));
#else
        SetHandle(handle == IntPtr.Zero ? Marshal.AllocHGlobal(capacity) : Marshal.ReAllocHGlobal(handle, (nint)capacity));
#endif
        MemoryWatch.Add(capacity - Capacity);
        Capacity = capacity;
    }

    protected override bool ReleaseHandle()
    {
        MemoryWatch.Add(-Capacity);
#if NET8_0_OR_GREATER
        NativeMemory.Free((void*)handle);
#else
        Marshal.FreeHGlobal(handle);
#endif
        return true;
    }
}

/// <summary>Counts one more user of a handle, until it is disposed. The finalizer does the same for documents that nobody disposed; it
/// runs before that of the handle, because safe handles have critical finalizers.</summary>
internal sealed class HandleUse : IDisposable
{
    private SafeHandle? handle;

    public HandleUse(SafeHandle handle)
    {
        var added = false;
        handle.DangerousAddRef(ref added);
        this.handle = handle;
    }

    ~HandleUse() => Release();

    public void Dispose()
    {
        Release();
        GC.SuppressFinalize(this);
    }

    private void Release() => System.Threading.Interlocked.Exchange(ref handle, null)?.DangerousRelease();
}
