using System;
using System.Collections.Generic;
using System.Threading;
using Clef.Pdf.Native;

namespace Clef.Pdf;

/// <summary>
/// Finished pages and templates in the order of the file, while other threads make PDF of them. All methods except <see cref="Work"/> are for the thread that is inside of
/// a call on the <see cref="PdfWriter"/>. That thread alone uses the engine and the output, and it adds the results, in order.
/// </summary>
/// <remarks>
/// The workers run on the thread pool: threads of our own would cost more to start than a small document takes, and many documents at once would start far more of them than
/// there are processors. The price is that the pool may have no thread for us, for example because all of them are making documents. So nobody ever waits for a page that
/// has not been begun: the thread that needs it makes it itself. It waits only while another thread is working on the page, and workers wait for nothing.
/// </remarks>
internal sealed class PageQueue : IDisposable
{
    /// <summary>Milliseconds after which a worker lets others in the thread pool go first.</summary>
    private const int Turn = 50;

    private enum State
    {
        Waiting,
        InWork,
        Done,

        /// <summary>A worker could not do it. The engine of the writer tries again, and says what is wrong.</summary>
        Failed,
    }

    private sealed class Slot
    {
        public PageJob Job;
        public State State;
    }

    private readonly Engine engine;
    private readonly Document document;
    private readonly int maxWorkers;
    private readonly int maxPages;

    /// <summary>For the thread that is inside of the writer.</summary>
    private PageWorker? own;

    /// <summary>Has an engine and no work yet.</summary>
    private PageWorker? next;

    // ---- With the lock. Only the thread inside of the writer changes `ring`, `first` and `count`, so it reads them without. ----

    private readonly object gate = new();
    private readonly List<PageWorker> workers = [];
    private readonly Stack<PageWorker> idle = new();

    private Slot[] ring;
    private int first;
    private int count;

    /// <summary>So many pages, from the first on, are in work or done. The others wait.</summary>
    private int begun;

    /// <summary>Workers that have a place in the thread pool.</summary>
    private int active;

    private bool stopped;
    private bool closed;

    /// <param name="engine">The writer.</param>
    /// <param name="document">Gets the recordings back.</param>
    /// <param name="threads">How many threads work, with the one inside of the writer.</param>
    /// <param name="maxPages">How many pages there are at most.</param>
    public PageQueue(Engine engine, Document document, int threads, int maxPages)
    {
        this.engine = engine;
        this.document = document;
        this.maxPages = maxPages;
        maxWorkers = threads - 1;
        ring = new Slot[Math.Min(maxPages, 16)];
    }

    private Slot At(int index) => ring[(first + index) % ring.Length];

    // ---- For the writer ----

    /// <summary>Makes room for one more page. When it fails, that page has not been touched.</summary>
    public void Prepare()
    {
        while (count >= maxPages)
            Advance();

        // The last page stays for this thread. If none follows, it is not worth a worker.
        bool isWanted;

        lock (gate)
            isWanted = next is null && count > begun && active < maxWorkers && idle.Count == 0;

        if (isWanted)
            next = CreateWorker();
    }

    /// <summary>Adds a page. <see cref="Prepare"/> comes before.</summary>
    public void Add(in PageJob job)
    {
        PageWorker? worker = null;

        lock (gate)
        {
            if (count == ring.Length)
                Grow();

            ref var slot = ref ring[(first + count) % ring.Length];
            slot ??= new Slot();
            slot.Job = job;
            slot.State = State.Waiting;
            count++;

            if (count - begun >= 2 && active < maxWorkers && (idle.Count > 0 || next != null))
            {
                if (idle.Count > 0)
                    worker = idle.Pop();
                else
                    (worker, next) = (next, null);

                active++;
            }
        }

        worker?.Start();
    }

    private void Grow()
    {
        var larger = new Slot[Math.Min(maxPages, 2 * ring.Length)];

        for (var i = 0; i < count; i++)
            larger[i] = At(i);

        (ring, first) = (larger, 0);
    }

    /// <summary>Adds the pages at the front that are done to the file. Does not wait.</summary>
    public void AddReady()
    {
        while (count > 0)
        {
            lock (gate)
            {
                if (ring[first].State is not (State.Done or State.Failed))
                    return;
            }

            AddFirst();
        }
    }

    /// <summary>Adds all pages to the file.</summary>
    /// <param name="cancellation">Ends it between two pages. The document can go on.</param>
    public void Drain(CancellationToken cancellation = default)
    {
        while (count > 0)
        {
            cancellation.ThrowIfCancellationRequested();
            Advance();
        }
    }

    /// <summary>Brings the first page into the file, or does something else that has to be done, or waits until the first page is done.</summary>
    private void Advance()
    {
        Slot slot;
        var isFirst = true;

        lock (gate)
        {
            slot = ring[first];

            if (slot.State == State.InWork)
            {
                if (begun == count || stopped)
                {
                    Monitor.Wait(gate);
                    return;
                }

                isFirst = false;
            }
            else if (slot.State == State.Waiting)
            {
                // Without a worker, in the engine of the writer.
                slot.State = State.InWork;
                begun++;
            }
        }

        if (isFirst)
            AddFirst();
        else
            Help();
    }

    /// <summary>Works on the first page that waits, unless a worker has just taken it.</summary>
    private void Help()
    {
        own ??= CreateWorker();
        Slot? slot = null;

        lock (gate)
        {
            // Without memory for a worker there is only waiting left.
            if (own != null)
                slot = Begin();
            else if (ring[first].State == State.InWork)
                Monitor.Wait(gate);
        }

        if (slot != null)
            End(slot, own!.Make(slot.Job));
    }

    /// <summary>The first page is done, or this thread has begun it.</summary>
    private void AddFirst()
    {
        var slot = ring[first];
        var job = slot.Job;

        try
        {
            if (slot.State == State.Done)
                engine.AddPart(job);
            else
                engine.Add(job);
        }
        finally
        {
            lock (gate)
            {
                slot.Job = default;
                first = (first + 1) % ring.Length;
                count--;
                begun--;
            }

            document.Return(job.Content);
        }
    }

    /// <summary>After a failure of the document. What is in work comes to its end.</summary>
    public void Stop()
    {
        lock (gate)
            stopped = true;
    }

    /// <summary>Frees everything, except what a thread is using at this moment; that thread does it.</summary>
    public void Dispose()
    {
        lock (gate)
        {
            if (closed)
                return;

            stopped = closed = true;
        }

        for (var i = 0; i < count; i++)
        {
            if (At(i).State != State.InWork)
                document.Return(At(i).Job.Content);
        }

        foreach (var worker in workers)
            worker.Dispose();
    }

    // ---- Workers ----

    /// <summary>Null when the system has no memory for it. The document then goes on without.</summary>
    private PageWorker? CreateWorker()
    {
        try
        {
            var worker = new PageWorker(this, engine.Handle);
            workers.Add(worker);
            return worker;
        }
        catch (PdfException exception) when (exception.Error == PdfError.OutOfMemory)
        {
            return null;
        }
    }

    /// <summary>On a thread of the pool: as long as there are pages.</summary>
    public void Work(PageWorker worker)
    {
        var start = Environment.TickCount;

        while (true)
        {
            Slot? slot;

            lock (gate)
            {
                slot = Begin();

                if (slot is null)
                {
                    active--;
                    idle.Push(worker);
                    return;
                }
            }

            End(slot, worker.Make(slot.Job));

            if (unchecked(Environment.TickCount - start) > Turn)
            {
                worker.Start();
                return;
            }
        }
    }

    /// <summary>The first page that waits, for the thread that has the lock.</summary>
    private Slot? Begin()
    {
        if (stopped || begun == count)
            return null;

        var slot = At(begun++);
        slot.State = State.InWork;
        return slot;
    }

    private void End(Slot slot, bool isDone)
    {
        lock (gate)
        {
            if (!closed)
            {
                slot.State = isDone ? State.Done : State.Failed;

                if (ReferenceEquals(slot, ring[first]))
                    Monitor.Pulse(gate);

                return;
            }
        }

        document.Return(slot.Job.Content);
    }
}

/// <summary>An engine that makes PDF of pages and templates, one at a time, for a writer that puts them into the file.</summary>
internal sealed unsafe class PageWorker :
#if NET8_0_OR_GREATER
    IThreadPoolWorkItem,
#endif
    IDisposable
{
    private readonly PageQueue queue;
    private readonly WorkerHandle handle;

    public PageWorker(PageQueue queue, WriterHandle writer)
    {
        this.queue = queue;
        NativeError.Check(NativeMethods.clefw_worker_create(writer, out handle));
        handle.AddMemory(MemoryWatch.Engine);
    }

    /// <summary>Asks the thread pool for a thread.</summary>
    public void Start()
    {
#if NET8_0_OR_GREATER
        ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
#else
        ThreadPool.UnsafeQueueUserWorkItem(static worker => ((PageWorker)worker).Execute(), this);
#endif
    }

    /// <summary>For the thread pool.</summary>
    public void Execute() => queue.Work(this);

    /// <summary>Replaces the records of the job by what becomes of them in the file. False when that is not possible; they are still there then.</summary>
    public bool Make(in PageJob job)
    {
        try
        {
            var content = job.Content;
            var status = job.Template == 0
                ? NativeMethods.clefw_worker_page(handle, job.Width, job.Height, content.Start, (uint)content.Length, out var part, out var length)
                : NativeMethods.clefw_worker_template(handle, job.Template, content.Start, (uint)content.Length, out part, out length);

            if (status != 0)
                return false;

            // The document may be disposed meanwhile.
            using var view = new NativeView(handle, part, length);
            content.Replace(view.Span);
            return true;
        }
        catch (Exception)
        {
            // No memory, or the document is disposed. On a thread of the pool, an exception would end the process.
            return false;
        }
    }

    public void Dispose() => handle.Dispose();
}
