using System;
using System.Threading;

namespace Clef.Pdf.Native;

/// <summary>
/// Counts the native memory of objects that are not disposed. The garbage collector does not see it, so documents that a program forgets to dispose would pile up.
/// GC.AddMemoryPressure is not used, because it also causes collections in programs that dispose everything.
/// </summary>
internal static class MemoryWatch
{
    /// <summary>About what an engine takes for a document of a few pages.</summary>
    public const long Engine = 2 << 20;

    private const long FirstLimit = 256 << 20;

    private static long used;
    private static long limit = FirstLimit;

    /// <summary>For tests.</summary>
    public static long Used => Volatile.Read(ref used);

    /// <param name="bytes">Negative when memory is given back.</param>
    public static void Add(long bytes)
    {
        var now = Interlocked.Add(ref used, bytes);
        var most = Volatile.Read(ref limit);

        // While one thread collects, the others go on.
        if (bytes > 0 && now > most && Interlocked.CompareExchange(ref limit, long.MaxValue, most) == most)
            Collect(most);
    }

    private static void Collect(long most)
    {
        try
        {
            GC.Collect();

            // The finalizers are on another thread. Waiting for all of them could end in a deadlock with code that we do not know, so only as long as they get on.
            for (long before = long.MaxValue, now; (now = Used) < before && now > most / 2; before = now)
                Thread.Sleep(5);
        }
        finally
        {
            // Memory that is in use and not forgotten: next time when there is twice as much. So a program that needs it is not held up again and again.
            Volatile.Write(ref limit, Math.Max(most, 2 * Used));
        }
    }
}
