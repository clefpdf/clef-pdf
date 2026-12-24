using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;

namespace Clef.Pdf.Tests;

/// <summary>Finished pages become PDF on several threads: the file is the same, and the document ends in the same way.</summary>
[NonParallelizable]
public class ParallelTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(120);

    private static readonly PdfFont Pictures = ColorGlyphTests.WithPictures(('A', 0xFF0000FF), ('B', 0xFFFF0000), ('C', 0xFF00FF00));

    private static readonly byte[] Inner = TestData.Pdf(pdf =>
    {
        var page = pdf.BeginPage(100, 80);
        page.DrawText(TestData.Regular, 12, 10, 60, "inner", PdfColor.Black);
        page.LinkToUri(new PdfRect(0, 0, 50, 50), "https://example.com/inner");
        page.Finish();
    });

    private static PdfWriterOptions Options(int threads, int waiting = 0) => new() { MaxParallelism = threads, MaxWaitingPages = waiting };

    /// <summary>Everything that has a place in the file, in an order that depends on the seed only.</summary>
    private static void Draw(PdfWriter pdf, int seed, int pages)
    {
        var random = new Random(seed);
        var images = RandomDrawing.AddImages(pdf);
        var small = images[0];
        var open = new List<PdfPage>();
        var templates = new List<PdfTemplate>();
        var filled = new HashSet<PdfTemplate>();

        for (var i = 0; i < pages; i++)
        {
            var page = pdf.BeginPage(random.Next(100, 400), random.Next(100, 400));
            new RandomDrawing(seed * 1000 + i, images, pdf.CreateBlock).Draw(page, random.Next(4) == 0 ? 300 : random.Next(20));
            page.DrawText(TestData.Regular, 12, 10, 50, $"Page {i}", PdfColor.Black);

            if (random.Next(3) == 0)
            {
                templates.Add(pdf.CreateTemplate());
                page.DrawTemplate(templates[random.Next(templates.Count)], 20, 20);
                page.DrawTemplate(templates[^1], System.Numerics.Matrix3x2.CreateRotation(.1f));
            }

            switch (random.Next(12))
            {
                case 0:
                    images[random.Next(images.Length)] = pdf.AddImage([(byte)i, 0, 0, 255], 1, 1);
                    break;
                case 1:
                    images[random.Next(images.Length)] = pdf.AddPdfPage(Inner);
                    break;
                case 2:
                    page.DrawText(Pictures, 20, 50, 80, "ABC".AsSpan(0, random.Next(1, 4)), PdfColor.Black);
                    break;
                case 3:
                    open.Add(page);
                    continue;
                case 4 when templates.Count > 0:
                    Fill(templates[^1]);
                    break;
                case 5:
                    pdf.Flush();
                    break;
                case 6:
                    page.Discard();
                    continue;
            }

            page.Finish();
        }

        foreach (var page in open)
            page.Finish();

        foreach (var template in templates)
            Fill(template);

        void Fill(PdfTemplate template)
        {
            if (!filled.Add(template))
                return;

            var c = template.Content;
            c.DrawText(TestData.Bold, 14, 0, 0, $"template {template.Number}", PdfColor.FromRgb(200, 0, 0));
            c.DrawImage(small, 5, 5, 10, 10);

            if (template.Number % 5 != 1)
                c.DrawTemplate(templates[(int)template.Number - 2], 3, 3);

            template.Finish();
        }
    }

    [Test]
    public void TheFileIsTheSameForEveryNumberOfThreads()
    {
        for (var seed = 0; seed < 12; seed++)
        {
            var one = TestData.Pdf(pdf => Draw(pdf, seed, 60));

            if (seed < 3)
                Assert.That(Mutool.Draw(one), Is.Not.Empty);

            foreach (var threads in new[] { 2, 3, 4, 8, 12 })
            {
                foreach (var waiting in new[] { 0, 1, 2, 3, 7, 1000 })
                    Assert.That(TestData.Pdf(pdf => Draw(pdf, seed, 60), Options(threads, waiting)).AsSpan().SequenceEqual(one), $"seed {seed}, {threads} threads, {waiting} pages");
            }
        }
    }

    [Test]
    public void AlsoAsPdfAAndWithAsynchronousOutput()
    {
        foreach (var threads in new[] { 1, 4 })
        {
            var options = Options(threads);
            options.PdfA = true;
            options.AutoFlush = false;
            var output = new MemoryStream();

            async Task Write()
            {
                using var pdf = new PdfWriter(output, options);
                var number = pdf.CreateTemplate();

                for (var i = 0; i < 100; i++)
                {
                    var page = pdf.BeginPage(300, 200);
                    page.DrawText(TestData.Regular, 12, 10, 50, $"Page {i} of", PdfColor.Black);
                    page.DrawTemplate(number, 100, 50);
                    page.Finish();

                    if (i % 7 == 0)
                        await pdf.FlushAsync();
                }

                number.Content.DrawText(TestData.Regular, 12, 0, 0, "100", PdfColor.Black);
                number.Finish();
                await pdf.FinishAsync();
            }

            Assert.That(Write().Wait(Limit));
            expected ??= output.ToArray();
            Assert.That(output.ToArray(), Is.EqualTo(expected));
        }

        Assert.That(Mutool.Pages(expected!)[99].Replace(" ", "").Replace("\n", ""), Is.EqualTo("Page99of100"));
        expected = null;
    }

    private byte[]? expected;

    // ---- Threads ----

    private static T Get<T>(object owner, string field) => (T)owner.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;

    private static PageQueue Queue(PdfWriter pdf) => Get<Engine>(pdf, "engine").Pages!;

    private static void Heavy(PdfWriter pdf, int pages, Action<PdfPage, int>? more = null)
    {
        for (var i = 0; i < pages; i++)
        {
            var page = pdf.BeginPage(300, 300);

            for (var k = 0; k < 300; k++)
                page.DrawText(TestData.Regular, 12, k % 17, k, "A line of text that takes some time", PdfColor.Black);

            more?.Invoke(page, i);
            page.Finish();
        }
    }

    [Test]
    public void ThePagesAreWorkedOnAtTheSameTimeAndTheirNumberIsLimited()
    {
        if (Environment.ProcessorCount < 4)
            Assert.Ignore("Needs 4 processors.");

        var (most, active) = (0, 0);

        // Whether the limits are reached depends on what else the machine does, so there are some tries. They must never be exceeded.
        for (var round = 0; round < 50 && (most < 6 || active < 3); round++)
        {
            using var pdf = new PdfWriter(Stream.Null, Options(4, 6));
            var queue = Queue(pdf);
            using var block = pdf.CreateBlock();

            for (var k = 0; k < 300; k++)
                block.DrawText(TestData.Regular, 12, k % 17, k, "A line of text that takes some time", PdfColor.Black);

            // Copying a block takes far less time than making PDF of it, so the pages pile up.
            for (var i = 0; i < 200; i++)
            {
                var page = pdf.BeginPage(300, 300);
                page.DrawBlock(block, 0, 0);
                page.Finish();
                most = Math.Max(most, Get<int>(queue, "count"));
                active = Math.Max(active, Get<int>(queue, "active"));
            }

            pdf.Finish();
            Assert.That(most, Is.LessThanOrEqualTo(6));
            Assert.That(active, Is.LessThanOrEqualTo(3), "with this thread there are 4");
            Assert.That(Get<List<PageWorker>>(queue, "workers"), Has.Count.LessThanOrEqualTo(4));
        }

        Assert.That((most, active), Is.EqualTo((6, 3)));
    }

    /// <summary>One page is not worth a worker, and one alone between two images neither.</summary>
    [Test]
    public void SmallDocumentsStartNoWorker()
    {
        using var pdf = new PdfWriter(Stream.Null, Options(8));

        for (var i = 0; i < 5; i++)
        {
            pdf.AddImage([(byte)i, 0, 0, 255], 1, 1);
            Heavy(pdf, 1);
        }

        pdf.Finish();
        Assert.That(Get<List<PageWorker>>(Queue(pdf), "workers"), Is.Empty);
    }

    /// <summary>All threads of the pool make documents, so that none is left for the workers.</summary>
    [Test]
    public void ManyDocumentsOnASmallThreadPool()
    {
        ThreadPool.GetMinThreads(out var minWorkers, out var minPorts);
        ThreadPool.GetMaxThreads(out var maxWorkers, out var maxPorts);
        var one = TestData.Pdf(pdf => Heavy(pdf, 20));

        try
        {
            Assert.That(ThreadPool.SetMinThreads(1, minPorts) && ThreadPool.SetMaxThreads(Environment.ProcessorCount, maxPorts));
            var tasks = Enumerable.Range(0, 6 * Environment.ProcessorCount).Select(i => Task.Run(async () =>
            {
                var output = new MemoryStream();
                using var pdf = new PdfWriter(output, Options(2 + i % 11, i % 5));
                Heavy(pdf, 20);

                if (i % 2 == 0)
                    pdf.Finish();
                else
                    await pdf.FinishAsync();

                return output.ToArray().AsSpan().SequenceEqual(one);
            })).ToArray();
            Assert.That(Task.WaitAll(tasks, Limit), "it hangs");
            Assert.That(tasks.All(x => x.Result));
        }
        finally
        {
            ThreadPool.SetMaxThreads(maxWorkers, maxPorts);
            ThreadPool.SetMinThreads(minWorkers, minPorts);
        }
    }

    /// <summary>Not a single thread, not even later.</summary>
    [Test]
    public void AThreadPoolThatIsBlocked()
    {
        var one = TestData.Pdf(pdf => Heavy(pdf, 50));
        ThreadPool.GetMaxThreads(out var maxWorkers, out var maxPorts);
        ThreadPool.GetMinThreads(out var minWorkers, out var minPorts);
        var gate = new ManualResetEventSlim();
        byte[]? made = null;
        var thread = new Thread(() => made = TestData.Pdf(pdf => Heavy(pdf, 50), Options(8)));

        try
        {
            Assert.That(ThreadPool.SetMaxThreads(Environment.ProcessorCount, maxPorts) && ThreadPool.SetMinThreads(Environment.ProcessorCount, minPorts));

            for (var i = 0; i < 2 * Environment.ProcessorCount; i++)
                ThreadPool.QueueUserWorkItem(_ => gate.Wait());

            // The test runner may have some of the threads. What counts is that nothing new begins.
            var begins = 0;

            for (var last = -1; last != begins;)
            {
                last = begins;
                ThreadPool.QueueUserWorkItem(_ => Interlocked.Increment(ref begins));
                Thread.Sleep(300);
            }

            thread.Start();
            Assert.That(thread.Join(Limit), "it hangs");
        }
        finally
        {
            gate.Set();
            ThreadPool.SetMaxThreads(maxWorkers, maxPorts);
            ThreadPool.SetMinThreads(minWorkers, minPorts);
        }

        Assert.That(made, Is.EqualTo(one));
    }

    // ---- Failures ----

    /// <summary>For example without memory for its engine. The engine of the writer does the work, and nobody sees a difference.</summary>
    [Test]
    public void WorkersThatCannotGoOn()
    {
        var expected = TestData.Pdf(pdf => Heavy(pdf, 60));
        var broken = 0;
        Assert.That(TestData.Pdf(pdf =>
        {
            for (var i = 0; i < 60; i++)
            {
                Heavy(pdf, 1);

                if (i % 20 != 10)
                    continue;

                foreach (var worker in Get<List<PageWorker>>(Queue(pdf), "workers"))
                {
                    Get<Native.WorkerHandle>(worker, "handle").Dispose();
                    broken++;
                }
            }
        }, Options(4)), Is.EqualTo(expected));
        Assert.That(broken, Is.GreaterThan(0));
    }

    /// <summary>A record that no engine knows. No call of the API can write it.</summary>
    private static unsafe void Spoil(PdfPage page) => ((Recording)typeof(PdfCanvas).GetField("recording", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(page)!).Add((Native.Op)77, 0);

    [Test]
    public void TheFirstPageThatFailsWins([Values(1, 2, 4, 8)] int threads, [Values(0, 1, 3)] int waiting)
    {
        for (var round = 0; round < 10; round++)
        {
            var output = new MemoryStream();
            using var pdf = new PdfWriter(output, Options(threads, waiting));
            var exception = Assert.Throws<PdfException>(() =>
            {
                Heavy(pdf, 40, (page, i) =>
                {
                    if (i is 11 or 12 or 20)
                        Spoil(page);
                });
                pdf.Finish();
            });
            Assert.That(exception!.Message, Does.StartWith("Page 12 was refused: "));
            Assert.That(exception.Error, Is.EqualTo(PdfError.NotSupported));

            foreach (var call in new Action[] { pdf.Finish, pdf.Flush, () => pdf.BeginPage(1, 1), () => pdf.AddImage([0, 0, 0, 0], 1, 1), () => pdf.CreateTemplate() })
                Assert.That(Assert.Throws<InvalidOperationException>(() => call())!.InnerException, Is.SameAs(exception));

            Assert.That(async () => await pdf.FinishAsync(), Throws.InvalidOperationException);
        }
    }

    [Test]
    public async Task AStreamThatFails([Values(1, 2, 8)] int threads, [Values] bool asynchronous)
    {
        for (var after = 0; after < 30; after += 3)
        {
            var (writes, thrown) = (0, (IOException?)null);
            var output = new WatchedStream(_ =>
            {
                if (++writes > after)
                    throw thrown = new IOException("disk full");
            });
            var options = Options(threads);
            options.AutoFlush = !asynchronous;
            using var pdf = new PdfWriter(output, options);
            Exception? exception = null;

            try
            {
                for (var i = 0; i < 60; i++)
                {
                    Heavy(pdf, 1);

                    if (asynchronous)
                        await pdf.FlushAsync();
                }

                await pdf.FinishAsync();
            }
            catch (Exception e)
            {
                exception = e;
            }

            Assert.That(exception, Is.SameAs(thrown));

            // Several pages that are done go out in one piece, so with many threads there may be fewer pieces than `after`.
            if (thrown is null)
            {
                Assert.That((threads > 1, after > 0, writes <= after), Is.EqualTo((true, true, true)));
                continue;
            }

            Assert.That(Assert.Throws<InvalidOperationException>(pdf.Finish)!.InnerException, Is.SameAs(thrown));
            Assert.That(writes, Is.EqualTo(after + 1), "nothing is written after the failure");
        }
    }

    /// <summary>Calls something for each piece, synchronous or not.</summary>
    private sealed class WatchedStream(WatchedStream.Handler onWrite) : Stream
    {
        public delegate void Handler(ReadOnlySpan<byte> buffer);

        public override void Write(ReadOnlySpan<byte> buffer) => onWrite(buffer);
        public override void Write(byte[] buffer, int offset, int count) => onWrite(buffer.AsSpan(offset, count));

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellation = default)
        {
            await Task.Yield();
            onWrite(buffer.Span);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellation) => WriteAsync(buffer.AsMemory(offset, count), cancellation).AsTask();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellation) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>The output is used by the thread that calls the writer, and by no other.</summary>
    [Test]
    public void TheStreamIsOnlyUsedInsideOfCalls()
    {
        var threads = new ConcurrentDictionary<int, bool>();
        var output = new WatchedStream(_ => threads.TryAdd(Environment.CurrentManagedThreadId, true));
        var thread = new Thread(() =>
        {
            using var pdf = new PdfWriter(output, Options(8));
            Heavy(pdf, 60);
            pdf.Finish();
        });
        thread.Start();
        thread.Join();
        Assert.That(threads.Keys, Is.EqualTo(new[] { thread.ManagedThreadId }));
    }

    /// <summary>
    /// Each document leaves pages that wait, are in work, or are done. A leak would be some gigabytes: each worker has written to more than a megabyte.
    /// </summary>
    [Test]
    public void DisposedHalfWay()
    {
        void Round(int i)
        {
            var pdf = new PdfWriter(Stream.Null, Options(8, 1 + i % 40));

            try
            {
                Heavy(pdf, 1 + i % 23);

                switch (i % 4)
                {
                    case 0:
                        pdf.BeginPage(10, 10).DrawText(TestData.Regular, 10, 0, 0, "open", PdfColor.Black);
                        break;
                    case 1:
                        // Throws when the page that was spoiled is found before the end.
                        var page = pdf.BeginPage(10, 10);
                        Spoil(page);
                        page.Finish();
                        Heavy(pdf, 1);
                        break;
                    case 2:
                        Thread.Sleep(1);
                        break;
                }
            }
            finally
            {
                pdf.Dispose();
                pdf.Dispose();
            }

            Assert.That(() => pdf.BeginPage(1, 1), Throws.InstanceOf<ObjectDisposedException>());
        }

        for (var i = 0; i < 100; i++)
            Try(i);

        var before = Memory();

        for (var i = 0; i < 1000; i++)
            Try(i);

        var after = Memory();
        TestContext.WriteLine($"{before >> 20} MB before, {after >> 20} MB after");
        Assert.That(after - before, Is.LessThan(300 << 20));

        void Try(int i)
        {
            try
            {
                Round(i);
            }
            catch (PdfException exception)
            {
                Assert.That(exception.Message, Does.Contain("refused"));
            }
        }

        static long Memory()
        {
            Thread.Sleep(200);
            using var process = Process.GetCurrentProcess();
            return process.WorkingSet64;
        }
    }

    /// <summary>From another thread, in every phase. The document is complete or it is not, but nothing hangs.</summary>
    [Test]
    public void DisposedByAnotherThread()
    {
        for (var round = 0; round < 200; round++)
        {
            var pdf = new PdfWriter(Stream.Null, Options(4));
            var thread = new Thread(() =>
            {
                try
                {
                    Heavy(pdf, 12);
                    pdf.Finish();
                }
                catch (ObjectDisposedException)
                {
                }
            });
            thread.Start();
            Thread.SpinWait(round * 2000);
            pdf.Dispose();
            Assert.That(thread.Join(Limit), "it hangs");
            Assert.That(() => pdf.BeginPage(1, 1), Throws.InstanceOf<ObjectDisposedException>());
        }
    }

    /// <summary>Canceled between two pages, the document can still be finished, and the file is the same.</summary>
    [Test]
    public void CanceledWhileTheLastPagesAreMade()
    {
        var one = TestData.Pdf(pdf => Heavy(pdf, 30));
        var canceled = 0;

        for (var round = 0; round < 60; round++)
        {
            // Does not look at the token. Other streams do, and then the document counts as damaged.
            var output = new MemoryStream();
            var stream = new WatchedStream(output.Write);
            using var pdf = new PdfWriter(stream, new PdfWriterOptions { MaxParallelism = 2 + round % 3, MaxWaitingPages = 100, AutoFlush = round % 2 == 0 });
            Heavy(pdf, 30);

            for (var delay = round * 10; ; delay *= 2)
            {
                // Not disposed, because the timer may come late.
                var cancellation = new CancellationTokenSource();
                using var timer = new Timer(_ => cancellation.Cancel(), null, TimeSpan.FromMicroseconds(delay), Timeout.InfiniteTimeSpan);

                try
                {
                    pdf.FinishAsync(cancellation.Token).GetAwaiter().GetResult();
                    break;
                }
                catch (OperationCanceledException)
                {
                    canceled++;
                }

                Assert.That(output.Length, Is.LessThan(one.Length));
            }

            Assert.That(output.ToArray(), Is.EqualTo(one));
        }

        TestContext.WriteLine($"{canceled} times canceled");
        Assert.That(canceled, Is.GreaterThan(5));
    }

    /// <summary>Whoever forgets Dispose loses memory only until the garbage collector comes.</summary>
    [Test]
    public void ForgottenDocumentsAreCollected()
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static WeakReference Make()
        {
            var pdf = new PdfWriter(Stream.Null, Options(4));
            Heavy(pdf, 10);
            return new WeakReference(pdf);
        }

        var all = Enumerable.Range(0, 30).Select(_ => Make()).ToArray();
        Thread.Sleep(100);

        for (var i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.That(all.Count(x => x.IsAlive), Is.LessThan(3));
    }

    /// <summary>One small object for a page, on all threads together, whatever is on the page.</summary>
    [Test]
    public void NothingGrowsWithTheContent()
    {
        using var pdf = new PdfWriter(Stream.Null, Options(4));
        Heavy(pdf, 200);
        var before = GC.GetTotalAllocatedBytes(true);
        Heavy(pdf, 400);
        var perPage = (GC.GetTotalAllocatedBytes(true) - before) / 400.0;
        TestContext.WriteLine($"{perPage} bytes for a page");
        Assert.That(perPage, Is.LessThan(250));
        pdf.Finish();
    }
}
